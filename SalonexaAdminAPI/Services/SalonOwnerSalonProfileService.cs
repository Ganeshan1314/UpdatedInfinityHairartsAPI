using System.Data;
using Dapper;
using Microsoft.Data.SqlClient;
using SalonexaAdminAPI.Modals;

namespace SalonexaAdminAPI.Services;

/// <summary>Reads and saves the signed-in owner's own salon (dbo.GetSalonOwnerProfile / dbo.SaveSalonOwnerProfile).</summary>
public sealed class SalonOwnerSalonProfileService(IConfiguration configuration)
{
    private SqlConnection Connect() => new(configuration.GetConnectionString("dbconnection")
        ?? throw new InvalidOperationException("The dbconnection connection string is not configured."));

    public async Task<OwnerSalonProfile?> GetAsync(Guid ownerId, Guid salonId, CancellationToken cancellationToken)
    {
        await using var connection = Connect();
        return await connection.QuerySingleOrDefaultAsync<OwnerSalonProfile>(new CommandDefinition(
            "dbo.GetSalonOwnerProfile", new { OwnerID = ownerId, SalonID = salonId },
            commandType: CommandType.StoredProcedure, cancellationToken: cancellationToken));
    }

    /// <summary>
    /// Points the owner's own salon at a newly saved photo. Returns the photo it replaced ("" when it had
    /// none), or null when this owner has no active salon (nothing is changed then).
    /// </summary>
    public async Task<string?> ReplacePhotoAsync(Guid ownerId, Guid salonId, string publicPath, CancellationToken cancellationToken)
    {
        await using var connection = Connect();
        await connection.OpenAsync(cancellationToken);
        await using var transaction = (SqlTransaction)await connection.BeginTransactionAsync(cancellationToken);
        var previous = await connection.QuerySingleOrDefaultAsync<string?>(new CommandDefinition("""
            SELECT COALESCE(s.ImagePath, N'') FROM dbo.SalonMaster s WITH (UPDLOCK, HOLDLOCK)
            WHERE s.SalonMasterID = @salonId AND s.IsActive = 1
              AND EXISTS (SELECT 1 FROM dbo.SalonOwner o WHERE o.SalonOwnerID = @ownerId AND o.SalonMasterID = @salonId AND o.IsActive = 1)
            """, new { ownerId, salonId }, transaction, cancellationToken: cancellationToken));
        if (previous is null) return null;
        await connection.ExecuteAsync(new CommandDefinition(
            "UPDATE dbo.SalonMaster SET ImagePath = @publicPath, UpdatedUtc = SYSUTCDATETIME() WHERE SalonMasterID = @salonId",
            new { publicPath, salonId }, transaction, cancellationToken: cancellationToken));
        await transaction.CommitAsync(cancellationToken);
        return previous;
    }

    public async Task<OwnerSalonProfile> SaveAsync(Guid ownerId, Guid salonId, OwnerSalonProfileRequest request,
        CancellationToken cancellationToken)
    {
        await using var connection = Connect();
        return await connection.QuerySingleAsync<OwnerSalonProfile>(new CommandDefinition("dbo.SaveSalonOwnerProfile", new
        {
            OwnerID = ownerId,
            SalonID = salonId,
            SalonName = request.SalonName.Trim(),
            request.LocationMasterID,
            SalonAddress = request.SalonAddress.Trim(),
            ContactNumber = request.ContactNumber,
            OpeningTime = TimeSpan.Parse(request.OpeningTime),
            ClosingTime = TimeSpan.Parse(request.ClosingTime),
            request.ChairCount,
            request.WeeklyHoliday,
            request.Latitude,
            request.Longitude,
        }, commandType: CommandType.StoredProcedure, cancellationToken: cancellationToken));
    }
}
