using System.Data;
using System.Globalization;
using Dapper;
using Microsoft.Data.SqlClient;

namespace InfinityHairartsAPI.Services;

public sealed class OwnerBookingNotification
{
    public long NotificationID { get; set; }
    public Guid SeatBookingDetailsID { get; set; }
    public Guid SalonMasterID { get; set; }
    /// <summary>"Booked" or "Cancelled".</summary>
    public string Kind { get; set; } = "Booked";
    public string CustomerName { get; set; } = "";
    public DateTime BookingDate { get; set; }
    public TimeSpan? StartTime { get; set; }
    public int SeatCount { get; set; }
    public string? ServiceNames { get; set; }
    public int? ServiceCount { get; set; }
    public decimal? TotalAmount { get; set; }
    public DateTime CreatedUtc { get; set; }
    public bool IsRead { get; set; }
}
public sealed record OwnerBookingInbox(IReadOnlyList<OwnerBookingNotification> Items, int UnreadCount);
public sealed class OwnerBookingPushDelivery
{
    public long DeliveryID { get; set; }
    public Guid LeaseID { get; set; }
    public Guid BindingID { get; set; }
    public Guid OwnerPushDeviceID { get; set; }
    public long NotificationID { get; set; }
    public Guid SeatBookingDetailsID { get; set; }
    public Guid SalonMasterID { get; set; }
    /// <summary>"Booked" or "Cancelled".</summary>
    public string Kind { get; set; } = "Booked";
    public string CustomerName { get; set; } = "";
    public DateTime BookingDate { get; set; }
    public TimeSpan? StartTime { get; set; }
    public int SeatCount { get; set; }
    public string? ServiceNames { get; set; }
    public int? ServiceCount { get; set; }
    public decimal? TotalAmount { get; set; }
    public string DeviceToken { get; set; } = "";
    /// <summary>"male" or "female", as chosen on the phone that receives the alert.</summary>
    public string Voice { get; set; } = "male";
}

/// <summary>The owner's "new booking" alert text: who booked, what, when and for how much.</summary>
public static class OwnerBookingText
{
    public const string Title = "New Booking from Salonexa";
    public const string CancelledTitle = "Booking Cancelled";

    public static string TitleFor(string? kind) => IsCancelled(kind) ? CancelledTitle : Title;

