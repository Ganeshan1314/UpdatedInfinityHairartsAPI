using System.Security.Cryptography;
using System.Text;
using Dapper;
using Microsoft.Data.SqlClient;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;

namespace InfinityHairartsAPI.Services;

public sealed record CustomerTokenPair(string AccessToken, int ExpiresInSeconds, string RefreshToken);

/// <summary>Who an access token belongs to, and the sign-in (refresh token row) it came from.</summary>
public sealed record CustomerTokenIdentity(Guid CustomerID, Guid TokenID);

/// <summary>
/// Customer JWT sign-in. A short-lived signed access token says who the customer is; a long-lived refresh token
/// gets a new one. Only the refresh token's hash is stored, and deleting its row ends that sign-in.
/// Off until Jwt:SigningKey is set (32 characters or more); needs Database/CustomerRefreshTokens.sql.
/// </summary>
public sealed class CustomerTokenService(IConfiguration configuration)
{
    public static readonly TimeSpan AccessLifetime = TimeSpan.FromMinutes(30);
    // Counted from the last use, so a customer who keeps using the app stays signed in.
    public const int RefreshDays = 90;
    private const int DevicesPerCustomer = 10;
    private const string Issuer = "salonexa-customer-api";
    private const string Audience = "salonexa-customer-app";

    // A deleted account must not keep working through a token issued earlier.
    private const string CustomerExists =
        "EXISTS (SELECT 1 FROM dbo.CustomerRegistration c WHERE c.CustomerID = {0} AND ISNULL(c.IsDeleted, 0) = 0)";

    public bool IsConfigured => Key() is not null;

    private SymmetricSecurityKey? Key()
    {
        var secret = configuration["Jwt:SigningKey"];
        return secret is { Length: >= 32 } ? new SymmetricSecurityKey(Encoding.UTF8.GetBytes(secret)) : null;
    }

    private SqlConnection Connection() => new(configuration.GetConnectionString("dbconnection")
        ?? throw new InvalidOperationException("The dbconnection connection string is not configured."));

    private static byte[] Hash(string refreshToken) => SHA256.HashData(Encoding.UTF8.GetBytes(refreshToken));

    /// <summary>Starts a new sign-in for one device. Null if the customer's account no longer exists.</summary>
    public async Task<CustomerTokenPair?> IssueAsync(Guid customer, CancellationToken cancellationToken)
    {
        var id = Guid.NewGuid();
        var refreshToken = Base64UrlEncoder.Encode(RandomNumberGenerator.GetBytes(32));
        await using var connection = Connection();
        var added = await connection.ExecuteScalarAsync<int>(new CommandDefinition($"""
            SET NOCOUNT ON;
            DELETE dbo.CustomerRefreshToken WHERE CustomerID = @customer AND ExpiresUtc <= SYSUTCDATETIME();
            DELETE dbo.CustomerRefreshToken WHERE TokenID IN (SELECT TokenID FROM dbo.CustomerRefreshToken
                WHERE CustomerID = @customer ORDER BY LastUsedUtc DESC OFFSET @keep ROWS);
            INSERT dbo.CustomerRefreshToken (TokenID, CustomerID, TokenHash, CreatedUtc, LastUsedUtc, ExpiresUtc)
            SELECT @id, @customer, @hash, SYSUTCDATETIME(), SYSUTCDATETIME(), DATEADD(day, @days, SYSUTCDATETIME())
            WHERE {string.Format(CustomerExists, "@customer")};
            SELECT @@ROWCOUNT;
            """, new { id, customer, hash = Hash(refreshToken), days = RefreshDays, keep = DevicesPerCustomer - 1 },
            cancellationToken: cancellationToken));
        return added == 1 ? Pair(new(customer, id), refreshToken) : null;
    }

