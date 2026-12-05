-- Salon-owner self-service account deletion (Apple guideline 5.1.1(v)).
-- Run on the API database BEFORE publishing the APIs that use it. Safe to run more than once.
-- Running this script changes no existing data. It creates one empty table, one trigger and procedures.
-- Works on SQL Server 2016 without Service Pack 1, which has no "create or alter" statement.
-- Needs SalonOwnerAuthentication.sql, SuperAdminDashboard.sql and SalonOwnerServices.sql first.
--
-- An owner's request records a date 7 days ahead and hides the salon from customers at once.
-- Until that date the owner can still sign in, serve existing bookings and cancel the request.
-- While it is pending the salon cannot be approved.
-- When the date has passed, the admin API runs dbo.DeleteSalonOwnerAccount, which:
--   * erases the owner's name, email, username and password and deactivates the sign-in;
--   * deactivates the salon and erases its address, contact number, PIN code, map position and photo;
--   * removes the salon's services from sale, with their descriptions;
--   * removes the owner's booking notifications and phone-alert devices.
-- The salon name, city and past bookings and bills stay, so customers' booking history still works.
-- Photo files are removed by the API, using the names returned here.
SET ANSI_NULLS ON;
SET QUOTED_IDENTIFIER ON;
SET XACT_ABORT ON;
GO

IF OBJECT_ID(N'dbo.SalonOwner', N'U') IS NULL OR OBJECT_ID(N'dbo.SalonMaster', N'U') IS NULL
    OR OBJECT_ID(N'dbo.SalonHairCutItem', N'U') IS NULL OR COL_LENGTH(N'dbo.SalonMaster', N'IsVisibleToCustomers') IS NULL
    THROW 50003, 'Install the salon-owner, super-admin and owner-service scripts before DeleteSalonOwnerAccount.sql.', 1;
GO

IF OBJECT_ID(N'dbo.SalonOwnerAccountDeletionRequest', N'U') IS NULL
    CREATE TABLE dbo.SalonOwnerAccountDeletionRequest
    (
        SalonOwnerID uniqueidentifier NOT NULL CONSTRAINT PK_SalonOwnerAccountDeletionRequest PRIMARY KEY,
        SalonMasterID uniqueidentifier NOT NULL,
        RequestedUtc datetime2(0) NOT NULL,
        DeleteAfterUtc datetime2(0) NOT NULL,
        -- Whether customers could see the salon before the request, so cancelling restores it.
        WasVisible bit NOT NULL
    );
GO

-- A salon waiting to be deleted cannot be approved, whichever screen or procedure tries.
IF OBJECT_ID(N'dbo.TR_SalonMaster_PendingDeletion', N'TR') IS NULL
    EXEC (N'CREATE TRIGGER dbo.TR_SalonMaster_PendingDeletion ON dbo.SalonMaster AFTER UPDATE AS BEGIN SET NOCOUNT ON; END');
GO

ALTER TRIGGER dbo.TR_SalonMaster_PendingDeletion
ON dbo.SalonMaster AFTER UPDATE
AS
BEGIN
    SET NOCOUNT ON;
    IF EXISTS (SELECT 1 FROM inserted i
        INNER JOIN dbo.SalonOwnerAccountDeletionRequest r ON r.SalonMasterID = i.SalonMasterID
        WHERE i.IsVisibleToCustomers = 1)
        AND UPDATE(IsVisibleToCustomers)
        THROW 50045, 'The owner of this salon has asked to delete the account, so it cannot be approved.', 1;
END;
GO

-- The date a pending deletion becomes due, or NULL when none is pending.
IF OBJECT_ID(N'dbo.GetSalonOwnerAccountDeletion', N'P') IS NULL
    EXEC (N'CREATE PROCEDURE dbo.GetSalonOwnerAccountDeletion AS BEGIN SET NOCOUNT ON; END;');
GO

