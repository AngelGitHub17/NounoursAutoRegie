using System.Globalization;
using Microsoft.EntityFrameworkCore;
using NAR.Core.Scheduling;
using NAR.Server.Data;

namespace NAR.Server.Services;

/// <summary>
/// Choix des spots pour une suite d'écrans pub d'une chaîne. Une session garde le compte de ce qu'elle
/// vient de placer : on en ouvre une par programmation (grille, insertion d'un programme type).
/// </summary>
public sealed class AdSession
{
    private readonly int _channelId;
    private readonly List<Campagne> _campaigns;
    private readonly List<MediaAsset> _free;
    private readonly MediaAsset? _debut, _fin;
    private readonly Dictionary<(int Campaign, DateTime Day), int> _daily = new();
    private readonly Dictionary<int, int> _total = new();
    private readonly Dictionary<int, int> _aired = new();

    private AdSession(int channelId, List<Campagne> campaigns, List<MediaAsset> free, MediaAsset? debut, MediaAsset? fin) =>
        (_channelId, _campaigns, _free, _debut, _fin) = (channelId, campaigns, free, debut, fin);

    public bool HasSpots => _free.Count > 0 || _campaigns.Any(c => c.Spots.Count > 0);

    public static async Task<AdSession> OpenAsync(NarDbContext db, Channel channel, CancellationToken ct)
    {
        var all = await db.Campagnes.AsNoTracking().Include(c => c.Spots).ThenInclude(s => s.Asset).ToListAsync(ct);
        // Un spot rattaché à une campagne ne passe que dans le cadre de celle-ci, même si elle est finie.
        var reserved = all.SelectMany(c => c.Spots).Select(s => s.AssetId).ToHashSet();
        var free = (await db.MediaAssets.AsNoTracking().Where(a => a.Kind == AssetKind.Spot && a.Status == AssetStatus.Pret).ToListAsync(ct))
            .Where(a => a.Duration > TimeSpan.Zero && !reserved.Contains(a.Id)).ToList();
        async Task<MediaAsset?> Ready(int? id) => id is { } i
            ? await db.MediaAssets.AsNoTracking().FirstOrDefaultAsync(a => a.Id == i && a.Status == AssetStatus.Pret, ct) : null;

        var session = new AdSession(channel.Id,
            all.Where(c => c.Active && (c.ChannelId == null || c.ChannelId == channel.Id)).ToList(), free,
            await Ready(channel.JinglePubDebutId), await Ready(channel.JinglePubFinId));

        // Déjà passés, puis déjà prévus.
        var now = DateTimeOffset.Now;
        var recent = now.AddDays(-7).ToUnixTimeMilliseconds();
        foreach (var p in await db.PassagesPub.AsNoTracking().Where(p => p.ChannelId == channel.Id && p.AtMs > recent).ToListAsync(ct))
            session.Count(p.AssetId, p.CampagneId, p.At);
        foreach (var g in await db.PassagesPub.AsNoTracking().Where(p => p.CampagneId != null).GroupBy(p => p.CampagneId!.Value)
                     .Select(g => new { g.Key, N = g.Count() }).ToListAsync(ct))
            session._total[g.Key] = g.N;
        foreach (var e in (await db.PlaylistEntries.AsNoTracking().Where(e => e.PrevuLe != null && e.OutPoint == null && e.InPoint == null)
                     .Select(e => new { e.ChannelId, e.AssetId, e.CampagneId, e.PrevuLe }).ToListAsync(ct)).Where(e => e.PrevuLe > now))
        {
            if (e.ChannelId == channel.Id) session.Count(e.AssetId, e.CampagneId, e.PrevuLe!.Value);
            if (e.CampagneId is { } c) session._total[c] = session._total.GetValueOrDefault(c) + 1;
        }
        return session;
    }

    private void Count(int assetId, int? campaignId, DateTimeOffset at)
    {
        _aired[assetId] = _aired.GetValueOrDefault(assetId) + 1;
        if (campaignId is { } id && _campaigns.FirstOrDefault(c => c.Id == id) is { } c)
        {
            var key = (id, Slot(c, at)?.Day ?? at.ToLocalTime().Date);
            _daily[key] = _daily.GetValueOrDefault(key) + 1;
        }
    }

