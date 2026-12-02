using System.Data;
using System.Text.RegularExpressions;
using Dapper;
using InfinityHairartsAPI.Modals;
using Microsoft.Extensions.FileProviders;

namespace InfinityHairartsAPI.Services;

/// <summary>
/// Serves the salon photos owners upload through the admin API, so customers see them in the app.
/// Both hosts must use the same folder: set SalonImages:Directory here to the folder the admin API saves into
/// (it defaults to a SalonImages folder in this host).
/// </summary>
public static class SalonImageFiles
{
    private const string Route = "/SalonImages";

    public static string Directory(IConfiguration configuration, IHostEnvironment environment)
    {
        var configured = configuration["SalonImages:Directory"];
        return string.IsNullOrWhiteSpace(configured)
            ? Path.Combine(environment.ContentRootPath, "SalonImages")
            : Path.GetFullPath(configured.Trim(), environment.ContentRootPath);
    }

    /// <summary>True only for a photo path in this salon's own folder with a generated file name.</summary>
    public static bool IsSalonPhoto(Guid salonId, string? path) =>
        path is not null && Regex.IsMatch(path, $@"^{Route}/{salonId:N}/[a-f0-9]{{32}}\.(?:jpg|png|webp)$");

    /// <summary>
    /// Adds each salon's photo to the directory list. It is read here, not by the directory procedure, so the list
    /// works before and after any database script. A photo is only passed on when it has the path an upload creates.
    /// </summary>
    public static async Task AttachPhotosAsync(IDbConnection connection, IReadOnlyList<DirectorySalon> salons, CancellationToken cancellationToken)
    {
        if (salons.Count == 0) return;
        var ids = salons.Select(salon => salon.SalonMasterID).ToArray();
        Dictionary<Guid, string?> byId;
        try
        {
            var photos = await connection.QueryAsync<(Guid SalonMasterID, string? ImagePath)>(new CommandDefinition(
                "SELECT SalonMasterID, ImagePath FROM dbo.SalonMaster WHERE SalonMasterID IN @ids",
                new { ids }, commandTimeout: 8, cancellationToken: cancellationToken));
            byId = photos.ToDictionary(photo => photo.SalonMasterID, photo => photo.ImagePath);
        }
        catch (System.Data.Common.DbException)
        {
            // A photo is only decoration: if it cannot be read, the salon list still works and shows initials.
            byId = [];
        }
        foreach (var salon in salons)
            salon.ImagePath = byId.TryGetValue(salon.SalonMasterID, out var path) && IsSalonPhoto(salon.SalonMasterID, path) ? path! : "";
    }

    public static WebApplication UseSalonImages(this WebApplication app)
    {
        var directory = Directory(app.Configuration, app.Environment);
        System.IO.Directory.CreateDirectory(directory);
        var files = new PhysicalFileProvider(directory);
        app.Lifetime.ApplicationStopped.Register(files.Dispose);
        app.UseStaticFiles(new StaticFileOptions { FileProvider = files, RequestPath = Route });
        return app;
    }
}