ALTER PROCEDURE dbo.GetSalonOwnerAccountDeletion
    @SalonOwnerID uniqueidentifier
AS
BEGIN
    SET NOCOUNT ON;

    SELECT MIN(DeleteAfterUtc) AS DeleteAfterUtc
    FROM dbo.SalonOwnerAccountDeletionRequest
    WHERE SalonOwnerID = @SalonOwnerID;
END;
GO

-- Records a request and hides the salon. Asking again keeps the original date.
IF OBJECT_ID(N'dbo.RequestSalonOwnerAccountDeletion', N'P') IS NULL
    EXEC (N'CREATE PROCEDURE dbo.RequestSalonOwnerAccountDeletion AS BEGIN SET NOCOUNT ON; END;');
GO

ALTER PROCEDURE dbo.RequestSalonOwnerAccountDeletion
    @SalonOwnerID uniqueidentifier
AS
BEGIN
    SET NOCOUNT ON;
    SET XACT_ABORT ON;

    BEGIN TRANSACTION;

    DECLARE @SalonID uniqueidentifier;
    SELECT @SalonID = SalonMasterID
    FROM dbo.SalonOwner WITH (UPDLOCK, HOLDLOCK)
    WHERE SalonOwnerID = @SalonOwnerID AND IsActive = 1;
    IF @SalonID IS NULL
        THROW 50071, 'The salon-owner account was not found.', 1;

    IF NOT EXISTS (SELECT 1 FROM dbo.SalonOwnerAccountDeletionRequest WITH (UPDLOCK, HOLDLOCK)
                   WHERE SalonOwnerID = @SalonOwnerID)
    BEGIN
        DECLARE @Visible bit = (SELECT IsVisibleToCustomers FROM dbo.SalonMaster WITH (UPDLOCK, HOLDLOCK)
                                WHERE SalonMasterID = @SalonID);
        -- Another owner who is staying keeps the salon open.
        DECLARE @OnlyOwner bit = CASE WHEN EXISTS (
            SELECT 1 FROM dbo.SalonOwner o
            WHERE o.SalonMasterID = @SalonID AND o.IsActive = 1 AND o.SalonOwnerID <> @SalonOwnerID
              AND NOT EXISTS (SELECT 1 FROM dbo.SalonOwnerAccountDeletionRequest r WHERE r.SalonOwnerID = o.SalonOwnerID))
            THEN 0 ELSE 1 END;

        IF @OnlyOwner = 1 AND @Visible = 1
            UPDATE dbo.SalonMaster SET IsVisibleToCustomers = 0, UpdatedUtc = SYSUTCDATETIME()
            WHERE SalonMasterID = @SalonID;

        INSERT dbo.SalonOwnerAccountDeletionRequest (SalonOwnerID, SalonMasterID, RequestedUtc, DeleteAfterUtc, WasVisible)
        VALUES (@SalonOwnerID, @SalonID, SYSUTCDATETIME(), DATEADD(DAY, 7, SYSUTCDATETIME()),
                CASE WHEN @OnlyOwner = 1 THEN @Visible ELSE 0 END);
    END;

    EXEC dbo.GetSalonOwnerAccountDeletion @SalonOwnerID;

    COMMIT TRANSACTION;
END;
GO

-- Cancels a request that is not yet due and shows the salon again if it was visible. Returns NULL
-- once nothing is pending; a date that is still returned means it is too late to stop the deletion.
IF OBJECT_ID(N'dbo.CancelSalonOwnerAccountDeletion', N'P') IS NULL
    EXEC (N'CREATE PROCEDURE dbo.CancelSalonOwnerAccountDeletion AS BEGIN SET NOCOUNT ON; END;');
GO

ALTER PROCEDURE dbo.CancelSalonOwnerAccountDeletion
    @SalonOwnerID uniqueidentifier