    /// <summary>La campagne peut-elle passer à cette heure ? Donne sa journée et la part de tranche écoulée.</summary>
    public static (DateTime Day, double Fraction)? Slot(Campagne c, DateTimeOffset at)
    {
        var local = at.ToLocalTime().DateTime;
        var time = local.TimeOfDay;
        var length = c.HeureFin - c.HeureDebut;
        if (length <= TimeSpan.Zero) length += TimeSpan.FromDays(1);
        var since = time - c.HeureDebut;
        var day = local.Date;
        if (since < TimeSpan.Zero) // avant l'heure de début : seulement si la tranche d'hier passe minuit
        {
            since += TimeSpan.FromDays(1);
            day = day.AddDays(-1);
        }
        if (since >= length) return null;
        if ((c.Jours & GrilleCase.Bit(day.DayOfWeek)) == 0) return null;
        if (c.Debut is { } d && day < d.Date || c.Fin is { } f && day > f.Date) return null;
        return (day, since / length);
    }

    /// <summary>Compose un écran pub, jingles d'entrée et de sortie compris si demandé.</summary>
    public List<PlannedItem> Ecran(int seconds, DateTimeOffset at, string label, bool jingles)
    {
        var target = TimeSpan.FromSeconds(Math.Clamp(seconds, 10, 1800));
        var spots = new List<AdSpot>();
        var assets = new Dictionary<int, MediaAsset>();
        var paces = new Dictionary<int, AdPace>();
        foreach (var c in _campaigns)
        {
            if (Slot(c, at) is not { } slot) continue;
            paces[c.Id] = new AdPace(c.PassagesParJour, _daily.GetValueOrDefault((c.Id, slot.Day)), slot.Fraction,
                c.Objectif is { } o ? o - _total.GetValueOrDefault(c.Id) : null);
            foreach (var a in c.Spots.Select(s => s.Asset).OfType<MediaAsset>().Where(a => a.Status == AssetStatus.Pret))
            {
                assets[a.Id] = a;
                spots.Add(new AdSpot(a.Id, a.Duration, c.Id, string.IsNullOrWhiteSpace(c.Annonceur) ? c.Name : c.Annonceur,
                    Math.Clamp(c.Priorite, 1, 3), _aired.GetValueOrDefault(a.Id)));
            }
        }
        foreach (var a in _free)
        {
            assets[a.Id] = a;
            spots.Add(new AdSpot(a.Id, a.Duration, Aired: _aired.GetValueOrDefault(a.Id)));
        }

        var picked = AdPlanner.Compose(spots, paces, target, Random.Shared);
        var list = new List<PlannedItem>();
        if (picked.Count == 0) return list;
        if (jingles && _debut is not null) list.Add(PlannedItem.Of(_debut, label));
        var cursor = at + (list.Count > 0 ? _debut!.Duration : TimeSpan.Zero);
        foreach (var s in picked)
        {
            list.Add(PlannedItem.Of(assets[s.Id], label) with { CampagneId = s.Campaign, Prevu = cursor });
            Count(s.Id, s.Campaign, cursor);
            if (s.Campaign is { } c) _total[c] = _total.GetValueOrDefault(c) + 1;
            cursor += s.Duration;
        }
        if (jingles && _fin is not null) list.Add(PlannedItem.Of(_fin, label));
        return list;
    }

    /// <summary>Coupe les longs programmes par des écrans pub, selon les réglages de la chaîne.</summary>
    public List<PlannedItem> Couper(Channel channel, List<PlannedItem> items, IReadOnlyDictionary<int, MediaAsset> assets, DateTimeOffset start)
    {
        if (!channel.CoupuresActives || !HasSpots) return items;
        var result = new List<PlannedItem>();
        var cursor = start;
        void Add(PlannedItem i) { result.Add(i); cursor += i.Duration; }
        foreach (var item in items)
        {
            var targets = item.Kind is AssetKind.Film or AssetKind.Programme or AssetKind.Episode && assets.TryGetValue(item.AssetId, out _)
                ? BreakPlanner.Targets(item.Duration, TimeSpan.FromMinutes(channel.CoupureToutesMinutes), TimeSpan.FromMinutes(channel.CoupureProgrammeMinMinutes))
                : [];
            var found = targets.Count > 0 ? Coupures.Parse(assets[item.AssetId].Coupures) : new();
            var from = TimeSpan.Zero;
            foreach (var target in targets)
            {
                var cut = found.TryGetValue((int)target.TotalSeconds, out var better) ? TimeSpan.FromSeconds(better) : target;
                if (cut <= from || cut >= item.Duration) continue;
                var screen = Ecran(channel.CoupurePubSeconds, cursor + (cut - from), "Coupure pub", jingles: true);
                if (screen.Count == 0) continue;
                Add(item with { In = from, Out = cut, Duration = cut - from });
                foreach (var s in screen) Add(s);
                from = cut;
            }
            Add(from == TimeSpan.Zero ? item : item with { In = from, Out = null, Duration = item.Duration - from });
        }
        return result;
    }
}

