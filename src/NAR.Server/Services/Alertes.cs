using System.Net.Http.Json;
using System.Text.Json;
using System.Threading.Channels;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using NAR.Core.Alerts;
using NAR.Server.Data;

namespace NAR.Server.Services;

/// <summary>Où et quand prévenir. Les adresses secrètes sont chiffrées dans alertes.json.</summary>
public sealed class AlerteSettings
{
    /// <summary>Webhook d'un salon Discord (secret : il permet d'y écrire).</summary>
    public string DiscordUrl { get; set; } = "";
    /// <summary>Notifications sur téléphone par l'application ntfy.</summary>
    public string NtfyServer { get; set; } = "https://ntfy.sh";
    public string NtfyTopic { get; set; } = "";
    /// <summary>Adresse appelée chaque minute : un service extérieur prévient quand elle se tait.</summary>
    public string BattementUrl { get; set; } = "";

    public bool Antenne { get; set; } = true;
    public bool BoucheTrou { get; set; } = true;
    public bool Fichiers { get; set; } = true;
    public bool Trous { get; set; } = true;
    public bool Systeme { get; set; } = true;
    public bool Retour { get; set; } = true;
    /// <summary>Trou minimal signalé dans le conducteur, et durée de bouche-trou tolérée.</summary>
    public int TrouMinutes { get; set; } = 5;
    public bool Remplacement { get; set; } = true;

    public AlerteSettings Clone() => (AlerteSettings)MemberwiseClone();
}

public sealed record Notification(AlertLevel Level, string Title, string Detail, bool Resolved = false);

/// <summary>Envoi des alertes vers Discord et le téléphone, avec nouvel essai si Internet est coupé.</summary>
public sealed class Notifier : BackgroundService
{
    private readonly IHttpClientFactory _http;
    private readonly IDataProtector _protector;
    private readonly ILogger<Notifier> _logger;
    private readonly string _path;
    private readonly Channel<Notification> _queue = System.Threading.Channels.Channel.CreateBounded<Notification>(new BoundedChannelOptions(200) { FullMode = BoundedChannelFullMode.DropOldest });
    private readonly object _lock = new();
    private AlerteSettings _settings = new();

    public string? LastError { get; private set; }
    public DateTimeOffset? LastSentAt { get; private set; }

    public Notifier(IHttpClientFactory http, IDataProtectionProvider protection, IOptions<NarOptions> options, ILogger<Notifier> logger)
    {
        (_http, _logger) = (http, logger);
        _protector = protection.CreateProtector("NAR.Alertes.v1");
        _path = Path.Combine(options.Value.ResolvedDataDirectory, "alertes.json");
        try
        {
            if (!File.Exists(_path)) return;
            _settings = JsonSerializer.Deserialize<AlerteSettings>(File.ReadAllText(_path)) ?? new();
            (_settings.DiscordUrl, _settings.NtfyTopic, _settings.BattementUrl) = (Open(_settings.DiscordUrl), Open(_settings.NtfyTopic), Open(_settings.BattementUrl));
        }
        catch (Exception ex) { logger.LogWarning("Réglages des alertes illisibles : {Error}", ex.Message); }
    }

    private string Open(string value)
    {
        if (value.Length == 0) return "";
        try { return _protector.Unprotect(value); }
        catch (System.Security.Cryptography.CryptographicException)
        {
            _logger.LogWarning("Une adresse d'alerte ne peut plus être déchiffrée : à saisir de nouveau.");
            return "";
        }
    }

    private string Seal(string value) => value.Length == 0 ? "" : _protector.Protect(value);

    public AlerteSettings Settings { get { lock (_lock) return _settings.Clone(); } }

