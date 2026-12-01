-- Customers see and book only the selected salon's services.
-- Adds one view and one procedure. No existing table, procedure or row is changed.
-- Works on SQL Server 2016 without Service Pack 1, which has no "create or alter" statement.
-- Run it on the application database after SalonOwnerServices.sql. It can be run again.
-- Until it has run, the customer API keeps showing and accepting every service, as before.
-- Undo: DROP PROCEDURE dbo.getSalonHairCut_Item_List; DROP VIEW dbo.CustomerBookableService;
-- (wait about 20 seconds, or restart the customer API, for saved service lists to refresh).
SET XACT_ABORT ON;
GO

-- One batch and one transaction: the API treats the feature as installed only when both
-- objects exist, so a failure must not leave a half-built one behind.
IF OBJECT_ID(N'dbo.SalonHairCutItem', N'U') IS NULL OR COL_LENGTH(N'dbo.SalonHairCutItem', N'IsActive') IS NULL
    THROW 50020, 'Run SalonOwnerServices.sql first: dbo.SalonHairCutItem is missing.', 1;
IF COL_LENGTH(N'dbo.SalonMaster', N'IsVisibleToCustomers') IS NULL
    THROW 50020, 'dbo.SalonMaster.IsVisibleToCustomers is missing.', 1;

BEGIN TRANSACTION;

IF OBJECT_ID(N'dbo.CustomerBookableService', N'V') IS NULL
    EXEC(N'CREATE VIEW dbo.CustomerBookableService AS SELECT 1 AS Placeholder');

-- Which services a customer may see and book at each salon.
EXEC(N'
ALTER VIEW dbo.CustomerBookableService
AS
    SELECT l.SalonMasterID, h.HairCut_Item_ID
    FROM dbo.SalonHairCutItem l
    JOIN dbo.HairCut_Item_List h ON h.HairCut_Item_ID = l.HairCutItemID
    JOIN dbo.SalonMaster s ON s.SalonMasterID = l.SalonMasterID
    WHERE l.IsActive = 1 AND COALESCE(h.IsDeleted, 0) = 0
      AND s.IsActive = 1 AND s.IsVisibleToCustomers = 1');

IF OBJECT_ID(N'dbo.getSalonHairCut_Item_List', N'P') IS NULL
    EXEC(N'CREATE PROCEDURE dbo.getSalonHairCut_Item_List AS BEGIN SET NOCOUNT ON; END');

-- The same columns as getAllHairCut_Item_List, for one salon.
EXEC(N'
ALTER PROCEDURE dbo.getSalonHairCut_Item_List @SalonMasterID uniqueidentifier
AS
BEGIN
    SET NOCOUNT ON;

    SELECT
        COUNT(A.HairCut_Item_ID) AS HairCut_Item_Count,
        A.HairCut_Item_ID, A.HairCut_Item_Code, A.HairCut_Item_Name, A.HairCut_Item_Price,
        A.HairCut_Item_Quantity, A.HairCut_Item_CGST, A.HairCut_Item_SGST, A.HairCut_Item_Taxable,
        A.HairCutItemImage, A.HairCutItemImageSystemPath, A.HairCutItemImageS3Path,
        A.Created_Date, A.Created_By, C.HairCutItemGroup
    FROM dbo.HairCut_Item_List A
    INNER JOIN dbo.HairCut_GroupMaster C
        ON C.HairCutItemGroupMaster_ID = A.HairCutItemGroupMaster_ID
    LEFT JOIN dbo.HairCut_Item_Customer_Bill B
        ON B.HairCut_Item_ID = A.HairCut_Item_ID
    WHERE EXISTS (SELECT 1 FROM dbo.CustomerBookableService v
                  WHERE v.SalonMasterID = @SalonMasterID AND v.HairCut_Item_ID = A.HairCut_Item_ID)
    GROUP BY
        A.HairCut_Item_ID, A.HairCut_Item_Code, A.HairCut_Item_Name, A.HairCut_Item_Price,
        A.HairCut_Item_Quantity, A.HairCut_Item_CGST, A.HairCut_Item_SGST, A.HairCut_Item_Taxable,
        A.HairCutItemImage, A.HairCutItemImageSystemPath, A.HairCutItemImageS3Path,
        A.Created_Date, A.Created_By, C.HairCutItemGroup
    ORDER BY A.HairCut_Item_Price ASC, A.HairCut_Item_Name ASC;
END');

COMMIT TRANSACTION;
GO
