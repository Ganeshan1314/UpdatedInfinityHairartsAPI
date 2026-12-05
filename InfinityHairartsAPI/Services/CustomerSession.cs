using System;
using Microsoft.AspNetCore.Http;

namespace InfinityHairartsAPI.Services;

public static class CustomerSession
{
	// Set when the session was signed in by an access token (see CustomerBearerMiddleware).
	public const string TokenIdKey = "CustomerTokenID";

	private static readonly string[] Keys = new string[7] { "CustomerID", "CustomerVerified", "CustomerAuthToken", "SeatBookingDetailsID", "UniqueBillID", "CustomerBillID", TokenIdKey };

	public static void Clear(ISession session)
	{
		string[] keys = Keys;
		foreach (string key in keys)
		{
			session.Remove(key);
		}
	}

	public static void SignIn(ISession session, Guid customerID)
	{
		if (!Guid.TryParse(session.GetString("CustomerID"), out var result) || result != customerID)
		{
			Clear(session);
		}
		session.SetString("CustomerID", customerID.ToString());
	}
}
