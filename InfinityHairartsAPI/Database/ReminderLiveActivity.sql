-- The iPhone reminder countdown (Live Activity). Run after PushNotificationSchema.sql. Safe to run again.
-- The server is SQL Server 2016 without Service Pack 1, so this does not use CREATE OR ALTER.
IF COL_LENGTH(N'dbo.CustomerPushDevice', N'LiveActivityStartToken') IS NULL
    ALTER TABLE dbo.CustomerPushDevice ADD LiveActivityStartToken nvarchar(512) NULL;
GO

IF OBJECT_ID(N'dbo.CustomerLiveActivity', N'U') IS NULL
BEGIN
    -- One row for each countdown now on a phone; removed once the server has ended it.
    CREATE TABLE dbo.CustomerLiveActivity
    (
        SeatBookingDetailsID uniqueidentifier NOT NULL,
        DeviceToken nvarchar(512) NOT NULL,
        ActivityToken nvarchar(512) NOT NULL,
        AppointmentStartLocal datetime2(0) NOT NULL,
        CreatedUtc datetime2(0) NOT NULL CONSTRAINT DF_CustomerLiveActivity_CreatedUtc DEFAULT SYSUTCDATETIME()
    );
    CREATE UNIQUE INDEX UX_CustomerLiveActivity_BookingDevice
        ON dbo.CustomerLiveActivity(SeatBookingDetailsID, DeviceToken);
END;
GO

IF OBJECT_ID(N'dbo.setCustomerLiveActivityStartToken', N'P') IS NULL
    EXEC(N'CREATE PROCEDURE dbo.setCustomerLiveActivityStartToken AS BEGIN SET NOCOUNT ON; END');
GO

ALTER PROCEDURE dbo.setCustomerLiveActivityStartToken
    @CustomerID UNIQUEIDENTIFIER,
    @DeviceToken NVARCHAR(512),
    @StartToken NVARCHAR(512) = NULL
AS
BEGIN
    SET NOCOUNT ON;

    -- The start token names one phone, so an older row for the same phone gives it up.
    IF @StartToken IS NOT NULL
        UPDATE dbo.CustomerPushDevice
        SET LiveActivityStartToken = NULL
        WHERE LiveActivityStartToken = @StartToken AND DeviceToken <> @DeviceToken;

    UPDATE dbo.CustomerPushDevice
    SET LiveActivityStartToken = @StartToken
    WHERE DeviceToken = @DeviceToken AND CustomerID = @CustomerID;
END;
GO

IF OBJECT_ID(N'dbo.getCustomerLiveActivityDevices', N'P') IS NULL
    EXEC(N'CREATE PROCEDURE dbo.getCustomerLiveActivityDevices AS BEGIN SET NOCOUNT ON; END');
GO

ALTER PROCEDURE dbo.getCustomerLiveActivityDevices
    @CustomerID UNIQUEIDENTIFIER
AS
BEGIN
    SET NOCOUNT ON;

    SELECT DeviceToken, LiveActivityStartToken AS StartToken
    FROM dbo.CustomerPushDevice
    WHERE CustomerID = @CustomerID
      AND IsActive = 1
      AND LiveActivityStartToken IS NOT NULL;
END;
GO

-- The start token is the caller's proof: only that phone knows it, and only for its own customer's bookings.
IF OBJECT_ID(N'dbo.saveCustomerLiveActivity', N'P') IS NULL
    EXEC(N'CREATE PROCEDURE dbo.saveCustomerLiveActivity AS BEGIN SET NOCOUNT ON; END');
GO

ALTER PROCEDURE dbo.saveCustomerLiveActivity
    @StartToken NVARCHAR(512),
    @SeatBookingDetailsID UNIQUEIDENTIFIER,
    @ActivityToken NVARCHAR(512)
AS
BEGIN
    SET NOCOUNT ON;

    DECLARE @DeviceToken NVARCHAR(512), @Start DATETIME2(0);

    SELECT TOP (1) @DeviceToken = D.DeviceToken, @Start = L.AppointmentStartLocal
    FROM dbo.CustomerPushDevice D
    INNER JOIN dbo.SeatBookingDetails SB ON SB.CustomerID = D.CustomerID
    INNER JOIN dbo.BookingReminderLog L ON L.SeatBookingDetailsID = SB.SeatBookingDetailsID
    WHERE D.LiveActivityStartToken = @StartToken
      AND D.IsActive = 1
      AND SB.SeatBookingDetailsID = @SeatBookingDetailsID
    ORDER BY L.AppointmentStartLocal DESC;

    IF @DeviceToken IS NULL
    BEGIN
        SELECT CAST(0 AS INT);
        RETURN;
    END;

    UPDATE dbo.CustomerLiveActivity
    SET ActivityToken = @ActivityToken, AppointmentStartLocal = @Start
    WHERE SeatBookingDetailsID = @SeatBookingDetailsID AND DeviceToken = @DeviceToken;

    IF @@ROWCOUNT = 0
        INSERT dbo.CustomerLiveActivity (SeatBookingDetailsID, DeviceToken, ActivityToken, AppointmentStartLocal)
        VALUES (@SeatBookingDetailsID, @DeviceToken, @ActivityToken, @Start);

    SELECT CAST(1 AS INT);
END;
GO

-- Due at the appointment time, or at once when the booking is no longer confirmed (cancelled or removed).
IF OBJECT_ID(N'dbo.getLiveActivitiesToEnd', N'P') IS NULL
    EXEC(N'CREATE PROCEDURE dbo.getLiveActivitiesToEnd AS BEGIN SET NOCOUNT ON; END');
GO

ALTER PROCEDURE dbo.getLiveActivitiesToEnd
    @NowLocal DATETIME2(0)
AS
BEGIN
    SET NOCOUNT ON;

    SELECT TOP (100) A.SeatBookingDetailsID, A.DeviceToken, A.ActivityToken
    FROM dbo.CustomerLiveActivity A
    LEFT JOIN dbo.SeatBookingDetails SB ON SB.SeatBookingDetailsID = A.SeatBookingDetailsID
    WHERE A.AppointmentStartLocal <= @NowLocal
       OR SB.SeatBookingDetailsID IS NULL
       OR SB.BookingStatusMasterID <> 2
    ORDER BY A.AppointmentStartLocal;
END;
GO

IF OBJECT_ID(N'dbo.removeCustomerLiveActivity', N'P') IS NULL
    EXEC(N'CREATE PROCEDURE dbo.removeCustomerLiveActivity AS BEGIN SET NOCOUNT ON; END');
GO

ALTER PROCEDURE dbo.removeCustomerLiveActivity
    @SeatBookingDetailsID UNIQUEIDENTIFIER,
    @DeviceToken NVARCHAR(512)
AS
BEGIN
    SET NOCOUNT ON;

    DELETE dbo.CustomerLiveActivity
    WHERE SeatBookingDetailsID = @SeatBookingDetailsID AND DeviceToken = @DeviceToken;
END;
GO
