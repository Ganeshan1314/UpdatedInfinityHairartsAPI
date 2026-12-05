# Monitoring

| API | Health address |
|---|---|
| Customer | `https://<customer api>/api/Login/health` |
| Admin | `https://<admin api>/api/health` |

Both answer `GET` and `HEAD` with `200` while the API is running. `uptimeSeconds` starts again from zero and
`instance` changes when the site restarts. `clientAddress` is the caller's own address (see `rate-limits.md`).

Point an uptime service at both addresses and have it email you when they stop answering.

**This shows only that the API process answers.** It does not test the database, sign-in or push alerts.

Logs are daily files in each API's `Logs` folder (settings: `FileLogging`).

Checks: `dotnet run --project tests/HealthChecks` (no database needed).
