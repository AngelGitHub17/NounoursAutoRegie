using System.IO.Compression;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using NAR.Server.Data;

namespace NAR.Server.Services;

public sealed record SauvegardeInfo(string Name, DateTime At, long Size, bool Auto);

/// <summary>Carte d'identité d'une sauvegarde (manifest.json).</summary>
public sealed class Manifeste
{
    public string Application { get; set; } = "NounoursAutoRegie";
    public string Version { get; set; } = "";
    public DateTimeOffset Date { get; set; }
    public string Machine { get; set; } = "";
    /// <summary>Dossier des données d'origine : les chemins des médias de l'atelier sont réécrits d'après lui.</summary>
    public string Donnees { get; set; } = "";
    public bool Videos { get; set; }
}

public sealed class SauvegardeSettings
{
    public bool Automatique { get; set; } = true;
    public int Garder { get; set; } = 7;
    /// <summary>Copie sur un autre disque (dossier local ou montage) ; vide = aucune.</summary>
    public string CopieVers { get; set; } = "";
}

/// <summary>Redémarre la régie. Le service (systemd, Docker) la relance ; sinon elle se relance elle-même.</summary>
public sealed class Redemarrage(IHostApplicationLifetime lifetime)
{
    public bool Demande { get; private set; }

    public void Lancer()
    {
        Demande = true;
        _ = Task.Delay(1500).ContinueWith(_ => lifetime.StopApplication()); // le temps d'afficher le message
    }

    /// <summary>À appeler une fois l'application arrêtée (ports libérés).</summary>
    public void Relancer(string[] args)
    {
        var supervised = Environment.GetEnvironmentVariable("INVOCATION_ID") is not null
                         || Environment.GetEnvironmentVariable("DOTNET_RUNNING_IN_CONTAINER") == "true"
                         || !Environment.UserInteractive;
        if (!Demande || supervised || Environment.ProcessPath is not { } exe) return;
        var psi = new System.Diagnostics.ProcessStartInfo(exe) { UseShellExecute = OperatingSystem.IsWindows() };
        if (Path.GetFileNameWithoutExtension(exe) == "dotnet") psi.ArgumentList.Add(typeof(Redemarrage).Assembly.Location);
        foreach (var a in args) psi.ArgumentList.Add(a);
        System.Diagnostics.Process.Start(psi);
    }
}

/// <summary>
/// Sauvegarde de toute la régie dans un seul fichier .zip : base (chaînes, grille, conducteurs, campagnes,
/// comptes), clés, réglages, logos, vignettes et sons de l'atelier. Pas les films. Une par nuit, sept gardées.
/// </summary>
public sealed class Sauvegardes : BackgroundService
{
    private static readonly string[] Files = ["diffusion.key", "diffusion.json", "alertes.json", "sauvegardes.json"];
    private static readonly SemaphoreSlim Busy = new(1, 1);

    private readonly IDbContextFactory<NarDbContext> _db;
    private readonly ILogger<Sauvegardes> _logger;
    private readonly string _data, _settingsPath;
    private SauvegardeSettings _settings = new();

    public string Dossier { get; }
    public string? LastError { get; private set; }
    public event Action? Changed;

    public Sauvegardes(IDbContextFactory<NarDbContext> db, IOptions<NarOptions> options, ILogger<Sauvegardes> logger)
    {
        (_db, _logger, _data) = (db, logger, options.Value.ResolvedDataDirectory);
        Dossier = Path.Combine(_data, "sauvegardes");
        _settingsPath = Path.Combine(_data, "sauvegardes.json");
        try { if (File.Exists(_settingsPath)) _settings = JsonSerializer.Deserialize<SauvegardeSettings>(File.ReadAllText(_settingsPath)) ?? new(); }
        catch (JsonException) { }
    }

    public SauvegardeSettings Settings => new() { Automatique = _settings.Automatique, Garder = _settings.Garder, CopieVers = _settings.CopieVers };

