using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Options;

namespace InfinityHairartsAPI.Services;

public sealed class BookingReminderOptions
{
    public int MinutesBefore { get; set; } = 30;
    public int PollingIntervalSeconds { get; set; } = 60;
    public string TimeZoneId { get; set; } = "Asia/Kolkata";

    /// <summary>
    /// Off by default. When true, reminders are sent as data messages the customer app draws itself
    /// so no arrival time shows next to them. Customers on an app version without that support
    /// will not see reminders, so turn it on only after most customers have updated.
    /// </summary>
    public bool DrawReminderInApp { get; set; }
}

/// <summary>
/// Which countdown cards are due to be redrawn. The customer's phone cannot move the card's
/// progress bar by itself (many phones freeze background apps), so the server nudges it about once
/// a minute and once at the start time. Kept in memory: after a restart the countdown on the phone
/// still runs, only the bar stops moving for the reminders already sent.
/// </summary>
public sealed class ReminderRedraws
{
    // Just under a minute, so a worker that polls every 60 seconds never misses a turn by a few
    // milliseconds and waits for the next one.
    public static readonly TimeSpan Interval = TimeSpan.FromSeconds(50);
    private readonly List<(BookingReminderCandidate Reminder, DateTime DueLocal)> _waiting = new();

    public void Add(BookingReminderCandidate reminder, DateTime nowLocal)
    {
        var start = reminder.AppointmentStartLocal;
        if (nowLocal >= start) return;
        var next = nowLocal + Interval;
        _waiting.Add((reminder, next < start ? next : start));
    }

    /// <summary>The cards to redraw now. One taken at or after its start time is not scheduled again.</summary>
    public IReadOnlyList<BookingReminderCandidate> TakeDue(DateTime nowLocal)
    {
        var due = _waiting.Where(item => item.DueLocal <= nowLocal).Select(item => item.Reminder).ToList();
        _waiting.RemoveAll(item => item.DueLocal <= nowLocal);
        foreach (var reminder in due) Add(reminder, nowLocal);
        return due;
    }
}

public sealed class BookingReminderWorker : BackgroundService
{
    private readonly NotificationRepository _repository;
    private readonly FirebasePushNotificationSender _sender;
    private readonly BookingReminderOptions _options;
    private readonly ILogger<BookingReminderWorker> _logger;
    private readonly TimeZoneInfo _timeZone;
    private readonly ReminderRedraws _redraws = new();
    private bool _countdownSqlMissing;

