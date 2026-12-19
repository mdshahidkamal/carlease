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
        var bookings = 0;
        var bookingEstimates = 0m;
        var created = db.Bookings.AsNoTracking()
            .Where(booking => booking.CreatedAtUtc >= start && booking.CreatedAtUtc < end)
            .Select(booking => new { booking.Status, booking.EstimatedAmountDollars });
        await foreach (var booking in created.AsAsyncEnumerable().WithCancellation(cancellationToken))
        {
            bookings++;
            if (booking.Status is BookingStatuses.PendingReview or BookingStatuses.Confirmed or "ACTIVE" or "COMPLETED")
                bookingEstimates += booking.EstimatedAmountDollars;
        }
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
        return Ok(new AdminOperationalSummary(bookings, pickups, revenue, bookingEstimates));
    }

    [HttpGet("bookings")]
    [ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
    public Task<ActionResult<List<AdminBooking>>> GetBookings(CancellationToken cancellationToken) => ListBookings(cancellationToken);

    [HttpGet("completed-bookings")]
    [ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
    public async Task<ActionResult<List<AdminBooking>>> GetCompletedBookings(CancellationToken cancellationToken)
    {
        if (!AdminAccess.IsAvailable(environment, HttpContext)) return NotFound();

        var now = DateTime.UtcNow;
        var start = now.AddDays(-7);
        var completionTimes = db.BookingStatusHistories.AsNoTracking()
            .Where(history => history.NewStatus == "COMPLETED")
            .GroupBy(history => history.BookingId)
            .Select(group => new { BookingId = group.Key, CompletedAtUtc = group.Max(history => history.ChangedAtUtc) });
        var bookings = await (from booking in db.Bookings.AsNoTracking()
            join completion in completionTimes on booking.Id equals completion.BookingId
            where booking.Status == "COMPLETED" && completion.CompletedAtUtc >= start && completion.CompletedAtUtc <= now
            orderby completion.CompletedAtUtc descending, booking.BookingReference
            select new AdminBooking(booking.BookingReference, booking.Customer.CustomerName,
                booking.Customer.Phone, booking.PickupDateTime, booking.Pickup, booking.Via, booking.Dropoff,
                booking.VehicleType, booking.Status, booking.PassengerCount, booking.BaggageCount, booking.Preferences, booking.PaymentMethod)
                { CompletedAtUtc = completion.CompletedAtUtc }).ToListAsync(cancellationToken);
        return Ok(bookings);
    }

    private async Task<ActionResult<List<AdminBooking>>> ListBookings(CancellationToken cancellationToken)
    {
        if (!AdminAccess.IsAvailable(environment, HttpContext)) return NotFound();

        var bookings = await db.Bookings.AsNoTracking()
            .Where(booking => booking.Status != "COMPLETED")
            .OrderBy(booking => booking.Status == "PENDING_REVIEW" ? 0 : booking.Status == "CONFIRMED" ? 1 : booking.Status == "ACTIVE" ? 2 : 3)
            .ThenByDescending(booking => booking.PickupDateTime)
            .ThenBy(booking => booking.BookingReference)
            .Select(booking => new AdminBooking(booking.BookingReference, booking.Customer.CustomerName,
                booking.Customer.Phone, booking.PickupDateTime, booking.Pickup, booking.Via, booking.Dropoff,
                booking.VehicleType, booking.Status, booking.PassengerCount, booking.BaggageCount, booking.Preferences, booking.PaymentMethod))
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
        if (request.Status == "COMPLETED" && (request.Payment is null ||
            request.Payment.AmountDollars <= 0 || request.Payment.AmountDollars > 9999999999.99m ||
            decimal.Round(request.Payment.AmountDollars, 2) != request.Payment.AmountDollars ||
            !PaymentMethods.IsValid(request.Payment.Method)))
            return BadRequest(new { message = "Confirm the amount received and payment method before completing the ride." });
        if (request.Status != "COMPLETED" && request.Payment is not null)
            return BadRequest(new { message = "Payment confirmation is only accepted when completing a ride." });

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
        if (request.Payment is { } payment)
        {
            var receipt = new PaymentReceipt
            {
                BookingId = booking.Id,
                PaidAmountDollars = payment.AmountDollars,
                PaymentMethod = payment.Method,
                IssuedAtUtc = DateTime.UtcNow,
                IssuedByAdminId = session.AdminLoginId
            };
            receipt.ImageSvg = PaymentReceiptImage.Create(booking, receipt.Id, receipt.PaidAmountDollars, receipt.PaymentMethod, receipt.IssuedAtUtc);
            db.PaymentReceipts.Add(receipt);
        }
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

    private bool IsTrustedOrigin() => AdminAccess.IsTrustedOrigin(environment, HttpContext, configuration);
}

public record AdminBookingCounts(int PendingReview, int Confirmed, int Active);
public record AdminOperationalSummary(int Bookings, int Pickups, decimal EstimatedRevenueDollars, decimal NewBookingEstimatesDollars);
public record AdminBooking(string BookingReference, string CustomerName, string Phone, DateTime PickupDateTime,
    string Pickup, string? Via, string Dropoff, string VehicleType, string Status, int PassengerCount, int BaggageCount, string? Preferences, string? PaymentMethod)
{
    public DateTime? CompletedAtUtc { get; init; }
}
public record FailedEmailNotification(Guid Id, string BookingReference, string EventType, string MaskedRecipient,
    int AttemptCount, string? LastError, DateTime CreatedAtUtc);
public record UpdateAdminBookingStatus(string ExpectedStatus, string Status)
{
    [StringLength(1000)]
    public string? RejectionReason { get; init; }
    public ConfirmedPayment? Payment { get; init; }
}
public record ConfirmedPayment(decimal AmountDollars, string Method);
