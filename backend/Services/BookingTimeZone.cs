namespace CarLease.Api.Services;

public static class BookingTimeZone
{
    public static bool TryFind(string? id, out TimeZoneInfo timeZone)
    {
        var lookupId = id == "Asia/Calcutta" ? "Asia/Kolkata" : id;
        if (!string.IsNullOrWhiteSpace(lookupId) && TimeZoneInfo.TryFindSystemTimeZoneById(lookupId, out var found))
        {
            timeZone = found;
            return true;
        }

        timeZone = TimeZoneInfo.Utc;
        return false;
    }
}
