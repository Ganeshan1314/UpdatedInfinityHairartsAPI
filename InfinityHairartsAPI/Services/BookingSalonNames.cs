using System.Data;
using Dapper;

namespace InfinityHairartsAPI.Services;

public sealed record BookingSalon(Guid SalonMasterID, string SalonName);

/// <summary>
/// The salon each booking belongs to, so customers see (and are reminded of) the right salon name.
/// It is read from the booking itself, which does not depend on what the older booking procedures return.
/// </summary>
public static class BookingSalonNames
{
    private const string Query = """
        SELECT sb.SeatBookingDetailsID, s.SalonMasterID, LTRIM(RTRIM(s.SalonName)) AS SalonName
        FROM dbo.SeatBookingDetails sb
        JOIN dbo.SalonMaster s ON s.SalonMasterID = sb.SalonMasterID
        WHERE sb.SeatBookingDetailsID IN @bookingIds AND NULLIF(LTRIM(RTRIM(s.SalonName)), N'') IS NOT NULL
        """;

    private sealed class Row
    {
        public Guid SeatBookingDetailsID { get; set; }
        public Guid SalonMasterID { get; set; }
        public string SalonName { get; set; } = "";
    }

    public static Dictionary<Guid, BookingSalon> Load(IDbConnection db, IReadOnlyCollection<Guid> bookingIds) =>
        bookingIds.Count == 0 ? [] : db.Query<Row>(Query, new { bookingIds })
            .ToDictionary(row => row.SeatBookingDetailsID, row => new BookingSalon(row.SalonMasterID, row.SalonName));

    public static async Task<Dictionary<Guid, BookingSalon>> LoadAsync(IDbConnection db, IReadOnlyCollection<Guid> bookingIds) =>
        bookingIds.Count == 0 ? [] : (await db.QueryAsync<Row>(Query, new { bookingIds }))
            .ToDictionary(row => row.SeatBookingDetailsID, row => new BookingSalon(row.SalonMasterID, row.SalonName));
}