    /// <summary>
    /// A new access token for a live refresh token. The refresh token stays the same: replacing it would sign a
    /// customer out whenever the reply was lost on a weak connection.
    /// </summary>
    public async Task<CustomerTokenPair?> RefreshAsync(string refreshToken, CancellationToken cancellationToken)
    {
        await using var connection = Connection();
        var identity = await connection.QuerySingleOrDefaultAsync<CustomerTokenIdentity>(new CommandDefinition($"""
            UPDATE t SET LastUsedUtc = SYSUTCDATETIME(), ExpiresUtc = DATEADD(day, @days, SYSUTCDATETIME())
            OUTPUT inserted.CustomerID, inserted.TokenID
            FROM dbo.CustomerRefreshToken t
            WHERE t.TokenHash = @hash AND t.ExpiresUtc > SYSUTCDATETIME() AND {string.Format(CustomerExists, "t.CustomerID")};
            """, new { hash = Hash(refreshToken), days = RefreshDays }, cancellationToken: cancellationToken));
        return identity is null ? null : Pair(identity, refreshToken);
    }

    public async Task<bool> IsLiveAsync(CustomerTokenIdentity identity, CancellationToken cancellationToken)
    {
        await using var connection = Connection();
        return await connection.ExecuteScalarAsync<int>(new CommandDefinition($"""
            SELECT COUNT(*) FROM dbo.CustomerRefreshToken t
            WHERE t.TokenID = @TokenID AND t.CustomerID = @CustomerID AND t.ExpiresUtc > SYSUTCDATETIME()
                AND {string.Format(CustomerExists, "t.CustomerID")};
            """, identity, cancellationToken: cancellationToken)) == 1;
    }

    public async Task RevokeAsync(string refreshToken, CancellationToken cancellationToken)
    {
        await using var connection = Connection();
        await connection.ExecuteAsync(new CommandDefinition("DELETE dbo.CustomerRefreshToken WHERE TokenHash = @hash",
            new { hash = Hash(refreshToken) }, cancellationToken: cancellationToken));
    }

    public async Task RevokeAsync(Guid tokenId, CancellationToken cancellationToken)
    {
        await using var connection = Connection();
        await connection.ExecuteAsync(new CommandDefinition("DELETE dbo.CustomerRefreshToken WHERE TokenID = @tokenId",
            new { tokenId }, cancellationToken: cancellationToken));
    }

    private CustomerTokenPair Pair(CustomerTokenIdentity identity, string refreshToken)
    {
        var now = DateTime.UtcNow;
        var accessToken = new JsonWebTokenHandler().CreateToken(new SecurityTokenDescriptor
        {
            Issuer = Issuer,
            Audience = Audience,
            IssuedAt = now,
            NotBefore = now,
            Expires = now + AccessLifetime,
            Claims = new Dictionary<string, object>
            {
                ["sub"] = identity.CustomerID.ToString(),
                ["sid"] = identity.TokenID.ToString()
            },
            SigningCredentials = new SigningCredentials(Key()!, SecurityAlgorithms.HmacSha256)
        });
        return new(accessToken, (int)AccessLifetime.TotalSeconds, refreshToken);
    }

    /// <summary>Checks the signature and expiry only; <see cref="IsLiveAsync"/> says whether the sign-in still exists.</summary>
    public async Task<CustomerTokenIdentity?> ReadAccessTokenAsync(string accessToken)
    {
        var key = Key();
        if (key is null) return null;
        var result = await new JsonWebTokenHandler().ValidateTokenAsync(accessToken, new TokenValidationParameters
        {
            ValidIssuer = Issuer,
            ValidAudience = Audience,
            IssuerSigningKey = key,
            ValidAlgorithms = [SecurityAlgorithms.HmacSha256],
            RequireExpirationTime = true,
            ClockSkew = TimeSpan.FromMinutes(1)
        });
        return result.IsValid
            && Guid.TryParse(result.ClaimsIdentity.FindFirst("sub")?.Value, out var customer) && customer != Guid.Empty
            && Guid.TryParse(result.ClaimsIdentity.FindFirst("sid")?.Value, out var id)
            ? new(customer, id) : null;
    }
}
