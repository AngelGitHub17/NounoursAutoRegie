using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using NAR.Server.Data;

namespace NAR.Server.Services;

/// <summary>
/// Relève dans le journal des moteurs les spots réellement passés à l'antenne (heure, durée, complet ou
/// coupé). Un spot recouvert par un direct n'a pas été vu : il n'est pas compté.
/// </summary>
public sealed class PassageWorker(IDbContextFactory<NarDbContext> dbFactory, IOptions<NarOptions> options, ILogger<PassageWorker> logger) : BackgroundService
{
    private sealed class FileState
    {
        public long Offset;
        public readonly Dictionary<string, (DateTimeOffset At, int Asset, int? Campaign, bool Hidden)> Open = new();
    }

    private readonly Dictionary<string, FileState> _files = new();
    private readonly Dictionary<int, bool> _live = new();

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await Task.Yield();
        while (!stoppingToken.IsCancellationRequested)
        {
            try { await RunOnceAsync(stoppingToken); }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { return; }
            catch (Exception ex) { logger.LogWarning(ex, "Relevé des passages pub"); }
            try { await Task.Delay(TimeSpan.FromSeconds(30), stoppingToken); } catch (OperationCanceledException) { return; }
        }
    }

    private async Task RunOnceAsync(CancellationToken ct)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var channels = await db.Channels.AsNoTracking().Select(c => new { c.Id, c.FrameRate }).ToListAsync(ct);
        var reserved = await db.Campagnes.SelectMany(c => c.Spots).Select(s => s.AssetId).ToListAsync(ct);
        var spots = (await db.MediaAssets.AsNoTracking().Where(a => a.Kind == AssetKind.Spot || reserved.Contains(a.Id)).ToListAsync(ct)).ToDictionary(a => a.Id);
        var byTitle = spots.Values.GroupBy(a => a.Title).Where(g => g.Count() == 1).ToDictionary(g => g.Key, g => g.First().Id);
        var everything = _files.Count == 0 && !await db.PassagesPub.AnyAsync(ct); // premier relevé : tout l'historique

        foreach (var channel in channels)
        {
            var dir = Path.Combine(options.Value.ChannelDirectory(channel.Id), "asrun");
            if (!Directory.Exists(dir)) continue;
            var fps = NAR.Core.Media.FrameRate.Parse(channel.FrameRate).FramesPerSecond;
            var found = new List<PassagePub>();
            foreach (var file in Directory.EnumerateFiles(dir, "*.jsonl").OrderBy(f => f[^14..]))
            {
                if (!everything && !_files.ContainsKey(file) && File.GetLastWriteTime(file) < DateTime.Now.AddDays(-2)) continue;
                if (!_files.TryGetValue(file, out var state)) _files[file] = state = new FileState();
                foreach (var line in ReadNew(file, state)) Read(line, state, channel.Id, fps, spots, byTitle, found);
            }
            if (found.Count == 0) continue;
            var (min, max) = (found.Min(p => p.AtMs), found.Max(p => p.AtMs));
            var known = (await db.PassagesPub.AsNoTracking().Where(p => p.ChannelId == channel.Id && p.AtMs >= min && p.AtMs <= max)
                .Select(p => new { p.AtMs, p.AssetId }).ToListAsync(ct)).Select(p => (p.AtMs, p.AssetId)).ToHashSet();
            db.PassagesPub.AddRange(found.Where(p => known.Add((p.AtMs, p.AssetId))));
            await db.SaveChangesAsync(ct);
        }
    }

    /// <summary>Lignes complètes ajoutées depuis la dernière lecture.</summary>
    private static List<string> ReadNew(string file, FileState state)
    {
        using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        if (stream.Length <= state.Offset) return [];
        stream.Seek(state.Offset, SeekOrigin.Begin);
        var bytes = new byte[stream.Length - state.Offset];
        stream.ReadExactly(bytes);
        var end = Array.LastIndexOf(bytes, (byte)'\n');
        if (end < 0) return [];
        state.Offset += end + 1;
        return Encoding.UTF8.GetString(bytes, 0, end).Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToList();
    }

    private void Read(string line, FileState state, int channelId, double fps, Dictionary<int, MediaAsset> spots,
        Dictionary<string, int> byTitle, List<PassagePub> found)
    {
        try
        {
            using var doc = JsonDocument.Parse(line);
            var r = doc.RootElement;
            string? Text(string name) => r.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
            var evt = Text("evt");
            if (evt is "live" or "liveend" or "shutdown")
            {
                _live[channelId] = evt == "live";
                if (evt == "live")
                    foreach (var k in state.Open.Keys.ToList()) state.Open[k] = state.Open[k] with { Hidden = true };
                return;
            }
            if (Text("id") is not { } id) return;
            if (evt == "start")
            {
                var parts = (Text("ref") ?? "").Split('|');
                int? asset = int.TryParse(parts[0], out var a) ? a : byTitle.TryGetValue(Text("title") ?? "", out var t) ? t : null;
                if (asset is { } known && spots.ContainsKey(known))
                    state.Open[id] = (r.GetProperty("time").GetDateTimeOffset(), known,
                        parts.Length > 1 && int.TryParse(parts[1], out var c) ? c : null, _live.GetValueOrDefault(channelId));
            }
            else if (evt is "end" or "cut" or "stop" && state.Open.Remove(id, out var o) && !o.Hidden && !_live.GetValueOrDefault(channelId))
            {
                var seconds = r.TryGetProperty("framesPlayed", out var f) && f.ValueKind == JsonValueKind.Number ? f.GetInt64() / fps : 0;
                if (seconds < 0.5) return; // jamais vraiment apparu
                found.Add(new PassagePub
                {
                    ChannelId = channelId, AssetId = o.Asset, CampagneId = o.Campaign, Title = spots[o.Asset].Title,
                    AtMs = o.At.ToUnixTimeMilliseconds(), Seconds = Math.Round(seconds, 1),
                    Complet = seconds >= spots[o.Asset].Duration.TotalSeconds - 0.5,
                });
            }
        }
        catch (JsonException) { /* ligne abîmée */ }
    }
}
