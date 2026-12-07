using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Threading.RateLimiting;
using Microsoft.AspNetCore.HttpOverrides;
using IPNetwork = Microsoft.AspNetCore.HttpOverrides.IPNetwork;

namespace InfinityHairartsAPI.Services;

/// <summary>Limits how often one visitor can try to sign in. See docs/rate-limits.md.</summary>
public static class RequestLimits
{
    public const string CustomerSignIn = "customer-sign-in";
    public const string OwnerSignIn = "owner-sign-in";

    // https://www.cloudflare.com/ips/ (checked 2026-12-05)
    private static readonly string[] CloudflareRanges =
    [
        "173.245.48.0/20", "103.21.244.0/22", "103.22.200.0/22", "103.31.4.0/22", "141.101.64.0/18",
        "108.162.192.0/18", "190.93.240.0/20", "188.114.96.0/20", "197.234.240.0/22", "198.41.128.0/17",
        "162.158.0.0/15", "104.16.0.0/13", "104.24.0.0/14", "172.64.0.0/13", "131.0.72.0/22",
        "2400:cb00::/32", "2606:4700::/32", "2803:f800::/32", "2405:b500::/32", "2405:8100::/32",
        "2a06:98c0::/29", "2c0f:f248::/32"
    ];

    public static IServiceCollection AddSignInRateLimits(this IServiceCollection services) =>
        services.AddRateLimiter(options =>
        {
            options.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
            // Used by every limit in this API, so a refused request always says why.
            options.OnRejected = async (rejected, token) =>
            {
                var response = rejected.HttpContext.Response;
                if (rejected.Lease.TryGetMetadata(MetadataName.RetryAfter, out var wait))
                    response.Headers.RetryAfter = ((int)Math.Ceiling(wait.TotalSeconds)).ToString(CultureInfo.InvariantCulture);
                await response.WriteAsJsonAsync(new { message = "Too many attempts. Please wait a few minutes and try again." }, token);
            };
            // Mobile networks put many people behind one address, so these are not very tight.
            options.AddPolicy(CustomerSignIn, context => PerVisitor(context, "RateLimits:CustomerSignInPer10Minutes", 30, 10));
            options.AddPolicy(OwnerSignIn, context => PerVisitor(context, "RateLimits:OwnerSignInPer5Minutes", 10, 5));
        });

    /// <summary>
    /// Behind Cloudflare every request arrives from a Cloudflare address, which would count different people
    /// together. Cloudflare sends the visitor's address in CF-Connecting-IP; it is believed only when the
    /// request really comes from Cloudflare, or from this machine itself (the Cloudflare Tunnel program
    /// runs here and passes the header on from the loopback address), so nobody else can invent an address.
    /// </summary>
    public static IApplicationBuilder UseCloudflareVisitorAddress(this IApplicationBuilder app)
    {
        var options = new ForwardedHeadersOptions
        {
            ForwardedHeaders = ForwardedHeaders.XForwardedFor,
            ForwardedForHeaderName = "CF-Connecting-IP",
            ForwardLimit = 1
        };
        options.KnownNetworks.Clear();
        options.KnownProxies.Clear();
        foreach (var range in CloudflareRanges)
        {
            var parts = range.Split('/');
            options.KnownNetworks.Add(new IPNetwork(IPAddress.Parse(parts[0]), int.Parse(parts[1], CultureInfo.InvariantCulture)));
        }
        // Cloudflare Tunnel connects from this machine, so the peer is the loopback address, not a Cloudflare one.
        options.KnownProxies.Add(IPAddress.Loopback);
        options.KnownProxies.Add(IPAddress.IPv6Loopback);
        return app.UseForwardedHeaders(options);
    }

    private static RateLimitPartition<string> PerVisitor(HttpContext context, string setting, int fallback, int minutes)
    {
        var configured = context.RequestServices.GetRequiredService<IConfiguration>().GetValue<int?>(setting);
        return RateLimitPartition.GetFixedWindowLimiter(VisitorKey(context.Connection.RemoteIpAddress), _ =>
            new FixedWindowRateLimiterOptions
            {
                PermitLimit = configured is > 0 ? configured.Value : fallback,
                Window = TimeSpan.FromMinutes(minutes),
                QueueLimit = 0
            });
    }

    // One IPv6 connection owns a whole /64 and can change address at will, so it is counted as one visitor.
    private static string VisitorKey(IPAddress? address)
    {
        if (address is null) return "unknown";
        if (address.IsIPv4MappedToIPv6) return address.MapToIPv4().ToString();
        return address.AddressFamily == AddressFamily.InterNetworkV6
            ? Convert.ToHexString(address.GetAddressBytes(), 0, 8)
            : address.ToString();
    }
}
