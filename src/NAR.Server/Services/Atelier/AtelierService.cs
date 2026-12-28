using System.Globalization;
using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using NAR.Core.Media;
using NAR.Server.Data;
using NAR.Server.Services.Network;

namespace NAR.Server.Services.Atelier;

/// <summary>
/// Atelier d'habillage : sons envoyés (et leur rythme), logos de chaîne, et fabrication en tâche
/// de fond des jingles, identités, génériques et bandes-annonces « Rétro 95 ». Chaque création
/// terminée entre dans la médiathèque (dossier « Atelier ») et peut aller dans un conducteur.
/// </summary>
public sealed class AtelierService(
    IDbContextFactory<NarDbContext> dbFactory,
    AudioAnalyzer analyzer,
    IOptions<NarOptions> options,
    ILogger<AtelierService> logger)
{
    public static readonly string[] AudioExtensions = [".mp3", ".wav", ".ogg", ".oga", ".flac", ".m4a", ".aac", ".opus", ".wma"];
    /// <summary>« fin nette » ou « fin qui résonne (2,1 s) », d'après l'analyse enregistrée.</summary>
    public static string EndingLabel(AtelierSound sound)
    {
        try
        {
            var rhythm = JsonSerializer.Deserialize<RhythmAnalysis>(sound.AnalysisJson, Json);
            return rhythm?.Ending(rhythm.Duration).Label ?? "";
        }
        catch (JsonException) { return ""; }
    }

    public static readonly JsonSerializerOptions Json = new() { NumberHandling = System.Text.Json.Serialization.JsonNumberHandling.AllowNamedFloatingPointLiterals };

    private readonly SemaphoreSlim _signal = new(0);
    private readonly System.Collections.Concurrent.ConcurrentDictionary<int, double> _live = new();

    public event Action? Changed;

    /// <summary>Avancement en direct d'une fabrication (0 à 1), sans écrire en base à chaque image.</summary>
    public double? LiveProgress(int id) => _live.TryGetValue(id, out var p) ? p : null;
    internal void SetProgress(int id, double? p)
    {
        if (p is { } v) _live[id] = v; else _live.TryRemove(id, out _);
    }

    public string Root => Path.Combine(options.Value.ResolvedDataDirectory, "atelier");
    public string SoundsDirectory => Path.Combine(Root, "sons");
    public string CreationsDirectory => Path.Combine(Root, "creations");
    public string LogoPath(int channelId) => Path.Combine(options.Value.ChannelDirectory(channelId), "logo.png");

    public void NotifyChanged() => Changed?.Invoke();
    internal Task WaitForWorkAsync(TimeSpan timeout, CancellationToken ct) => _signal.WaitAsync(timeout, ct);

    public async Task<AtelierSound> AddSoundAsync(Stream content, string originalName, CancellationToken ct, string? fourni = null)
    {
        var ext = Path.GetExtension(originalName).ToLowerInvariant();
        if (!AudioExtensions.Contains(ext)) throw new InvalidDataException("Format de son non reconnu (mp3, wav, ogg, flac, m4a…).");
        Directory.CreateDirectory(SoundsDirectory);
        var stored = $"{Guid.NewGuid():N}{ext}";
        var path = Path.Combine(SoundsDirectory, stored);
        await using (var file = File.Create(path)) await content.CopyToAsync(file, ct);

        RhythmAnalysis rhythm;
        try
        {
            rhythm = await analyzer.AnalyzeAsync(path, ct);
        }
        catch
        {
            File.Delete(path);
            throw;
        }

        await using var db = await dbFactory.CreateDbContextAsync(ct);
        // Un son fourni dont le fichier a disparu est refait sur la même fiche.
        var sound = (fourni is null ? null : await db.AtelierSounds.FirstOrDefaultAsync(s => s.Fourni == fourni, ct)) ?? db.AtelierSounds.Add(new AtelierSound()).Entity;
        {
            var name = Path.GetFileNameWithoutExtension(originalName);
            sound.Name = name.Length > 200 ? name[..200] : name;
            sound.FileName = stored;
            sound.Duration = Math.Round(rhythm.Duration, 2);
            sound.Bpm = rhythm.Bpm;
            sound.BeatCount = rhythm.Beats.Length;
            sound.AnalysisJson = JsonSerializer.Serialize(rhythm, Json);
            sound.Fourni = fourni;
        }
        await db.SaveChangesAsync(ct);
        logger.LogInformation("Son « {Name} » : {Duration:0.0} s, {Bpm} BPM, {Beats} temps", sound.Name, sound.Duration, sound.Bpm, sound.BeatCount);
        Changed?.Invoke();
        return sound;
    }

    public async Task DeleteSoundAsync(int id)
    {
        await using var db = await dbFactory.CreateDbContextAsync();
        var sound = await db.AtelierSounds.FindAsync(id);
        if (sound is null) return;
        db.AtelierSounds.Remove(sound);
        await db.SaveChangesAsync();
        try { File.Delete(Path.Combine(SoundsDirectory, sound.FileName)); } catch { }
        Changed?.Invoke();
    }

    public async Task SaveLogoAsync(int channelId, Stream content, CancellationToken ct)
    {
        // Conversion en PNG (garde la transparence) et taille raisonnable.
        using var memory = new MemoryStream();
        await content.CopyToAsync(memory, ct);
        memory.Position = 0;
        using var bitmap = SkiaSharp.SKBitmap.Decode(memory) ?? throw new InvalidDataException("Image illisible (PNG, JPEG, WebP…).");
        var scale = Math.Min(1.0, 1200.0 / Math.Max(bitmap.Width, bitmap.Height));
        using var resized = scale < 1
            ? bitmap.Resize(new SkiaSharp.SKImageInfo((int)(bitmap.Width * scale), (int)(bitmap.Height * scale)), SkiaSharp.SKFilterQuality.High)
            : bitmap.Copy();
        using var image = SkiaSharp.SKImage.FromBitmap(resized);
        using var png = image.Encode(SkiaSharp.SKEncodedImageFormat.Png, 100);
        var path = LogoPath(channelId);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        // Écrit à côté puis échangé : l'antenne ne lit jamais un logo à moitié écrit.
        await using (var file = File.Create(path + ".part")) png.SaveTo(file);
        File.Move(path + ".part", path, true);

        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var channel = await db.Channels.FindAsync([channelId], ct);
        if (channel is not null)
        {
            channel.HasLogo = true;
            await db.SaveChangesAsync(ct);
        }
    }

    /// <summary>Met une création dans la file de fabrication.</summary>
    /// <param name="reserve">
    /// Crée tout de suite la fiche de la médiathèque (durée connue d'avance) : le jingle peut être placé
    /// au conducteur avant d'être fabriqué.
    /// </param>
    public async Task<AtelierCreation> QueueAsync(AtelierCreation creation, bool reserve = false, CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        creation.Status = CreationStatus.EnAttente;
        creation.Progress = 0;
        if (creation.Seed == 0) creation.Seed = Random.Shared.Next(1, int.MaxValue);
        db.AtelierCreations.Add(creation);
        await db.SaveChangesAsync(ct);
        if (reserve)
        {
            var folder = await FolderAsync(db, ct);
            var sound = creation.SoundId is { } soundId ? await db.AtelierSounds.AsNoTracking().FirstOrDefaultAsync(s => s.Id == soundId, ct) : null;
            var path = OutputPath(creation);
            var asset = new MediaAsset
            {
                FolderId = folder.Id, Path = path, FileName = Path.GetFileName(path), Title = AssetTitle(creation), Kind = AssetKindOf((AtelierKind)creation.Kind),
                Status = AssetStatus.Absent, Error = "En cours de fabrication dans l'atelier", Duration = TimeSpan.FromSeconds(DurationOf(creation, sound)),
            };
            db.MediaAssets.Add(asset);
            await db.SaveChangesAsync(ct);
            creation.AssetId = asset.Id;
            await db.SaveChangesAsync(ct);
        }
        _signal.Release();
        Changed?.Invoke();
        return creation;
    }

    /// <summary>Dossier « Atelier » de la médiathèque.</summary>
    internal async Task<MediaFolder> FolderAsync(NarDbContext db, CancellationToken ct)
    {
        Directory.CreateDirectory(CreationsDirectory);
        var folder = await db.MediaFolders.FirstOrDefaultAsync(f => f.Path == CreationsDirectory, ct);
        if (folder is not null) return folder;
        folder = new MediaFolder { Path = CreationsDirectory, DefaultKind = AssetKind.Habillage };
        db.MediaFolders.Add(folder);
        await db.SaveChangesAsync(ct);
        return folder;
    }

    internal string OutputPath(AtelierCreation c) =>
        Path.Combine(CreationsDirectory, $"{Slug(KindLabel((AtelierKind)c.Kind))}-{Slug(c.Title)}-{c.Id}.mp4");

    internal static string AssetTitle(AtelierCreation c)
    {
        var title = $"{KindLabel((AtelierKind)c.Kind)} — {c.Title}";
        return title.Length > 300 ? title[..300] : title;
    }

    /// <summary>Durée finale : celle demandée, sans dépasser le son ; sinon celle du son.</summary>
    internal static double DurationOf(AtelierCreation c, AtelierSound? sound)
    {
        var kind = (AtelierKind)c.Kind;
        var fallback = sound?.Duration ?? kind switch { AtelierKind.BandeAnnonce or AtelierKind.Attente => 30, AtelierKind.Pub => 4, _ => 10 };
        var wanted = c.DurationSeconds is > 0 and var d ? (sound is null ? d : Math.Min(d, sound.Duration)) : fallback;
        return Math.Clamp(wanted, 2, kind == AtelierKind.BandeAnnonce ? 180 : 90);
    }

    // ── Habillage fait par la régie ─────────────────────────────────────────────────────────────

    public const string RoleIdent = "ident", RolePubDebut = "pub-debut", RolePubFin = "pub-fin", RoleAttente = "attente";

    public sealed record Pack(int ChannelId, string Palette, bool LogoNoir, int? SonIdent, int? SonPubDebut, int? SonPubFin, int? SonJingle, int? SonAttente);

    /// <summary>
    /// Habillage complet d'une chaîne : identité, entrée et sortie de pub, écran d'attente, plus les jingles
    /// automatiques de chaque programme. Chaque vidéo prend sa place dans la chaîne dès qu'elle est prête.
    /// </summary>
    public async Task PackAsync(Pack p, CancellationToken ct = default)
    {
        await SonsFournis.EnsureAsync(dbFactory, this, ct);
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var channel = await db.Channels.FirstOrDefaultAsync(c => c.Id == p.ChannelId, ct) ?? throw new InvalidOperationException("Chaîne introuvable.");
        var supplied = await db.AtelierSounds.AsNoTracking().Where(s => s.Fourni != null).ToDictionaryAsync(s => s.Fourni!, s => s.Id, ct);

        foreach (var (role, kind, title, sound, key) in new[]
                 {
                     (RoleIdent, AtelierKind.Ident, channel.Name, p.SonIdent, SonsFournis.Ident),
                     (RolePubDebut, AtelierKind.Pub, "Publicité", p.SonPubDebut, SonsFournis.PubDebut),
                     (RolePubFin, AtelierKind.Pub, "Publicité", p.SonPubFin, SonsFournis.PubFin),
                     (RoleAttente, AtelierKind.Attente, "La suite dans un instant", p.SonAttente, SonsFournis.Attente),
                 })
        {
            // Refaire le pack remplace les vidéos sur place : ce qui est au conducteur suit.
            var creation = await db.AtelierCreations.FirstOrDefaultAsync(c => c.ChannelId == p.ChannelId && c.Role == role, ct);
            if (creation is null) db.AtelierCreations.Add(creation = new AtelierCreation { ChannelId = p.ChannelId, Role = role });
            (creation.Kind, creation.Title, creation.PaletteKey, creation.SoundId, creation.LogoOnBlack) = ((int)kind, title, p.Palette, sound ?? supplied.GetValueOrDefault(key), p.LogoNoir);
            (creation.Seed, creation.Status, creation.Progress, creation.Error) = (Random.Shared.Next(1, int.MaxValue), CreationStatus.EnAttente, 0, null);
        }
        channel.HabillageAuto = true;
        channel.HabillagePalette = p.Palette;
        channel.HabillageLogoNoir = p.LogoNoir;
        channel.HabillageSonId = p.SonJingle;
        channel.EnchainementActif = true;
        channel.EnchainementJingleProgramme = true;
        await db.SaveChangesAsync(ct);
        _signal.Release();
        Changed?.Invoke();
    }

    /// <summary>Donne à une vidéo terminée sa place dans l'habillage de la chaîne.</summary>
    internal static async Task AssignAsync(NarDbContext db, AtelierCreation c, CancellationToken ct)
    {
        if (c.Role is null || c.AssetId is not { } asset || c.ChannelId is not { } id) return;
        if (await db.Channels.FirstOrDefaultAsync(x => x.Id == id, ct) is not { } channel) return;
        switch (c.Role)
        {
            case RoleIdent: channel.IdentId = asset; break;
            case RolePubDebut: channel.JinglePubDebutId = asset; break;
            case RolePubFin: channel.JinglePubFinId = asset; break;
            case RoleAttente: channel.FillerAssetId = asset; break;
        }
        await db.SaveChangesAsync(ct);
    }

    /// <summary>
    /// Jingle d'un programme de la grille : celui qui existe, ou, si la chaîne fabrique son habillage,
    /// un nouveau mis en fabrication tout de suite et déjà utilisable au conducteur.
    /// </summary>
    public async Task<MediaAsset?> JinglePourAsync(NarDbContext db, Channel channel, MediaAsset programme, DateTimeOffset start, CancellationToken ct)
    {
        if (await ProgrammeTypes.FindCreationAsync(db, programme, 0, ct, channel.Id, withPending: true) is { } existing) return existing;
        // Trop tard pour le fabriquer : la case passe sans.
        if (!channel.HabillageAuto || start < DateTimeOffset.Now.AddMinutes(10)) return null;
        var title = TitreAntenne(programme);
        if (title.Length == 0) return null;
        // Un échec n'est pas retenté sans fin : il reste affiché dans l'atelier.
        if (await db.AtelierCreations.AnyAsync(c => c.Automatique && c.ChannelId == channel.Id && c.Title == title && c.Status == CreationStatus.Erreur, ct)) return null;

        var sound = channel.HabillageSonId is { } chosen && await db.AtelierSounds.AnyAsync(s => s.Id == chosen, ct) ? chosen
            : await db.AtelierSounds.Where(s => s.Fourni == SonsFournis.Jingle).Select(s => (int?)s.Id).FirstOrDefaultAsync(ct);
        var creation = await QueueAsync(new AtelierCreation
        {
            Kind = (int)AtelierKind.Jingle, Title = title, Subtitle = "Tout de suite", ChannelId = channel.Id, Automatique = true,
            Label = programme.Kind switch { AssetKind.Film => "Cinéma", AssetKind.Episode => "Série", _ => null },
            PaletteKey = channel.HabillagePalette, LogoOnBlack = channel.HabillageLogoNoir, SoundId = sound,
            SourceAssetId = programme.SeriesName is null && title == programme.Title ? programme.Id : null,
        }, reserve: true, ct);
        return await db.MediaAssets.AsNoTracking().FirstOrDefaultAsync(a => a.Id == creation.AssetId, ct);
    }

    /// <summary>« Ma.Serie.S01E02.1080p » → « Ma Serie » ; « Le Grand Film (2019) » → « Le Grand Film ».</summary>
    public static string TitreAntenne(MediaAsset a)
    {
        var title = (a.SeriesName ?? a.Title).Trim();
        var cut = System.Text.RegularExpressions.Regex.Match(title,
            @"[\s\-–—_.(\[]*(\bS\d{1,2}\s?E\d{1,3}\b|\(\d{4}\)|\b(19|20)\d{2}\b(?=.*\b\d{3,4}p\b)|\b(2160p|1080p|720p|480p|4K|BluRay|WEB-?DL|WEBRip|DVDRip|x26[45]|HEVC|MULTI|TRUEFRENCH|VOSTFR)\b).*$",
            System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        if (cut.Success && cut.Index > 0) title = title[..cut.Index].Trim(' ', '-', '–', '—', '_', '.');
        return title.Length > 120 ? title[..120] : title;
    }

    /// <summary>Jingles automatiques dont plus aucun conducteur ne se sert depuis trois semaines.</summary>
    internal async Task PurgeAsync(CancellationToken ct)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var old = (await db.AtelierCreations.AsNoTracking().Where(c => c.Automatique && c.Status != CreationStatus.EnCours).ToListAsync(ct))
            .Where(c => (c.FinishedAt ?? c.CreatedAt) < DateTimeOffset.UtcNow.AddDays(-21)).ToList();
        foreach (var c in old)
            if (c.AssetId is null || !await db.PlaylistEntries.AnyAsync(e => e.AssetId == c.AssetId, ct)) await DeleteCreationAsync(c.Id);
    }

    /// <summary>Refaire avec un autre tirage de mosaïque (mêmes réglages).</summary>
    public async Task RedoAsync(int id)
    {
        await using var db = await dbFactory.CreateDbContextAsync();
        var c = await db.AtelierCreations.FindAsync(id);
        if (c is null) return;
        c.Seed = Random.Shared.Next(1, int.MaxValue);
        c.Status = CreationStatus.EnAttente;
        c.Progress = 0;
        c.Error = null;
        await db.SaveChangesAsync();
        _signal.Release();
        Changed?.Invoke();
    }

    /// <summary>Nombre de passages prévus d'une création (tous conducteurs).</summary>
    public async Task<int> UsesAsync(int id)
    {
        await using var db = await dbFactory.CreateDbContextAsync();
        var asset = await db.AtelierCreations.Where(c => c.Id == id).Select(c => c.AssetId).FirstOrDefaultAsync();
        return asset is null ? 0 : await db.PlaylistEntries.CountAsync(e => e.AssetId == asset);
    }

    /// <summary>Supprime une création, sa vidéo, sa fiche et ses passages prévus.</summary>
    public async Task DeleteCreationAsync(int id)
    {
        await using var db = await dbFactory.CreateDbContextAsync();
        var c = await db.AtelierCreations.FindAsync(id);
        if (c is null) return;
        db.AtelierCreations.Remove(c);
        string? file = null;
        if (c.AssetId is { } assetId && await db.MediaAssets.FindAsync(assetId) is { } asset)
        {
            await Grille.Lock.WaitAsync();
            try
            {
                foreach (var entry in await db.PlaylistEntries.Where(e => e.AssetId == assetId).ToListAsync())
                {
                    // S'il portait l'heure fixe d'une case, l'élément suivant la reprend.
                    if (entry.StartMode == StartMode.HeureFixe && await db.PlaylistEntries.Where(e => e.ChannelId == entry.ChannelId && e.Position > entry.Position).OrderBy(e => e.Position).FirstOrDefaultAsync()
                            is { StartMode: StartMode.Enchaine } next && next.GroupKey == entry.GroupKey)
                        (next.StartMode, next.FixedStart) = (StartMode.HeureFixe, entry.FixedStart);
                    db.PlaylistEntries.Remove(entry);
                }
                foreach (var channel in await db.Channels.Where(x => x.FillerAssetId == assetId || x.IdentId == assetId || x.JinglePubDebutId == assetId || x.JinglePubFinId == assetId).ToListAsync())
                {
                    if (channel.FillerAssetId == assetId) channel.FillerAssetId = null;
                    if (channel.IdentId == assetId) channel.IdentId = null;
                    if (channel.JinglePubDebutId == assetId) channel.JinglePubDebutId = null;
                    if (channel.JinglePubFinId == assetId) channel.JinglePubFinId = null;
                }
                db.MediaAssets.Remove(asset);
                file = asset.Path;
                await db.SaveChangesAsync();
            }
            finally { Grille.Lock.Release(); }
        }
        else await db.SaveChangesAsync();
        // Seulement les vidéos de l'atelier, jamais un fichier de l'utilisateur.
        if (file is not null && Path.GetDirectoryName(file) == CreationsDirectory)
            try { File.Delete(file); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { logger.LogWarning("Vidéo {File} pas supprimée : {Error}", file, ex.Message); }
        Changed?.Invoke();
    }

    /// <summary>Place une création juste après l'élément en cours d'une chaîne.</summary>
    public async Task<string> PasserEnsuiteAsync(int id, EngineMonitor monitor, CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var c = await db.AtelierCreations.AsNoTracking().FirstOrDefaultAsync(x => x.Id == id, ct);
        if (c?.AssetId is not { } assetId) throw new InvalidOperationException("Cette création n'est pas prête.");
        var channel = await db.Channels.AsNoTracking().FirstOrDefaultAsync(x => c.ChannelId == null || x.Id == c.ChannelId, ct) ?? throw new InvalidOperationException("La chaîne de cette création n'existe plus.");
        await Grille.Lock.WaitAsync(ct);
        try
        {
            var entries = await db.PlaylistEntries.Where(e => e.ChannelId == channel.Id).OrderBy(e => e.Position).ToListAsync(ct);
            var current = entries.FindIndex(e => e.Key == monitor.Get(channel.Id)?.CurrentId);
            var entry = new PlaylistEntry { ChannelId = channel.Id, AssetId = assetId, GroupKey = current >= 0 ? entries[current].GroupKey : null };
            entries.Insert(current + 1, entry);
            db.PlaylistEntries.Add(entry);
            for (var i = 0; i < entries.Count; i++) entries[i].Position = i;
            await db.SaveChangesAsync(ct);
            return current >= 0 ? $"« {c.Title} » passera juste après le programme en cours de {channel.Name}." : $"« {c.Title} » ajouté en tête du conducteur de {channel.Name}.";
        }
        finally { Grille.Lock.Release(); }
    }

    public static AssetKind AssetKindOf(AtelierKind kind) => kind switch
    {
        AtelierKind.BandeAnnonce => AssetKind.BandeAnnonce,
        AtelierKind.Generique => AssetKind.Habillage,
        AtelierKind.Attente => AssetKind.BoucheTrou,
        _ => AssetKind.Jingle,
    };

    public static string KindLabel(AtelierKind kind) => kind switch
    {
        AtelierKind.Jingle => "Jingle avant programme",
        AtelierKind.Ident => "Identité de chaîne",
        AtelierKind.Generique => "Générique",
        AtelierKind.BandeAnnonce => "Bande-annonce",
        AtelierKind.Pub => "Jingle pub",
        AtelierKind.Attente => "Écran d'attente",
        _ => kind.ToString(),
    };

    public static string Slug(string text)
    {
        var sb = new StringBuilder();
        foreach (var c in NAR.Core.Text.Accents.Strip(text))
            sb.Append(char.IsAsciiLetterOrDigit(c) ? char.ToLowerInvariant(c) : '-');
        var slug = string.Join('-', sb.ToString().Split('-', StringSplitOptions.RemoveEmptyEntries));
        return slug.Length == 0 ? "habillage" : slug.Length > 50 ? slug[..50] : slug;
    }
}

/// <summary>Fabrique les créations en attente, une à la fois, en priorité basse.</summary>
public sealed class AtelierWorker(
    IDbContextFactory<NarDbContext> dbFactory,
    AtelierService atelier,
    Retro95Renderer renderer,
    MediaLibrary library,
    SmbSources sources,
    FfmpegTools ffmpeg,
    ILogger<AtelierWorker> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await Task.Yield();
        // Une fabrication interrompue (redémarrage) repart de zéro.
        try
        {
            await using var db = await dbFactory.CreateDbContextAsync(stoppingToken);
            await db.AtelierCreations.Where(c => c.Status == CreationStatus.EnCours)
                .ExecuteUpdateAsync(s => s.SetProperty(c => c.Status, CreationStatus.EnAttente), stoppingToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "Remise en file des créations interrompues impossible");
        }

        // Vidéos à moitié faites d'un arrêt brutal.
        try { if (Directory.Exists(TempDirectory)) Directory.Delete(TempDirectory, true); } catch (IOException) { }
        var nextPurge = DateTime.UtcNow.AddMinutes(10);
        var sounds = false;

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                if (!sounds)
                {
                    await SonsFournis.EnsureAsync(dbFactory, atelier, stoppingToken);
                    sounds = true;
                }
                if (DateTime.UtcNow > nextPurge)
                {
                    nextPurge = DateTime.UtcNow.AddHours(12);
                    await atelier.PurgeAsync(stoppingToken);
                }
                if (!await RenderNextAsync(stoppingToken))
                    await atelier.WaitForWorkAsync(TimeSpan.FromSeconds(30), stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { }
            catch (Exception ex)
            {
                logger.LogError(ex, "Erreur de l'atelier d'habillage");
                await Task.Delay(3000, stoppingToken);
            }
        }
    }

    private string TempDirectory => Path.Combine(atelier.Root, "en-cours");

    private async Task<bool> RenderNextAsync(CancellationToken ct)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var creation = await db.AtelierCreations.Include(c => c.Sound)
            .Where(c => c.Status == CreationStatus.EnAttente).OrderBy(c => c.Automatique).ThenBy(c => c.Id).FirstOrDefaultAsync(ct);
        if (creation is null) return false;

        creation.Status = CreationStatus.EnCours;
        creation.Error = null;
        await db.SaveChangesAsync(ct);
        atelier.NotifyChanged();

        try
        {
            var job = await BuildJobAsync(db, creation, ct);
            var lastSaved = 0.0;
            // Appel direct (pas Progress<T>, qui livre dans le désordre et pouvait écrire après la fin).
            var progress = new DirectProgress(p =>
            {
                atelier.SetProgress(creation.Id, p);
                if (p - lastSaved < 0.05) return;
                lastSaved = p;
                atelier.NotifyChanged();
            });
            var started = DateTimeOffset.UtcNow;
            var folder = await atelier.FolderAsync(db, ct);
            await renderer.RenderAsync(job, progress, ct);

            // Fabriquée à l'écart, contrôlée, puis mise en place d'un coup : l'antenne et la médiathèque ne voient
            // jamais une vidéo incomplète, même si l'on refait un jingle pendant sa diffusion.
            var check = await ffmpeg.ProbeAsync(job.OutputPath, ct);
            if (!check.Ok || Math.Abs(check.Duration.TotalSeconds - job.Duration) > 1)
                throw new InvalidOperationException($"Vidéo incomplète ({check.Error ?? $"{check.Duration.TotalSeconds:0.0} s au lieu de {job.Duration:0.0} s"}).");
            var asset = creation.AssetId is { } known ? await db.MediaAssets.FirstOrDefaultAsync(a => a.Id == known, ct) : null;
            var final = asset is not null && Path.GetDirectoryName(asset.Path) == atelier.CreationsDirectory ? asset.Path : atelier.OutputPath(creation);
            await MoveAsync(job.OutputPath, final, ct);

            await library.ScanFolderAsync(folder.Id, ct);
            asset = await db.MediaAssets.FirstOrDefaultAsync(a => a.Path == final, ct);
            if (asset is not null)
            {
                await db.Entry(asset).ReloadAsync(ct);
                asset.Kind = AtelierService.AssetKindOf((AtelierKind)creation.Kind);
                asset.Title = AtelierService.AssetTitle(creation);
            }

            creation.Status = CreationStatus.Pret;
            creation.Progress = 1;
            creation.AssetId = asset?.Id;
            creation.FinishedAt = DateTimeOffset.UtcNow;
            await db.SaveChangesAsync(ct);
            await AtelierService.AssignAsync(db, creation, ct);
            logger.LogInformation("Atelier : « {Title} » fabriqué en {Seconds:0.0} s", creation.Title, (DateTimeOffset.UtcNow - started).TotalSeconds);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            creation.Status = CreationStatus.Erreur;
            creation.Error = ex.Message.Length > 500 ? ex.Message[..500] : ex.Message;
            if (await db.AtelierCreations.AsNoTracking().AnyAsync(c => c.Id == creation.Id, CancellationToken.None)) // supprimée pendant sa fabrication ?
                await db.SaveChangesAsync(CancellationToken.None);
            logger.LogWarning("Atelier : échec de « {Title} » : {Error}", creation.Title, ex.Message);
        }
        atelier.SetProgress(creation.Id, null);
        atelier.NotifyChanged();
        return true;
    }

    private sealed class DirectProgress(Action<double> report) : IProgress<double>
    {
        public void Report(double value) => report(value);
    }

    /// <summary>Remplace une vidéo ; sous Windows, un fichier en cours de diffusion est verrouillé : on attend la fin.</summary>
    private static async Task MoveAsync(string from, string to, CancellationToken ct)
    {
        for (var attempt = 0; ; attempt++)
        {
            try { File.Move(from, to, true); return; }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException && attempt < 60) { await Task.Delay(3000, ct); }
        }
    }

    private async Task<AtelierJob> BuildJobAsync(NarDbContext db, AtelierCreation c, CancellationToken ct)
    {
        var kind = (AtelierKind)c.Kind;
        var channel = c.ChannelId is { } chId ? await db.Channels.AsNoTracking().FirstOrDefaultAsync(x => x.Id == chId, ct) : null;
        var width = channel?.Width ?? 1920;
        var height = channel?.Height ?? 1080;
        var rate = FrameRate.Parse(channel?.FrameRate ?? "25");
        var logo = channel is { HasLogo: true } ? atelier.LogoPath(channel.Id) : null;

        if (kind != AtelierKind.Ident && !Retro95Renderer.CanWrite(c.Title))
            throw new InvalidOperationException("La police de l'habillage ne sait pas écrire ce titre (alphabet non latin, ou seulement des symboles).");

        string? soundPath = null;
        RhythmAnalysis rhythm;
        var duration = AtelierService.DurationOf(c, c.Sound);
        if (c.Sound is { } sound)
        {
            soundPath = Path.Combine(atelier.SoundsDirectory, sound.FileName);
            if (!File.Exists(soundPath)) throw new FileNotFoundException("Le son de cette création a été supprimé.");
            rhythm = JsonSerializer.Deserialize<RhythmAnalysis>(sound.AnalysisJson, AtelierService.Json)
                     ?? throw new InvalidDataException("Analyse du son illisible : renvoyez le son.");
        }
        else
        {
            rhythm = RhythmAnalysis.Grid(duration);
        }
        string? source = null;
        double[] starts = [];
        if (kind == AtelierKind.BandeAnnonce)
        {
            var asset = c.SourceAssetId is { } aid ? await db.MediaAssets.AsNoTracking().FirstOrDefaultAsync(a => a.Id == aid, ct) : null;
            if (asset is not { Status: AssetStatus.Pret }) throw new InvalidOperationException("Choisissez un programme prêt (analysé) pour la bande-annonce.");
            source = sources.Playable(asset);
            var check = await ffmpeg.ProbeAsync(source, ct);
            if (!check.Ok) throw new InvalidOperationException($"Programme illisible pour la bande-annonce ({check.Error}). Sa source (partage, Jellyfin) est-elle joignable ?");
            var total = asset.Duration.TotalSeconds;
            starts = (c.ExtractStarts ?? "").Split(new[] { ',', ';', ' ' }, StringSplitOptions.RemoveEmptyEntries)
                .Select(s => Components.Shared.Fmt.TryParseTime(s, out var ts) ? ts.TotalSeconds : -1)
                .Where(s => s >= 0 && s < total - 1)
                .ToArray();
            if (starts.Length == 0)
            {
                // Extraits répartis entre 10 % et 85 % du programme (on évite génériques et fin).
                const int count = 10;
                starts = Enumerable.Range(0, count).Select(i => total * (0.10 + 0.75 * i / (count - 1))).ToArray();
            }
        }

        Directory.CreateDirectory(TempDirectory);
        var output = Path.Combine(TempDirectory, $"{c.Id}.mp4");
        return new AtelierJob(kind, c.Title, c.Subtitle, c.Label, Palettes.Get(c.PaletteKey), soundPath, rhythm, logo, c.LogoOnBlack,
            width, height, rate, duration, source, starts, c.Seed, output, channel?.Name);
    }
}