    /// <summary>Enregistre les réglages, ou renvoie ce qui ne va pas.</summary>
    public string? Save(AlerteSettings s)
    {
        s = s.Clone();
        (s.DiscordUrl, s.NtfyServer, s.NtfyTopic, s.BattementUrl) = (s.DiscordUrl.Trim(), s.NtfyServer.Trim().TrimEnd('/'), s.NtfyTopic.Trim(), s.BattementUrl.Trim());
        if (s.NtfyServer.Length == 0) s.NtfyServer = "https://ntfy.sh";
        if (s.DiscordUrl.Length > 0 && (!IsWeb(s.DiscordUrl) || !s.DiscordUrl.Contains("/api/webhooks/"))) return "L'adresse Discord doit être celle d'un webhook (https://discord.com/api/webhooks/…).";
        if (!IsWeb(s.NtfyServer)) return "L'adresse du serveur ntfy n'est pas valable.";
        if (s.NtfyTopic.Length > 0 && !System.Text.RegularExpressions.Regex.IsMatch(s.NtfyTopic, "^[A-Za-z0-9_-]{8,64}$")) return "Le sujet ntfy : 8 à 64 lettres, chiffres, - ou _.";
        if (s.BattementUrl.Length > 0 && !IsWeb(s.BattementUrl)) return "L'adresse de surveillance extérieure n'est pas valable.";
        s.TrouMinutes = Math.Clamp(s.TrouMinutes, 1, 240);
        lock (_lock)
        {
            _settings = s;
            var stored = s.Clone();
            (stored.DiscordUrl, stored.NtfyTopic, stored.BattementUrl) = (Seal(s.DiscordUrl), Seal(s.NtfyTopic), Seal(s.BattementUrl));
            File.WriteAllText(_path, JsonSerializer.Serialize(stored, new JsonSerializerOptions { WriteIndented = true }));
        }
        return null;
    }

    private static bool IsWeb(string url) => Uri.TryCreate(url, UriKind.Absolute, out var u) && u.Scheme is "http" or "https" && u.Host.Length > 0;

    public void Send(Notification n)
    {
        var s = Settings;
        if (s.DiscordUrl.Length + s.NtfyTopic.Length > 0) _queue.Writer.TryWrite(n);
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            await foreach (var n in _queue.Reader.ReadAllAsync(stoppingToken))
            {
                // Chaque destination a ses propres essais : un Discord en panne ne retarde pas le téléphone.
                await Task.WhenAll(DeliverAsync(DiscordAsync, n, stoppingToken), DeliverAsync(NtfyAsync, n, stoppingToken));
            }
        }
        catch (OperationCanceledException) { }
    }

    private async Task DeliverAsync(Func<Notification, CancellationToken, Task> send, Notification n, CancellationToken ct)
    {
        foreach (var wait in new[] { 0, 5, 30, 120 })
        {
            if (wait > 0) await Task.Delay(TimeSpan.FromSeconds(wait), ct);
            try
            {
                await send(n, ct);
                LastError = null;
                return;
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                LastError = $"{DateTime.Now:HH:mm} — {ex.Message}";
                _logger.LogWarning("Alerte non envoyée : {Error}", ex.Message);
            }
        }
    }

    /// <summary>Envoi immédiat d'un message d'essai ; renvoie les échecs.</summary>
    public async Task<List<string>> TestAsync(CancellationToken ct = default)
    {
        var errors = new List<string>();
        var n = new Notification(AlertLevel.Info, "Essai des alertes", "Si tu lis ce message, la régie peut te prévenir.");
        try { await DiscordAsync(n, ct); } catch (Exception ex) { errors.Add("Discord : " + ex.Message); }
        try { await NtfyAsync(n, ct); } catch (Exception ex) { errors.Add("Téléphone : " + ex.Message); }
        return errors;
    }

    private async Task DiscordAsync(Notification n, CancellationToken ct)
    {
        var s = Settings;
        if (s.DiscordUrl.Length == 0) return;
        var (icon, color) = Look(n);
        var payload = new
        {
            username = "NounoursAutoRegie",
            embeds = new[] { new { title = Cut($"{icon} {n.Title}", 250), description = Cut(n.Detail, 3500), color, timestamp = DateTimeOffset.UtcNow.ToString("O") } },
            allowed_mentions = new { parse = Array.Empty<string>() },
        };
        using var response = await _http.CreateClient("alertes").PostAsJsonAsync(s.DiscordUrl, payload, ct);
        Check(response, "Discord");
    }

    private async Task NtfyAsync(Notification n, CancellationToken ct)
    {
        var s = Settings;
        if (s.NtfyTopic.Length == 0) return;
        var payload = new
        {
            topic = s.NtfyTopic,
            title = Cut(n.Title, 200),
            message = Cut(n.Detail.Length == 0 ? n.Title : n.Detail, 3500),
            priority = n.Resolved ? 3 : n.Level switch { AlertLevel.Critique => 5, AlertLevel.Avertissement => 3, _ => 2 },
            tags = new[] { n.Resolved ? "white_check_mark" : n.Level switch { AlertLevel.Critique => "rotating_light", AlertLevel.Avertissement => "warning", _ => "information_source" } },
        };
        using var response = await _http.CreateClient("alertes").PostAsJsonAsync(s.NtfyServer, payload, ct);
        Check(response, "ntfy");
    }

    private void Check(HttpResponseMessage response, string who)
    {
        if (!response.IsSuccessStatusCode)
            throw new HttpRequestException((int)response.StatusCode is 401 or 403 or 404 ? $"{who} refuse l'adresse (code {(int)response.StatusCode}) : elle a peut-être été supprimée." : $"{who} a répondu {(int)response.StatusCode}.");
        LastSentAt = DateTimeOffset.Now;
    }

    private static (string, int) Look(Notification n) => n.Resolved ? ("✅", 0x3FB950) : n.Level switch
    {
        AlertLevel.Critique => ("🔴", 0xE5484D),
        AlertLevel.Avertissement => ("🟠", 0xD29922),
        _ => ("ℹ️", 0x4F8CFF),
    };

    private static string Cut(string text, int max) => text.Length <= max ? text : text[..(max - 1)] + "…";
}

