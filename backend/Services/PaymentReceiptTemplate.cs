using System.Globalization;
using System.Net;
using System.Text.RegularExpressions;
using CarLease.Api.Models;

namespace CarLease.Api.Services;

public static class PaymentReceiptTemplate
{
    private static readonly string WebTemplate = LoadTemplate("PaymentReceiptWeb.html");
    private static readonly string BannerData = LoadBanner();
    private static readonly CultureInfo Culture = CultureInfo.GetCultureInfo("en-US");

    public static string RenderWeb(Booking booking, PaymentReceipt receipt)
    {
        var pickupUtc = DateTime.SpecifyKind(booking.PickupDateTime, DateTimeKind.Utc);
        var hasZone = BookingTimeZone.TryFind(booking.PickupTimeZoneId, out var zone);
        var pickup = hasZone ? TimeZoneInfo.ConvertTimeFromUtc(pickupUtc, zone) : pickupUtc;
        var values = new Dictionary<string, string>
        {
            ["ReceiptNumber"] = receipt.Id.ToString(),
            ["BookingId"] = booking.BookingReference,
            ["BookingDate"] = booking.CreatedAtUtc.ToUniversalTime().ToString("MMM d, yyyy 'UTC'", Culture),
            ["RideDate"] = pickup.ToString("MMM d, yyyy", Culture),
            ["RideTime"] = pickup.ToString("h:mm tt", Culture) + (hasZone ? $" ({zone.Id})" : " UTC"),
            ["CustomerName"] = booking.Customer.CustomerName,
            ["CustomerPhone"] = booking.Customer.Phone,
            ["CustomerEmail"] = booking.Customer.Email ?? "Not available",
            ["VehicleName"] = booking.VehicleType,
            ["PassengerCount"] = booking.PassengerCount.ToString(Culture),
            ["KidsCount"] = booking.KidsCount.ToString(Culture),
            ["BaggageCount"] = booking.BaggageCount.ToString(Culture),
            ["PickupLocation"] = booking.Pickup,
            ["DropoffLocation"] = booking.Dropoff,
            ["Via"] = string.IsNullOrWhiteSpace(booking.Via) ? "Not specified" : booking.Via,
            ["TripDistance"] = booking.EstimatedDistanceMiles is decimal distance ? $"{distance.ToString("0.##", Culture)} miles (estimated)" : "Not available",
            ["TripDuration"] = "Not available",
            ["PaymentMethod"] = receipt.PaymentMethod switch { "CASH" => "Cash", "ZELLE" => "Zelle", "CREDIT_CARD" => "Credit Card", _ => throw new InvalidOperationException("Unknown payment method.") },
            ["PaymentStatus"] = "Paid",
            ["CurrencySymbol"] = "$",
            ["TotalAmount"] = receipt.PaidAmountDollars.ToString("N2", Culture),
            ["BusinessEmail"] = "alerts@royallimoservice.us",
            ["BusinessWebsite"] = "royallimoservice.us",
            ["BannerData"] = BannerData
        };
        return Regex.Replace(WebTemplate, @"\{\{([A-Za-z]+)\}\}", match =>
            values.TryGetValue(match.Groups[1].Value, out var value)
                ? WebUtility.HtmlEncode(value)
                : throw new InvalidOperationException($"Unknown receipt template field: {match.Groups[1].Value}"));
    }

    private static string LoadTemplate(string name)
    {
        using var stream = typeof(PaymentReceiptTemplate).Assembly.GetManifestResourceStream($"CarLease.Api.Document.{name}")
            ?? throw new InvalidOperationException($"The receipt HTML template {name} is missing.");
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }

    private static string LoadBanner()
    {
        using var stream = typeof(PaymentReceiptTemplate).Assembly.GetManifestResourceStream("CarLease.Api.Document.ReceiptBanner.jpg")
            ?? throw new InvalidOperationException("The receipt banner is missing.");
        using var buffer = new MemoryStream();
        stream.CopyTo(buffer);
        return Convert.ToBase64String(buffer.ToArray());
    }
}
