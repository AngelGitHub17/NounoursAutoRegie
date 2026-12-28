using System.Collections.Concurrent;
using Microsoft.EntityFrameworkCore;
using NAR.Core.Alerts;
using NAR.Core.Scheduling;
using NAR.Server.Data;

namespace NAR.Server.Services;

/// <summary>Un média prévu à l'antenne qui ne s'ouvre pas.</summary>
public sealed record FichierEnPanne(int ChannelId, string Channel, string Title, DateTimeOffset At, string Error, int AssetId, int? FolderId, bool SourceDown);

/// <summary>
/// Ouvre à l'avance chaque fichier des prochaines 24 h, et remplace ceux qui ne marchent toujours pas
/// vingt minutes avant leur passage. Rien n'est remplacé plus tôt : le PC des films est peut-être
/// simplement éteint pour la nuit.
/// </summary>
public sealed class Verification(
    IDbContextFactory<NarDbContext> dbFactory,
    ScheduleService schedule,
    FfmpegTools ffmpeg,
    Network.SmbSources sources,
    Notifier notifier,
    ILogger<Verification> logger) : BackgroundService
{
    private static readonly TimeSpan Horizon = TimeSpan.FromHours(24);
    /// <summary>Une source éteinte n'est signalée que si l'on en a besoin bientôt.</summary>
    private static readonly TimeSpan SourceNotice = TimeSpan.FromHours(3);
    private static readonly TimeSpan ReplaceBefore = TimeSpan.FromMinutes(20);

    private sealed record Check(DateTimeOffset At, long Stamp, string? Error);
    private sealed record ChannelView(int Id, string Name, bool Loop, List<UpcomingProgramme> Items, DateTimeOffset? Then, DateTimeOffset At);

    private readonly ConcurrentDictionary<int, Check> _checks = new();
    private readonly ConcurrentDictionary<int, (DateTimeOffset At, string? Error, string Name)> _sources = new();
    private readonly SemaphoreSlim _wake = new(0);
    private volatile IReadOnlyList<ChannelView> _views = [];
    private readonly HashSet<string> _hopeless = new();

    /// <summary>Un premier tour complet a été fait depuis le démarrage.</summary>
    public bool Ready { get; private set; }
    public bool Running { get; private set; }
    public (int Done, int Total) Progress { get; private set; }
    public DateTimeOffset? LastRunAt { get; private set; }
    public IReadOnlyList<FichierEnPanne> Pannes { get; private set; } = [];
    public IReadOnlyList<AlertCondition> Problemes { get; private set; } = [];

    public event Action? Changed;
    /// <summary>Programme remplacé (chaîne, titre, détail).</summary>
    public event Action<int, string, string>? Replaced;

    public static bool Owns(string key) => key.StartsWith("fichiers:") || key.StartsWith("source:") || key.StartsWith("trou:");

    /// <summary>Tout revérifier maintenant.</summary>
    public void Now()
    {
        _checks.Clear();
        _sources.Clear();
        _wake.Release();
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            await Task.Delay(TimeSpan.FromSeconds(25), stoppingToken); // l'antenne d'abord
            while (!stoppingToken.IsCancellationRequested)
            {
                try { await RunOnceAsync(stoppingToken); }
                catch (Exception ex) when (!stoppingToken.IsCancellationRequested) { logger.LogWarning(ex, "Vérification des fichiers à venir"); }
                finally { Running = false; }
                Changed?.Invoke();
                await _wake.WaitAsync(TimeSpan.FromMinutes(1), stoppingToken);
            }
        }
        catch (OperationCanceledException) { }
    }

    private async Task RunOnceAsync(CancellationToken ct)
    {
        await LoadAsync(ct);
        var now = DateTimeOffset.Now;
        var all = _views.SelectMany(v => v.Items.Where(i => !i.OnAir).Select(i => (View: v, Item: i))).ToList();
        var todo = all.GroupBy(x => x.Item.Entry.AssetId).Select(g => g.MinBy(x => x.Item.Start).Item)
            .Where(i => Stale(i, now)).OrderBy(i => i.Start).ToList();
        Running = todo.Count > 0;
        for (var i = 0; i < todo.Count && !ct.IsCancellationRequested; i++)
        {
            Progress = (i, todo.Count);
            if (i % 5 == 0) Changed?.Invoke();
            await CheckAsync(todo[i].Entry.Asset!, ct);
            // Un long premier tour ne doit pas retarder un remplacement urgent.
            if (i % 20 == 19) { Evaluate(); await ReplaceAsync(ct); }
        }
        Progress = (todo.Count, todo.Count);
        Evaluate();
        if (await ReplaceAsync(ct)) { await LoadAsync(ct); Evaluate(); }
        LastRunAt = DateTimeOffset.Now;
        Ready = true;
        foreach (var id in _checks.Keys.Except(all.Select(x => x.Item.Entry.AssetId)).ToList())
            if (_checks.TryGetValue(id, out var c) && now - c.At > TimeSpan.FromHours(12)) _checks.TryRemove(id, out _);
    }

    private async Task LoadAsync(CancellationToken ct)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var ids = await db.Channels.Where(c => c.Enabled).Select(c => c.Id).ToListAsync(ct);
        // Un jingle encore en fabrication n'a pas de fichier : ce n'est pas une panne.
        var making = (await db.AtelierCreations.AsNoTracking().Where(c => c.AssetId != null && (c.Status == CreationStatus.EnAttente || c.Status == CreationStatus.EnCours))
            .Select(c => c.AssetId!.Value).ToListAsync(ct)).ToHashSet();
        var views = new List<ChannelView>();
        var now = DateTimeOffset.Now;
        foreach (var id in ids)
            if (await schedule.UpcomingAsync(id, Horizon * 2, ct, withBroken: true) is { } u)
                views.Add(new ChannelView(id, u.Channel.Name, u.Channel.Loop, 
                    u.Items.Where(i => i.End > now && i.Start < now + Horizon && !(making.Contains(i.Entry.AssetId) && i.Start > now.AddMinutes(20))).ToList(), u.Items.FirstOrDefault(i => i.Start >= now + Horizon)?.Start, now));
        _views = views;
    }

    private bool Stale(UpcomingProgramme item, DateTimeOffset now)
    {
        if (!_checks.TryGetValue(item.Entry.AssetId, out var c) || c.Stamp != item.Entry.Asset!.FileModifiedUtc.Ticks) return true;
        var age = now - c.At;
        var soon = item.Start - now < TimeSpan.FromMinutes(45);
        return c.Error is not null ? age > TimeSpan.FromMinutes(soon ? 3 : 10) : age > (soon ? TimeSpan.FromMinutes(30) : TimeSpan.FromHours(6));
    }

    private async Task<string?> CheckAsync(MediaAsset asset, CancellationToken ct)
    {
        string? error;
        if (await SourceErrorAsync(asset.FolderId, ct) is { } down) error = down;
        else if (!Network.SmbSources.IsRemote(asset.Path) && !File.Exists(asset.Path)) error = "fichier introuvable";
        else error = Explain(await ffmpeg.CheckReadableAsync(sources.Playable(asset), asset.Duration, ct));
        _checks[asset.Id] = new Check(DateTimeOffset.Now, asset.FileModifiedUtc.Ticks, error);
        return error;
    }

    private static string? Explain(string? error) => error switch
    {
        null => null,
        _ when error.Contains("404") => "fichier introuvable sur le serveur",
        _ when error.Contains("5XX") || error.Contains("503") => "fichier introuvable ou refusé par le partage",
        _ when error.Contains("moov atom") || error.Contains("Invalid data") => "fichier abîmé ou incomplet",
        _ => error.Length > 200 ? error[..200] : error,
    };

    /// <summary>Le partage ou le serveur répond-il ? Une réponse vaut deux minutes.</summary>
    private async Task<string?> SourceErrorAsync(int? folderId, CancellationToken ct)
    {
        if (folderId is not { } id) return null;
        if (_sources.TryGetValue(id, out var known) && DateTimeOffset.Now - known.At < TimeSpan.FromMinutes(2)) return known.Error;
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        if (await db.MediaFolders.AsNoTracking().FirstOrDefaultAsync(f => f.Id == id, ct) is not { } folder) return null;
        string? error = null;
        var name = folder.Source switch
        {
            FolderSource.Smb => $"{folder.SmbShare} sur {folder.SmbHost}",
            FolderSource.Jellyfin => $"{folder.RemoteLibraryName} de Jellyfin",
            _ => Path.GetFileName(folder.Path.TrimEnd('/', '\\')),
        };
        try
        {
            switch (folder.Source)
            {
                case FolderSource.Smb:
                    await Task.Run(() => { using var session = Network.SmbSession.Open(sources.TargetOf(folder)); }, ct).WaitAsync(TimeSpan.FromSeconds(20), ct);
                    break;
                case FolderSource.Jellyfin:
                    await sources.JellyfinOf(folder).ServerNameAsync(ct).WaitAsync(TimeSpan.FromSeconds(20), ct);
                    break;
                default:
                    if (!Directory.Exists(folder.Path)) error = "dossier introuvable";
                    break;
            }
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            error = ex is TimeoutException ? "ne répond pas" : ex.Message.TrimEnd('.');
        }
        _sources[id] = (DateTimeOffset.Now, error, name);
        return error;
    }

    /// <summary>
    /// Source en panne : elle ne répond pas, ou aucun de ses fichiers essayés (au moins trois) ne s'ouvre
    /// (Jellyfin allumé, mais le disque des films éteint).
    /// </summary>
    private HashSet<int> DownFolders(IEnumerable<UpcomingProgramme> items)
    {
        var down = _sources.Where(s => s.Value.Error is not null).Select(s => s.Key).ToHashSet();
        foreach (var g in items.Select(i => i.Entry.Asset!).Where(a => a.FolderId is not null).DistinctBy(a => a.Id).GroupBy(a => a.FolderId!.Value))
        {
            var results = g.Select(a => _checks.GetValueOrDefault(a.Id)).OfType<Check>().ToList();
            if (results.Count >= 3 && results.All(r => r.Error is not null)) down.Add(g.Key);
        }
        return down;
    }

    private void Evaluate()
    {
        var now = DateTimeOffset.Now;
        var down = DownFolders(_views.SelectMany(v => v.Items));
        var broken = new List<FichierEnPanne>();
        var problems = new List<AlertCondition>();
        foreach (var v in _views)
        {
            var mine = v.Items.Where(i => !i.OnAir && _checks.GetValueOrDefault(i.Entry.AssetId)?.Error is not null)
                .DistinctBy(i => i.Entry.AssetId)
                .Select(i => new FichierEnPanne(v.Id, v.Name, i.Entry.DisplayTitle, i.Start, _checks[i.Entry.AssetId].Error!, i.Entry.AssetId,
                    i.Entry.Asset!.FolderId, i.Entry.Asset.FolderId is { } f && down.Contains(f)))
                .OrderBy(f => f.At).ToList();
            broken.AddRange(mine);
            var files = mine.Where(f => !f.SourceDown).ToList();
            if (files.Count > 0)
                problems.Add(new($"fichiers:{v.Id}", AlertLevel.Avertissement,
                    files.Count == 1 ? $"{v.Name} : un fichier prévu ne s'ouvre pas" : $"{v.Name} : {files.Count} fichiers prévus ne s'ouvrent pas",
                    string.Join("\n", files.Take(5).Select(f => $"{Grille.When(f.At)} « {f.Title} » : {f.Error}")) + (files.Count > 5 ? $"\n… et {files.Count - 5} autre(s)" : ""),
                    TimeSpan.Zero, v.Id));
        }
        foreach (var g in broken.Where(f => f.SourceDown).GroupBy(f => f.FolderId!.Value))
        {
            var first = g.MinBy(f => f.At)!;
            if (first.At - now > SourceNotice) continue;
            var (_, error, name) = _sources.GetValueOrDefault(g.Key);
            problems.Add(new($"source:{g.Key}", AlertLevel.Avertissement, $"Source « {name ?? "?"} » injoignable",
                $"{error ?? "Elle répond, mais aucun de ses fichiers ne s'ouvre"}. Premier besoin : {Quand(first.At)} sur {first.Channel}, « {first.Title} ». Allume l'ordinateur qui la partage.", TimeSpan.FromSeconds(30)));
        }
        Pannes = broken;
        Problemes = problems;
    }

    /// <summary>Trous du conducteur dans les 24 h (chaînes en boucle : jamais).</summary>
    public List<AlertCondition> Trous(int minutes)
    {
        var list = new List<AlertCondition>();
        var now = DateTimeOffset.Now;
        foreach (var v in _views.Where(v => !v.Loop))
        {
            var holes = ScheduleGuard.Holes(v.Items.Select(i => (i.Start, i.End)), now, v.At + Horizon, TimeSpan.FromMinutes(minutes));
            if (holes.Count == 0) continue;
            string Say(ScheduleHole h) => h.End < v.At + Horizon ? $"• {Quand(h.Start)}, pendant {Components.Shared.Fmt.Duration(h.Duration)}"
                : v.Then is { } next ? $"• {Quand(h.Start)}, pendant {Components.Shared.Fmt.Duration(next - h.Start)}" : $"• plus rien de prévu après {Quand(h.Start)}";
            list.Add(new($"trou:{v.Id}", AlertLevel.Avertissement, v.Items.Count == 0 ? $"{v.Name} : aucun programme prévu" : $"{v.Name} : {(holes.Count == 1 ? "un trou" : $"{holes.Count} trous")} dans les 24 h",
                v.Items.Count == 0 ? "Le conducteur est vide : le bouche-trou va passer en continu." : string.Join("\n", holes.Take(4).Select(Say)) + (holes.Count > 4 ? $"\n… et {holes.Count - 4} autre(s)" : ""), TimeSpan.FromSeconds(60), v.Id));
        }
        return list;
    }

    // ── Remplacement ────────────────────────────────────────────────────────────────────────────

    /// <summary>« aujourd'hui 20:50 », pour le milieu d'une phrase.</summary>
    private static string Quand(DateTimeOffset t) => Grille.When(t) is var w ? char.ToLower(w[0]) + w[1..] : "";

    private static bool IsProgramme(AssetKind k) => k is AssetKind.Film or AssetKind.Programme or AssetKind.Episode;

    private async Task<bool> ReplaceAsync(CancellationToken ct)
    {
        if (!notifier.Settings.Remplacement) return false;
        var any = false;
        foreach (var v in _views)
        {
            var now = DateTimeOffset.Now;
            // Sur une chaîne en boucle, seuls les éléments posés par la grille sont touchés : les autres reviennent
            // à chaque tour, les remplacer serait définitif. Pas l'élément imminent : le moteur l'a déjà préchargé.
            var due = v.Items.Where(i => !i.OnAir && (!v.Loop || i.Entry.GroupKey is not null) && i.Start > now.AddSeconds(60) && i.Start < now + ReplaceBefore
                                         && _checks.GetValueOrDefault(i.Entry.AssetId)?.Error is not null && !_hopeless.Contains(i.Entry.Key)).ToList();
            if (due.Count == 0) continue;
            await Grille.Lock.WaitAsync(ct);
            try
            {
                foreach (var item in due) any |= await ReplaceOneAsync(v, item, ct);
            }
            finally { Grille.Lock.Release(); }
        }
        return any;
    }

    private async Task<bool> ReplaceOneAsync(ChannelView view, UpcomingProgramme item, CancellationToken ct)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var entries = await db.PlaylistEntries.Include(e => e.Asset).Where(e => e.ChannelId == view.Id).OrderBy(e => e.Position).ToListAsync(ct);
        var entry = entries.FirstOrDefault(e => e.Key == item.Entry.Key);
        if (entry?.Asset is not { } original || entry.AssetId != item.Entry.AssetId) return false; // déjà changé (à la main, ou avec la partie précédente)
        var error = _checks.GetValueOrDefault(original.Id)?.Error;
        if (error is null) return false;

        // Un habillage ou un spot illisible est simplement retiré : la suite s'enchaîne.
        if (!IsProgramme(original.Kind))
        {
            Remove(db, entries, entry);
            await RenumberAsync(db, entries, ct);
// Journal seulement : l'alerte sur le fichier ou la source est déjà partie, inutile d'en envoyer une par bande-annonce.
            logger.LogInformation("{Channel} : « {Title} » ({At}) retiré du conducteur, {Error}", view.Name, entry.DisplayTitle, Quand(item.Start), error);
            return true;
        }

        // Toutes les parties à venir du même programme (film coupé par la pub).
        var parts = entry.GroupKey is null ? [entry]
            : entries.Where(e => e.GroupKey == entry.GroupKey && e.AssetId == original.Id && e.Position >= entry.Position).ToList();
        var room = parts.Aggregate(TimeSpan.Zero, (t, e) => t + e.PlayedDuration);

        var planned = view.Items.Select(i => i.Entry.AssetId).ToHashSet();
        var down = DownFolders(view.Items);
        var pool = (await db.MediaAssets.AsNoTracking().Where(a => a.Status == AssetStatus.Pret).ToListAsync(ct))
            .Where(a => a.Id != original.Id && (a.FolderId is not { } f || !down.Contains(f)) && _checks.GetValueOrDefault(a.Id)?.Error is null).ToList();
        bool Earlier(MediaAsset a) => original.SeriesName is not null && a.SeriesName == original.SeriesName
            && (a.SeasonNumber ?? 0, a.EpisodeNumber ?? 0).CompareTo((original.SeasonNumber ?? 0, original.EpisodeNumber ?? 0)) < 0;
        // Une émission pour adultes ne remplace jamais un programme plus sage.
        var limit = Signaletique.Of(original) ?? 0;
        var ranked = ScheduleGuard.Rank(pool.Where(a => IsProgramme(a.Kind) && (Signaletique.Of(a) ?? 0) <= limit)
            .Select(a => new ReplacementCandidate(a.Id, a.Duration, a.Kind == original.Kind, Earlier(a), planned.Contains(a.Id))), room);
        MediaAsset? choice = null;
        foreach (var candidate in ranked.Take(5))
        {
            var asset = pool.First(a => a.Id == candidate.Id);
            if (await CheckAsync(asset, ct) is null) { choice = asset; break; }
        }
        if (choice is null)
        {
            _hopeless.Add(entry.Key);
            Tell(view, $"{view.Name} : « {entry.DisplayTitle} » ne peut pas être remplacé", $"Prévu {Quand(item.Start)}, {error}. Aucun autre programme lisible ne tient à sa place ({Components.Shared.Fmt.Duration(room)}).");
            return false;
        }

        // Le jingle « à suivre » du programme d'origine annoncerait le mauvais titre.
        if (entry.GroupKey is not null && await ProgrammeTypes.FindCreationAsync(db, original, 0, ct, view.Id, withPending: true) is { } jingle)
            foreach (var j in entries.Where(e => e.GroupKey == entry.GroupKey && e.AssetId == jingle.Id && e.Position < entry.Position
                                                 && view.Items.Any(i => i.Entry.Key == e.Key && !i.OnAir && i.Start > DateTimeOffset.Now.AddSeconds(60))).ToList())
                Remove(db, entries, j);

        var name = entry.DisplayTitle;
        var cuts = ScheduleGuard.Split(parts.Select(p => p.PlayedDuration).ToList(), choice.Duration);
        for (var i = 0; i < parts.Count; i++)
        {
            var p = parts[i];
            // Nouvelle clé : le moteur ne doit pas reprendre l'ancien fichier déjà préparé sous ce nom.
            (p.Key, p.AssetId, p.Asset, p.TitleOverride, p.RemplaceDe) = (Guid.NewGuid().ToString("N"), choice.Id, null, null, Cut(name));
            (p.InPoint, p.OutPoint) = (i == 0 ? null : cuts[i].In, i == parts.Count - 1 ? null : cuts[i].Out);
            p.CoupureAuto = parts.Count > 1 && i < parts.Count - 1;
        }

        // Le temps gagné est comblé par du remplissage, comme dans la grille.
        var left = room - choice.Duration;
        var channel = await db.Channels.AsNoTracking().FirstAsync(c => c.Id == view.Id, ct);
        var kinds = channel.RemplissageKinds.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(k => Enum.TryParse<AssetKind>(k, out var kind) ? kind : (AssetKind?)null).OfType<AssetKind>().Append(AssetKind.BandeAnnonce).ToHashSet();
        var reserved = (await db.Campagnes.AsNoTracking().SelectMany(c => c.Spots).Select(s => s.AssetId).ToListAsync(ct)).ToHashSet();
        var fillers = pool.Where(a => kinds.Contains(a.Kind) && !reserved.Contains(a.Id) && a.Id != choice.Id && (Signaletique.Of(a) ?? 0) <= limit).ToList();
        var at = entries.IndexOf(parts[^1]) + 1;
        for (var n = 0; n < 40 && left > TimeSpan.FromSeconds(5); n++)
        {
            var fit = fillers.Where(a => a.Duration > TimeSpan.Zero && a.Duration <= left).OrderByDescending(a => a.Duration).Take(4).ToList();
            if (fit.Count == 0) break;
            var pick = fit[Random.Shared.Next(fit.Count)];
            fillers.Remove(pick);
            if (await CheckAsync(pick, ct) is not null) continue;
            var filler = new PlaylistEntry { ChannelId = view.Id, AssetId = pick.Id, GroupKey = entry.GroupKey, Remplissage = true };
            db.PlaylistEntries.Add(filler);
            entries.Insert(at++, filler);
            left -= pick.Duration;
        }
        await RenumberAsync(db, entries, ct);
        Tell(view, $"{view.Name} : programme remplacé", $"{Grille.When(item.Start)} : « {choice.Title} » passe à la place de « {name} » : {error}.");
        return true;
    }

    /// <summary>Retire un élément ; s'il portait l'heure fixe de sa case, le suivant la reprend.</summary>
    private static void Remove(NarDbContext db, List<PlaylistEntry> entries, PlaylistEntry entry)
    {
        var index = entries.IndexOf(entry);
        if (entry.StartMode == StartMode.HeureFixe && index + 1 < entries.Count && entries[index + 1] is { StartMode: StartMode.Enchaine } next && next.GroupKey == entry.GroupKey)
            (next.StartMode, next.FixedStart) = (StartMode.HeureFixe, entry.FixedStart);
        entries.Remove(entry);
        db.PlaylistEntries.Remove(entry);
    }

    private static async Task RenumberAsync(NarDbContext db, List<PlaylistEntry> entries, CancellationToken ct)
    {
        for (var i = 0; i < entries.Count; i++) entries[i].Position = i;
        await db.SaveChangesAsync(ct);
    }

    private void Tell(ChannelView view, string title, string detail)
    {
        logger.LogWarning("{Title} — {Detail}", title, detail);
        Replaced?.Invoke(view.Id, title, detail);
    }

    private static string Cut(string text) => text.Length <= 300 ? text : text[..300];
}
