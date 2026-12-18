using System.Net;
using System.Security.Claims;
using System.ComponentModel.DataAnnotations;
using CarLease.Api.Data;
using CarLease.Api.Models;
using CarLease.Api.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace CarLease.Api.Controllers;

[ApiController]
[Route("api/admin/dashboard")]
[Authorize(Policy = AdminAuthController.DashboardPolicy)]
public class AdminDashboardController(ApplicationDbContext db, AdminAccountService accounts, IWebHostEnvironment environment, IConfiguration configuration, BookingEmailNotificationService emailNotifications) : ControllerBase
{
    [HttpGet("booking-counts")]
    [ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
    public async Task<ActionResult<AdminBookingCounts>> GetBookingCounts(CancellationToken cancellationToken)
    {
        if (!AdminAccess.IsAvailable(environment, HttpContext)) return NotFound();

        var counts = await db.Bookings.AsNoTracking()
            .Where(booking => booking.Status == "PENDING_REVIEW" || booking.Status == "CONFIRMED" || booking.Status == "ACTIVE")
            .GroupBy(booking => booking.Status)
            .Select(group => new { Status = group.Key, Count = group.Count() })
            .ToDictionaryAsync(group => group.Status, group => group.Count, cancellationToken);

        return Ok(new AdminBookingCounts(
            counts.GetValueOrDefault("PENDING_REVIEW"),
            counts.GetValueOrDefault("CONFIRMED"),
            counts.GetValueOrDefault("ACTIVE")));
    }

    [HttpGet("operational-summary")]
    [ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
    public async Task<ActionResult<AdminOperationalSummary>> GetOperationalSummary(DateTimeOffset? startUtc, DateTimeOffset? endUtc, CancellationToken cancellationToken)
    {
        if (!AdminAccess.IsAvailable(environment, HttpContext)) return NotFound();
        if (startUtc is null || endUtc is null || endUtc <= startUtc || endUtc - startUtc > TimeSpan.FromHours(26))
            return BadRequest(new { message = "A valid local-day interval is required." });

        var start = startUtc.Value.UtcDateTime;
        var end = endUtc.Value.UtcDateTime;
        var bookings = await db.Bookings.AsNoTracking()
            .CountAsync(booking => booking.CreatedAtUtc >= start && booking.CreatedAtUtc < end, cancellationToken);
        var pickups = 0;
        var revenue = 0m;
        var scheduled = db.Bookings.AsNoTracking()
            .Where(booking => booking.PickupDateTime >= start && booking.PickupDateTime < end && booking.Status != "REJECTED" && booking.Status != CarLease.Api.Models.BookingStatuses.AutoRejected && booking.Status != CarLease.Api.Models.BookingStatuses.UserCancelled)
            .Select(booking => new { booking.Status, booking.EstimatedAmountDollars });
        await foreach (var booking in scheduled.AsAsyncEnumerable().WithCancellation(cancellationToken))
        {
            pickups++;
            if (booking.Status is "CONFIRMED" or "ACTIVE" or "COMPLETED") revenue += booking.EstimatedAmountDollars;
        }
        return Ok(new AdminOperationalSummary(bookings, pickups, revenue));
    }

    [HttpGet("bookings")]
    [ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
    public Task<ActionResult<List<AdminBooking>>> GetBookings(CancellationToken cancellationToken) => ListBookings(false, cancellationToken);

    [HttpGet("completed-bookings")]
    [ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
    public Task<ActionResult<List<AdminBooking>>> GetCompletedBookings(CancellationToken cancellationToken) => ListBookings(true, cancellationToken);

    private async Task<ActionResult<List<AdminBooking>>> ListBookings(bool completed, CancellationToken cancellationToken)
    {
        if (!AdminAccess.IsAvailable(environment, HttpContext)) return NotFound();

        var bookings = await db.Bookings.AsNoTracking()
            .Where(booking => completed ? booking.Status == "COMPLETED" : booking.Status != "COMPLETED")
            .OrderBy(booking => booking.Status == "PENDING_REVIEW" ? 0 : booking.Status == "CONFIRMED" ? 1 : booking.Status == "ACTIVE" ? 2 : 3)
            .ThenByDescending(booking => booking.PickupDateTime)
            .ThenBy(booking => booking.BookingReference)
            .Select(booking => new AdminBooking(booking.BookingReference, booking.Customer.CustomerName,
                booking.Customer.Phone, booking.PickupDateTime, booking.Pickup, booking.Via, booking.Dropoff,
                booking.VehicleType, booking.Status, booking.PassengerCount, booking.BaggageCount, booking.Preferences))
            .ToListAsync(cancellationToken);
        return Ok(bookings);
    }

    [HttpGet("email-notifications/failed")]
    [ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
    public async Task<ActionResult<List<FailedEmailNotification>>> GetFailedEmailNotifications(CancellationToken cancellationToken)
    {
        if (!AdminAccess.IsAvailable(environment, HttpContext)) return NotFound();

        var failed = await db.TransactionalEmailOutbox.AsNoTracking()
            .Where(item => item.Status == TransactionalEmailOutboxStatuses.Failed)
            .OrderByDescending(item => item.CreatedAtUtc)
            .Take(100)
            .Select(item => new { item.Id, item.BookingReference, item.EventType, item.Recipient, item.AttemptCount, item.LastError, item.CreatedAtUtc })
            .ToListAsync(cancellationToken);
        return Ok(failed.Select(item => new FailedEmailNotification(
            item.Id, item.BookingReference, item.EventType, BookingEmailNotificationService.MaskAddress(item.Recipient),
            item.AttemptCount, item.LastError, item.CreatedAtUtc)).ToList());
    }

    [HttpPut("bookings/{bookingReference}/status")]
    [Consumes("application/json")]
    [ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
    public async Task<IActionResult> UpdateStatus(string bookingReference, UpdateAdminBookingStatus request, CancellationToken cancellationToken)
    {
        if (!AdminAccess.IsAvailable(environment, HttpContext)) return NotFound();
        if (Request.Headers["X-Admin-Request"] != "booking-status" || !IsTrustedOrigin())
            return BadRequest(new { message = "A trusted admin request is required." });
        if (!Guid.TryParse(User.FindFirstValue(ClaimTypes.NameIdentifier), out var sessionId)) return Unauthorized();
        var session = await accounts.FindSessionAsync(sessionId, cancellationToken);
        if (session is null || session.AdminLogin.MustChangePassword) return Unauthorized();

        var allowed = (request.ExpectedStatus, request.Status) switch
        {
            ("PENDING_REVIEW", "CONFIRMED" or "REJECTED") => true,
            ("CONFIRMED", "ACTIVE" or "REJECTED") => true,
            ("ACTIVE", "COMPLETED") => true,
            _ => false
        };
        if (!allowed) return BadRequest(new { message = "This booking status transition is not allowed." });

        var bookingId = await db.Bookings.AsNoTracking().Where(booking => booking.BookingReference == bookingReference)
            .Select(booking => (Guid?)booking.Id).SingleOrDefaultAsync(cancellationToken);
        if (bookingId is null) return NotFound(new { message = "Booking not found." });

        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        var updated = await db.Bookings
            .Where(booking => booking.Id == bookingId && booking.Status == request.ExpectedStatus)
            .ExecuteUpdateAsync(setters => setters.SetProperty(booking => booking.Status, request.Status), cancellationToken);
        if (updated != 1) return Conflict(new { message = "The booking status has changed. Refresh and try again." });
        var booking = await db.Bookings.AsNoTracking().Include(item => item.Customer)
            .SingleAsync(item => item.Id == bookingId.Value, cancellationToken);
        db.BookingStatusHistories.Add(new BookingStatusHistory
        {
            BookingId = bookingId.Value,
            PreviousStatus = request.ExpectedStatus,
            NewStatus = request.Status,
            Reason = "ADMIN_STATUS_CHANGE",
            ChangedBy = $"ADMIN:{session.AdminLoginId}",
            ChangedAtUtc = DateTime.UtcNow
        });
        await emailNotifications.EnqueueStatusChangeAsync(
            db, booking, request.ExpectedStatus, request.Status, request.RejectionReason, cancellationToken);
        await db.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return NoContent();
    }

    private bool IsTrustedOrigin()
    {
        var value = Request.Headers.Origin.ToString();
        if (!Uri.TryCreate(value, UriKind.Absolute, out var origin) ||
            (origin.Scheme != Uri.UriSchemeHttp && origin.Scheme != Uri.UriSchemeHttps) ||
            !string.IsNullOrEmpty(origin.UserInfo) || origin.AbsolutePath != "/" ||
            !string.IsNullOrEmpty(origin.Query) || !string.IsNullOrEmpty(origin.Fragment)) return false;
        if (environment.IsDevelopment()) return IsLoopbackHost(Request.Host.Host) && IsLoopbackHost(origin.Host);
        return environment.IsStaging() &&
            Uri.TryCreate(configuration["Admin:AllowedOrigin"], UriKind.Absolute, out var frontend) &&
            frontend.Scheme == Uri.UriSchemeHttps && string.IsNullOrEmpty(frontend.UserInfo) &&
            frontend.AbsolutePath == "/" && string.IsNullOrEmpty(frontend.Query) && string.IsNullOrEmpty(frontend.Fragment) &&
            string.Equals(origin.GetLeftPart(UriPartial.Authority), frontend.GetLeftPart(UriPartial.Authority), StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsLoopbackHost(string host) =>
        string.Equals(host, "localhost", StringComparison.OrdinalIgnoreCase) ||
        (IPAddress.TryParse(host.Trim('[', ']'), out var address) && IPAddress.IsLoopback(address));
}

public record AdminBookingCounts(int PendingReview, int Confirmed, int Active);
public record AdminOperationalSummary(int Bookings, int Pickups, decimal EstimatedRevenueDollars);
public record AdminBooking(string BookingReference, string CustomerName, string Phone, DateTime PickupDateTime,
    string Pickup, string? Via, string Dropoff, string VehicleType, string Status, int PassengerCount, int BaggageCount, string? Preferences);
public record FailedEmailNotification(Guid Id, string BookingReference, string EventType, string MaskedRecipient,
    int AttemptCount, string? LastError, DateTime CreatedAtUtc);
public record UpdateAdminBookingStatus(string ExpectedStatus, string Status)
{
    [StringLength(1000)]
    public string? RejectionReason { get; init; }
}
