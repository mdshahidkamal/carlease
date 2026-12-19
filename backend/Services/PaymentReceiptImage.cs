using System.Globalization;
using System.Security;
using System.Text;
using System.Xml;
using CarLease.Api.Models;

namespace CarLease.Api.Services;

public static class PaymentReceiptImage
{
    public static string Create(Booking booking, Guid receiptId, decimal amount, string method, DateTime issuedAtUtc)
    {
        var rows = new List<(string Label, string Value)>
        {
            ("Receipt ID", receiptId.ToString()),
            ("Booking ID", booking.BookingReference),
            ("Issued", issuedAtUtc.ToString("yyyy-MM-dd HH:mm 'UTC'", CultureInfo.InvariantCulture)),
            ("Booked", booking.CreatedAtUtc.ToUniversalTime().ToString("yyyy-MM-dd HH:mm 'UTC'", CultureInfo.InvariantCulture)),
            ("Customer", booking.Customer.CustomerName),
            ("Pickup", booking.PickupDateTime.ToUniversalTime().ToString("yyyy-MM-dd HH:mm 'UTC'", CultureInfo.InvariantCulture)),
            ("Vehicle", booking.VehicleType),
            ("From", booking.Pickup)
        };
        if (!string.IsNullOrWhiteSpace(booking.Via)) rows.Add(("Via", booking.Via));
        rows.Add(("To", booking.Dropoff));
        rows.Add(("Payment method", method switch { "CASH" => "Cash", "ZELLE" => "Zelle", "CREDIT_CARD" => "Credit Card", _ => throw new ArgumentOutOfRangeException(nameof(method)) }));
        rows.Add(("Amount paid", amount.ToString("C", CultureInfo.GetCultureInfo("en-US"))));

        var content = new StringBuilder();
        var y = 235;
        foreach (var (label, value) in rows)
        {
            var lines = Wrap(value, 38).ToList();
            content.Append($"<text x=\"55\" y=\"{y}\" fill=\"#9e7b37\" font-weight=\"bold\">{Escape(label)}</text>");
            foreach (var line in lines)
            {
                content.Append($"<text x=\"290\" y=\"{y}\" fill=\"#252525\">{Escape(line)}</text>");
                y += 30;
            }
            y += 15;
        }
        var height = y + 100;
        return $"<svg xmlns=\"http://www.w3.org/2000/svg\" width=\"900\" height=\"{height}\" viewBox=\"0 0 900 {height}\"><rect width=\"900\" height=\"{height}\" fill=\"#ffffff\"/><rect width=\"900\" height=\"160\" fill=\"#181818\"/><g font-family=\"Arial, sans-serif\" font-size=\"23\"><text x=\"55\" y=\"65\" fill=\"#d4af62\" font-size=\"34\" font-weight=\"bold\">ROYAL LIMO SERVICE</text><text x=\"55\" y=\"120\" fill=\"#ffffff\" font-size=\"28\">PAYMENT RECEIPT</text>{content}<text x=\"55\" y=\"{y + 35}\" fill=\"#555555\">Thank you for riding with us.</text></g></svg>";
    }

    private static string Escape(string value)
    {
        var valid = new StringBuilder();
        foreach (var rune in value.EnumerateRunes())
            if (rune.Value >= 0x10000 || XmlConvert.IsXmlChar((char)rune.Value)) valid.Append(rune.ToString());
        return SecurityElement.Escape(valid.ToString()) ?? string.Empty;
    }

    private static IEnumerable<string> Wrap(string value, int width)
    {
        var remaining = value.Replace('\r', ' ').Replace('\n', ' ').Trim();
        if (remaining.Length == 0) { yield return "-"; yield break; }
        while (remaining.Length > width)
        {
            var split = remaining.LastIndexOf(' ', width - 1, width);
            if (split <= 0) split = width;
            if (char.IsHighSurrogate(remaining[split - 1]) && char.IsLowSurrogate(remaining[split])) split--;
            yield return remaining[..split];
            remaining = remaining[split..].TrimStart();
        }
        if (remaining.Length > 0) yield return remaining;
    }
}
