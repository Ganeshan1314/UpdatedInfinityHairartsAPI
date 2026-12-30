using Dapper;
using Microsoft.Data.SqlClient;
using System.Data;

namespace InfinityHairartsAPI.Services;

public sealed class BookingReminderCandidate
{
    public Guid SeatBookingDetailsID { get; set; }
    public Guid CustomerID { get; set; }
    public DateTime AppointmentStartLocal { get; set; }
    public int SeatCount { get; set; }
    /// <summary>The salon the booking is at; empty when it could not be found.</summary>
    public string SalonName { get; set; } = "";
}

/// <summary>An iPhone that can have a reminder countdown started on it.</summary>
public sealed class LiveActivityDevice
{
    public string DeviceToken { get; set; } = "";
    public string StartToken { get; set; } = "";
}

/// <summary>A countdown on a phone that is due to be taken away.</summary>
public sealed class LiveActivityToEnd
{
    public Guid SeatBookingDetailsID { get; set; }
    public string DeviceToken { get; set; } = "";
    public string ActivityToken { get; set; } = "";
}

public sealed class NotificationRepository
{
    private readonly string _connectionString;
    private readonly SemaphoreSlim _schemaLock = new(1, 1);
    private bool _schemaReady;

    public NotificationRepository(IConfiguration configuration)
    {
        _connectionString = configuration.GetConnectionString("dbconnection")
            ?? throw new InvalidOperationException("ConnectionStrings:dbconnection is required.");
    }

    public async Task EnsureSchemaAsync(CancellationToken cancellationToken)
    {
        if (_schemaReady)
        {
            return;
        }

        await _schemaLock.WaitAsync(cancellationToken);
        try
        {
            if (_schemaReady)
            {
                return;
            }

            await using var connection = await OpenConnectionAsync(cancellationToken);
            await connection.ExecuteAsync(new CommandDefinition(
                "dbo.ensurePushNotificationSchema",
                commandType: CommandType.StoredProcedure,
                cancellationToken: cancellationToken));
            _schemaReady = true;
        }
        finally
        {
            _schemaLock.Release();
        }
    }

    public async Task RegisterDeviceAsync(
        Guid customerId,
        string token,
        string platform,
        CancellationToken cancellationToken)
    {
        await EnsureSchemaAsync(cancellationToken);

        await using var connection = await OpenConnectionAsync(cancellationToken);
        await connection.ExecuteAsync(new CommandDefinition(
            "dbo.registerCustomerPushDevice",
            new { CustomerID = customerId, DeviceToken = token, Platform = platform },
            commandType: CommandType.StoredProcedure,
            cancellationToken: cancellationToken));
    }

    public async Task<IReadOnlyList<BookingReminderCandidate>> GetDueRemindersAsync(
        DateTime nowLocal,
        DateTime reminderCutoffLocal,
        DateTime nowUtc,
        CancellationToken cancellationToken)
    {
        await EnsureSchemaAsync(cancellationToken);

        await using var connection = await OpenConnectionAsync(cancellationToken);
        var reminders = await connection.QueryAsync<BookingReminderCandidate>(new CommandDefinition(
            "dbo.getDueBookingReminders",
            new { NowLocal = nowLocal, ReminderCutoffLocal = reminderCutoffLocal, NowUtc = nowUtc },
            commandType: CommandType.StoredProcedure,
            cancellationToken: cancellationToken));
        var due = reminders.AsList();
        // Say which salon the booking is at; the reminder is still sent without a name if it cannot be read.
        try
        {
            var salons = await BookingSalonNames.LoadAsync(connection, due.Select(reminder => reminder.SeatBookingDetailsID).Distinct().ToArray());
            foreach (var reminder in due)
                if (salons.TryGetValue(reminder.SeatBookingDetailsID, out var salon)) reminder.SalonName = salon.SalonName;
        }
        catch (Exception)
        {
            // Keep the reminder going without the name.
        }
        return due;
    }

    public async Task<bool> TryClaimReminderAsync(
        BookingReminderCandidate reminder,
        DateTime nowUtc,
        CancellationToken cancellationToken)
    {
        await using var connection = await OpenConnectionAsync(cancellationToken);
        var claimed = await connection.ExecuteScalarAsync<int>(new CommandDefinition(
            "dbo.tryClaimBookingReminder",
            new
            {
                reminder.SeatBookingDetailsID,
                reminder.AppointmentStartLocal,
                NowUtc = nowUtc
            },
            commandType: CommandType.StoredProcedure,
            cancellationToken: cancellationToken));
        return claimed == 1;
    }

    public async Task<IReadOnlyList<string>> GetActiveTokensAsync(
        Guid customerId,
        CancellationToken cancellationToken)
    {
        await using var connection = await OpenConnectionAsync(cancellationToken);
        var tokens = await connection.QueryAsync<string>(new CommandDefinition(
            "dbo.getActiveCustomerPushTokens",
            new { CustomerID = customerId },
            commandType: CommandType.StoredProcedure,
            cancellationToken: cancellationToken));
        return tokens.Distinct(StringComparer.Ordinal).ToList();
    }