    public static bool IsCancelled(string? kind) => string.Equals(kind, "Cancelled", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Added to every channel id. Android fixes a channel's sound when the phone first creates it and restores the old
    /// settings if the same id is recreated, so a phone left with a wrong or muted channel is only repaired by a new id.
    /// It must match the ids the admin app creates (owner-notifications.service.ts). Admin apps before this change do not
    /// have these channels and fall back to the default channel declared in their manifest.
    /// </summary>
    public const string ChannelVersion = "_v2";

    /// <summary>
    /// The Android channel and sound file (shipped inside the admin app) for an alert. A cancellation is not good news,
    /// so it has its own channel and words; each voice has its own channels because Android fixes a channel's sound.
    /// </summary>
    public static (string Channel, string Sound) Alert(string? kind, string? voice)
    {
        var suffix = string.Equals(voice, "female", StringComparison.OrdinalIgnoreCase) ? "_female" : "";
        return IsCancelled(kind)
            ? ("owner_booking_cancelled_voice" + suffix + ChannelVersion, "booking_cancelled_voice" + suffix)
            : ("owner_bookings_bell" + suffix + ChannelVersion, "new_booking_bell" + suffix);
    }

    public static string Body(string customerName, string? serviceNames, int? serviceCount, decimal? totalAmount,
        DateTime bookingDate, TimeSpan? startTime, int seatCount, DateTime today, string? kind = null)
    {
        var verb = IsCancelled(kind) ? "cancelled" : "booked";
        var when = bookingDate.Date == today.Date ? "" : bookingDate.ToString("d MMM", CultureInfo.InvariantCulture);
        if (startTime is { } time)
        {
            var clock = DateTime.Today.Add(time).ToString("h:mm tt", CultureInfo.InvariantCulture);
            when = when.Length == 0 ? clock : when + ", " + clock;
        }
        var name = string.IsNullOrWhiteSpace(customerName) ? "Customer" : customerName.Trim();
        var what = Services(serviceNames, serviceCount);
        // Bookings made before service names were recorded keep the earlier, shorter wording.
        var text = what is null
            ? $"{name} {verb} {seatCount} seat(s)" + (when.Length == 0 ? "" : ", " + when)
            : $"{name} {verb} {what}" + (when.Length == 0 ? "" : ", " + when);
        if (what is not null && totalAmount is > 0)
            text += " · ₹" + totalAmount.Value.ToString("#,##0.##", CultureInfo.InvariantCulture);
        return text;
    }

    private static string? Services(string? serviceNames, int? serviceCount)
    {
        var names = (serviceNames ?? "").Split(", ", StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (names.Length == 0) return null;
        var count = Math.Max(serviceCount ?? names.Length, names.Length);
        return count <= 2 ? string.Join(" & ", names) : $"{names[0]} +{count - 1} more";
    }
}

public sealed class OwnerBookingNotificationStore(IConfiguration configuration)
{
    private SqlConnection Connection() => new(configuration.GetConnectionString("dbconnection")
        ?? throw new InvalidOperationException("The dbconnection connection string is required."));
    private static CommandDefinition Command(string procedure, object values, CancellationToken cancellationToken) =>
        new(procedure, values, commandType: CommandType.StoredProcedure, cancellationToken: cancellationToken);

    public async Task<OwnerBookingInbox> GetInboxAsync(Guid ownerId, Guid salonId, CancellationToken cancellationToken)
    {
        await using var connection = Connection();
        using var results = await connection.QueryMultipleAsync(Command("dbo.GetOwnerBookingNotifications",
            new { OwnerID = ownerId, SalonID = salonId }, cancellationToken));
        var items = (await results.ReadAsync<OwnerBookingNotification>()).ToList();
        return new(items, await results.ReadSingleAsync<int>());
    }
    public async Task RegisterAsync(Guid ownerId, string token, CancellationToken cancellationToken, string? voice = null)
    {
        Task Register(object values) => ExecuteAsync("dbo.RegisterOwnerPushDevice", values, cancellationToken);
        if (voice is null) { await Register(new { OwnerID = ownerId, Token = token }); return; }
        // Error 8144 or 8145: the database has not had the voice update yet. Alerts must still be registered.
        try { await Register(new { OwnerID = ownerId, Token = token, Voice = voice }); }
        catch (SqlException error) when (error.Number is 8144 or 8145) { await Register(new { OwnerID = ownerId, Token = token }); }
    }
    public Task UnregisterAsync(Guid ownerId, string token, CancellationToken cancellationToken) =>
        ExecuteAsync("dbo.UnregisterOwnerPushDevice", new { OwnerID = ownerId, Token = token }, cancellationToken);
    public Task ReadAsync(Guid ownerId, Guid salonId, long throughId, CancellationToken cancellationToken) =>
        ExecuteAsync("dbo.ReadOwnerBookingNotifications", new { OwnerID = ownerId, SalonID = salonId, ThroughID = throughId }, cancellationToken);
    public async Task<IReadOnlyList<OwnerBookingPushDelivery>> ClaimAsync(CancellationToken cancellationToken)
    {
        await using var connection = Connection();
        return (await connection.QueryAsync<OwnerBookingPushDelivery>(Command("dbo.ClaimOwnerBookingPush",
            new { LeaseID = Guid.NewGuid() }, cancellationToken))).ToList();
    }
    public Task FinishAsync(OwnerBookingPushDelivery delivery, bool success, bool invalidToken, string? error, CancellationToken cancellationToken) =>
        ExecuteAsync("dbo.FinishOwnerBookingPush", new {
            delivery.DeliveryID, delivery.LeaseID, Success = success, InvalidToken = invalidToken,
            Error = error is { Length: > 1000 } ? error[..1000] : error
        }, cancellationToken);
    private async Task ExecuteAsync(string procedure, object values, CancellationToken cancellationToken)
    {
        await using var connection = Connection();
        await connection.ExecuteAsync(Command(procedure, values, cancellationToken));
    }
}
