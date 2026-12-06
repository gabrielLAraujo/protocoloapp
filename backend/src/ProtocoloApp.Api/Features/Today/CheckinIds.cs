using System.Globalization;

namespace ProtocoloApp.Api.Features.Today;

/// <summary>
/// The deterministic id of a user's check-in for a date, the twin of the front's <c>checkinIdForDate</c>
/// (<c>frontend/src/data/ids.ts</c>): a UUID v5 of <c>{userId}:daily_checkin:{yyyy-MM-dd}</c> in the fixed check-in namespace.
/// A check-in the server writes then has the same id a device would give it, so both converge on one row.
/// </summary>
public static class CheckinIds
{
    public static Guid For(Guid userId, DateOnly date) =>
        AdherenceIds.NameBased(AdherenceIds.Namespace, string.Create(CultureInfo.InvariantCulture, $"{userId:D}:daily_checkin:{date:yyyy-MM-dd}"));
}
