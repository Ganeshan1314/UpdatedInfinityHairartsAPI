using System.Globalization;
using FirebaseAdmin;
using FirebaseAdmin.Messaging;
using Google.Apis.Auth.OAuth2;

namespace InfinityHairartsAPI.Services;

public sealed record PushSendResult(
    int SuccessCount,
    IReadOnlyCollection<string> InvalidTokens,
    IReadOnlyCollection<string> Errors);

public sealed class FirebasePushNotificationSender : IOwnerBookingPushSender
{
    private readonly FirebaseMessaging? _messaging;

    public bool IsConfigured => _messaging is not null;
    private readonly ILogger<FirebasePushNotificationSender> _logger;

    public FirebasePushNotificationSender(
        IConfiguration configuration,
        IWebHostEnvironment environment,
        ILogger<FirebasePushNotificationSender> logger)
    {
        _logger = logger;
        var projectId = configuration["Fcm:ProjectId"]?.Trim();
        var configuredPath = configuration["Fcm:ServiceAccountJson"]?.Trim();

        if (string.IsNullOrWhiteSpace(projectId) || string.IsNullOrWhiteSpace(configuredPath))
        {
            _logger.LogWarning("Firebase notifications are disabled because Fcm configuration is incomplete.");
            return;
        }

        var credentialPath = Path.IsPathRooted(configuredPath)
            ? configuredPath
            : Path.Combine(environment.ContentRootPath, configuredPath);

        if (!File.Exists(credentialPath))
        {
            _logger.LogWarning("Firebase notifications are disabled because the service-account file was not found.");
            return;
        }

        try
        {
            var firebaseApp = FirebaseApp.Create(
                new AppOptions
                {
                    Credential = CredentialFactory
                        .FromFile<ServiceAccountCredential>(credentialPath)
                        .ToGoogleCredential(),
                    ProjectId = projectId
                },
                "InfinityHairArtsBookingReminders");
            _messaging = FirebaseMessaging.GetMessaging(firebaseApp);
        }
        catch (Exception exception)
        {
            _logger.LogError(exception, "Firebase notifications are disabled because Firebase initialization failed.");
        }
    }

    /// <param name="drawInApp">
    /// When true the reminder is sent as a data message that the customer app draws itself, which
    /// lets it leave out the arrival time Android prints next to a system-drawn notification.
    /// Only turn this on once most customers have the app version that can draw it.
    /// </param>
    /// <summary>The reminder text, naming the salon the booking is at (and no salon when it is not known).</summary>
    public static string ReminderMessage(BookingReminderCandidate reminder)
    {
        var appointmentTime = reminder.AppointmentStartLocal.ToString("hh:mm tt", CultureInfo.InvariantCulture);
        var salon = reminder.SalonName?.Trim();
        return string.IsNullOrEmpty(salon)
            ? $"Your booking starts at {appointmentTime}."
            : $"Your booking at {salon} starts at {appointmentTime}.";
    }

    public async Task<PushSendResult> SendBookingReminderAsync(
        BookingReminderCandidate reminder,
        IReadOnlyList<string> tokens,
        CancellationToken cancellationToken,
        bool drawInApp = false)
    {
        return await SendAsync(
            tokens,
            "Appointment reminder",
            ReminderMessage(reminder),
            new Dictionary<string, string>
            {
                ["type"] = "booking-reminder",
                ["route"] = "mybooking",
                ["bookingId"] = reminder.SeatBookingDetailsID.ToString("D"),
                ["appointmentStart"] = reminder.AppointmentStartLocal.ToString("yyyy-MM-ddTHH:mm:ss", CultureInfo.InvariantCulture)
            },
            $"booking-{reminder.SeatBookingDetailsID:D}",
            cancellationToken,
            dataOnly: drawInApp);
    }

    public Task<PushSendResult> SendOwnerBookingAsync(OwnerBookingPushDelivery delivery, CancellationToken cancellationToken)
    {
        var when = delivery.BookingDate.ToString("d MMM yyyy", CultureInfo.InvariantCulture);
        if (delivery.StartTime is { } time) when += " at " + DateTime.Today.Add(time).ToString("h:mm tt", CultureInfo.InvariantCulture);
        return SendAsync([delivery.DeviceToken], "New appointment booked", $"{delivery.CustomerName} booked {delivery.SeatCount} seat(s) for {when}.",
            new Dictionary<string, string> {
                ["type"] = "owner-new-booking", ["route"] = "dashboard",
                ["salonId"] = delivery.SalonMasterID.ToString("D"),
                ["bookingId"] = delivery.SeatBookingDetailsID.ToString("D"),
                ["bookingDate"] = delivery.BookingDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                ["notificationId"] = delivery.NotificationID.ToString(CultureInfo.InvariantCulture)
            }, $"owner-booking-{delivery.NotificationID}", cancellationToken, "owner_bookings");
    }

    private async Task<PushSendResult> SendAsync(
        IReadOnlyList<string> tokens,
        string title,
        string body,
        Dictionary<string, string> data,
        string tag,
        CancellationToken cancellationToken,
        string channelId = "booking_reminders",
        bool dataOnly = false)
    {
        if (_messaging is null)
        {
            throw new InvalidOperationException("Firebase messaging is not configured on the API server.");
        }

        var successCount = 0;
        var invalidTokens = new List<string>();
        var errors = new List<string>();

        foreach (var tokenBatch in tokens.Chunk(500))
        {
            var batch = tokenBatch.ToArray();
            var message = dataOnly
                // Android: no notification block, so the app draws it (without the arrival time).
                // iPhone: an Apple alert in the same message, since iOS cannot draw a data message.
                ? new MulticastMessage
                {
                    Tokens = batch,
                    Data = new Dictionary<string, string>(data) { ["title"] = title, ["body"] = body, ["tag"] = tag },
                    Android = new AndroidConfig { Priority = Priority.High },
                    Apns = new ApnsConfig
                    {
                        Aps = new Aps
                        {
                            Alert = new ApsAlert { Title = title, Body = body },
                            Sound = "default"
                        }
                    }
                }
                : new MulticastMessage
                {
                    Tokens = batch,
                    Notification = new Notification
                    {
                        Title = title,
                        Body = body
                    },
                    Data = data,
                    Android = new AndroidConfig
                    {
                        Priority = Priority.High,
                        Notification = new AndroidNotification
                        {
                            ChannelId = channelId,
                            DefaultSound = true,
                            Tag = tag
                        }
                    }
                };
            var response = await _messaging.SendEachForMulticastAsync(message, cancellationToken);

            successCount += response.SuccessCount;
            for (var index = 0; index < response.Responses.Count; index++)
            {
                var sendResponse = response.Responses[index];
                if (sendResponse.IsSuccess)
                {
                    continue;
                }

                if (sendResponse.Exception is FirebaseMessagingException firebaseException &&
                    firebaseException.MessagingErrorCode is MessagingErrorCode.Unregistered or MessagingErrorCode.InvalidArgument)
                {
                    invalidTokens.Add(batch[index]);
                }

                errors.Add(sendResponse.Exception?.Message ?? "Firebase rejected a reminder notification.");
            }
        }

        return new PushSendResult(successCount, invalidTokens, errors);
    }
}
