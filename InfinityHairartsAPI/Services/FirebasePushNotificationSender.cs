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
            ReminderTitle,
            ReminderMessage(reminder),
            ReminderData(reminder, "booking-reminder"),
            ReminderTag(reminder),
            cancellationToken,
            dataOnly: drawInApp);
    }

    /// <summary>
    /// Silently redraws a countdown card that is already on the phone. It has its own type so that an
    /// app without the card ignores it instead of showing and sounding the reminder again.
    /// </summary>
    public Task<PushSendResult> SendReminderRedrawAsync(
        BookingReminderCandidate reminder,
        IReadOnlyList<string> tokens,
        CancellationToken cancellationToken) =>
        SendAsync(
            tokens,
            ReminderTitle,
            ReminderMessage(reminder),
            ReminderData(reminder, "booking-reminder-update"),
            ReminderTag(reminder),
            cancellationToken,
            dataOnly: true,
            redrawLifetime: ReminderRedraws.Interval);

    private const string ReminderTitle = "Appointment reminder";

    /// <summary>
    /// Starts the countdown card on an iPhone (iOS 17.2 and later). The names and fields match
    /// ReminderActivityAttributes in the customer app. It has no sound: the reminder itself sounds.
    /// </summary>
    public static Message ReminderActivityStartMessage(
        BookingReminderCandidate reminder,
        LiveActivityDevice device,
        DateTimeOffset appointmentStart,
        DateTimeOffset now) =>
        ActivityMessage(
            device.DeviceToken,
            device.StartToken,
            appointmentStart,
            new Dictionary<string, object>
            {
                ["timestamp"] = now.ToUnixTimeSeconds(),
                ["event"] = "start",
                ["content-state"] = new Dictionary<string, object> { ["startsAt"] = appointmentStart.ToUnixTimeSeconds() },
                ["attributes-type"] = "ReminderActivityAttributes",
                ["attributes"] = new Dictionary<string, object>
                {
                    ["bookingId"] = reminder.SeatBookingDetailsID.ToString("D"),
                    ["salonName"] = reminder.SalonName?.Trim() ?? "",
                    ["remindedAt"] = now.ToUnixTimeSeconds()
                },
                ["stale-date"] = appointmentStart.ToUnixTimeSeconds()
            },
            new ApsAlert { Title = ReminderTitle, Body = ReminderMessage(reminder) });

    /// <summary>Takes a countdown card away at once.</summary>
    public static Message ReminderActivityEndMessage(LiveActivityToEnd activity, DateTimeOffset now) =>
        ActivityMessage(
            activity.DeviceToken,
            activity.ActivityToken,
            now.AddHours(1),
            new Dictionary<string, object>
            {
                ["timestamp"] = now.ToUnixTimeSeconds(),
                ["event"] = "end",
                ["content-state"] = new Dictionary<string, object> { ["startsAt"] = now.ToUnixTimeSeconds() },
                ["dismissal-date"] = now.ToUnixTimeSeconds()
            },
            alert: null);

    private static Message ActivityMessage(
        string deviceToken,
        string activityToken,
        DateTimeOffset expires,
        Dictionary<string, object> aps,
        ApsAlert? alert) =>
        new()
        {
            Token = deviceToken,
            Apns = new ApnsConfig
            {
                LiveActivityToken = activityToken,
                Headers = new Dictionary<string, string>
                {
                    ["apns-priority"] = "10",
                    ["apns-expiration"] = expires.ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture)
                },
                Aps = new Aps { Alert = alert, CustomData = aps }
            }
        };

    /// <summary>
    /// Returns one error for each message Firebase refused. A refusal is about the countdown, so it
    /// never switches off the phone's ordinary notification token.
    /// </summary>
    public async Task<IReadOnlyList<string>> SendLiveActivitiesAsync(
        IReadOnlyList<Message> messages,
        CancellationToken cancellationToken)
    {
        if (_messaging is null)
        {
            throw new InvalidOperationException("Firebase messaging is not configured on the API server.");
        }

        var response = await _messaging.SendEachAsync(messages, cancellationToken);
        return response.Responses
            .Where(item => !item.IsSuccess)
            .Select(item => item.Exception?.Message ?? "Firebase rejected a countdown.")
            .ToList();
    }

    private static string ReminderTag(BookingReminderCandidate reminder) => $"booking-{reminder.SeatBookingDetailsID:D}";

    private static Dictionary<string, string> ReminderData(BookingReminderCandidate reminder, string type) => new()
    {
        ["type"] = type,
        ["route"] = "mybooking",
        ["bookingId"] = reminder.SeatBookingDetailsID.ToString("D"),
        ["appointmentStart"] = reminder.AppointmentStartLocal.ToString("yyyy-MM-ddTHH:mm:ss", CultureInfo.InvariantCulture)
    };

    // The owner's alert sounds ship inside the admin app (res/raw on Android, the app bundle on iPhone).
    // Admin apps without them fall back to their default notification sound.
    public Task<PushSendResult> SendOwnerBookingAsync(OwnerBookingPushDelivery delivery, CancellationToken cancellationToken)
    {
        var body = OwnerBookingText.Body(delivery.CustomerName, delivery.ServiceNames, delivery.ServiceCount, delivery.TotalAmount,
            delivery.BookingDate, delivery.StartTime, delivery.SeatCount, DateTime.Today, delivery.Kind);
        var (channel, sound) = OwnerBookingText.Alert(delivery.Kind, delivery.Voice);
        return SendAsync([delivery.DeviceToken], OwnerBookingText.TitleFor(delivery.Kind), body,
            new Dictionary<string, string> {
                ["type"] = OwnerBookingText.IsCancelled(delivery.Kind) ? "owner-booking-cancelled" : "owner-new-booking", ["route"] = "dashboard",
                ["salonId"] = delivery.SalonMasterID.ToString("D"),
                ["bookingId"] = delivery.SeatBookingDetailsID.ToString("D"),
                ["bookingDate"] = delivery.BookingDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                ["notificationId"] = delivery.NotificationID.ToString(CultureInfo.InvariantCulture)
            }, $"owner-booking-{delivery.NotificationID}", cancellationToken,
            channel, sound: sound);
    }

    private async Task<PushSendResult> SendAsync(
        IReadOnlyList<string> tokens,
        string title,
        string body,
        Dictionary<string, string> data,
        string tag,
        CancellationToken cancellationToken,
        string channelId = "booking_reminders",
        bool dataOnly = false,
        string? sound = null,
        TimeSpan? redrawLifetime = null)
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
                    // A redraw that arrives late is useless, and a newer one replaces it.
                    Android = new AndroidConfig
                    {
                        Priority = Priority.High,
                        TimeToLive = redrawLifetime,
                        CollapseKey = redrawLifetime is null ? null : tag
                    },
                    // iPhone shows no card, so a redraw carries no Apple alert.
                    Apns = redrawLifetime is not null ? null : new ApnsConfig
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
                            DefaultSound = sound is null,
                            Sound = sound,
                            Tag = tag
                        }
                    },
                    // iPhone plays a sound only when the alert names one.
                    Apns = sound is null ? null : new ApnsConfig { Aps = new Aps { Sound = sound + ".wav" } }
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
