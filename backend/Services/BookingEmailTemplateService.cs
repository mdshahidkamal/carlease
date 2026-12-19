using CarLease.Api.Models;
using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json;

namespace CarLease.Api.Services;

public sealed class BookingEmailTemplateService
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    public string GetSubject(string eventType, BookingEmailSnapshot booking) => eventType switch
    {
        BookingEmailEventTypes.BookingCreated => $"Royal Limo Service – Your Ride Request Has Been Received ({booking.BookingReference})",
        BookingEmailEventTypes.UserCancelled => $"Royal Limo Service – Your Ride Has Been Cancelled ({booking.BookingReference})",
        BookingEmailEventTypes.AdminRejected => $"Royal Limo Service – Update on Your Ride Request ({booking.BookingReference})",
        BookingEmailEventTypes.AdminConfirmed => $"Royal Limo Service – Your Ride Is Confirmed ({booking.BookingReference})",
        BookingEmailEventTypes.RideActivated => $"Royal Limo Service – Your Ride Is Now Active ({booking.BookingReference})",
        BookingEmailEventTypes.RideCompleted => $"Royal Limo Service – Thank You for Riding With Us ({booking.BookingReference})",
        _ => throw new ArgumentOutOfRangeException(nameof(eventType), eventType, "Unknown booking email event type.")
    };

    public string GetPaymentReceiptSubject(string bookingReference) =>
        $"Royal Limo Service – Your Payment Receipt ({bookingReference})";

    public RenderedBookingEmail Render(string eventType, string payload)
    {
        if (eventType == BookingEmailEventTypes.PaymentReceipt)
        {
            var receipt = JsonSerializer.Deserialize<PaymentReceiptEmailSnapshot>(payload, JsonOptions)
                ?? throw new InvalidOperationException("The payment receipt email payload is empty.");
            var receiptSubject = GetPaymentReceiptSubject(receipt.BookingReference);
            var receiptContent = new EmailContentParts(receipt.CustomerName,
                "Thank you for choosing Royal Limo Service.",
                "Please find your payment receipt attached.",
                "Thank you for riding with us.",
                [("Booking Reference", receipt.BookingReference)]);
            var attachment = !string.IsNullOrWhiteSpace(receipt.HtmlContent)
                ? new TransactionalEmailAttachment("payment-receipt.html", "text/html", Encoding.UTF8.GetBytes(receipt.HtmlContent))
                : receipt.PdfContent is { Length: > 0 }
                    ? new TransactionalEmailAttachment("payment-receipt.pdf", "application/pdf", receipt.PdfContent)
                    : !string.IsNullOrWhiteSpace(receipt.ImageSvg)
                        ? new TransactionalEmailAttachment("payment-receipt.svg", "image/svg+xml", Encoding.UTF8.GetBytes(receipt.ImageSvg))
                        : throw new InvalidOperationException("The payment receipt attachment is missing.");
            return new RenderedBookingEmail(receiptSubject, BuildHtml(receiptSubject, receiptContent),
                BuildText(receiptSubject, receiptContent), attachment);
        }

        var booking = JsonSerializer.Deserialize<BookingEmailSnapshot>(payload, JsonOptions)
            ?? throw new InvalidOperationException("The booking email payload is empty.");
        var subject = GetSubject(eventType, booking);
        var content = BuildContent(eventType, booking);
        return new RenderedBookingEmail(subject, BuildHtml(subject, content), BuildText(subject, content));
    }

    private static EmailContentParts BuildContent(string eventType, BookingEmailSnapshot booking)
    {
        var rows = new List<(string Label, string Value)> { ("Booking Reference", booking.BookingReference) };
        string greeting;
        string message;
        string closing;

        switch (eventType)
        {
            case BookingEmailEventTypes.BookingCreated:
                rows.Add(("Booking Status", "Pending Review"));
                rows.Add(("Pickup Date", FormatDate(booking)));
                rows.Add(("Pickup Time", FormatPickupTime(booking)));
                rows.Add(("Pickup Location", booking.Pickup));
                rows.Add(("Via", string.IsNullOrWhiteSpace(booking.Via) ? "None specified" : booking.Via));
                rows.Add(("Drop-off Location", booking.Dropoff));
                rows.Add(("Vehicle", booking.VehicleName));
                rows.Add(("Passengers", booking.PassengerCount.ToString(CultureInfo.InvariantCulture)));
                rows.Add(("Children", booking.ChildrenCount.ToString(CultureInfo.InvariantCulture)));
                rows.Add(("Baggage", booking.BaggageCount.ToString(CultureInfo.InvariantCulture)));
                rows.Add(("Estimated Distance", FormatDistance(booking.EstimatedDistanceMiles)));
                greeting = "Thank you for choosing Royal Limo Service.";
                message = "We have successfully received your ride booking request. Our team will review your booking and notify you once it has been confirmed.";
                closing = "Thank you for choosing Royal Limo Service.";
                break;
            case BookingEmailEventTypes.UserCancelled:
                rows.Add(("Previous Status", FormatStatus(booking.PreviousStatus)));
                rows.Add(("Current Status", "Cancelled by You"));
                rows.Add(("Pickup Date", FormatDate(booking)));
                rows.Add(("Pickup Time", FormatPickupTime(booking)));
                rows.Add(("Pickup Location", booking.Pickup));
                rows.Add(("Destination", booking.Dropoff));
                rows.Add(("Vehicle", booking.VehicleName));
                greeting = "This is to confirm that your ride booking has been successfully cancelled.";
                message = "Your cancellation has been recorded successfully.";
                closing = "Thank you for considering Royal Limo Service.";
                break;
            case BookingEmailEventTypes.AdminRejected:
                rows.Add(("Previous Status", FormatStatus(booking.PreviousStatus)));
                rows.Add(("Current Status", "Rejected"));
                rows.Add(("Pickup Date", FormatDate(booking)));
                rows.Add(("Pickup Location", booking.Pickup));
                rows.Add(("Destination", booking.Dropoff));
                if (!string.IsNullOrWhiteSpace(booking.RejectionReason))
                    rows.Add(("Reason for rejection", booking.RejectionReason));
                greeting = "Thank you for choosing Royal Limo Service.";
                message = "Unfortunately, we are unable to accept your ride booking request. We apologise for the inconvenience. Please contact Royal Limo Service if you require further assistance.";
                closing = string.Empty;
                break;
            case BookingEmailEventTypes.AdminConfirmed:
                rows.Add(("Booking Status", "Confirmed"));
                rows.Add(("Pickup Date", FormatDate(booking)));
                rows.Add(("Pickup Time", FormatPickupTime(booking)));
                rows.Add(("Pickup Location", booking.Pickup));
                rows.Add(("Destination", booking.Dropoff));
                rows.Add(("Vehicle", booking.VehicleName));
                rows.Add(("Passengers", booking.PassengerCount.ToString(CultureInfo.InvariantCulture)));
                rows.Add(("Baggage", booking.BaggageCount.ToString(CultureInfo.InvariantCulture)));
                greeting = "Good news!";
                message = "Your ride booking has been successfully reviewed and confirmed by Royal Limo Service. Your booking is now confirmed.";
                closing = "We look forward to serving you.";
                break;
            case BookingEmailEventTypes.RideActivated:
                rows.Add(("Booking Status", "Active"));
                rows.Add(("Pickup Date", FormatDate(booking)));
                rows.Add(("Pickup Time", FormatPickupTime(booking)));
                rows.Add(("Pickup Location", booking.Pickup));
                rows.Add(("Destination", booking.Dropoff));
                rows.Add(("Vehicle", booking.VehicleName));
                greeting = "Your ride booking has now been activated by Royal Limo Service.";
                message = "Your ride is now marked as ACTIVE in our booking system.";
                closing = "Thank you for choosing Royal Limo Service.";
                break;
            case BookingEmailEventTypes.RideCompleted:
                rows.Add(("Booking Status", "Completed"));
                rows.Add(("Pickup Date", FormatDate(booking)));
                rows.Add(("Pickup Location", booking.Pickup));
                rows.Add(("Destination", booking.Dropoff));
                rows.Add(("Vehicle", booking.VehicleName));
                rows.Add(("Estimated Distance", FormatDistance(booking.EstimatedDistanceMiles)));
                greeting = "We are pleased to inform you that your ride has been successfully completed.";
                message = "We hope you enjoyed your journey.";
                closing = "Thank you for choosing Royal Limo Service. We look forward to serving you again.";
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(eventType), eventType, "Unknown booking email event type.");
        }

        return new EmailContentParts(booking.CustomerName, greeting, message, closing, rows);
    }

    private static string BuildHtml(string subject, EmailContentParts content)
    {
        var rows = new StringBuilder();
        foreach (var (label, value) in content.Rows)
        {
            rows.Append("<tr><td style=\"padding:12px 14px;border-bottom:1px solid #333;color:#d4af62;font-weight:600;\">")
                .Append(WebUtility.HtmlEncode(label))
                .Append("</td><td style=\"padding:12px 14px;border-bottom:1px solid #333;color:#f5f2eb;\">")
                .Append(WebUtility.HtmlEncode(value))
                .Append("</td></tr>");
        }

        var extra = string.IsNullOrWhiteSpace(content.Closing)
            ? string.Empty
            : $"<p style=\"margin:24px 0 0;color:#e8e4dc;line-height:1.6;\">{WebUtility.HtmlEncode(content.Closing)}</p>";
        return $"""
            <!doctype html>
            <html lang="en">
            <head><meta charset="utf-8"><meta name="viewport" content="width=device-width,initial-scale=1"><title>{WebUtility.HtmlEncode(subject)}</title></head>
            <body style="margin:0;padding:0;background:#111;color:#f5f2eb;font-family:Arial,Helvetica,sans-serif;">
            <table role="presentation" width="100%" cellspacing="0" cellpadding="0" border="0" style="background:#111;padding:24px 10px;"><tr><td align="center">
            <table role="presentation" width="600" cellspacing="0" cellpadding="0" border="0" style="width:100%;max-width:600px;background:#1b1b1b;border:1px solid #38332a;">
            <tr><td style="padding:28px 24px;text-align:center;border-bottom:3px solid #b3262d;">
            <div style="display:inline-block;padding:8px 12px;border:1px solid #d4af62;color:#d4af62;font-size:13px;font-weight:bold;letter-spacing:3px;">RLS</div>
            <div style="margin-top:12px;color:#fff;font-size:22px;font-weight:700;letter-spacing:1px;">Royal Limo Service</div>
            <div style="margin-top:5px;color:#d4af62;font-size:12px;letter-spacing:2px;">Luxury Chauffeur Services</div>
            </td></tr>
            <tr><td style="padding:28px 24px;">
            <h1 style="margin:0 0 20px;color:#d4af62;font-size:21px;line-height:1.35;">{WebUtility.HtmlEncode(subject)}</h1>
            <p style="margin:0 0 14px;color:#f5f2eb;line-height:1.6;">Dear {WebUtility.HtmlEncode(content.CustomerName)},</p>
            <p style="margin:0 0 14px;color:#e8e4dc;line-height:1.6;">{WebUtility.HtmlEncode(content.Greeting)}</p>
            <p style="margin:0 0 20px;color:#e8e4dc;line-height:1.6;">{WebUtility.HtmlEncode(content.Message)}</p>
            <table role="presentation" width="100%" cellspacing="0" cellpadding="0" border="0" style="border-collapse:collapse;background:#242424;">{rows}</table>
            {extra}
            </td></tr>
            <tr><td style="padding:22px 24px;text-align:center;border-top:1px solid #38332a;color:#c7c2b9;font-size:12px;line-height:1.7;">
            <strong style="color:#fff;">Royal Limo Service</strong><br><a href="mailto:alerts@royallimoservice.us" style="color:#d4af62;">alerts@royallimoservice.us</a><br><a href="https://royallimoservice.us" style="color:#d4af62;">royallimoservice.us</a><br>© {DateTime.UtcNow.Year} Royal Limo Service. All rights reserved.
            </td></tr></table>
            </td></tr></table>
            </body></html>
            """;
    }

    private static string BuildText(string subject, EmailContentParts content)
    {
        var text = new StringBuilder()
            .AppendLine(subject)
            .AppendLine()
            .AppendLine($"Dear {content.CustomerName},")
            .AppendLine()
            .AppendLine(content.Greeting)
            .AppendLine()
            .AppendLine(content.Message)
            .AppendLine()
            .AppendLine("Booking details:");
        foreach (var (label, value) in content.Rows)
            text.AppendLine($"{label}: {value}");
        if (!string.IsNullOrWhiteSpace(content.Closing))
            text.AppendLine().AppendLine(content.Closing);
        return text.AppendLine().AppendLine("Royal Limo Service")
            .AppendLine("Luxury Chauffeur Services")
            .AppendLine("alerts@royallimoservice.us")
            .AppendLine("https://royallimoservice.us")
            .ToString();
    }

    private static string FormatDate(BookingEmailSnapshot booking) => GetPickupTime(booking).ToString("dddd, dd MMMM yyyy", CultureInfo.InvariantCulture);

    private static string FormatPickupTime(BookingEmailSnapshot booking)
    {
        var pickupTime = GetPickupTime(booking);
        if (!BookingTimeZone.TryFind(booking.PickupTimeZoneId, out var timeZone))
            return pickupTime.ToString("h:mm tt 'UTC'", CultureInfo.InvariantCulture);

        var offset = timeZone.GetUtcOffset(DateTime.SpecifyKind(booking.PickupDateTime, DateTimeKind.Utc));
        var offsetSign = offset < TimeSpan.Zero ? "-" : "+";
        return $"{pickupTime.ToString("h:mm tt", CultureInfo.InvariantCulture)} (UTC{offsetSign}{offset.Duration().ToString(@"hh\:mm", CultureInfo.InvariantCulture)})";
    }

    private static DateTime GetPickupTime(BookingEmailSnapshot booking)
    {
        var pickupUtc = DateTime.SpecifyKind(booking.PickupDateTime, DateTimeKind.Utc);
        return BookingTimeZone.TryFind(booking.PickupTimeZoneId, out var timeZone)
            ? TimeZoneInfo.ConvertTimeFromUtc(pickupUtc, timeZone)
            : pickupUtc;
    }

    private static string FormatDistance(decimal? distance) => distance is null
        ? "Not available"
        : $"{distance.Value.ToString("0.##", CultureInfo.InvariantCulture)} miles";

    private static string FormatStatus(string status) => status switch
    {
        "PENDING_REVIEW" => "Pending Review",
        "CONFIRMED" => "Confirmed",
        "ACTIVE" => "Active",
        "COMPLETED" => "Completed",
        "REJECTED" => "Rejected",
        "USER_CANCELLED" => "Cancelled by You",
        _ => status
    };

    private sealed record EmailContentParts(
        string CustomerName,
        string Greeting,
        string Message,
        string Closing,
        IReadOnlyList<(string Label, string Value)> Rows);
}

public static class BookingEmailEventTypes
{
    public const string BookingCreated = "BookingCreated";
    public const string UserCancelled = "UserCancelled";
    public const string AdminRejected = "AdminRejected";
    public const string AdminConfirmed = "AdminConfirmed";
    public const string RideActivated = "RideActivated";
    public const string RideCompleted = "RideCompleted";
    public const string PaymentReceipt = "PaymentReceipt";
}

public sealed record BookingEmailSnapshot(
    string BookingReference,
    string CustomerName,
    string Pickup,
    string? Via,
    string Dropoff,
    DateTime PickupDateTime,
    string? PickupTimeZoneId,
    string VehicleName,
    int PassengerCount,
    int ChildrenCount,
    int BaggageCount,
    decimal? EstimatedDistanceMiles,
    string PreviousStatus,
    string CurrentStatus,
    string? RejectionReason);

public sealed record PaymentReceiptEmailSnapshot(string BookingReference, string CustomerName, string? ImageSvg = null, byte[]? PdfContent = null, string? HtmlContent = null);

public sealed record RenderedBookingEmail(
    string Subject, string HtmlBody, string TextBody, TransactionalEmailAttachment? Attachment = null);
