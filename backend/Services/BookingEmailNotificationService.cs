using CarLease.Api.Data;
using CarLease.Api.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using System.Net.Mail;
using System.Text.Json;

namespace CarLease.Api.Services;

public sealed class BookingEmailNotificationService(
    IOptions<EmailNotificationOptions> options,
    BookingEmailTemplateService templates,
    ILogger<BookingEmailNotificationService> logger)
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    private readonly EmailNotificationOptions settings = options.Value;

    public Task<bool> EnqueuePaymentReceiptAsync(
        ApplicationDbContext db, Booking booking, PaymentReceipt receipt, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!settings.TransactionalNotificationsEnabled)
            return Task.FromResult(false);

        if (!TryNormalizeAddress(booking.Customer.Email, out var recipient))
        {
            logger.LogWarning("Skipping payment receipt email. BookingReference {BookingReference} Recipient {Recipient}",
                booking.BookingReference, MaskAddress(booking.Customer.Email));
            return Task.FromResult(false);
        }

        if (string.IsNullOrWhiteSpace(receipt.HtmlContent))
            throw new InvalidOperationException("The payment receipt HTML is missing.");
        var snapshot = new PaymentReceiptEmailSnapshot(booking.BookingReference, booking.Customer.CustomerName, HtmlContent: receipt.HtmlContent);
        var createdAtUtc = DateTime.UtcNow;
        db.TransactionalEmailOutbox.Add(new TransactionalEmailOutbox
        {
            EventKey = $"{booking.Id:N}:{BookingEmailEventTypes.PaymentReceipt}:{Guid.NewGuid():N}",
            BookingId = booking.Id,
            BookingReference = booking.BookingReference,
            EventType = BookingEmailEventTypes.PaymentReceipt,
            Recipient = recipient,
            Subject = templates.GetPaymentReceiptSubject(snapshot.BookingReference),
            Payload = JsonSerializer.Serialize(snapshot, JsonOptions),
            CreatedAtUtc = createdAtUtc,
            NextAttemptAtUtc = createdAtUtc
        });
        logger.LogInformation("Queued payment receipt email. BookingReference {BookingReference} Recipient {Recipient} CreatedAtUtc {CreatedAtUtc}",
            booking.BookingReference, MaskAddress(recipient), createdAtUtc);
        return Task.FromResult(true);
    }

    public Task EnqueueBookingCreatedAsync(ApplicationDbContext db, Booking booking, CancellationToken cancellationToken) =>
        EnqueueAsync(db, booking, BookingEmailEventTypes.BookingCreated, string.Empty, booking.Status, null,
            [booking.Customer.Email, settings.AdminNotificationEmail], cancellationToken);

    public Task EnqueueStatusChangeAsync(
        ApplicationDbContext db,
        Booking booking,
        string previousStatus,
        string currentStatus,
        string? rejectionReason,
        CancellationToken cancellationToken)
    {
        var eventType = (previousStatus, currentStatus) switch
        {
            (BookingStatuses.PendingReview or BookingStatuses.Confirmed, BookingStatuses.UserCancelled) => BookingEmailEventTypes.UserCancelled,
            (BookingStatuses.PendingReview or BookingStatuses.Confirmed, "REJECTED") => BookingEmailEventTypes.AdminRejected,
            (BookingStatuses.PendingReview, BookingStatuses.Confirmed) => BookingEmailEventTypes.AdminConfirmed,
            (BookingStatuses.Confirmed, "ACTIVE") => BookingEmailEventTypes.RideActivated,
            ("ACTIVE", "COMPLETED") => BookingEmailEventTypes.RideCompleted,
            _ => null
        };
        if (eventType is null)
            return Task.CompletedTask;

        var recipients = eventType is BookingEmailEventTypes.UserCancelled
            ? new[] { booking.Customer.Email, settings.AdminNotificationEmail }
            : new[] { booking.Customer.Email };
        return EnqueueAsync(db, booking, eventType, previousStatus, currentStatus, rejectionReason, recipients, cancellationToken);
    }

    private async Task EnqueueAsync(
        ApplicationDbContext db,
        Booking booking,
        string eventType,
        string previousStatus,
        string currentStatus,
        string? rejectionReason,
        IEnumerable<string?> recipients,
        CancellationToken cancellationToken)
    {
        if (!settings.TransactionalNotificationsEnabled)
            return;

        var snapshot = new BookingEmailSnapshot(
            booking.BookingReference,
            booking.Customer.CustomerName,
            booking.Pickup,
            booking.Via,
            booking.Dropoff,
            DateTime.SpecifyKind(booking.PickupDateTime, DateTimeKind.Utc),
            booking.PickupTimeZoneId,
            booking.VehicleType,
            booking.PassengerCount,
            booking.KidsCount,
            booking.BaggageCount,
            booking.EstimatedDistanceMiles,
            previousStatus,
            currentStatus,
            string.IsNullOrWhiteSpace(rejectionReason) ? null : rejectionReason.Trim());
        var subject = templates.GetSubject(eventType, snapshot);
        var payload = JsonSerializer.Serialize(snapshot, JsonOptions);

        foreach (var recipientValue in recipients)
        {
            if (!TryNormalizeAddress(recipientValue, out var recipient))
            {
                var skipReason = string.IsNullOrWhiteSpace(recipientValue) ? "Missing recipient" : "Invalid recipient address";
                logger.LogWarning(
                    "Skipping booking email. BookingReference {BookingReference} EventType {EventType} Recipient {Recipient} SkipReason {SkipReason} SkippedAtUtc {SkippedAtUtc}",
                    booking.BookingReference, eventType, MaskAddress(recipientValue), skipReason, DateTime.UtcNow);
                continue;
            }

            var eventKey = $"{booking.Id:N}:{eventType}:{recipient.ToLowerInvariant()}";
            if (db.ChangeTracker.Entries<TransactionalEmailOutbox>()
                .Any(entry => entry.State != EntityState.Deleted && entry.Entity.EventKey == eventKey))
                continue;
            if (await db.TransactionalEmailOutbox.AnyAsync(item => item.EventKey == eventKey, cancellationToken))
                continue;

            var createdAtUtc = DateTime.UtcNow;
            db.TransactionalEmailOutbox.Add(new TransactionalEmailOutbox
            {
                EventKey = eventKey,
                BookingId = booking.Id,
                BookingReference = booking.BookingReference,
                EventType = eventType,
                Recipient = recipient,
                Subject = subject,
                Payload = payload,
                CreatedAtUtc = createdAtUtc,
                NextAttemptAtUtc = createdAtUtc
            });
            logger.LogInformation(
                "Queued booking email. BookingReference {BookingReference} EventType {EventType} Recipient {Recipient} NotificationStatus {NotificationStatus} CreatedAtUtc {CreatedAtUtc}",
                booking.BookingReference, eventType, MaskAddress(recipient), TransactionalEmailOutboxStatuses.Pending, createdAtUtc);
        }
    }

    public static bool TryNormalizeAddress(string? value, out string address)
    {
        address = string.Empty;
        if (!MailAddress.TryCreate(value?.Trim(), out var parsed) || parsed.Address.Length > 254)
            return false;
        address = parsed.Address;
        return true;
    }

    public static string MaskAddress(string? address)
    {
        if (!TryNormalizeAddress(address, out var normalized))
            return "[invalid or missing]";
        var separator = normalized.LastIndexOf('@');
        if (separator <= 0 || separator == normalized.Length - 1)
            return "[invalid or missing]";
        return $"{normalized[0]}***{normalized[separator..]}";
    }
}
