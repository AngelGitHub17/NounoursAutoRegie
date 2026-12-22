using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.EntityFrameworkCore;
using NAR.Core.Config;
using NAR.Server.Data;
using NAR.Server.Services;

namespace NAR.Server.Endpoints;

public static class Endpoints
{
    /// <summary>API réservée aux moteurs : configuration + conducteur de leur chaîne.</summary>
    public static void MapEngineApi(this WebApplication app)
    {
        app.MapGet("/api/engine/channels/{id:int}/config", async (int id, HttpContext http, EngineKey key, EngineConfigBuilder builder, DataVersion version) =>
        {
            var given = http.Request.Headers["X-NAR-Engine-Key"].ToString();
            if (!CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(given), Encoding.UTF8.GetBytes(key.Value)))
                return Results.StatusCode(StatusCodes.Status401Unauthorized);

            // Reconstruite seulement si la base a changé (ou au bout d'une minute : logo, fichiers…).
            var now = Environment.TickCount64;
            var v = version.Value;
            if (!ConfigCache.TryGetValue(id, out var cached) || cached.Version != v || now - cached.At > 60_000)
            {
                var config = await builder.BuildAsync(id, http.RequestAborted);
                if (config is null)
                {
                    ConfigCache.TryRemove(id, out _);
                    return Results.NotFound();
                }
                cached = (v, now, $"\"{config.Revision}\"", JsonSerializer.Serialize(config, ChannelConfig.JsonOptions));
                ConfigCache[id] = cached;
            }

            if (http.Request.Headers.IfNoneMatch.ToString() == cached.ETag) return Results.StatusCode(StatusCodes.Status304NotModified);
            http.Response.Headers.ETag = cached.ETag;
            return Results.Text(cached.Json, "application/json");
        }).AllowAnonymous();
    }

    /// <summary>
    /// Flux publics : /live/{id}/index.m3u8 (HLS relayé depuis le moteur) et /live/chaines.m3u (liste IPTV).
    /// Sans connexion, pour NounoursTV, Jellyfin et les lecteurs IPTV.
    /// </summary>
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<int, (long Version, long At, string ETag, string Json)> ConfigCache = new();

    /// <summary>
    /// Demande aux lecteurs (site, téléphones, IPTV) de démarrer 6 segments derrière le direct : ils ont
    /// ainsi ~24 s d'avance en réserve, même quand on ne maîtrise pas leurs réglages.
    /// </summary>
    internal static string WithStart(string playlist)
    {
        const string tag = "#EXT-X-TARGETDURATION:";
        var at = playlist.IndexOf(tag, StringComparison.Ordinal);
        if (at < 0 || playlist.Contains("#EXT-X-START")) return playlist; // liste des qualités
        var end = playlist.IndexOf('\n', at);
        if (end < 0 || !int.TryParse(playlist.AsSpan(at + tag.Length, end - at - tag.Length).Trim(), out var target)) return playlist;
        var segments = playlist.Split("#EXTINF").Length - 1;
        var offset = Math.Min(6, segments) * target;
        return offset <= 0 ? playlist : playlist.Insert(end + 1, $"#EXT-X-START:TIME-OFFSET=-{offset}\n");
    }

    public static void MapLive(this WebApplication app)
    {
        app.MapGet("/live/chaines.m3u", async (HttpContext http, IDbContextFactory<NarDbContext> dbFactory) =>
        {
            await using var db = await dbFactory.CreateDbContextAsync();
            var channels = await db.Channels.AsNoTracking().Where(c => c.Enabled).OrderBy(c => c.Number).ToListAsync();
            var root = $"{http.Request.Scheme}://{http.Request.Host}";
            // Accès par le port de diffusion : la clé suit chaque adresse.
            var key = http.Request.Query["cle"].ToString();
            var q = key.Length > 0 ? "?cle=" + Uri.EscapeDataString(key) : "";
            var sb = new StringBuilder($"#EXTM3U x-tvg-url=\"{root}/live/epg.xml{q}\" url-tvg=\"{root}/live/epg.xml{q}\"\n");
            foreach (var c in channels)
            {
                sb.Append(CultureInfo.InvariantCulture, $"#EXTINF:-1 tvg-id=\"nar-{c.Id}\" tvg-chno=\"{c.Number}\" group-title=\"NounoursCorp\",{c.Name}\n");
                sb.Append(CultureInfo.InvariantCulture, $"{root}/live/{c.Id}/{c.PlaylistName}{q}\n");
            }
            http.Response.Headers.AccessControlAllowOrigin = "*";
            return Results.Text(sb.ToString(), "audio/x-mpegurl");
        }).AllowAnonymous();

        app.MapGet("/live/{id:int}/{**path}", async (int id, string path, HttpContext http, EngineMonitor monitor, IHttpClientFactory factory) =>
        {
            if (path.Contains("..") || path.Contains('\\')) return Results.BadRequest();
            if (monitor.PortOf(id) is not { } port) return Results.NotFound();

            var client = factory.CreateClient("live");
            HttpResponseMessage response;
            try
            {
                response = await client.GetAsync($"http://127.0.0.1:{port}/hls/{path}", HttpCompletionOption.ResponseHeadersRead, http.RequestAborted);
            }
            catch (HttpRequestException)
            {
                return Results.StatusCode(StatusCodes.Status503ServiceUnavailable);
            }

            using (response)
            {
                http.Response.Headers.AccessControlAllowOrigin = "*";
                if (response.StatusCode != HttpStatusCode.OK) return Results.StatusCode((int)response.StatusCode);
                http.Response.StatusCode = 200;
                http.Response.ContentType = response.Content.Headers.ContentType?.ToString()
                                            ?? (path.EndsWith(".m3u8") ? "application/vnd.apple.mpegurl" : "video/mp2t");
                http.Response.Headers.CacheControl = path.EndsWith(".m3u8") ? "no-cache" : "max-age=60";
                var key = http.Request.Query["cle"].ToString();
                if (path.EndsWith(".m3u8"))
                {
                    var text = WithStart(await response.Content.ReadAsStringAsync(http.RequestAborted));
                    if (key.Length == 0)
                    {
                        await http.Response.WriteAsync(text, http.RequestAborted);
                        return Results.Empty;
                    }
                    // Les segments héritent de la clé (un lecteur ne recopie pas la requête de la playlist).
                    var suffix = "?cle=" + Uri.EscapeDataString(key);
                    var lines = text.Split('\n').Select(l => l.Length > 0 && l[0] != '#' && !l.Contains('?') ? l.TrimEnd('\r') + suffix : l);
                    await http.Response.WriteAsync(string.Join('\n', lines), http.RequestAborted);
                    return Results.Empty;
                }
                if (response.Content.Headers.ContentLength is { } length) http.Response.ContentLength = length;
                await response.Content.CopyToAsync(http.Response.Body, http.RequestAborted);
                return Results.Empty;
            }
        }).AllowAnonymous();
    }

    /// <summary>Vignettes de la médiathèque (connexion requise).</summary>
    public static void MapMediaFiles(this WebApplication app)
    {
        app.MapGet("/medias/{id:int}/vignette.jpg", (int id, MediaLibrary library) =>
        {
            var path = library.ThumbnailPath(id);
            return File.Exists(path)
                ? Results.File(path, "image/jpeg", enableRangeProcessing: false, lastModified: File.GetLastWriteTimeUtc(path))
                : Results.NotFound();
        }).RequireAuthorization();
    }

    public static void MapAccountEndpoints(this WebApplication app)
    {
        app.MapPost("/deconnexion", async (HttpContext http) =>
        {
            await http.SignOutAsync(CookieAuthenticationDefaults.AuthenticationScheme);
            return Results.Redirect("/connexion");
        });
    }
}