    /// <summary>Enregistre les réglages, ou renvoie ce qui ne va pas (le dossier de copie est essayé).</summary>
    public string? Save(SauvegardeSettings s)
    {
        var copy = s.CopieVers.Trim();
        if (copy.Length > 0)
        {
            if (!Path.IsPathRooted(copy)) return "Donne le chemin complet du dossier de copie.";
            if (!Directory.Exists(copy)) return "Le dossier de copie n'existe pas sur la machine de la régie.";
            try
            {
                var probe = Path.Combine(copy, $".nar-{Guid.NewGuid():N}");
                File.WriteAllText(probe, "");
                File.Delete(probe);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return "La régie n'a pas le droit d'écrire dans le dossier de copie."; }
        }
        _settings = new() { Automatique = s.Automatique, Garder = Math.Clamp(s.Garder, 1, 60), CopieVers = copy };
        File.WriteAllText(_settingsPath, JsonSerializer.Serialize(_settings));
        return null;
    }

    public List<SauvegardeInfo> List() => !Directory.Exists(Dossier) ? []
        : new DirectoryInfo(Dossier).GetFiles("*.zip").Select(f => new SauvegardeInfo(f.Name, f.LastWriteTime, f.Length, f.Name.Contains("-auto-")))
            .OrderByDescending(f => f.At).ToList();

    /// <summary>Chemin d'une sauvegarde de la liste ; null si le nom n'y est pas.</summary>
    public string? PathOf(string name) => List().Any(s => s.Name == name) ? Path.Combine(Dossier, name) : null;

