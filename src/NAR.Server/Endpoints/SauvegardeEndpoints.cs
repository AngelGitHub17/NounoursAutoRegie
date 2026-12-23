using NAR.Server.Data;
using NAR.Server.Services;

namespace NAR.Server.Endpoints;

public static class SauvegardeEndpoints
{
    /// <summary>Téléchargement d'une sauvegarde (administrateurs : elle contient les clés et les comptes).</summary>
    public static void MapSauvegardes(this WebApplication app)
    {
        app.MapGet("/sauvegardes/{name}", (string name, Sauvegardes sauvegardes) =>
            sauvegardes.PathOf(name) is { } path ? Results.File(path, "application/zip", name) : Results.NotFound())
            .RequireAuthorization(p => p.RequireRole(Roles.Admin));
    }
}
