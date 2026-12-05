# Salon-owner account deletion

Apple requires that an app with sign-up also lets people delete their account.

## What happens

| When | What happens |
| --- | --- |
| Owner chooses **Delete account** | The deletion date (7 days ahead) is shown |
| At once | The salon is hidden from customers, takes no new bookings and cannot be approved |
| During 7 days | The owner can sign in, serve existing bookings and cancel. Cancelling shows the salon again if it was visible |
| After 7 days | Sign-in, owner details, salon address, contact number, map position, photo, services and alert devices are removed |
| Kept | Salon name, city, past bookings and bills |

The salon name stays reserved: a new salon cannot be registered with the same name.

## Install

1. Back up the database.
2. Run `SalonexaAdminAPI/Database/DeleteSalonOwnerAccount.sql`. It changes no existing data and can be run again.
3. Publish **both** APIs. The admin API takes the requests and runs the deletions; the customer API
   refuses new bookings for a salon that is being deleted.

The admin API checks for due deletions shortly after it starts and then every hour. It deletes photo files
from the folders set in `SalonImages:Directory` and `ServiceImages:Directory`.

## Check on staging

1. Sign in as a test owner whose salon is approved. Choose **My account > Delete account**.
2. The salon disappears from the customer app. Approving it as super admin is refused.
3. Choose **Cancel deletion**. The salon is back.
4. To test the final step, request again, then in the staging database only:
   `UPDATE dbo.SalonOwnerAccountDeletionRequest SET DeleteAfterUtc = SYSUTCDATETIME();`
   Restart the admin API, wait a minute, and check that the owner cannot sign in.

Automated checks: `dotnet run --project tests/OwnerAccountDeletionChecks` (temporary LocalDB database).

## Routes

`GET`, `POST api/Admin/account-deletion` and `POST api/Admin/account-deletion/cancel`. They need a signed-in
owner; the two `POST` routes also need the `X-Salonexa-Request: 1` header.