    public async Task MarkSentAsync(
        BookingReminderCandidate reminder,
        DateTime nowUtc,
        CancellationToken cancellationToken)
    {
        await ExecuteReminderUpdateAsync(
            "dbo.markBookingReminderSent",
            reminder,
            nowUtc,
            null,
            cancellationToken);
    }

    public async Task MarkFailedAsync(
        BookingReminderCandidate reminder,
        DateTime nowUtc,
        string error,
        CancellationToken cancellationToken)
    {
        await ExecuteReminderUpdateAsync(
            "dbo.markBookingReminderFailed",
            reminder,
            nowUtc,
            error[..Math.Min(error.Length, 1000)],
            cancellationToken);
    }

    public async Task DeactivateTokensAsync(
        IReadOnlyCollection<string> tokens,
        CancellationToken cancellationToken)
    {
        if (tokens.Count == 0)
        {
            return;
        }

        var tokenTable = new DataTable();
        tokenTable.Columns.Add("DeviceToken", typeof(string));
        foreach (var token in tokens)
        {
            tokenTable.Rows.Add(token);
        }

        var parameters = new DynamicParameters();
        parameters.Add("Tokens", tokenTable.AsTableValuedParameter("dbo.DeviceTokenList"));

        await using var connection = await OpenConnectionAsync(cancellationToken);
        await connection.ExecuteAsync(new CommandDefinition(
            "dbo.deactivateCustomerPushDevices",
            parameters,
            commandType: CommandType.StoredProcedure,
            cancellationToken: cancellationToken));
    }

    public async Task SetLiveActivityStartTokenAsync(
        Guid customerId,
        string deviceToken,
        string? startToken,
        CancellationToken cancellationToken)
    {
        await using var connection = await OpenConnectionAsync(cancellationToken);
        await connection.ExecuteAsync(new CommandDefinition(
            "dbo.setCustomerLiveActivityStartToken",
            new { CustomerID = customerId, DeviceToken = deviceToken, StartToken = startToken },
            commandType: CommandType.StoredProcedure,
            cancellationToken: cancellationToken));
    }

    public async Task<IReadOnlyList<LiveActivityDevice>> GetLiveActivityDevicesAsync(
        Guid customerId,
        CancellationToken cancellationToken)
    {
        await using var connection = await OpenConnectionAsync(cancellationToken);
        var devices = await connection.QueryAsync<LiveActivityDevice>(new CommandDefinition(
            "dbo.getCustomerLiveActivityDevices",
            new { CustomerID = customerId },
            commandType: CommandType.StoredProcedure,
            cancellationToken: cancellationToken));
        return devices.AsList();
    }

    /// <summary>False when the start token does not belong to the booking's customer.</summary>
    public async Task<bool> SaveLiveActivityAsync(
        string startToken,
        Guid bookingId,
        string activityToken,
        CancellationToken cancellationToken)
    {
        await using var connection = await OpenConnectionAsync(cancellationToken);
        return await connection.ExecuteScalarAsync<int>(new CommandDefinition(
            "dbo.saveCustomerLiveActivity",
            new { StartToken = startToken, SeatBookingDetailsID = bookingId, ActivityToken = activityToken },
            commandType: CommandType.StoredProcedure,
            cancellationToken: cancellationToken)) == 1;
    }

    public async Task<IReadOnlyList<LiveActivityToEnd>> GetLiveActivitiesToEndAsync(
        DateTime nowLocal,
        CancellationToken cancellationToken)
    {
        await using var connection = await OpenConnectionAsync(cancellationToken);
        var ending = await connection.QueryAsync<LiveActivityToEnd>(new CommandDefinition(
            "dbo.getLiveActivitiesToEnd",
            new { NowLocal = nowLocal },
            commandType: CommandType.StoredProcedure,
            cancellationToken: cancellationToken));
        return ending.AsList();
    }

    public async Task RemoveLiveActivityAsync(
        Guid bookingId,
        string deviceToken,
        CancellationToken cancellationToken)
    {
        await using var connection = await OpenConnectionAsync(cancellationToken);
        await connection.ExecuteAsync(new CommandDefinition(
            "dbo.removeCustomerLiveActivity",
            new { SeatBookingDetailsID = bookingId, DeviceToken = deviceToken },
            commandType: CommandType.StoredProcedure,
            cancellationToken: cancellationToken));
    }

    private async Task ExecuteReminderUpdateAsync(
        string procedureName,
        BookingReminderCandidate reminder,
        DateTime nowUtc,
        string? error,
        CancellationToken cancellationToken)
    {
        await using var connection = await OpenConnectionAsync(cancellationToken);
        await connection.ExecuteAsync(new CommandDefinition(
            procedureName,
            new
            {
                reminder.SeatBookingDetailsID,
                reminder.AppointmentStartLocal,
                NowUtc = nowUtc,
                Error = error
            },
            commandType: CommandType.StoredProcedure,
            cancellationToken: cancellationToken));
    }

    private async Task<SqlConnection> OpenConnectionAsync(CancellationToken cancellationToken)
    {
        var connection = new SqlConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);
        return connection;
    }
}
