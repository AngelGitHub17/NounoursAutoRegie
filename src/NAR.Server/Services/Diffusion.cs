using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Options;

namespace NAR.Server.Services;

/// <summary>Réglages de la diffusion vers l'extérieur (site Nounours.TV, lecteurs IPTV hors de la maison).</summary>
public sealed class DiffusionSettings
{
    /// <summary>Adresse publique du port de diffusion, vue d'Internet : « 82.67.240.20:8091 » ou « http://tv.mondomaine.fr:8091 ».</summary>
    public string PublicAddress { get; set; } = "";

    /// <summary>Adresse du site Nounours.TV où est déposé nar.php.</summary>
    public string SiteUrl { get; set; } = "https://ntvbydidikaria.fr";
}

/// <summary>
/// Diffusion publique : clé exigée sur le port ouvert sur Internet, adresses à recopier dans
/// Nounours.TV, et fabrication du relais nar.php du site (même principe que son stream.php).
/// </summary>
public sealed class Diffusion
{
    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true };
    private readonly NarOptions _options;
    private readonly string _keyPath, _settingsPath;
    private readonly object _lock = new();
    private string _key;
    private DiffusionSettings _settings;

    public Diffusion(IOptions<NarOptions> options)
    {
        _options = options.Value;
        var dir = _options.ResolvedDataDirectory;
        _keyPath = Path.Combine(dir, "diffusion.key");
        _settingsPath = Path.Combine(dir, "diffusion.json");
        _key = File.Exists(_keyPath) ? File.ReadAllText(_keyPath).Trim() : "";
        if (_key.Length < 16) _key = NewKey();
        try
        {
            _settings = File.Exists(_settingsPath)
                ? JsonSerializer.Deserialize<DiffusionSettings>(File.ReadAllText(_settingsPath)) ?? new()
                : new();
        }
        catch (JsonException) { _settings = new(); }
    }

    public int PublicPort => _options.PublicPort;
    public int LocalPort => _options.HttpPort;
    public string Key { get { lock (_lock) return _key; } }
    public DiffusionSettings Settings { get { lock (_lock) return new DiffusionSettings { PublicAddress = _settings.PublicAddress, SiteUrl = _settings.SiteUrl }; } }

    public bool KeyMatches(string? candidate)
    {
        if (string.IsNullOrEmpty(candidate)) return false;
        var expected = Encoding.UTF8.GetBytes(Key);
        var given = Encoding.UTF8.GetBytes(candidate);
        return CryptographicOperations.FixedTimeEquals(expected, given);
    }

    public string RegenerateKey()
    {
        lock (_lock) return _key = NewKey();
    }

    public void Save(DiffusionSettings settings)
    {
        lock (_lock)
        {
            _settings = new DiffusionSettings
            {
                PublicAddress = settings.PublicAddress.Trim().TrimEnd('/'),
                SiteUrl = settings.SiteUrl.Trim().TrimEnd('/'),
            };
            File.WriteAllText(_settingsPath, JsonSerializer.Serialize(_settings, Json));
        }
    }

    /// <summary>« http://hôte:port » d'après l'adresse publique saisie (vide si non renseignée).</summary>
    public string PublicBase
    {
        get
        {
            var a = Settings.PublicAddress;
            if (string.IsNullOrWhiteSpace(a)) return "";
            var raw = a.Contains("://") ? a : "http://" + a;
            if (!Uri.TryCreate(raw, UriKind.Absolute, out var uri)) return "";
            var authority = raw[(raw.IndexOf("://", StringComparison.Ordinal) + 3)..].Split('/')[0];
            return authority.Contains(':') ? $"{uri.Scheme}://{uri.Authority}" : $"{uri.Scheme}://{uri.Host}:{PublicPort}";
        }
    }

    public string PublicEpgUrl(int channelId) => $"{PublicBase}/live/epg.xml?chaine={channelId}&cle={Uri.EscapeDataString(Key)}";
    public string PublicM3uUrl => $"{PublicBase}/live/chaines.m3u?cle={Uri.EscapeDataString(Key)}";
    public string SiteStreamUrl(int channelId) => $"{Settings.SiteUrl}/nar.php?c={channelId}";

    /// <summary>Lien de test du relais (mesure la liaison régie → site), protégé par une empreinte de la clé.</summary>
    public string SiteDiagUrl(int channelId) =>
        $"{Settings.SiteUrl}/nar.php?c={channelId}&diag={Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(Key))).ToLowerInvariant()[..16]}";

    /// <summary>Réglage conseillé pour passer par Internet : segments de 4 s, débit modéré.</summary>
    public static (int Segment, int Kbps) InternetProfile(int height) =>
        (4, height >= 2160 ? 12000 : height >= 1080 ? 3500 : height >= 720 ? 2500 : 1500);

    private string NewKey()
    {
        var key = Convert.ToHexString(RandomNumberGenerator.GetBytes(16)).ToLowerInvariant();
        Directory.CreateDirectory(Path.GetDirectoryName(_keyPath)!);
        File.WriteAllText(_keyPath, key);
        return key;
    }

    /// <summary>Le relais à déposer dans le site Nounours.TV (www3/nar.php), déjà réglé.</summary>
    public string NarPhp()
    {
        var template = NarPhpTemplate;
        return template
            .Replace("{{BASE}}", PhpString(PublicBase))
            .Replace("{{KEY}}", PhpString(Key));
    }

    private static string PhpString(string value) => "'" + value.Replace("\\", "\\\\").Replace("'", "\\'") + "'";

    private const string NarPhpTemplate = """
<?php
/**
 * nar.php — relais HLS pour les chaînes NounoursAutoRegie (même principe que stream.php
 * pour ErsatzTV) : le site est en HTTPS, la régie répond en HTTP chez toi, donc les
 * playlists et les segments repassent par ici. Les règles du site s'appliquent : palier
 * d'abonnement, chaînes adultes, chaîne active.
 *
 * Installation : déposer ce fichier dans www3/ (à côté de stream.php), puis dans
 * Administration → Chaînes IPTV, créer une chaîne « Flux externe » avec l'adresse
 *   https://<ton site>/nar.php?c=<numéro de la chaîne dans la régie>
 *
 * Fabriqué par NounoursAutoRegie (page Diffusion). Si tu changes la clé ou l'adresse
 * publique dans la régie, télécharge-le à nouveau.
 */

require_once __DIR__ . '/config.php';

const NAR_BASE = {{BASE}};
const NAR_KEY  = {{KEY}};

header('Access-Control-Allow-Origin: *');
header('Cache-Control: no-cache');

function nar_fetch(string $url, int $timeout = 15): array {
    $ch = curl_init($url);
    curl_setopt_array($ch, [
        CURLOPT_RETURNTRANSFER => true, CURLOPT_TIMEOUT => $timeout, CURLOPT_CONNECTTIMEOUT => 5,
        CURLOPT_FOLLOWLOCATION => false,
    ]);
    $body = curl_exec($ch);
    $code = curl_getinfo($ch, CURLINFO_HTTP_CODE);
    $err = curl_error($ch);
    curl_close($ch);
    return ['body' => $body, 'code' => $code, 'err' => $err];
}

function nar_fail(int $code, string $message): never {
    http_response_code($code);
    header('Content-Type: text/plain; charset=utf-8');
    exit($message);
}

function nar_detail(array $r): string {
    if ($r['err']) return "régie injoignable ({$r['err']}) — vérifie que la redirection de port de la box vers le conteneur est faite et que l'adresse publique est juste dans la page Diffusion de la régie";
    if ($r['code'] == 403) return "la régie refuse la clé — télécharge à nouveau nar.php depuis la page Diffusion de la régie";
    if ($r['code'] == 404) return "chaîne inconnue ou éteinte dans la régie";
    return "la régie a répondu avec le code {$r['code']}";
}

if (NAR_BASE === '') nar_fail(500, "adresse publique de la régie non renseignée : remplis-la dans la page Diffusion de la régie puis télécharge à nouveau nar.php");

$c = (int)($_GET['c'] ?? 0);
$seg = (string)($_GET['seg'] ?? '');
if ($c <= 0 || $c > 9999) nar_fail(400, 'chaîne invalide');
// Qualité (qualité adaptative de la régie) : vide = liste des qualités, « main » = la meilleure.
$v = (string)($_GET['v'] ?? '');
if ($v !== '' && !preg_match('/^[a-z0-9]{1,10}$/', $v)) nar_fail(400, 'qualité invalide');

// ── Diagnostic (lien « Tester le relais » de la page Diffusion) ─────
// Mesure la liaison régie → site : un segment doit arriver nettement plus vite qu'il ne dure.
if (isset($_GET['diag'])) {
    if (!hash_equals(substr(hash('sha256', NAR_KEY), 0, 16), (string)$_GET['diag'])) nar_fail(403, 'lien de test invalide');
    header('Content-Type: text/plain; charset=utf-8');
    $t = microtime(true);
    $r = nar_fetch(NAR_BASE . '/live/' . $c . '/index.m3u8?cle=' . rawurlencode(NAR_KEY), 10);
    $ms = (int)round((microtime(true) - $t) * 1000);
    if ($r['err'] || $r['code'] != 200) exit("Playlist : ÉCHEC — " . nar_detail($r) . "\n");
    echo "Playlist : reçue en $ms ms\n";
    preg_match('/#EXT-X-TARGETDURATION:(\d+)/', $r['body'], $m);
    $dur = (int)($m[1] ?? 2);
    $segs = array_values(array_filter(explode("\n", $r['body']), fn($l) => $l !== '' && $l[0] !== '#'));
    $total = 0.0; $bytes = 0; $n = 0;
    foreach (array_slice($segs, -4, 3) as $line) {
        $name = basename(parse_url(trim($line), PHP_URL_PATH) ?: '');
        $t = microtime(true);
        $s = nar_fetch(NAR_BASE . '/live/' . $c . '/' . $name . '?cle=' . rawurlencode(NAR_KEY), 30);
        $sec = microtime(true) - $t;
        if ($s['err'] || $s['code'] != 200) { echo "Segment $name : ÉCHEC — " . nar_detail($s) . "\n"; continue; }
        $len = strlen($s['body']); $total += $sec; $bytes += $len; $n++;
        printf("Segment %s : %.1f Mo en %.2f s (%.1f Mbit/s) pour %d s de vidéo\n", $name, $len / 1048576, $sec, $len * 8 / max($sec, 0.001) / 1e6, $dur);
    }
    if ($n === 0) exit("\nAucun segment reçu.\n");
    $ratio = ($total / $n) / max($dur, 1);
    $need = $bytes * 8 / $n / max($dur, 1) / 1e6;
    printf("\nDébit de la chaîne : %.1f Mbit/s par spectateur. Chaque segment arrive en %d %% de sa durée.\n", $need, (int)round($ratio * 100));
    echo $ratio < 0.4 ? "Verdict : liaison confortable.\n"
        : ($ratio < 0.8 ? "Verdict : ça passe, mais sans grande marge (plusieurs spectateurs ou un ralentissement provoqueront des coupures). Utilise le « réglage Internet » de la page Diffusion.\n"
        : "Verdict : trop lent, les coupures viennent de là. Baisse le débit vidéo de la chaîne (page Diffusion → « réglage Internet ») ; vérifie aussi le débit montant de ta box.\n");
    exit;
}

// La chaîne du site dont l'adresse de flux pointe ici : ce sont ses règles qui s'appliquent.
$channel = null;
foreach (channels_all() as $ch) {
    if (preg_match('#nar\.php\?(?:[^"]*&)?c=' . $c . '(?:&|$)#', (string)($ch['stream_url'] ?? ''))) { $channel = $ch; break; }
}
if (!$channel || empty($channel['active'])) nar_fail(404, "aucune chaîne active du site n'utilise nar.php?c=$c (Administration → Chaînes IPTV)");

$token = (string)($_GET['token'] ?? '');
$tokenSuffix = $token !== '' ? '&token=' . urlencode($token) : '';
if ($token === '' && !empty($_GET['_na_token']) && preg_match('/^[A-Za-z0-9._-]{32,200}$/', (string)$_GET['_na_token'])) {
    $tokenSuffix = '&_na_token=' . urlencode((string)$_GET['_na_token']);
}
if ($token !== '') {
    $auth = m3u_token_verify($token);
    if (!$auth) nar_fail(403, 'lien invalide ou révoqué');
    $level = $auth['level']; $isAdmin = false; $is18 = false;
} else {
    $who = viewer();
    $level = $who['level']; $isAdmin = $who['admin']; $is18 = $who['is18'];
}
if (!channel_is_unlocked($channel, $level, $isAdmin)) nar_fail(403, 'abonnement requis pour cette chaîne');
if (!empty($channel['is_adult']) && !$is18 && !$isAdmin) nar_fail(403, 'contenu réservé aux adultes');

// Droits vérifiés : on libère la session. Sinon PHP fait attendre chaque demande du visiteur
// (playlist, segment suivant…) jusqu'à la fin de la précédente, et la vidéo coupe.
if (session_status() === PHP_SESSION_ACTIVE) session_write_close();

$key = '?cle=' . rawurlencode(NAR_KEY);

// Cache partagé entre spectateurs (hors du dossier web : les segments n'y sont pas accessibles
// directement). Dix spectateurs = un seul envoi depuis la maison.
$cache = sys_get_temp_dir() . '/nar-cache/' . $c;
if (!is_dir($cache) && !@mkdir($cache, 0700, true)) $cache = null;
if ($cache && mt_rand(1, 20) === 1) {
    foreach (glob($cache . '/*') ?: [] as $f) { if (@filemtime($f) < time() - 120) @unlink($f); }
}

// Un spectateur qui s'en va (zapping, nouvel essai du lecteur) n'interrompt pas la récupération :
// le segment finit d'arriver et reste en cache pour les autres.
ignore_user_abort(true);

/**
 * Récupère un segment de la régie dans le cache, en l'envoyant au passage à $sink (spectateur).
 * Un seul récupérateur à la fois par segment (fichier .part créé en exclusif) ; nouvel essai si
 * la régie n'a encore rien envoyé.
 */
function nar_cache_fetch(string $url, ?string $file, ?callable $sink, array &$r): bool {
    for ($attempt = 1; $attempt <= 2; $attempt++) {
        $fp = $file ? @fopen($file . '.part', 'x') : false;
        if ($file && !$fp && !$sink) return false; // préchargement déjà en cours ailleurs
        $sent = 0;
        $ch = curl_init($url);
        curl_setopt_array($ch, [
            CURLOPT_CONNECTTIMEOUT => 5, CURLOPT_TIMEOUT => 25,
            CURLOPT_WRITEFUNCTION => function ($ch, $data) use (&$fp, &$sent, $sink) {
                if (curl_getinfo($ch, CURLINFO_HTTP_CODE) != 200) return 0;
                if ($fp) fwrite($fp, $data);
                if ($sink) $sink($ch, $data, $sent === 0);
                $sent += strlen($data);
                return strlen($data);
            },
        ]);
        $done = curl_exec($ch);
        $r = ['err' => curl_error($ch), 'code' => curl_getinfo($ch, CURLINFO_HTTP_CODE), 'body' => ''];
        curl_close($ch);
        if ($fp) {
            fclose($fp);
            if ($done && $sent > 0 && $r['code'] == 200) { @rename($file . '.part', $file); return true; }
            @unlink($file . '.part');
        } elseif ($done && $sent > 0 && $r['code'] == 200) {
            return true;
        }
        if ($sent > 0 || $r['code'] == 404 || $r['code'] == 403) return false; // déjà commencé, ou réponse définitive
        usleep(300000);
    }
    return false;
}

function nar_send_file(string $file): never {
    header('Content-Type: video/MP2T');
    header('Cache-Control: public, max-age=60');
    header('Content-Length: ' . filesize($file));
    readfile($file);
    exit;
}

// ── Segment vidéo ────────────────────────────────────────────────
if ($seg !== '') {
    if (!preg_match('/^seg_\d+\.ts$/', $seg)) nar_fail(400, 'segment invalide');
    $vname = $v === '' ? 'main' : $v;
    $sub = $vname === 'main' ? '' : $vname . '/';
    $file = $cache ? $cache . '/' . $vname . '-' . $seg : null;
    if ($file) {
        if (is_file($file)) nar_send_file($file);
        // Déjà en cours de récupération : on attend tant que le fichier grossit (sinon on le reprend).
        $t0 = microtime(true);
        while (is_file($file . '.part') && microtime(true) - $t0 < 15) {
            clearstatcache();
            if (is_file($file)) nar_send_file($file);
            if (time() - (int)@filemtime($file . '.part') > 3) { @unlink($file . '.part'); break; }
            usleep(100000);
        }
        clearstatcache();
        if (is_file($file)) nar_send_file($file);
    }
    // Transmis au fil de l'eau : le lecteur reçoit les premiers octets sans attendre la fin du segment.
    while (ob_get_level()) ob_end_clean();
    $started = false;
    $sink = function ($ch, $data, $first) use (&$started) {
        if ($first) {
            $started = true;
            header('Content-Type: video/MP2T');
            header('Cache-Control: public, max-age=60');
            $size = curl_getinfo($ch, CURLINFO_CONTENT_LENGTH_DOWNLOAD_T);
            if ($size > 0) header('Content-Length: ' . (int)$size);
        }
        if (!connection_aborted()) { echo $data; flush(); }
    };
    $r = [];
    $ok = nar_cache_fetch(NAR_BASE . '/live/' . $c . '/' . $sub . $seg . $key, $file, $sink, $r);
    if (!$ok && !$started) {
        clearstatcache();
        if ($file && is_file($file)) nar_send_file($file); // un autre l'a terminé entre-temps
        nar_fail(502, 'segment indisponible : ' . nar_detail($r));
    }
    exit;
}

// ── Liste des qualités (master) ─────────────────────────────────
// Si la régie propose plusieurs qualités, le lecteur reçoit la liste et choisit lui-même
// celle qui passe sur la connexion du spectateur.
if ($v === '') {
    $mf = $cache ? $cache . '/master.m3u8' : null;
    if ($mf && is_file($mf) && time() - filemtime($mf) < 30) {
        $master = file_get_contents($mf);
    } else {
        $r = nar_fetch(NAR_BASE . '/live/' . $c . '/master.m3u8' . $key, 10);
        $master = ($r['code'] == 200 && $r['body']) ? $r['body'] : '';
        if ($r['err'] && !$master) nar_fail(502, 'playlist indisponible : ' . nar_detail($r));
        if ($mf) { @file_put_contents($mf . '.tmp', $master); @rename($mf . '.tmp', $mf); }
    }
    if ($master !== '') {
        $out = [];
        foreach (explode("\n", trim($master)) as $line) {
            $line = rtrim($line);
            if ($line === '' || $line[0] === '#') { $out[] = $line; continue; }
            $path = parse_url($line, PHP_URL_PATH) ?: '';
            $name = strpos($path, '/') !== false ? explode('/', $path)[0] : 'main';
            $out[] = 'nar.php?c=' . $c . '&v=' . rawurlencode($name) . $tokenSuffix;
        }
        $txt = implode("\n", $out) . "\n";
        header('Content-Type: application/vnd.apple.mpegurl');
        header('Content-Length: ' . strlen($txt));
        echo $txt;
        exit;
    }
    $v = 'main'; // une seule qualité : on sert directement sa playlist
}

// ── Playlist d'une qualité (gardée 1 s : tous les spectateurs partagent la même lecture) ──
$sub = $v === 'main' ? '' : $v . '/';
$pl = $cache ? $cache . '/' . $v . '-index.m3u8' : null;
if ($pl && is_file($pl) && microtime(true) - filemtime($pl) < 1.0) {
    $body = file_get_contents($pl);
} else {
    $r = nar_fetch(NAR_BASE . '/live/' . $c . '/' . $sub . 'index.m3u8' . $key, 10);
    if ($r['err'] || $r['code'] != 200 || !$r['body']) nar_fail(502, 'playlist indisponible : ' . nar_detail($r));
    $body = $r['body'];
    if ($pl) { @file_put_contents($pl . '.tmp', $body); @rename($pl . '.tmp', $pl); }
}
$out = [];
$names = [];
foreach (explode("\n", trim($body)) as $line) {
    $line = rtrim($line);
    if ($line === '' || $line[0] === '#') { $out[] = $line; continue; }
    $name = basename(parse_url($line, PHP_URL_PATH) ?: '');
    if (preg_match('/^seg_\d+\.ts$/', $name)) $names[] = $name;
    $out[] = $name !== '' ? 'nar.php?c=' . $c . '&v=' . $v . '&seg=' . rawurlencode($name) . $tokenSuffix : $line;
}
$txt = implode("\n", $out) . "\n";
header('Content-Type: application/vnd.apple.mpegurl');
header('Content-Length: ' . strlen($txt));
echo $txt;

// Préchargement : la playlist est partie, on va chercher tout de suite les derniers segments
// pour qu'ils attendent déjà sur le site quand le lecteur les demandera.
if ($cache && function_exists('fastcgi_finish_request')) {
    fastcgi_finish_request();
    foreach (array_slice($names, -2) as $name) {
        $file = $cache . '/' . $v . '-' . $name;
        if (is_file($file) || is_file($file . '.part')) continue;
        $r = [];
        nar_cache_fetch(NAR_BASE . '/live/' . $c . '/' . $sub . $name . $key, $file, null, $r);
    }
}

""";
}
