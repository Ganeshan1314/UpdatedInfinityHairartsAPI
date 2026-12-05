using System.ComponentModel.DataAnnotations;

namespace InfinityHairartsAPI.Modals;

public sealed class CustomerRefreshRequest
{
    [Required]
    [StringLength(100, MinimumLength = 20)]
    public string RefreshToken { get; set; } = string.Empty;
}
