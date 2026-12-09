-- Lets a customer cancel their own upcoming booking.
-- Run after OwnerBookingNotifications.sql (it tells the salon owner) and getCustomerBookingInformation.sql.
-- Rerunnable. Nothing is changed for existing bookings.
--   Result 'Cancelled'  the booking was released: its times are free again and it is no longer billed.
--   Result 'TooLate'    the appointment starts within @MinimumMinutes, or a visit was already scanned.
--   Result 'NotFound'   no confirmed, not-yet-completed booking of this customer with that id.
SET XACT_ABORT ON;
GO
IF OBJECT_ID(N'dbo.CancelCustomerBooking', N'P') IS NULL
    EXEC (N'CREATE PROCEDURE dbo.CancelCustomerBooking AS BEGIN SET NOCOUNT ON; END;');
GO
ALTER PROCEDURE dbo.CancelCustomerBooking
    @CustomerID uniqueidentifier,
    @SeatBookingDetailsID uniqueidentifier,
    @NowLocal datetime2(0),          -- salon (India) time
    @MinimumMinutes int = 60
AS
BEGIN
    SET NOCOUNT ON; SET XACT_ABORT ON;
    BEGIN TRANSACTION;

    DECLARE @SalonMasterID uniqueidentifier, @BookingDate date, @SeatCount int;
    SELECT @SalonMasterID = s.SalonMasterID, @BookingDate = CONVERT(date, s.BookingDate), @SeatCount = COALESCE(s.SeatCount, 1)
    FROM dbo.SeatBookingDetails s WITH (UPDLOCK, HOLDLOCK)
    WHERE s.SeatBookingDetailsID = @SeatBookingDetailsID AND s.CustomerID = @CustomerID
      AND s.BookingStatusMasterID = 2 AND s.CompletionStatus = N'Pending';
    IF @BookingDate IS NULL
    BEGIN
        ROLLBACK TRANSACTION; SELECT Result = N'NotFound'; RETURN;
    END;

    DECLARE @StartTime time(0) = (SELECT MIN(CONVERT(time(0), t.FullTiming))
        FROM dbo.CustomerTimeSelection cs JOIN dbo.TimeAllocation t ON t.TimeAllocationID = cs.TimeAllocationID
        WHERE cs.SeatBookingDetailsID = @SeatBookingDetailsID);
    IF @StartTime IS NULL
    BEGIN
        ROLLBACK TRANSACTION; SELECT Result = N'NotFound'; RETURN;
    END;
    -- A visit that was already scanned at the salon cannot be cancelled.
    DECLARE @Scanned bit = 0;
    IF OBJECT_ID(N'dbo.BookingQrCompletion', N'U') IS NOT NULL
        EXEC sp_executesql N'SET @Scanned = CASE WHEN EXISTS (SELECT 1 FROM dbo.BookingQrCompletion q WHERE q.SeatBookingDetailsID = @Id) THEN 1 ELSE 0 END;',
            N'@Id uniqueidentifier, @Scanned bit OUTPUT', @Id = @SeatBookingDetailsID, @Scanned = @Scanned OUTPUT;
    IF @Scanned = 1
       OR DATEADD(MINUTE, @MinimumMinutes, @NowLocal) >= DATEADD(SECOND, DATEDIFF(SECOND, 0, @StartTime), CONVERT(datetime2(0), @BookingDate))
    BEGIN
        ROLLBACK TRANSACTION; SELECT Result = N'TooLate'; RETURN;
    END;

    -- Remember what was booked for the owner's message before it is released.
    DECLARE @Names nvarchar(400), @NameCount int, @Amount decimal(12, 2);
    SELECT @NameCount = COUNT(*),
           @Names = LEFT(STUFF((SELECT N', ' + n.ServiceName FROM (
                SELECT DISTINCT h.HairCut_Item_Name AS ServiceName
                FROM dbo.HairCut_Item_Bill_Master b2
                JOIN dbo.HairCut_Item_Customer_Bill c2 ON c2.UniqueBillID = b2.UniqueBillID AND COALESCE(c2.IsDeleted, 0) = 0
                JOIN dbo.HairCut_Item_List h ON h.HairCut_Item_ID = c2.HairCut_Item_ID
                WHERE b2.SeatBookingDetailsID = @SeatBookingDetailsID AND COALESCE(b2.IsDeleted, 0) = 0) n
                ORDER BY n.ServiceName FOR XML PATH(N''), TYPE).value(N'.', N'nvarchar(max)'), 1, 2, N''), 400)
    FROM (SELECT DISTINCT c1.HairCut_Item_ID
          FROM dbo.HairCut_Item_Bill_Master b1
          JOIN dbo.HairCut_Item_Customer_Bill c1 ON c1.UniqueBillID = b1.UniqueBillID AND COALESCE(c1.IsDeleted, 0) = 0
          WHERE b1.SeatBookingDetailsID = @SeatBookingDetailsID AND COALESCE(b1.IsDeleted, 0) = 0) lines;
    SELECT @Amount = CONVERT(decimal(12, 2), SUM(c3.HairCut_Item_Total))
    FROM dbo.HairCut_Item_Bill_Master b3
    JOIN dbo.HairCut_Item_Customer_Bill c3 ON c3.UniqueBillID = b3.UniqueBillID AND COALESCE(c3.IsDeleted, 0) = 0
    WHERE b3.SeatBookingDetailsID = @SeatBookingDetailsID AND COALESCE(b3.IsDeleted, 0) = 0;
    DECLARE @CustomerName nvarchar(300) = (SELECT LEFT(COALESCE(NULLIF(LTRIM(RTRIM(CONCAT(c.FirstName, N' ', c.LastName))), N''), N'Customer'), 300)
        FROM dbo.CustomerRegistration c WHERE c.CustomerID = @CustomerID);

    -- Same release steps as account deletion: the times are freed, the bill is retired, the booking
    -- goes back to an open draft. The draft is reused the next time this customer books.
    DELETE FROM dbo.CustomerTimeSelection WHERE SeatBookingDetailsID = @SeatBookingDetailsID;
    UPDATE dbo.HairCut_Item_Bill_Master SET IsDeleted = 1 WHERE SeatBookingDetailsID = @SeatBookingDetailsID;
    -- The working copy of the bill too, so the next booking on this draft starts a fresh bill instead of
    -- adding its service to the finished one (the cart hides finished bills and would show nothing).
    UPDATE dbo.HairCut_Item_Bill_Master_Primary SET IsDeleted = 1 WHERE SeatBookingDetailsID = @SeatBookingDetailsID;
    UPDATE dbo.SeatBookingDetails SET BookingStatusMasterID = 1 WHERE SeatBookingDetailsID = @SeatBookingDetailsID;

    IF @SalonMasterID IS NOT NULL AND OBJECT_ID(N'dbo.OwnerBookingNotification', N'U') IS NOT NULL
       AND COL_LENGTH(N'dbo.OwnerBookingNotification', N'Kind') IS NOT NULL
    BEGIN
        DECLARE @New TABLE (NotificationID bigint, SalonMasterID uniqueidentifier);
        INSERT dbo.OwnerBookingNotification (SeatBookingDetailsID, SalonMasterID, Kind, CustomerName, BookingDate, StartTime, SeatCount,
            ServiceNames, ServiceCount, TotalAmount)
        OUTPUT inserted.NotificationID, inserted.SalonMasterID INTO @New
        VALUES (@SeatBookingDetailsID, @SalonMasterID, N'Cancelled', COALESCE(@CustomerName, N'Customer'), @BookingDate, @StartTime,
            @SeatCount, @Names, @NameCount, @Amount);
        INSERT dbo.OwnerBookingPushDelivery (NotificationID, OwnerPushDeviceID, BindingID)
        SELECT n.NotificationID, p.OwnerPushDeviceID, p.BindingID FROM @New n
        INNER JOIN dbo.SalonOwner o ON o.SalonMasterID = n.SalonMasterID AND o.IsActive = 1
        INNER JOIN dbo.SalonMaster s ON s.SalonMasterID = n.SalonMasterID AND s.IsActive = 1
        INNER JOIN dbo.OwnerPushDevice p ON p.SalonOwnerID = o.SalonOwnerID AND p.IsActive = 1;
    END;

    COMMIT TRANSACTION;
    SELECT Result = N'Cancelled';
END;
GO
