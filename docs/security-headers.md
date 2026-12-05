# Security headers

Both APIs send these with every reply (`Services/SecurityHeaders.cs`):

| Header | Value | Purpose |
|---|---|---|
| `Strict-Transport-Security` | `max-age=2592000` (30 days) | Browsers use only HTTPS for this address. Subdomains are not included. |
| `X-Content-Type-Options` | `nosniff` | Browsers do not guess the file type. |
| `X-Frame-Options` | `DENY` | Other sites cannot show a reply inside their page. |
| `Referrer-Policy` | `no-referrer` | The address is not passed on to other sites. |

`web.config` in each API removes IIS's `X-Powered-By` header. Publishing adds the ASP.NET Core settings to
that file, so a hand-edited `web.config` on the server is replaced, as it was before.

Browsers remember the HTTPS rule, so keep the certificate valid. Lengthen the time once this has worked
for a while.

**Check after publishing:** `curl -sI https://<api>/api/Login/health` (admin: `/api/Admin/session`) should
show the four headers and no `x-powered-by`.

## Swagger

`/swagger` is off on a published API. It is on when the API runs in Development (the Visual Studio
profiles), or when the server's `appsettings.json` has this (restart the site afterwards):

```json
"Swagger": { "Enabled": true }
```

**Check after publishing:** `/swagger/index.html` should give `404`. If it still opens, the server is
running in Development mode or has the setting above.

Checks: `dotnet run --project tests/SecurityHeaderChecks` (no database needed).
