// Checks the iPhone reminder countdown: the message Firebase receives and the SQL behind it.
// Uses LocalDB only, in a database it creates and drops.
using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;
using Dapper;
using FirebaseAdmin;
using FirebaseAdmin.Messaging;
using Google.Apis.Auth.OAuth2;
using Google.Apis.Http;
using InfinityHairartsAPI.Controllers;
using InfinityHairartsAPI.Modals;
using InfinityHairartsAPI.Services;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Data.SqlClient;

var checks = 0;
void Check(bool value, string label) { if (!value) throw new Exception("FAIL: " + label); checks++; Console.WriteLine("PASS: " + label); }

var root = Directory.GetCurrentDirectory();
while (!File.Exists(Path.Combine(root, "InfinityHairartsAPI.sln"))) root = Directory.GetParent(root)?.FullName ?? throw new Exception("Run from the API repository.");

// What goes to Firebase, captured instead of sent.
var capture = new Capture();
var messaging = FirebaseMessaging.GetMessaging(FirebaseApp.Create(new AppOptions
{
    Credential = GoogleCredential.FromAccessToken("test"), ProjectId = "test", HttpClientFactory = capture
}));
var reminder = new BookingReminderCandidate
{
    SeatBookingDetailsID = Guid.NewGuid(), CustomerID = Guid.NewGuid(), SalonName = "Test Salon",
    AppointmentStartLocal = new DateTime(2026, 12, 30, 15, 30, 0)
};
var start = new DateTimeOffset(2026, 12, 30, 15, 30, 0, TimeSpan.FromMinutes(330));
var now = start.AddMinutes(-30);
await messaging.SendAsync(FirebasePushNotificationSender.ReminderActivityStartMessage(
    reminder, new LiveActivityDevice { DeviceToken = "fcm-token", StartToken = "start-token" }, start, now));
var message = JsonDocument.Parse(capture.Bodies[^1]).RootElement.GetProperty("message");
var apns = message.GetProperty("apns");
var aps = apns.GetProperty("payload").GetProperty("aps");
Check(message.GetProperty("token").GetString() == "fcm-token", "start: sent to the phone's Firebase token");
Check(apns.GetProperty("live_activity_token").GetString() == "start-token", "start: carries the start token");
Check(apns.GetProperty("headers").GetProperty("apns-priority").GetString() == "10", "start: high priority");
Check(aps.GetProperty("event").GetString() == "start", "start: event");
Check(aps.GetProperty("attributes-type").GetString() == "ReminderActivityAttributes", "start: attributes type");
Check(aps.GetProperty("attributes").GetProperty("bookingId").GetString() == reminder.SeatBookingDetailsID.ToString("D"), "start: booking id");
Check(aps.GetProperty("attributes").GetProperty("salonName").GetString() == "Test Salon", "start: salon name");
Check(aps.GetProperty("attributes").GetProperty("remindedAt").GetInt64() == now.ToUnixTimeSeconds(), "start: reminder time");
Check(aps.GetProperty("content-state").GetProperty("startsAt").GetInt64() == start.ToUnixTimeSeconds(), "start: appointment time");
Check(aps.GetProperty("stale-date").GetInt64() == start.ToUnixTimeSeconds(), "start: goes stale at the appointment");
Check(aps.GetProperty("alert").GetProperty("title").GetString() == "Appointment reminder"
    && !aps.TryGetProperty("sound", out _), "start: has the required alert and no second sound");

await messaging.SendAsync(FirebasePushNotificationSender.ReminderActivityEndMessage(
    new LiveActivityToEnd { DeviceToken = "fcm-token", ActivityToken = "update-token" }, start));
apns = JsonDocument.Parse(capture.Bodies[^1]).RootElement.GetProperty("message").GetProperty("apns");
aps = apns.GetProperty("payload").GetProperty("aps");
Check(apns.GetProperty("live_activity_token").GetString() == "update-token", "end: carries that countdown's token");
Check(aps.GetProperty("event").GetString() == "end" && aps.GetProperty("dismissal-date").GetInt64() == start.ToUnixTimeSeconds()
    && !aps.TryGetProperty("alert", out _), "end: silent, and removes the card at once");

// The SQL.
// Pass a local server name to run on another engine, for example "localhost" for SQL Server 2016.
var server = args.FirstOrDefault() ?? "(localdb)\\MSSQLLocalDB";
if (!new[] { ".", "localhost", "(localdb)\\MSSQLLocalDB" }.Contains(server, StringComparer.OrdinalIgnoreCase))
    throw new Exception("These checks only use a local SQL Server.");
