# Application-owner dashboard

The application owner uses `/super-admin/login` in the admin frontend.
`/api/SuperAdmin` is a separate authentication boundary from `/api/Admin`.
Salon-owner registration and cookies cannot grant access to these endpoints.

Deploy `InfinityHairartsAPI/Database/SuperAdminDashboard.sql` after the owner
authentication and booking QR schema. The script is rerunnable and uses the same
SQL Server-compatible procedure creation pattern as the existing migrations.
It preserves existing visibility flags; if the column is missing it adds
`IsVisibleToCustomers` with a default of false. It also updates
`getActiveSalonsByLocation` to exclude hidden/inactive salons from customer listings.
Review and approve existing hidden salons through the dashboard after deployment.

Accounts live only in `dbo.SuperAdmin`; there is no environment-variable fallback
(`SuperAdmin__PasswordHash`/`SuperAdmin__UserName`, from an older version of this
tool, are not read by the current API). Create an account with
`dotnet run --project tools/SuperAdminAccount -- create`, or reset one below.
Usernames are case-sensitive.

**Passwords are stored as plain text in `dbo.SuperAdmin.PasswordHash`, not
hashed or encrypted** (changed 2026-12-07, at the application owner's request).
Anyone who can read that table, a backup, or a log can read every super admin's
and every salon owner's password as typed. Treat database access, backups and
logs accordingly.

## Resetting a forgotten super admin password

Run `dotnet run --project tools/SuperAdminAccount -- reset`, then enter the
username and the new password (12-256 characters) twice.

- **Local database:** the password is updated straight away.
- **Server database:** the tool does not connect to it. It prints one
  `UPDATE dbo.SuperAdmin ...` statement; run that on the server (SSMS or sqlcmd)
  against the Salonexa database and check it reports `(1 row affected)`.

The statement, and the terminal it was printed in, contain the password itself
in plain text; clear scrollback/history after running it. Every device signed in
as that account is signed out. `-- list` shows the usernames.

The API issues `Salonexa.SuperAdmin`, a secure HTTP-only cookie using a separate
authentication scheme and the existing persisted data-protection key ring. It has
a persistent 365-day lifetime that use renews (Salonexa admin API; the older customer
API copy keeps eight hours), so the application owner stays signed in until signing
out. Signing out clears only that device; changing the password or deactivating the
account revokes every ticket. Every request revalidates the configured account
and credential version. Updating/removing configuration revokes existing tickets;
restart for environment-variable changes. The API requires HTTPS and uses the
existing CORS origin allowlist. Browser mutations require `X-Salonexa-Request: 1`.
Sign-in is limited to five attempts per minute per remote IP.

Endpoints:

| Method | Path | Purpose |
| --- | --- | --- |
| POST | `/api/SuperAdmin/login` | Configured application-owner credentials |
| POST | `/api/SuperAdmin/logout` | Clear the super admin cookie |
| GET | `/api/SuperAdmin/session` | Validate and return the current display identity |
| POST | `/api/SuperAdmin/change-password` | JSON: `currentPassword`, `newPassword` (12–256 characters) and `confirmPassword`. Signs out and revokes every earlier ticket. Five attempts per minute per remote IP (Salonexa admin API only) |
| GET | `/api/SuperAdmin/dashboard?fromDate=YYYY-MM-DD&toDate=YYYY-MM-DD` | Platform counts, date-range totals, seven-day bookings and latest 50 audit events |
| GET | `/api/SuperAdmin/salons?search=&status=all&page=1` | Salon directory, 20 per page; status is all, pending, visible, rejected or inactive |
| PUT | `/api/SuperAdmin/salons/{id}/visibility` | JSON: `isVisibleToCustomers` and `expectedVisible` booleans |
| POST | `/api/SuperAdmin/salons/{id}/reject` | Reject a hidden salon (Salonexa admin API only) |

Rejecting sets `SalonMaster.RejectedUtc`. The salon stays hidden, leaves the
pending filter, the all-salons list and the awaiting-approval count (it is listed only
under the rejected filter), and gets an audit row marked
`IsRejection`. Nothing is deleted and owner access is unchanged. Approving clears
the rejection. A visible salon cannot be rejected. Run the updated
`SuperAdminDashboard.sql` before publishing the admin API. The new result columns
are returned only when `@IncludeRejection = 1`, so an older API keeps working.

Overview salon/owner counts are current platform totals. Confirmed bookings,
completed bookings and distinct booking customers use both inclusive booking-date
boundaries. Billed amount uses bill creation dates and excludes deleted bills;
it does not confirm payment. The chart always covers seven days ending on To date.
Directory searches match salon name, location name, primary owner name and email.
The directory shows one owner per salon and does not return credential hashes.

The visibility procedure locks the salon row, checks the expected prior state,
rejects approval for inactive salons, and updates both the salon and an audit
snapshot in one transaction. Client-provided actor names are ignored. Unchanged
visibility does not add duplicate audit events. This control changes customer
discovery; it preserves existing bookings and owner access. Both never-approved
and previously hidden salons share the pending filter because the existing model
stores a single visibility boolean.

Validation on 27 October 2026: API build, 35 real HTTP authentication/access checks
and 14 SQL checks passed. Run `dotnet run --project
tests/SuperAdminChecks/SuperAdminChecks.csproj` for HTTP checks. Add `-- --database`
to also create, test and remove a disposable local SQL Server database using the
API's local connection settings. Database checks refuse nonlocal hosts. The tests
do not enable a real super admin account or deploy the production SQL migration.