/// <summary>Surveille la régie toutes les 10 s et lève les alertes.</summary>
public sealed class Alertes(
    IDbContextFactory<NarDbContext> dbFactory,
    EngineMonitor monitor,
    EngineSupervisor supervisor,
    Verification verification,
    Sauvegardes sauvegardes,
    Notifier notifier,
    IHttpClientFactory http,
    IOptions<NarOptions> options,
    ILogger<Alertes> logger) : BackgroundService
{
    private readonly AlertTracker _tracker = new(TimeSpan.FromSeconds(60));
    private string AlivePath => Path.Combine(options.Value.ResolvedDataDirectory, "derniere-activite");

    /// <summary>Alertes en cours, les plus graves d'abord.</summary>
    public IReadOnlyList<Incident> Open { get; private set; } = [];
    public event Action? Changed;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await Task.Yield();
        verification.Replaced += (channel, title, detail) =>
            _ = EventAsync(title, detail, AlertLevel.Avertissement, notifier.Settings.Fichiers, channel, CancellationToken.None);
        try
        {
            await ResumeAsync(stoppingToken);
            var tick = 0;
            while (!stoppingToken.IsCancellationRequested)
            {
                try
                {
                    await RunOnceAsync(stoppingToken);
                    if (tick % 3 == 0) await File.WriteAllTextAsync(AlivePath, DateTimeOffset.UtcNow.ToUnixTimeSeconds().ToString(), stoppingToken);
                    if (tick % 6 == 0) await BeatAsync(stoppingToken);
                }
                catch (Exception ex) when (!stoppingToken.IsCancellationRequested) { logger.LogWarning(ex, "Surveillance de la régie"); }
                tick++;
                await Task.Delay(TimeSpan.FromSeconds(10), stoppingToken);
            }
        }
        catch (OperationCanceledException) { }
    }

    private async Task ResumeAsync(CancellationToken ct)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var open = await db.Incidents.Where(i => i.ClosedMs == null).ToListAsync(ct);
        _tracker.Resume(open.Select(i => new AlertCondition(i.Key, i.Level, i.Title, i.Detail, TimeSpan.Zero, i.ChannelId)), DateTimeOffset.Now);
        await RefreshAsync(db, ct);

        // La régie ne peut pas prévenir de sa propre panne : elle le dit en revenant.
        if (File.Exists(AlivePath) && long.TryParse(await File.ReadAllTextAsync(AlivePath, ct), out var last))
        {
            var away = DateTimeOffset.UtcNow - DateTimeOffset.FromUnixTimeSeconds(last);
            if (away > TimeSpan.FromMinutes(3))
                await EventAsync("La régie était arrêtée",
                    $"De {Local(DateTimeOffset.UtcNow - away)} à {Local(DateTimeOffset.UtcNow)} ({Components.Shared.Fmt.Duration(away)}). L'antenne repart toute seule.", AlertLevel.Avertissement, notifier.Settings.Systeme, null, ct);
        }
        // Six mois d'historique suffisent.
        var old = DateTimeOffset.UtcNow.AddDays(-180).ToUnixTimeMilliseconds();
        await db.Incidents.Where(i => i.ClosedMs != null && i.OpenedMs < old).ExecuteDeleteAsync(ct);
    }

    private static string Local(DateTimeOffset t) => Grille.When(t).Replace("Aujourd'hui ", "");

    /// <summary>Événement ponctuel : gardé dans l'historique et envoyé, sans rester « en cours ».</summary>
    public async Task EventAsync(string title, string detail, AlertLevel level, bool send, int? channelId = null, CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        db.Incidents.Add(new Incident { Key = "evenement", Level = level, Title = Cut(title, 200), Detail = Cut(detail, 2000), ChannelId = channelId, OpenedMs = now, ClosedMs = now });
        await db.SaveChangesAsync(ct);
        if (send) notifier.Send(new Notification(level, title, detail));
        Changed?.Invoke();
    }

    private async Task BeatAsync(CancellationToken ct)
    {
        if (notifier.Settings.BattementUrl is not { Length: > 0 } url) return;
        try { using var r = await http.CreateClient("alertes").GetAsync(url, ct); }
        catch (Exception ex) when (!ct.IsCancellationRequested) { logger.LogDebug("Surveillance extérieure injoignable : {Error}", ex.Message); }
    }

    private async Task RunOnceAsync(CancellationToken ct)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var channels = await db.Channels.AsNoTracking().Where(c => c.Enabled).Select(c => new { c.Id, c.Name }).ToListAsync(ct);
        var s = notifier.Settings;
        var list = new List<AlertCondition>();
        foreach (var c in channels)
        {
            var status = monitor.Get(c.Id);
            var engine = supervisor.Get(c.Id);
            if (s.Antenne && status is null)
                list.Add(new($"moteur:{c.Id}", AlertLevel.Critique, $"{c.Name} : plus d'antenne",
                    engine?.State == EngineState.Erreur ? "Le moteur s'arrête et la régie essaie de le relancer." : "Le moteur ne répond plus ; la régie le relance s'il reste muet une minute.", TimeSpan.FromSeconds(30), c.Id));
            if (status is null) continue;
            if (s.Antenne && status.State is "Slate" or "Hold" && !status.LiveOnAir)
                list.Add(new($"image:{c.Id}", AlertLevel.Critique, $"{c.Name} : pas de programme à l'écran",
                    "L'écran « Désolé, votre programme ne peut pas être diffusé » est affiché." + Incident(status.LastIncident), TimeSpan.FromSeconds(60), c.Id));
            if (s.BoucheTrou && status.State == "Filler" && !status.LiveOnAir)
                list.Add(new($"bouchetrou:{c.Id}", AlertLevel.Avertissement, $"{c.Name} : bouche-trou à l'antenne",
                    $"Il passe depuis plus de {s.TrouMinutes} min, faute de programme." + Incident(status.LastIncident), TimeSpan.FromMinutes(s.TrouMinutes), c.Id));
            if (s.Systeme && status.LateMs > 1500)
                list.Add(new($"retard:{c.Id}", AlertLevel.Critique, $"{c.Name} : la machine ne suit plus",
                    "L'encodage prend du retard sur l'horloge : l'image va saccader. Baisse la qualité de la chaîne ou donne plus de processeur au conteneur.", TimeSpan.FromSeconds(60), c.Id));
        }

        if (s.Fichiers) list.AddRange(verification.Problemes);
        if (s.Trous) list.AddRange(verification.Trous(s.TrouMinutes));
        if (s.Systeme)
        {
            if (Disk() is { } disk) list.Add(disk);
            if (sauvegardes.LastError is { } backup)
                list.Add(new("sauvegarde", AlertLevel.Avertissement, "La sauvegarde automatique a échoué", backup, TimeSpan.Zero));
        }

        var (opened, closed, changed) = _tracker.Update(DateTimeOffset.Now, list, key => !verification.Ready && Verification.Owns(key));
        if (opened.Count + closed.Count + changed.Count == 0) return;

        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var known = await db.Incidents.Where(i => i.ClosedMs == null).ToListAsync(ct);
        foreach (var c in opened.Concat(changed))
        {
            var row = known.FirstOrDefault(i => i.Key == c.Key);
            if (row is null) db.Incidents.Add(row = new Incident { Key = c.Key, OpenedMs = now, ChannelId = c.ChannelId });
            (row.Level, row.Title, row.Detail) = (c.Level, Cut(c.Title, 200), Cut(c.Detail, 2000));
        }
        foreach (var c in closed)
            foreach (var row in known.Where(i => i.Key == c.Key)) row.ClosedMs = now;
        await db.SaveChangesAsync(ct);
        await RefreshAsync(db, ct);

        foreach (var c in opened) logger.LogWarning("Alerte : {Title} — {Detail}", c.Title, c.Detail);
        if (opened.Count > 0) notifier.Send(Group(opened, false));
        // Un réglage décoché ferme l'alerte sans message : le problème n'est pas forcément résolu.
        if (s.Retour && closed.Where(c => Watched(c.Key, s)).ToList() is { Count: > 0 } done) notifier.Send(Group(done, true));
    }

    private static bool Watched(string key, AlerteSettings s) => key.Split(':')[0] switch
    {
        "moteur" or "image" => s.Antenne,
        "bouchetrou" => s.BoucheTrou,
        "fichiers" or "source" => s.Fichiers,
        "trou" => s.Trous,
        _ => s.Systeme,
    };

    /// <summary>Plusieurs problèmes au même moment = un seul message.</summary>
    private static Notification Group(List<AlertCondition> list, bool resolved) => list.Count == 1
        ? new Notification(list[0].Level, resolved ? $"Réglé — {list[0].Title}" : list[0].Title, resolved ? "Tout est revenu à la normale." : list[0].Detail, resolved)
        : new Notification(list.Max(c => c.Level), resolved ? $"{list.Count} problèmes réglés" : $"{list.Count} problèmes",
            string.Join("\n", list.OrderByDescending(c => c.Level).Select(c => resolved ? "• " + c.Title : $"• {c.Title} — {c.Detail}")), resolved);

    private AlertCondition? Disk()
    {
        try
        {
            var free = new DriveInfo(options.Value.ResolvedDataDirectory).AvailableFreeSpace / 1048576;
            return free >= 2048 ? null
                : new AlertCondition("disque", free < 500 ? AlertLevel.Critique : AlertLevel.Avertissement, "Disque presque plein",
                    $"Il reste moins de {(free < 500 ? "500 Mo" : "2 Go")} pour les données de la régie. Une fois plein, l'antenne s'arrête.", TimeSpan.FromSeconds(30));
        }
        catch (Exception ex) when (ex is IOException or ArgumentException or UnauthorizedAccessException) { return null; }
    }

    private async Task RefreshAsync(NarDbContext db, CancellationToken ct)
    {
        Open = (await db.Incidents.AsNoTracking().Where(i => i.ClosedMs == null).ToListAsync(ct)).OrderByDescending(i => i.Level).ThenByDescending(i => i.OpenedMs).ToList();
        Changed?.Invoke();
    }

    private static string Incident(string? last) => string.IsNullOrWhiteSpace(last) ? "" : $" Dernier incident : {last}";
    private static string Cut(string text, int max) => text.Length <= max ? text : text[..(max - 1)] + "…";
}