    public void Delete(string name)
    {
        if (PathOf(name) is { } path) File.Delete(path);
        Changed?.Invoke();
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            await Task.Delay(TimeSpan.FromMinutes(2), stoppingToken);
            while (!stoppingToken.IsCancellationRequested)
            {
                try
                {
                    var last = List().FirstOrDefault(s => s.Auto)?.At;
                    // Vers 4 h 30 ; un PC éteint la nuit rattrape dès son démarrage.
                    var due = last is null || DateTime.Now - last > TimeSpan.FromHours(30)
                              || last.Value.Date < DateTime.Today && DateTime.Now.TimeOfDay > new TimeSpan(4, 30, 0);
                    if (_settings.Automatique && due) await CreateAsync(videos: false, auto: true, stoppingToken);
                }
                catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
                {
                    LastError = ex.Message;
                    _logger.LogError(ex, "Sauvegarde automatique impossible");
                }
                if (!_settings.Automatique) LastError = null;
                await Task.Delay(TimeSpan.FromMinutes(15), stoppingToken);
            }
        }
        catch (OperationCanceledException) { }
    }

    /// <param name="videos">Ajoute les vidéos fabriquées par l'atelier (sinon elles sont refabriquées à la restauration).</param>
    public async Task<string> CreateAsync(bool videos, bool auto, CancellationToken ct = default)
    {
        await Busy.WaitAsync(ct);
        try
        {
            Directory.CreateDirectory(Dossier);
            var name = $"nar-{(auto ? "auto-" : videos ? "complete-" : "")}{DateTime.Now:yyyyMMdd-HHmmss}.zip";
            var temp = Path.Combine(Dossier, name + ".part");
            var copy = Path.Combine(Dossier, $".base-{Guid.NewGuid():N}.db");
            try
            {
                await Task.Run(() =>
                {
                    CopyDatabase(copy);
                    using var zip = ZipFile.Open(temp, ZipArchiveMode.Create);
                    var manifest = new Manifeste { Version = Version, Date = DateTimeOffset.Now, Machine = Environment.MachineName, Donnees = _data, Videos = videos };
                    using (var w = new StreamWriter(zip.CreateEntry("manifest.json").Open())) w.Write(JsonSerializer.Serialize(manifest));
                    zip.CreateEntryFromFile(copy, "nar.db");
                    foreach (var f in Files) Add(f);
                    Folder("keys", "*.xml");
                    Folder("thumbs", "*.jpg");
                    Folder(Path.Combine("atelier", "sons"), "*");
                    if (videos) Folder(Path.Combine("atelier", "creations"), "*.mp4");
                    var channels = Path.Combine(_data, "channels");
                    if (Directory.Exists(channels))
                        foreach (var d in Directory.GetDirectories(channels)) Add(Path.Combine("channels", Path.GetFileName(d), "logo.png"));

                    void Folder(string relative, string pattern)
                    {
                        var dir = Path.Combine(_data, relative);
                        if (!Directory.Exists(dir)) return;
                        foreach (var f in Directory.EnumerateFiles(dir, pattern)) Add(Path.Combine(relative, Path.GetFileName(f)));
                    }
                    void Add(string relative)
                    {
                        ct.ThrowIfCancellationRequested();
                        var path = Path.Combine(_data, relative);
                        if (!File.Exists(path)) return;
                        var ready = Path.GetExtension(path) is ".jpg" or ".mp4" or ".mp3" or ".png";
                        try { zip.CreateEntryFromFile(path, relative.Replace('\\', '/'), ready ? CompressionLevel.NoCompression : CompressionLevel.Fastest); }
                        catch (FileNotFoundException) { /* supprimé entre-temps */ }
                    }
                }, ct);
                var final = Path.Combine(Dossier, name);
                File.Move(temp, final);
                Restrict(final);
                if (auto)
                {
                    Prune(Dossier);
                    LastError = null;
                    if (_settings.CopieVers is { Length: > 0 } other)
                    {
                        File.Copy(final, Path.Combine(other, name), true);
                        Prune(other);
                    }
                }
                _logger.LogInformation("Sauvegarde {Name} ({Size:0.0} Mo)", name, new FileInfo(final).Length / 1048576.0);
                Changed?.Invoke();
                return name;
            }
            finally
            {
                foreach (var f in new[] { temp, copy }) try { File.Delete(f); } catch (IOException) { }
            }
        }
        finally { Busy.Release(); }
    }

    private static string Version => typeof(Sauvegardes).Assembly.GetName().Version?.ToString(3) ?? "?";

    /// <summary>La sauvegarde contient les clés : lisible par le compte de la régie seulement.</summary>
    private static void Restrict(string path)
    {
        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
    }

    private void Prune(string dir)
    {
        foreach (var old in new DirectoryInfo(dir).GetFiles("nar-auto-*.zip").OrderByDescending(f => f.Name).Skip(_settings.Garder)) old.Delete();
    }

    /// <summary>Copie cohérente de la base pendant que la régie tourne.</summary>
    private void CopyDatabase(string target)
    {
        using var db = _db.CreateDbContext();
        using var source = new SqliteConnection(db.Database.GetConnectionString());
        using var dest = new SqliteConnection($"Data Source={target};Pooling=False");
        source.Open();
        dest.Open();
        source.BackupDatabase(dest);
        using var cmd = dest.CreateCommand();
        cmd.CommandText = "PRAGMA journal_mode=DELETE;";
        cmd.ExecuteNonQuery();
    }

    /// <summary>
    /// Vérifie une sauvegarde et la prépare ; elle s'installe au prochain démarrage.
    /// Lève <see cref="InvalidDataException"/> avec la raison si elle ne convient pas.
    /// </summary>
    public async Task<Manifeste> PrepareAsync(string zipPath, CancellationToken ct = default)
    {
        await Busy.WaitAsync(ct);
        try
        {
            await using var db = await _db.CreateDbContextAsync(ct);
            var known = db.Database.GetMigrations().ToHashSet();
            return await Task.Run(() => Restauration.Prepare(zipPath, _data, known), ct);
        }
        finally { Busy.Release(); }
    }
}

/// <summary>Restauration en deux temps : contrôle et extraction pendant que la régie tourne, échange au démarrage.</summary>
public static class Restauration
{
    private const string Pending = "restauration", Previous = "avant-restauration", ReadyMark = "pret";