AS
BEGIN
    SET NOCOUNT ON;
    SET XACT_ABORT ON;

    BEGIN TRANSACTION;

    DECLARE @SalonID uniqueidentifier, @WasVisible bit;
    SELECT @SalonID = SalonMasterID, @WasVisible = WasVisible
    FROM dbo.SalonOwnerAccountDeletionRequest WITH (UPDLOCK, HOLDLOCK)
    WHERE SalonOwnerID = @SalonOwnerID AND DeleteAfterUtc > SYSUTCDATETIME();

    IF @SalonID IS NOT NULL
    BEGIN
        DELETE dbo.SalonOwnerAccountDeletionRequest WHERE SalonOwnerID = @SalonOwnerID;

        IF @WasVisible = 1
            UPDATE dbo.SalonMaster SET IsVisibleToCustomers = 1, UpdatedUtc = SYSUTCDATETIME()
            WHERE SalonMasterID = @SalonID AND IsActive = 1
              AND NOT EXISTS (SELECT 1 FROM dbo.SalonOwnerAccountDeletionRequest r WHERE r.SalonMasterID = @SalonID);
    END;

    EXEC dbo.GetSalonOwnerAccountDeletion @SalonOwnerID;

    COMMIT TRANSACTION;
END;
GO

-- Requests whose waiting period has ended.
IF OBJECT_ID(N'dbo.GetDueSalonOwnerAccountDeletions', N'P') IS NULL
    EXEC (N'CREATE PROCEDURE dbo.GetDueSalonOwnerAccountDeletions AS BEGIN SET NOCOUNT ON; END;');
GO

ALTER PROCEDURE dbo.GetDueSalonOwnerAccountDeletions
AS
BEGIN
    SET NOCOUNT ON;

    SELECT TOP (100) SalonOwnerID
    FROM dbo.SalonOwnerAccountDeletionRequest
    WHERE DeleteAfterUtc <= SYSUTCDATETIME()
    ORDER BY DeleteAfterUtc;
END;
GO

-- Erases an account. It does nothing unless that account has a request whose waiting period has ended.
-- First result: one row when an account was erased, with its salon and, when the salon went too, the
-- photo path it had. Second result: the service image names the API may delete.
IF OBJECT_ID(N'dbo.DeleteSalonOwnerAccount', N'P') IS NULL
    EXEC (N'CREATE PROCEDURE dbo.DeleteSalonOwnerAccount AS BEGIN SET NOCOUNT ON; END;');
GO

ALTER PROCEDURE dbo.DeleteSalonOwnerAccount
    @SalonOwnerID uniqueidentifier
