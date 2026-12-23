using System.Globalization;
using System.Text;
using Microsoft.EntityFrameworkCore;
using NAR.Server.Data;

namespace NAR.Server.Endpoints;

public static class PubliciteEndpoints
{
    /// <summary>Bilan détaillé, un passage par ligne, pour un tableur.</summary>
    public static void MapPublicite(this WebApplication app)
    {
        app.MapGet("/publicite/bilan.csv", async (IDbContextFactory<NarDbContext> dbFactory, DateTime du, DateTime au, int? chaine) =>
        {
            await using var db = await dbFactory.CreateDbContextAsync();
            var from = new DateTimeOffset(DateTime.SpecifyKind(du.Date, DateTimeKind.Local)).ToUnixTimeMilliseconds();
            var to = new DateTimeOffset(DateTime.SpecifyKind(au.Date.AddDays(1), DateTimeKind.Local)).ToUnixTimeMilliseconds();
            var rows = await db.PassagesPub.AsNoTracking().Where(p => p.AtMs >= from && p.AtMs < to && (chaine == null || p.ChannelId == chaine))
                .OrderBy(p => p.AtMs).ToListAsync();
            var channels = await db.Channels.AsNoTracking().ToDictionaryAsync(c => c.Id, c => c.Name);
            var campaigns = await db.Campagnes.AsNoTracking().ToDictionaryAsync(c => c.Id);
            var sb = new StringBuilder("Date;Heure;Chaîne;Campagne;Annonceur;Spot;Durée diffusée (s);Complet\r\n");
            foreach (var p in rows)
            {
                var c = p.CampagneId is { } id ? campaigns.GetValueOrDefault(id) : null;
                sb.AppendJoin(';', p.At.ToString("dd/MM/yyyy", CultureInfo.InvariantCulture), p.At.ToString("HH:mm:ss", CultureInfo.InvariantCulture),
                    Cell(channels.GetValueOrDefault(p.ChannelId)), Cell(c?.Name), Cell(c?.Annonceur), Cell(p.Title),
                    p.Seconds.ToString("0.0", CultureInfo.InvariantCulture).Replace('.', ','), p.Complet ? "oui" : "non").Append("\r\n");
            }
            return Results.File(Encoding.UTF8.GetPreamble().Concat(Encoding.UTF8.GetBytes(sb.ToString())).ToArray(), "text/csv; charset=utf-8",
                $"bilan-pub-{du:yyyyMMdd}-{au:yyyyMMdd}.csv");
        }).RequireAuthorization();
    }

    /// <summary>Guillemets si besoin ; un texte qui commence comme une formule est neutralisé.</summary>
    private static string Cell(string? text)
    {
        text ??= "";
        if (text.Length > 0 && "=+-@\t".Contains(text[0])) text = "'" + text;
        return text.IndexOfAny([';', '"', '\n', '\r']) < 0 ? text : $"\"{text.Replace("\"", "\"\"")}\"";
    }
}