    private static bool Allowed(string name)
    {
        if (name.Contains("..") || name.Contains('\\') || name.Contains(':') || name.StartsWith('/')) return false;
        var parts = name.Split('/');
        if (parts.Any(p => p.Length == 0)) return false;
        return parts switch
        {
            [var file] => file is "manifest.json" or "nar.db" or "diffusion.key" or "diffusion.json" or "alertes.json" or "sauvegardes.json",
            ["keys", var f] => f.EndsWith(".xml"),
            ["thumbs", var f] => f.EndsWith(".jpg"),
            ["atelier", "sons", _] => true,
            ["atelier", "creations", var f] => f.EndsWith(".mp4"),
            ["channels", var id, "logo.png"] => int.TryParse(id, out _),
            _ => false,
        };
    }

    public static Manifeste Prepare(string zipPath, string data, HashSet<string> migrations)
    {
        var dir = Path.Combine(data, Pending);
        if (Directory.Exists(dir)) Directory.Delete(dir, true);
        try
        {
            using var zip = ZipFile.OpenRead(zipPath);
            if (zip.GetEntry("manifest.json") is not { } m || zip.GetEntry("nar.db") is null) throw new InvalidDataException("Ce fichier n'est pas une sauvegarde de NounoursAutoRegie.");
            Manifeste manifest;
            using (var reader = new StreamReader(m.Open())) manifest = JsonSerializer.Deserialize<Manifeste>(reader.ReadToEnd()) ?? throw new InvalidDataException("Sauvegarde illisible.");
            var files = zip.Entries.Where(e => Allowed(e.FullName)).ToList();
            var free = new DriveInfo(data).AvailableFreeSpace;
            if (files.Sum(f => f.Length) > free - 500L * 1048576) throw new InvalidDataException("Pas assez de place sur le disque pour restaurer.");
            foreach (var e in files)
            {
                var path = Path.Combine(dir, e.FullName.Replace('/', Path.DirectorySeparatorChar));
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                e.ExtractToFile(path, true);
            }
            CheckDatabase(Path.Combine(dir, "nar.db"), migrations, manifest);
            File.WriteAllText(Path.Combine(dir, ReadyMark), "");
            return manifest;
        }
        catch (Exception ex)
        {
            try { if (Directory.Exists(dir)) Directory.Delete(dir, true); } catch (IOException) { }
            if (ex is InvalidDataException or JsonException or SqliteException)
                throw new InvalidDataException(ex is InvalidDataException && !ex.Message.Contains("Central Directory") ? ex.Message : "Sauvegarde abîmée ou incomplète.", ex);
            throw;
        }
    }

    private static void CheckDatabase(string path, HashSet<string> migrations, Manifeste manifest)
    {
        using var c = new SqliteConnection($"Data Source={path};Pooling=False");
        c.Open();
        List<string> Read(string sql)
        {
            using var cmd = c.CreateCommand();
            cmd.CommandText = sql;
            using var r = cmd.ExecuteReader();
            var list = new List<string>();
            while (r.Read()) list.Add(r.GetValue(0).ToString() ?? "");
            return list;
        }
        if (Read("PRAGMA integrity_check").FirstOrDefault() != "ok") throw new InvalidDataException("La base de cette sauvegarde est abîmée.");
        if (Read("SELECT MigrationId FROM __EFMigrationsHistory").Any(m => !migrations.Contains(m)))
            throw new InvalidDataException($"Cette sauvegarde vient d'une version plus récente (v{manifest.Version}) : mets d'abord la régie à jour.");
        using var admin = c.CreateCommand();
        admin.CommandText = "SELECT COUNT(*) FROM Users WHERE Role = $r";
        admin.Parameters.AddWithValue("$r", Roles.Admin);
        if (Convert.ToInt64(admin.ExecuteScalar()) == 0) throw new InvalidDataException("Cette sauvegarde ne contient aucun compte administrateur.");
    }