    public BookingReminderWorker(
        NotificationRepository repository,
        FirebasePushNotificationSender sender,
        IOptions<BookingReminderOptions> options,
        ILogger<BookingReminderWorker> logger)
    {
        _repository = repository;
        _sender = sender;
        _options = options.Value;
        _logger = logger;
        _timeZone = ResolveTimeZone(_options.TimeZoneId);
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var pollingSeconds = Math.Max(15, _options.PollingIntervalSeconds);
        var minutesBefore = Math.Max(1, _options.MinutesBefore);

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                if (!_sender.IsConfigured)
                {
                    await Task.Delay(TimeSpan.FromSeconds(pollingSeconds), stoppingToken);
                    continue;
                }

                var nowUtc = DateTime.UtcNow;
                var nowLocal = TimeZoneInfo.ConvertTimeFromUtc(nowUtc, _timeZone);
                var dueReminders = await _repository.GetDueRemindersAsync(
                    nowLocal,
                    nowLocal.AddMinutes(minutesBefore),
                    nowUtc,
                    stoppingToken);

                foreach (var reminder in dueReminders)
                {
                    await ProcessReminderAsync(reminder, nowUtc, stoppingToken);
                }

                foreach (var reminder in _redraws.TakeDue(nowLocal))
                {
                    await RedrawReminderAsync(reminder, stoppingToken);
                }

                await EndCountdownsAsync(nowLocal, stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception exception)
            {
                _logger.LogError(exception, "The booking-reminder check failed.");
            }

            await Task.Delay(TimeSpan.FromSeconds(pollingSeconds), stoppingToken);
        }
    }

    private async Task ProcessReminderAsync(
        BookingReminderCandidate reminder,
        DateTime nowUtc,
        CancellationToken cancellationToken)
    {
        if (!await _repository.TryClaimReminderAsync(reminder, nowUtc, cancellationToken))
        {
            return;
        }

        try
        {
            var tokens = await _repository.GetActiveTokensAsync(reminder.CustomerID, cancellationToken);
            if (tokens.Count == 0)
            {
                await _repository.MarkFailedAsync(reminder, nowUtc, "No active device token.", cancellationToken);
                return;
            }

            var result = await _sender.SendBookingReminderAsync(
                reminder, tokens, cancellationToken, _options.DrawReminderInApp);
            await _repository.DeactivateTokensAsync(result.InvalidTokens, cancellationToken);

            if (result.SuccessCount > 0)
            {
                if (_options.DrawReminderInApp)
                {
                    _redraws.Add(reminder, TimeZoneInfo.ConvertTimeFromUtc(nowUtc, _timeZone));
                }
                await _repository.MarkSentAsync(reminder, nowUtc, cancellationToken);
                _logger.LogInformation(
                    "Sent booking reminder for {BookingId} to {DeviceCount} device(s).",
                    reminder.SeatBookingDetailsID,
                    result.SuccessCount);
                await StartCountdownAsync(reminder, nowUtc, cancellationToken);
                return;
            }

            var error = result.Errors.Count > 0
                ? string.Join(" | ", result.Errors)
                : "Firebase did not deliver the reminder to any active device.";
            await _repository.MarkFailedAsync(reminder, nowUtc, error, cancellationToken);
        }
        catch (Exception exception)
        {
            await _repository.MarkFailedAsync(reminder, nowUtc, exception.Message, cancellationToken);
            _logger.LogError(exception, "Could not send booking reminder for {BookingId}.", reminder.SeatBookingDetailsID);
        }
    }

    // The iPhone countdown is extra to the reminder, so nothing here may fail the reminder.
    private async Task StartCountdownAsync(
        BookingReminderCandidate reminder,
        DateTime nowUtc,
        CancellationToken cancellationToken)
    {
        try
        {
            var devices = await _repository.GetLiveActivityDevicesAsync(reminder.CustomerID, cancellationToken);
            if (devices.Count == 0) return;
            var local = DateTime.SpecifyKind(reminder.AppointmentStartLocal, DateTimeKind.Unspecified);
            var start = new DateTimeOffset(local, _timeZone.GetUtcOffset(local));
            var now = new DateTimeOffset(DateTime.SpecifyKind(nowUtc, DateTimeKind.Utc));
            var errors = await _sender.SendLiveActivitiesAsync(
                devices.Select(device => FirebasePushNotificationSender.ReminderActivityStartMessage(reminder, device, start, now)).ToList(),
                cancellationToken);
            if (errors.Count > 0)
            {
                _logger.LogWarning("Could not start the countdown for {BookingId}: {Errors}",
                    reminder.SeatBookingDetailsID, string.Join(" | ", errors));
            }
        }
        catch (Exception exception) when (!cancellationToken.IsCancellationRequested)
        {
            _logger.LogWarning(exception, "Could not start the countdown for {BookingId}.", reminder.SeatBookingDetailsID);
        }
    }

    private async Task EndCountdownsAsync(DateTime nowLocal, CancellationToken cancellationToken)
    {
        try
        {
            var ending = await _repository.GetLiveActivitiesToEndAsync(nowLocal, cancellationToken);
            if (ending.Count == 0) return;
            var now = DateTimeOffset.UtcNow;
            var errors = await _sender.SendLiveActivitiesAsync(
                ending.Select(activity => FirebasePushNotificationSender.ReminderActivityEndMessage(activity, now)).ToList(),
                cancellationToken);
            if (errors.Count > 0)
            {
                _logger.LogWarning("Could not end some countdowns: {Errors}", string.Join(" | ", errors));
            }

            // A refused one would be refused again, so each is tried once.
            foreach (var activity in ending)
            {
                await _repository.RemoveLiveActivityAsync(activity.SeatBookingDetailsID, activity.DeviceToken, cancellationToken);
            }
        }
        // 2812: ReminderLiveActivity.sql has not been run; say so once rather than every minute.
        catch (SqlException exception) when (exception.Number == 2812)
        {
            if (!_countdownSqlMissing)
            {
                _logger.LogWarning("The iPhone countdown is off until ReminderLiveActivity.sql is run.");
            }
            _countdownSqlMissing = true;
        }
        catch (Exception exception) when (!cancellationToken.IsCancellationRequested)
        {
            _logger.LogWarning(exception, "Could not end the countdowns that are due.");
        }
    }

    private async Task RedrawReminderAsync(BookingReminderCandidate reminder, CancellationToken cancellationToken)
    {
        try
        {
            var tokens = await _repository.GetActiveTokensAsync(reminder.CustomerID, cancellationToken);
            if (tokens.Count == 0) return;
            var result = await _sender.SendReminderRedrawAsync(reminder, tokens, cancellationToken);
            await _repository.DeactivateTokensAsync(result.InvalidTokens, cancellationToken);
        }
        catch (Exception exception) when (!cancellationToken.IsCancellationRequested)
        {
            // A missed redraw only leaves the bar where it was; the next one catches up.
            _logger.LogWarning(exception, "Could not redraw the reminder for {BookingId}.", reminder.SeatBookingDetailsID);
        }
    }

    private static TimeZoneInfo ResolveTimeZone(string configuredId)
    {
        foreach (var timeZoneId in new[] { configuredId, "Asia/Kolkata", "India Standard Time" }.Distinct())
        {
            try
            {
                return TimeZoneInfo.FindSystemTimeZoneById(timeZoneId);
            }
            catch (TimeZoneNotFoundException)
            {
            }
            catch (InvalidTimeZoneException)
            {
            }
        }

        throw new InvalidOperationException("The configured notification time zone is unavailable.");
    }
}
