-- Fixes an empty "Review booking" cart after a customer cancels a booking and books again.
-- Rerunnable. Run it together with the updated CustomerBookingCancel.sql.
--
-- The cart read (getClientSideCartItemsByBill) hides a bill flagged IsNextBillClicked = 'Clicked' (a finished
-- booking). Adding a service looked up the "latest active" bill for the booking without that check, so after a
-- cancel the service was added to the finished bill and the cart showed "No services selected yet".
-- This lookup now skips finished bills, so the next booking starts a fresh one.
-- Same definition as in ApplicationStoredProcedures.sql.
-- Written for SQL Server 2016 RTM (no CREATE OR ALTER there): create an empty shell first, then ALTER it.
SET XACT_ABORT ON;
GO
IF OBJECT_ID(N'dbo.getLatestActiveHairCutItemBillMasterPrimary', N'P') IS NULL
    EXEC (N'CREATE PROCEDURE dbo.getLatestActiveHairCutItemBillMasterPrimary AS BEGIN SET NOCOUNT ON; END;');
GO
ALTER PROCEDURE dbo.getLatestActiveHairCutItemBillMasterPrimary
    @CustomerID UNIQUEIDENTIFIER,
    @SeatBookingDetailsID UNIQUEIDENTIFIER
AS
BEGIN
    SET NOCOUNT ON;

    SELECT TOP (1)
        UniqueBillID,
        CreatedBy,
        CreatedDate,
        CusotmerBillCount
    FROM dbo.HairCut_Item_Bill_Master_Primary
    WHERE CreatedBy = @CustomerID
      AND SeatBookingDetailsID = @SeatBookingDetailsID
      AND ISNULL(IsDeleted, 0) = 0
      AND ISNULL(IsNextBillClicked, '') <> 'Clicked'
    ORDER BY CreatedDate DESC;
END;
GO
