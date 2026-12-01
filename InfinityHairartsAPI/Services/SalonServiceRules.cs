using System.Data;
using Dapper;

namespace InfinityHairartsAPI.Services;

/// <summary>
/// Which services a customer may see and book at a salon (Database/CustomerSalonServices.sql).
/// Until that script has run, nothing here restricts anything.
/// </summary>
public static class SalonServiceRules
{
    /// <summary>Reply when a chosen service cannot be booked at the booking's salon.</summary>
    public const string ServiceUnavailable = "Service Unavailable";

    public static bool IsInstalled(IDbConnection db, IDbTransaction? tx = null) => db.ExecuteScalar<int>(
        "SELECT CASE WHEN OBJECT_ID(N'dbo.CustomerBookableService', N'V') IS NOT NULL " +
        "AND OBJECT_ID(N'dbo.getSalonHairCut_Item_List', N'P') IS NOT NULL THEN 1 ELSE 0 END", transaction: tx) == 1;

    public static bool IsBookable(IDbConnection db, Guid salon, Guid service, IDbTransaction? tx = null) =>
        db.ExecuteScalar<int>(
            "SELECT COUNT(*) FROM dbo.CustomerBookableService WHERE SalonMasterID=@salon AND HairCut_Item_ID=@service",
            new { salon, service }, tx) > 0;

    /// <summary>True when any saved price line of this bill is not bookable at the salon.</summary>
    public static bool HasUnavailableService(IDbConnection db, IDbTransaction tx, Guid bill, Guid customer, Guid? salon) =>
        db.ExecuteScalar<int>(
            "SELECT COUNT(*) FROM dbo.HairCut_Item_Customer_Bill_Primary i WHERE i.UniqueBillID=@bill AND i.Created_By=@customer " +
            "AND NOT EXISTS(SELECT 1 FROM dbo.CustomerBookableService v WHERE v.SalonMasterID=@salon AND v.HairCut_Item_ID=i.HairCut_Item_ID)",
            new { bill, customer, salon }, tx) > 0;
}
