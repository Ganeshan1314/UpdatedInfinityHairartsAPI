# Customer JWT sign-in (stage 1: customer API)

Added alongside the cookie session. Installed apps do not use it and behave as before.
It stays **off** until a signing key is set.

## Server setup (staging first, then live)

1. Back up the database, then run `InfinityHairartsAPI/Database/CustomerRefreshTokens.sql`.
   The API's database login must be able to read and write `dbo.CustomerRefreshToken`.
2. Make a key in PowerShell. Use a different one for staging and live, and never commit it:

   ```powershell
   $b = New-Object byte[] 48; [Security.Cryptography.RandomNumberGenerator]::Create().GetBytes($b); [Convert]::ToBase64String($b)
   ```

3. Add it to the server's `appsettings.json` (publishing does not copy this file):

   ```json
   "Jwt": { "SigningKey": "<the key>" }
   ```

4. Publish the customer API and restart the site.

Changing the key invalidates every access token; apps get new ones with their refresh token.

## What the app does (stage 2)

All `POST` requests keep sending `X-Salonexa-Request: 1`, and requests keep sending cookies.

| Request | Body | Reply |
|---|---|---|
| `POST api/Login/token` (after the normal sign-in) | `{}` | `accessToken`, `expiresInSeconds`, `refreshToken` |
| `POST api/Login/token/refresh` | `{ "refreshToken": "..." }` | the same three |
| `POST api/Login/token/revoke` (on sign-out) | `{ "refreshToken": "..." }` | success |

- Send `Authorization: Bearer <accessToken>` with customer requests.
- On `401`, refresh once and retry. If the refresh also returns `401`, sign out.
- On `503`, try again later. It is not a sign-out.
- Keep the refresh token in the iPhone Keychain or Android Keystore-protected storage.
- The access token lasts 30 minutes; the refresh token 90 days from its last use.

## Limits

- The booking in progress (seat and bill IDs) is still kept in the cookie session. A token restores *who*
  the customer is, not a half-finished booking, and cookies cannot be removed until that state moves
  out of the session.
- Sign-in itself is still by mobile number only. Tokens do not change that; OTP would.
- Salon owner and super admin sign-in are unchanged.
- Account deletion ends token access through the customer lookup; no change to the deletion script.

Checks: `dotnet run --project tests/CustomerTokenChecks` (temporary database on local SQL Server).