var settings = new SqlConnectionStringBuilder($"Server={server};Integrated Security=true;Encrypt=False") { InitialCatalog = "master" };
await using var master = new SqlConnection(settings.ConnectionString);
await master.OpenAsync();
Console.WriteLine("SQL Server " + await master.ExecuteScalarAsync<string>("SELECT CAST(SERVERPROPERTY('ProductVersion') AS nvarchar(30))"));
var database = "SalonexaLiveActivity_" + Guid.NewGuid().ToString("N");
await master.ExecuteAsync($"CREATE DATABASE [{database}]");
settings.InitialCatalog = database;
try
{
    await using var db = new SqlConnection(settings.ConnectionString);
    await db.OpenAsync();
    await db.ExecuteAsync("""
        CREATE TABLE dbo.SeatBookingDetails(SeatBookingDetailsID uniqueidentifier PRIMARY KEY, CustomerID uniqueidentifier,
            BookingDate date, SeatCount int, BookingStatusMasterID int);
        CREATE TABLE dbo.TimeAllocation(TimeAllocationID uniqueidentifier PRIMARY KEY, FullTiming time, IsDeleted bit);
        CREATE TABLE dbo.CustomerTimeSelection(SeatBookingDetailsID uniqueidentifier, TimeAllocationID uniqueidentifier);
        """);
    async Task Run(string file)
    {
        var sql = await File.ReadAllTextAsync(Path.Combine(root, "InfinityHairartsAPI", "Database", file));
        // The older script is only set-up here, and SQL Server 2016 RTM does not know CREATE OR ALTER.
        if (file == "PushNotificationSchema.sql") sql = sql.Replace("CREATE OR ALTER PROCEDURE", "CREATE PROCEDURE");
        else Check(!sql.Contains("\nCREATE OR ALTER"), file + " avoids syntax the server does not have");
        foreach (var batch in Regex.Split(sql, @"^\s*GO\s*$", RegexOptions.Multiline | RegexOptions.IgnoreCase))
            if (!string.IsNullOrWhiteSpace(batch)) await db.ExecuteAsync(batch);
    }
    await Run("PushNotificationSchema.sql");
    await Run("ReminderLiveActivity.sql");
    await Run("ReminderLiveActivity.sql");
    Check(true, "the SQL file runs twice");

    var repository = new NotificationRepository(new ConfigurationBuilder()
        .AddInMemoryCollection(new Dictionary<string, string?> { ["ConnectionStrings:dbconnection"] = settings.ConnectionString }).Build());
    var controller = new LiveActivityController(repository);
    var customer = Guid.NewGuid(); var stranger = Guid.NewGuid(); var booking = Guid.NewGuid(); var none = CancellationToken.None;
    var due = new DateTime(2026, 12, 30, 15, 30, 0);
    await db.ExecuteAsync("INSERT dbo.SeatBookingDetails VALUES(@booking,@customer,'20261230',1,2)", new { booking, customer });
    await repository.RegisterDeviceAsync(customer, "old-fcm-token", "ios", none);
    await repository.SetLiveActivityStartTokenAsync(customer, "old-fcm-token", "start-token-1", none);
    await repository.RegisterDeviceAsync(customer, "new-fcm-token", "ios", none);
    await repository.SetLiveActivityStartTokenAsync(customer, "new-fcm-token", "start-token-1", none);
    await repository.RegisterDeviceAsync(customer, "android-token", "android", none);
    var devices = await repository.GetLiveActivityDevicesAsync(customer, none);
    Check(devices.Count == 1 && devices[0].DeviceToken == "new-fcm-token", "one start token names one phone, and Android has none");
    await repository.RegisterDeviceAsync(stranger, "other-fcm-token", "ios", none);
    await repository.SetLiveActivityStartTokenAsync(stranger, "other-fcm-token", "start-token-2", none);

    Task<IActionResult> Upload(string startToken, string activityToken) => controller.SaveUpdateToken(
        new LiveActivityTokenRequest { StartToken = startToken, BookingId = booking, ActivityToken = activityToken }, none);
    Check(await Upload("start-token-1", "update-token-1") is NotFoundResult, "nothing is stored for a booking with no reminder");
    await db.ExecuteAsync("INSERT dbo.BookingReminderLog(SeatBookingDetailsID,AppointmentStartLocal,Status) VALUES(@booking,@due,'Sent')", new { booking, due });
    Check(await Upload("start-token-2", "stolen-token") is NotFoundResult, "another customer's phone cannot claim the booking");
    Check(await Upload("unknown-start-token", "stolen-token") is NotFoundResult, "an unknown start token is refused");
    Check(await Upload("start-token-1", "update-token-1") is OkObjectResult, "the booking's own phone is accepted");
    Check(await Upload("start-token-1", "update-token-2") is OkObjectResult, "a changed token replaces the old one");

    Check((await repository.GetLiveActivitiesToEndAsync(due.AddMinutes(-1), none)).Count == 0, "kept until the appointment");
    var ending = await repository.GetLiveActivitiesToEndAsync(due, none);
    Check(ending.Count == 1 && ending[0].ActivityToken == "update-token-2", "due at the appointment time");
    await db.ExecuteAsync("UPDATE dbo.SeatBookingDetails SET BookingStatusMasterID = 1");
    Check((await repository.GetLiveActivitiesToEndAsync(due.AddMinutes(-20), none)).Count == 1, "due at once when the booking is cancelled");
    await repository.RemoveLiveActivityAsync(booking, "new-fcm-token", none);
    Check((await repository.GetLiveActivitiesToEndAsync(due, none)).Count == 0, "removed once ended");
    await repository.SetLiveActivityStartTokenAsync(customer, "new-fcm-token", null, none);
    Check((await repository.GetLiveActivityDevicesAsync(customer, none)).Count == 0, "switched off on the phone clears the token");
}
finally
{
    SqlConnection.ClearAllPools();
    await master.ExecuteAsync($"ALTER DATABASE [{database}] SET SINGLE_USER WITH ROLLBACK IMMEDIATE; DROP DATABASE [{database}]");
}
Console.WriteLine($"{checks} checks passed.");

sealed class Capture : Google.Apis.Http.HttpClientFactory
{
    public List<string> Bodies { get; } = new();

    protected override HttpMessageHandler CreateHandler(CreateHttpClientArgs args) => new Handler(Bodies);

    private sealed class Handler(List<string> bodies) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            // Firebase's client compresses nothing here, so the body reads as sent.
            bodies.Add(await request.Content!.ReadAsStringAsync(cancellationToken));
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("{\"name\":\"projects/test/messages/1\"}", System.Text.Encoding.UTF8, "application/json")
            };
        }
    }
}
