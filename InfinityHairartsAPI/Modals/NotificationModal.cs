using System.ComponentModel.DataAnnotations;

namespace InfinityHairartsAPI.Modals;

public sealed class RegisterDeviceRequest
{
    [Required]
    [StringLength(512, MinimumLength = 10)]
    public string Token { get; set; } = string.Empty;

    [StringLength(20)]
    public string Platform { get; set; } = "android";

    /// <summary>Salon owners only: the booking alert voice chosen on this phone.</summary>
    public string? Voice { get; set; }

    /// <summary>
    /// Customer iPhones only: lets the server start the reminder countdown. Left out, the stored value
    /// stays; empty clears it (countdowns are switched off on the phone).
    /// </summary>
    [StringLength(512)]
    public string? LiveActivityToken { get; set; }
}

/// <summary>Sent by the iPhone app for a countdown that has started, so the server can end it.</summary>
public sealed class LiveActivityTokenRequest
{
    [Required]
    [StringLength(512, MinimumLength = 10)]
    public string StartToken { get; set; } = string.Empty;

    [NonEmptyGuid]
    public Guid BookingId { get; set; }

    [Required]
    [StringLength(512, MinimumLength = 10)]
    public string ActivityToken { get; set; } = string.Empty;
}