    /// <summary>
    /// Au démarrage, avant d'ouvrir la base : échange les données. En cas d'échec, tout est remis comme avant.
    /// Renvoie vrai si une sauvegarde vient d'être installée.
    /// </summary>
    public static bool Apply(string data, Action<string> log)
    {
        var source = Path.Combine(data, Pending);
        if (!File.Exists(Path.Combine(source, ReadyMark)))
        {
            if (Directory.Exists(source)) Directory.Delete(source, true);
            return false;
        }
        var backup = Path.Combine(data, Previous);
        if (Directory.Exists(backup)) Directory.Delete(backup, true);
        Directory.CreateDirectory(backup);
        var moved = new List<(string From, string To)>();
        void Move(string from, string to)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(to)!);
            File.Move(from, to);
            moved.Add((from, to));
        }
        try
        {
            var manifest = JsonSerializer.Deserialize<Manifeste>(File.ReadAllText(Path.Combine(source, "manifest.json")))!;
            foreach (var f in new[] { "nar.db", "nar.db-wal", "nar.db-shm" })
                if (File.Exists(Path.Combine(data, f))) Move(Path.Combine(data, f), Path.Combine(backup, f));
            // Les clés déjà présentes restent à côté : elles ne gênent pas celles de la sauvegarde.
            foreach (var file in Directory.EnumerateFiles(source, "*", SearchOption.AllDirectories).ToList())
            {
                var relative = Path.GetRelativePath(source, file);
                if (relative is "manifest.json" or ReadyMark) continue;
                var target = Path.Combine(data, relative);
                if (File.Exists(target)) Move(target, Path.Combine(backup, relative));
                Move(file, target);
            }
            if (manifest.Donnees.Length > 0) Relocate(Path.Combine(data, "nar.db"), manifest.Donnees, data);
            Directory.Delete(source, true);
            log($"Sauvegarde du {manifest.Date.ToLocalTime():dd/MM/yyyy HH:mm} restaurée. Les données d'avant sont dans « {Previous} ».");
            return true;
        }
        catch (Exception ex)
        {
            foreach (var (from, to) in Enumerable.Reverse(moved)) File.Move(to, from, true);
            File.Delete(Path.Combine(source, ReadyMark)); // on ne réessaie pas en boucle
            log($"Restauration impossible, rien n'a changé : {ex.Message}");
            return false;
        }
    }

    /// <summary>Sauvegarde venue d'une autre installation : les chemins sous l'ancien dossier de données suivent.</summary>
    private static void Relocate(string dbPath, string oldData, string newData)
    {
        oldData = oldData.TrimEnd('/', '\\');
        newData = newData.TrimEnd('/', '\\');
        if (oldData == newData) return;
        using var c = new SqliteConnection($"Data Source={dbPath};Pooling=False");
        c.Open();
        foreach (var table in new[] { "MediaAssets", "MediaFolders" })
        {
            using var cmd = c.CreateCommand();
            cmd.CommandText = $"UPDATE {table} SET Path = $new || replace(substr(Path, length($old) + 1), $from, $to) WHERE substr(Path, 1, length($old) + 1) IN ($old || '/', $old || '\\')";
            cmd.Parameters.AddWithValue("$old", oldData);
            cmd.Parameters.AddWithValue("$new", newData);
            cmd.Parameters.AddWithValue("$from", Path.DirectorySeparatorChar == '/' ? "\\" : "/");
            cmd.Parameters.AddWithValue("$to", Path.DirectorySeparatorChar.ToString());
            cmd.ExecuteNonQuery();
        }
    }

    /// <summary>Après restauration : les vidéos de l'atelier absentes sont refabriquées, les vignettes manquantes oubliées.</summary>
    public static async Task FinishAsync(IDbContextFactory<NarDbContext> factory, string data)
    {
        await using var db = await factory.CreateDbContextAsync();
        foreach (var creation in await db.AtelierCreations.Where(c => c.Status == CreationStatus.Pret && c.AssetId != null).ToListAsync())
        {
            var path = await db.MediaAssets.Where(a => a.Id == creation.AssetId).Select(a => a.Path).FirstOrDefaultAsync();
            if (path is not null && !File.Exists(path)) (creation.Status, creation.Progress) = (CreationStatus.EnAttente, 0);
        }
        foreach (var asset in await db.MediaAssets.Where(a => a.HasThumbnail).ToListAsync())
            if (!File.Exists(Path.Combine(data, "thumbs", $"{asset.Id}.jpg"))) asset.HasThumbnail = false;
        await db.SaveChangesAsync();
    }
}
