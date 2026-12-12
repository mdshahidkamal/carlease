namespace CarLease.Api.Models;

public static class BookingStatuses
{
    public const string PendingReview = "PENDING_REVIEW";
    public const string Confirmed = "CONFIRMED";
    public const string AutoRejected = "AUTO_REJECTED";
    public const string UserCancelled = "USER_CANCELLED";
}