AS
BEGIN
    SET NOCOUNT ON;
    SET XACT_ABORT ON;

    DECLARE @Done TABLE (SalonMasterID uniqueidentifier NOT NULL, SalonImagePath nvarchar(200) NULL);
    DECLARE @Images TABLE (ImageName nvarchar(400) NOT NULL);

    BEGIN TRANSACTION;

    -- Holding this row stops a cancellation from slipping in while the account is erased.
    DECLARE @SalonID uniqueidentifier;
    SELECT @SalonID = SalonMasterID
    FROM dbo.SalonOwnerAccountDeletionRequest WITH (UPDLOCK, HOLDLOCK)
    WHERE SalonOwnerID = @SalonOwnerID AND DeleteAfterUtc <= SYSUTCDATETIME();

    IF @SalonID IS NOT NULL
    BEGIN
        DECLARE @SalonGoes bit = CASE WHEN EXISTS (
            SELECT 1 FROM dbo.SalonOwner
            WHERE SalonMasterID = @SalonID AND IsActive = 1 AND SalonOwnerID <> @SalonOwnerID)
            THEN 0 ELSE 1 END;

        IF OBJECT_ID(N'dbo.OwnerBookingPushDelivery', N'U') IS NOT NULL AND OBJECT_ID(N'dbo.OwnerPushDevice', N'U') IS NOT NULL
        BEGIN
            DELETE d FROM dbo.OwnerBookingPushDelivery d
            INNER JOIN dbo.OwnerPushDevice p ON p.OwnerPushDeviceID = d.OwnerPushDeviceID
            WHERE p.SalonOwnerID = @SalonOwnerID;
            DELETE dbo.OwnerPushDevice WHERE SalonOwnerID = @SalonOwnerID;
        END;
        IF OBJECT_ID(N'dbo.OwnerBookingNotificationRead', N'U') IS NOT NULL
            DELETE dbo.OwnerBookingNotificationRead WHERE SalonOwnerID = @SalonOwnerID;

        -- The username is unique, so it is replaced with one nobody can type at sign-in.
        UPDATE dbo.SalonOwner
        SET OwnerName = N'Deleted owner',
            UserName = N'deleted ' + CONVERT(nvarchar(36), SalonOwnerID),
            PasswordHash = N'', EmailAddress = NULL, LastLoginUtc = NULL, IsActive = 0, UpdatedUtc = SYSUTCDATETIME()
        WHERE SalonOwnerID = @SalonOwnerID;

        DECLARE @Photo nvarchar(200) = NULL;
        IF @SalonGoes = 1
        BEGIN
            SELECT @Photo = ImagePath FROM dbo.SalonMaster WHERE SalonMasterID = @SalonID;

            UPDATE dbo.SalonMaster
            SET IsActive = 0, IsVisibleToCustomers = 0, SalonAddress = NULL, ContactNumber = NULL,
                Pincode = NULL, Latitude = NULL, Longitude = NULL, ImagePath = NULL, UpdatedUtc = SYSUTCDATETIME()
            WHERE SalonMasterID = @SalonID;

            -- Image names that no other salon's service uses.
            INSERT @Images (ImageName)
            SELECT DISTINCT h.HairCutItemImage
            FROM dbo.SalonHairCutItem l
            INNER JOIN dbo.HairCut_Item_List h ON h.HairCut_Item_ID = l.HairCutItemID
            WHERE l.SalonMasterID = @SalonID AND h.HairCutItemImage IS NOT NULL
              AND NOT EXISTS (SELECT 1 FROM dbo.HairCut_Item_List other
                  WHERE other.HairCutItemImage = h.HairCutItemImage
                    AND NOT EXISTS (SELECT 1 FROM dbo.SalonHairCutItem mine
                                    WHERE mine.HairCutItemID = other.HairCut_Item_ID AND mine.SalonMasterID = @SalonID));

            -- Services are retired, not removed: past bills still need their names.
            UPDATE h SET IsDeleted = 1
            FROM dbo.HairCut_Item_List h
            INNER JOIN dbo.SalonHairCutItem l ON l.HairCutItemID = h.HairCut_Item_ID
            WHERE l.SalonMasterID = @SalonID;

            UPDATE dbo.SalonHairCutItem SET IsActive = 0, Description = NULL, UpdatedUtc = SYSUTCDATETIME()
            WHERE SalonMasterID = @SalonID;

            IF OBJECT_ID(N'dbo.SalonService', N'U') IS NOT NULL
                UPDATE dbo.SalonService SET IsActive = 0, Description = NULL, UpdatedUtc = SYSUTCDATETIME()
                WHERE SalonMasterID = @SalonID;

            IF OBJECT_ID(N'dbo.OwnerBookingNotification', N'U') IS NOT NULL
                DELETE dbo.OwnerBookingNotification WHERE SalonMasterID = @SalonID;
        END;

        DELETE dbo.SalonOwnerAccountDeletionRequest WHERE SalonOwnerID = @SalonOwnerID;
        INSERT @Done (SalonMasterID, SalonImagePath) VALUES (@SalonID, @Photo);
    END;

    COMMIT TRANSACTION;

    SELECT SalonMasterID, SalonImagePath FROM @Done;
    SELECT ImageName FROM @Images;
END;
GO
