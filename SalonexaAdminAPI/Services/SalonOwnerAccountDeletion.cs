using System.Data;
using System.Text.RegularExpressions;
using Dapper;
using Microsoft.Data.SqlClient;

namespace SalonexaAdminAPI.Services;

/// <summary>
/// A salon owner's own account deletion (Database/DeleteSalonOwnerAccount.sql). A request only records
/// a date and hides the salon; <see cref="SalonOwnerAccountDeletionWorker"/> erases when it is due.
/// </summary>
public sealed class SalonOwnerAccountDeletion(IConfiguration configuration, IHostEnvironment environment,
    SalonImageStore salonImages, ILogger<SalonOwnerAccountDeletion> logger)
{
    private sealed record Erased(Guid SalonMasterID, string? SalonImagePath);

    /// <summary>When the account will be deleted (UTC), or null when nothing is pending.</summary>
    public Task<DateTime?> GetAsync(Guid ownerId, CancellationToken cancellationToken) =>
        RunAsync("dbo.GetSalonOwnerAccountDeletion", ownerId, cancellationToken);

    public Task<DateTime?> RequestAsync(Guid ownerId, CancellationToken cancellationToken) =>
        RunAsync("dbo.RequestSalonOwnerAccountDeletion", ownerId, cancellationToken);

    /// <summary>A date that is still returned means it was too late to cancel.</summary>
    public Task<DateTime?> CancelAsync(Guid ownerId, CancellationToken cancellationToken) =>
        RunAsync("dbo.CancelSalonOwnerAccountDeletion", ownerId, cancellationToken);

    public async Task<IReadOnlyList<Guid>> GetDueAsync(CancellationToken cancellationToken)
    {
        await using var connection = Connect();
        return (await connection.QueryAsync<Guid>(new CommandDefinition("dbo.GetDueSalonOwnerAccountDeletions",
            commandTimeout: 15, commandType: CommandType.StoredProcedure, cancellationToken: cancellationToken))).ToList();
    }

    /// <summary>Erases a due account and its photo files. False when there was nothing due.</summary>
    public async Task<bool> DeleteAsync(Guid ownerId, CancellationToken cancellationToken)
    {
        Erased? erased;
        List<string> images;
        await using (var connection = Connect())
        {
            await using var results = await connection.QueryMultipleAsync(new CommandDefinition("dbo.DeleteSalonOwnerAccount",
                new { SalonOwnerID = ownerId }, commandTimeout: 30, commandType: CommandType.StoredProcedure,
                cancellationToken: cancellationToken));
            erased = (await results.ReadAsync<Erased>()).SingleOrDefault();
            images = (await results.ReadAsync<string>()).ToList();
        }
        if (erased is null) return false;

        // The database change is already committed, so a file that cannot be removed is only logged.
        salonImages.DeletePrevious(erased.SalonMasterID, erased.SalonImagePath);
        var directory = ServiceImageFiles.ImageDirectory(configuration, environment);
        foreach (var name in images)
        {
            // Only names this application generates, so a saved value can never point elsewhere.
            if (!Regex.IsMatch(name, @"\A[a-f0-9]{32}\.(jpg|png|webp)\z")) continue;
            try { File.Delete(Path.Combine(directory, name)); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                logger.LogWarning("A deleted account's service image could not be removed: ErrorType={ErrorType}", ex.GetType().Name);
            }
        }
        return true;
    }

    private SqlConnection Connect() => new(configuration.GetConnectionString("dbconnection"));

    private async Task<DateTime?> RunAsync(string procedure, Guid ownerId, CancellationToken cancellationToken)
    {
        await using var connection = Connect();
        var due = await connection.ExecuteScalarAsync<DateTime?>(new CommandDefinition(procedure,
            new { SalonOwnerID = ownerId }, commandTimeout: 10, commandType: CommandType.StoredProcedure,
            cancellationToken: cancellationToken));
        // Marked as UTC so that the JSON value carries its time zone.
        return due.HasValue ? DateTime.SpecifyKind(due.Value, DateTimeKind.Utc) : null;
    }
}

// The host can stop an idle application, so due requests are checked soon after every start and then hourly.
public sealed class SalonOwnerAccountDeletionWorker(IServiceScopeFactory scopes,
    ILogger<SalonOwnerAccountDeletionWorker> logger) : BackgroundService
{
    private static readonly TimeSpan StartDelay = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan Interval = TimeSpan.FromHours(1);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            await Task.Delay(StartDelay, stoppingToken);
            using var timer = new PeriodicTimer(Interval);
            do
            {
                await ProcessDueAsync(stoppingToken);
            }
            while (await timer.WaitForNextTickAsync(stoppingToken));
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
    }

    // Returns the number of requests completed. A failure is logged and retried on the next run.
    public async Task<int> ProcessDueAsync(CancellationToken cancellationToken = default)
    {
        var completed = 0;
        try
        {
            using var scope = scopes.CreateScope();
            var accounts = scope.ServiceProvider.GetRequiredService<SalonOwnerAccountDeletion>();
            foreach (var ownerId in await accounts.GetDueAsync(cancellationToken))
            {
                try
                {
                    // A deleted owner is inactive, so any signed-in device is refused on its next request.
                    if (!await accounts.DeleteAsync(ownerId, cancellationToken)) continue;
                    completed++;
                    logger.LogInformation("A scheduled salon-owner account deletion was completed.");
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    logger.LogError("Scheduled salon-owner account deletion failed: ErrorType={ErrorType} SqlErrorNumber={SqlErrorNumber}",
                        ex.GetType().Name, (ex as SqlException)?.Number);
                }
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning("Scheduled salon-owner account deletions could not be checked: ErrorType={ErrorType} SqlErrorNumber={SqlErrorNumber}",
                ex.GetType().Name, (ex as SqlException)?.Number);
        }
        return completed;
    }
}