/// <summary>Coupures pub retenues pour un média : « visé:retenu|visé:retenu » en secondes.</summary>
public static class Coupures
{
    public static Dictionary<int, double> Parse(string? text)
    {
        var map = new Dictionary<int, double>();
        foreach (var pair in (text ?? "").Split('|', StringSplitOptions.RemoveEmptyEntries))
        {
            var parts = pair.Split(':');
            if (parts.Length == 2 && int.TryParse(parts[0], out var target)
                && double.TryParse(parts[1], NumberStyles.Float, CultureInfo.InvariantCulture, out var cut)) map[target] = cut;
        }
        return map;
    }

    public static string Format(Dictionary<int, double> map) =>
        string.Join('|', map.OrderBy(m => m.Key).TakeLast(20).Select(m => string.Create(CultureInfo.InvariantCulture, $"{m.Key}:{m.Value:0.###}")));
}

/// <summary>
/// Affine les coupures déjà programmées : cherche dans le film un noir ou un silence proche du moment
/// visé, puis déplace la coupure. La durée totale ne change pas, donc rien d'autre ne bouge.
/// </summary>
public sealed class CoupureWorker(IDbContextFactory<NarDbContext> dbFactory, FfmpegTools ffmpeg, Network.SmbSources sources, ILogger<CoupureWorker> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await Task.Yield();
        while (!stoppingToken.IsCancellationRequested)
        {
            var worked = false;
            try { worked = await RunOnceAsync(stoppingToken); }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { return; }
            catch (Exception ex) { logger.LogWarning(ex, "Recherche des coupures pub"); }
            try { await Task.Delay(TimeSpan.FromSeconds(worked ? 1 : 30), stoppingToken); } catch (OperationCanceledException) { return; }
        }
    }

    /// <summary>Traite une coupure. Faux s'il n'y a plus rien à faire.</summary>
    private async Task<bool> RunOnceAsync(CancellationToken ct)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var parts = await db.PlaylistEntries.Include(e => e.Asset).Where(e => e.InPoint != null || e.OutPoint != null)
            .OrderBy(e => e.ChannelId).ThenBy(e => e.Position).ToListAsync(ct);
        for (var i = 0; i + 1 < parts.Count; i++)
        {
            var (a, b) = (parts[i], parts[i + 1]);
            if (!a.CoupureAuto || a.Asset is null || a.AssetId != b.AssetId || a.GroupKey != b.GroupKey || a.OutPoint is not { } cut || b.InPoint != cut) continue;
            // Trop proche de l'antenne : on n'y touche plus.
            if (a.PrevuLe is { } at && at < DateTimeOffset.Now.AddMinutes(10)) continue;

            var target = (int)Math.Round(cut.TotalSeconds);
            var known = Coupures.Parse(a.Asset.Coupures);
            if (!known.TryGetValue(target, out var best))
            {
                best = await ffmpeg.FindCutAsync(sources.Playable(a.Asset), target, a.Asset.Duration, ct) ?? target;
                known[target] = best;
                a.Asset.Coupures = Coupures.Format(known);
                logger.LogInformation("Coupure pub de « {Title} » : {Cut} (visé {Target})", a.Asset.Title,
                    TimeSpan.FromSeconds(best).ToString(@"hh\:mm\:ss"), cut.ToString(@"hh\:mm\:ss"));
            }
            var moved = TimeSpan.FromSeconds(best);
            var end = b.OutPoint ?? a.Asset.Duration;
            if (moved > (a.InPoint ?? TimeSpan.Zero) + TimeSpan.FromMinutes(1) && moved < end - TimeSpan.FromMinutes(1))
                (a.OutPoint, b.InPoint) = (moved, moved);
            a.CoupureAuto = false; // affinée
            await db.SaveChangesAsync(ct);
            return true;
        }
        return false;
    }
}
