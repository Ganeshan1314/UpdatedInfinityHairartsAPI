# Sign-in rate limits

How often one visitor address can try. A refused request gets `429`, a `Retry-After` header and
`{ "message": "Too many attempts. Please wait a few minutes and try again." }`.

| Route | API | Limit |
|---|---|---|
| `POST api/Login/customerLoginButtomClick` and `api/Login/CheckUserLogin` (shared) | customer | 30 per 10 minutes |
| `POST api/Admin/login` (salon owner) | admin, and the older one in customer | 10 per 5 minutes |
| Super admin sign-in and password change | both / admin | 5 per minute |
| Owner sign-up | admin | 10 per 10 minutes |
| App error reports | both | 30 per minute |

Successful tries count too. The first two can be changed in the server's `appsettings.json`
(restart the site afterwards):

```json
"RateLimits": { "CustomerSignInPer10Minutes": 30, "OwnerSignInPer5Minutes": 10 }
```

## Visitor address behind Cloudflare

Both APIs read the visitor's address from `CF-Connecting-IP`, and only when the connection comes from a
Cloudflare address or from the server itself (the Cloudflare Tunnel program connects from the loopback
address, `127.0.0.1`, so that is trusted too; other machines on the network are not). The ranges are listed in `Services/RequestLimits.cs` of each API; compare them with
<https://www.cloudflare.com/ips/> from time to time.

**Check after publishing:** open `https://<customer api>/api/Login/health` (admin:
`https://<admin api>/api/health`) on your phone. `clientAddress`
must be your own public address (the one a "what is my IP" page shows), not a Cloudflare address, your
router's address or the same value for everyone. If it is not, everyone is being counted together:
raise the limits in the settings until it is fixed.

## What this does not do

- It slows guessing; it does not prove who owns a mobile number. Only OTP would.
- Counts are kept in memory, so they reset when the site restarts.
- `api/Login/CheckUserLogin` is not used by the current apps but still saves a customer record.

Checks: `dotnet run --project tests/RateLimitChecks` (no database needed).
