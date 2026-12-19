using CarLease.Api.Data;
using CarLease.Api.DTOs;
using CarLease.Api.Models;
using CarLease.Api.Services;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using System.Security.Cryptography;

namespace CarLease.Api.Controllers;

[ApiController]
[Route("api/[controller]")]
public class BookingsController(ApplicationDbContext db, BookingEmailNotificationService emailNotifications) : ControllerBase
{
    private const int MinimumLeadHours = 24;

    [HttpGet]
    [ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
    public async Task<ActionResult<List<CustomerBookingSummary>>> GetMyBookings(CancellationToken cancellationToken)
    {
        var session = await FindSessionAsync(cancellationToken);
        if (session is null)
            return Unauthorized(new { message = "Please sign in to view your bookings." });

        var bookings = await db.Bookings.AsNoTracking()
            .Where(x => x.CustomerId == session.CustomerId && x.Status != "COMPLETED" && x.Status != BookingStatuses.UserCancelled)
            .OrderByDescending(x => db.BookingStatusHistories
                .Where(history => history.BookingId == x.Id)
                .Max(history => (DateTime?)history.ChangedAtUtc) ?? x.CreatedAtUtc)
            .ThenByDescending(x => x.CreatedAtUtc).ThenBy(x => x.BookingReference)
            .Take(5)
            .Select(x => new CustomerBookingSummary(x.BookingReference, x.PickupDateTime, x.Status))
            .ToListAsync(cancellationToken);
        return Ok(bookings);
    }

    [HttpGet("receipts")]
    [ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
    public async Task<IActionResult> GetMyReceipts(CancellationToken cancellationToken)
    {
        var session = await FindSessionAsync(cancellationToken);
        if (session is null) return Unauthorized(new { message = "Please sign in to view your receipts." });
        var receipts = await db.PaymentReceipts.AsNoTracking()
            .Where(x => x.Booking.CustomerId == session.CustomerId && x.Booking.Status == "COMPLETED" && x.Booking.ActualAmountDollars != null)
            .OrderByDescending(x => x.IssuedAtUtc)
            .Select(x => new { x.Booking.BookingReference, x.IssuedAtUtc, HasHtmlReceipt = x.HtmlContent != null })
            .ToListAsync(cancellationToken);
        return Ok(receipts);
    }

    [HttpGet("{bookingReference}/receipt/html")]
    [ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
    public async Task<IActionResult> GetMyReceiptHtml(string bookingReference, bool download, CancellationToken cancellationToken)
    {
        var session = await FindSessionAsync(cancellationToken);
        if (session is null) return Unauthorized(new { message = "Please sign in to view your receipt." });
        var html = await db.PaymentReceipts.AsNoTracking()
            .Where(x => x.Booking.CustomerId == session.CustomerId && x.Booking.BookingReference == bookingReference && x.Booking.Status == "COMPLETED" && x.Booking.ActualAmountDollars != null)
            .Select(x => x.HtmlContent).SingleOrDefaultAsync(cancellationToken);
        if (html is null) return NotFound(new { message = "An HTML receipt is not available." });
        return ReceiptHtmlResponse.Create(Response, html, bookingReference, download);
    }

    [HttpGet("{bookingReference}")]
    [ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
    public async Task<ActionResult<CustomerBookingDetails>> GetMyBooking(string bookingReference, CancellationToken cancellationToken)
    {
        var session = await FindSessionAsync(cancellationToken);
        if (session is null)
            return Unauthorized(new { message = "Please sign in to view your bookings." });

        var booking = await db.Bookings.AsNoTracking()
            .Where(x => x.CustomerId == session.CustomerId && x.BookingReference == bookingReference)
            .Select(x => new CustomerBookingDetails(x.BookingReference, x.Pickup, x.Via, x.Dropoff, x.PickupDateTime, x.Status,
                x.VehicleType, x.PassengerCount, x.KidsCount, x.BaggageCount,
                x.EstimatedDistanceMiles, x.EstimatedAmountDollars, x.Preferences, x.PaymentMethod))
            .SingleOrDefaultAsync(cancellationToken);
        return booking is null ? NotFound(new { message = "Booking not found." }) : Ok(booking);
    }

    [HttpPost("{bookingReference}/cancel")]
    [Consumes("application/json")]
    public async Task<IActionResult> Cancel(string bookingReference, CancelBookingRequest request, CancellationToken cancellationToken)
    {
        var session = await FindSessionAsync(cancellationToken);
        if (session is null)
            return Unauthorized(new { message = "Please sign in to cancel this ride." });

        var booking = await db.Bookings.AsNoTracking().Include(x => x.Customer)
            .SingleOrDefaultAsync(x => x.CustomerId == session.CustomerId && x.BookingReference == bookingReference, cancellationToken);
        if (booking is null) return NotFound(new { message = "Booking not found." });
        if (booking.Status != request.ExpectedStatus)
            return Conflict(new { message = "The booking status has changed. Refresh and review the latest status." });
        if (booking.Status is not (BookingStatuses.PendingReview or BookingStatuses.Confirmed))
            return BadRequest(new { message = "This ride can no longer be cancelled." });

        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        var updated = await db.Bookings
            .Where(x => x.Id == booking.Id && x.CustomerId == session.CustomerId && x.Status == request.ExpectedStatus)
            .ExecuteUpdateAsync(setters => setters.SetProperty(x => x.Status, BookingStatuses.UserCancelled), cancellationToken);
        if (updated != 1)
            return Conflict(new { message = "The booking status has changed. Refresh and review the latest status." });

        db.BookingStatusHistories.Add(new BookingStatusHistory
        {
            BookingId = booking.Id,
            PreviousStatus = booking.Status,
            NewStatus = BookingStatuses.UserCancelled,
            Reason = "CUSTOMER_CANCELLATION",
            ChangedBy = $"CUSTOMER:{session.CustomerId}",
            ChangedAtUtc = DateTime.UtcNow
        });
        await emailNotifications.EnqueueStatusChangeAsync(
            db, booking, booking.Status, BookingStatuses.UserCancelled, null, cancellationToken);
        await db.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return NoContent();
    }

    [HttpPost]
    public async Task<ActionResult<CreateBookingResponse>> Create(CreateBookingRequest request, CancellationToken cancellationToken)
    {
        var session = await FindSessionAsync(cancellationToken);
        if (session is null)
            return Unauthorized(new { message = "Please sign in before creating a booking." });
        var now = DateTime.UtcNow;

        if (request.EstimatedDistanceMiles is null or < 0 or > 9999999999.99m)
            return BadRequest(new { message = "A valid driving distance is required." });

        if (request.PickupAtUtc is null)
            return BadRequest(new { message = "Select a pickup date and time." });
        var pickupDateTime = request.PickupAtUtc.Value.UtcDateTime;
        var earliest = now.AddHours(MinimumLeadHours);
        var earliestMinute = new DateTime(earliest.Year, earliest.Month, earliest.Day, earliest.Hour, earliest.Minute, 0, DateTimeKind.Utc);
        if (pickupDateTime < earliestMinute)
            return BadRequest(new { message = $"Pickups must be booked at least {MinimumLeadHours} hours in advance." });

        if (request.PassengerCount is < 1 or > 12)
            return BadRequest(new { message = "Please enter a valid passenger count." });
        if (request.BaggageCount is null or < 0 or > 30)
            return BadRequest(new { message = "Please enter a valid baggage count." });
        if (!PaymentMethods.IsValid(request.PaymentMethod))
            return BadRequest(new { message = "Please select Cash, Zelle, or Credit Card as the payment method." });
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        var vehicles = db.Database.IsNpgsql()
            ? db.Vehicles.FromSqlInterpolated($"SELECT * FROM \"Vehicles\" WHERE \"Id\" = {request.VehicleId} FOR UPDATE")
            : db.Vehicles.Where(x => x.Id == request.VehicleId);
        var vehicle = await vehicles.AsNoTracking().SingleOrDefaultAsync(cancellationToken);
        if (vehicle is null || !vehicle.IsActive)
            return BadRequest(new { message = "Please select an available vehicle." });
        if (request.PassengerCount > vehicle.PassengerCapacity)
            return BadRequest(new { message = $"The selected vehicle supports no more than {vehicle.PassengerCapacity} passengers." });
        if (request.BaggageCount.Value > vehicle.LuggageCapacity)
            return BadRequest(new { message = $"The selected vehicle supports no more than {vehicle.LuggageCapacity} bags." });
        if (vehicle.RatePerMile is null or <= 0)
            return BadRequest(new { message = "Pricing is not available for the selected vehicle. Please select another vehicle or contact us." });
        var distanceMiles = Math.Round(request.EstimatedDistanceMiles.Value, 2, MidpointRounding.AwayFromZero);
        var estimatedAmount = Math.Round(distanceMiles * vehicle.RatePerMile.Value, 2, MidpointRounding.AwayFromZero);
        if (estimatedAmount > 9999999999.99m)
            return BadRequest(new { message = "The estimated amount exceeds the supported limit. Please contact us." });
        var pickupTimeZoneId = request.PickupTimeZoneId?.Trim();
        if (!string.IsNullOrEmpty(pickupTimeZoneId) && !BookingTimeZone.TryFind(pickupTimeZoneId, out _))
            return BadRequest(new { message = "Please provide a valid pickup time zone." });

        var booking = new Booking
        {
            Customer = session.Customer, Pickup = request.Pickup.Trim(), PickupPlaceId = request.PickupPlaceId,
            PickupLatitude = request.PickupLatitude, PickupLongitude = request.PickupLongitude,
            Via = string.IsNullOrWhiteSpace(request.Via) ? null : request.Via.Trim(),
            Dropoff = request.Dropoff.Trim(), DropoffPlaceId = request.DropoffPlaceId,
            DropoffLatitude = request.DropoffLatitude, DropoffLongitude = request.DropoffLongitude,
            EstimatedDistanceMiles = distanceMiles,
            EstimatedAmountDollars = estimatedAmount,
            PickupDateTime = pickupDateTime,
            PickupTimeZoneId = string.IsNullOrEmpty(pickupTimeZoneId) ? null : pickupTimeZoneId,
            PaymentMethod = request.PaymentMethod,
            VehicleId = vehicle.Id, VehicleType = vehicle.VehicleName,
            PassengerCount = request.PassengerCount, KidsCount = request.KidsCount, BaggageCount = request.BaggageCount.Value,
            Preferences = request.Preferences?.Trim()
        };

        db.Bookings.Add(booking);
        const int maxReferenceAttempts = 12;
        for (var attempt = 0; attempt < maxReferenceAttempts; attempt++)
        {
            booking.BookingReference = CreateReference();
            try
            {
                await emailNotifications.EnqueueBookingCreatedAsync(db, booking, cancellationToken);
                await db.SaveChangesAsync(cancellationToken);
                await transaction.CommitAsync(cancellationToken);
                return StatusCode(StatusCodes.Status201Created, new CreateBookingResponse(booking.Id, booking.BookingReference, booking.Status));
            }
            catch (DbUpdateException ex) when (IsBookingReferenceConflict(ex) && attempt < maxReferenceAttempts - 1)
            {
                foreach (var entry in db.ChangeTracker.Entries<TransactionalEmailOutbox>().Where(entry => entry.State == EntityState.Added).ToList())
                    entry.State = EntityState.Detached;
                db.Entry(booking).State = EntityState.Added;
            }
        }

        return StatusCode(StatusCodes.Status500InternalServerError, new { message = "Could not generate a unique booking reference. Please try again." });
    }

    private Task<CustomerSession?> FindSessionAsync(CancellationToken cancellationToken)
    {
        var token = Request.Cookies[AuthController.SessionCookieName];
        if (string.IsNullOrEmpty(token)) return Task.FromResult<CustomerSession?>(null);
        var hash = AuthTokenHash.HashSessionToken(token);
        var now = DateTime.UtcNow;
        return db.CustomerSessions.Include(x => x.Customer)
            .SingleOrDefaultAsync(x => x.TokenHash == hash && x.RevokedAtUtc == null && x.ExpiresAtUtc > now, cancellationToken);
    }

    private static string CreateReference()
    {
        const string prefix = "RL";
        const string alphabet = "ABCDEFGHJKLMNPQRSTUVWXYZ23456789";
        Span<char> chars = stackalloc char[6];
        chars[0] = prefix[0];
        chars[1] = prefix[1];
        for (var index = 2; index < chars.Length; index++)
            chars[index] = alphabet[RandomNumberGenerator.GetInt32(alphabet.Length)];
        return new string(chars);
    }

    private static bool IsBookingReferenceConflict(DbUpdateException ex)
    {
        if (ex.InnerException is PostgresException postgresException)
            return postgresException.SqlState == PostgresErrorCodes.UniqueViolation
                && string.Equals(postgresException.ConstraintName, "IX_Bookings_BookingReference", StringComparison.Ordinal);

        var message = ex.InnerException?.Message ?? ex.Message;
        return message.Contains("IX_Bookings_BookingReference", StringComparison.OrdinalIgnoreCase)
            || (message.Contains("BookingReference", StringComparison.OrdinalIgnoreCase)
                && message.Contains("UNIQUE", StringComparison.OrdinalIgnoreCase));
    }
}
