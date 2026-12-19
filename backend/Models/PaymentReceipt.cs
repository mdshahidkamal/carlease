namespace CarLease.Api.Models;

public class PaymentReceipt
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid BookingId { get; set; }
    public Booking Booking { get; set; } = null!;
    public decimal PaidAmountDollars { get; set; }
    public string PaymentMethod { get; set; } = string.Empty;
    public DateTime IssuedAtUtc { get; set; }
    public Guid IssuedByAdminId { get; set; }
    public string ImageSvg { get; set; } = string.Empty;
    public byte[]? PdfContent { get; set; }
    public string? HtmlContent { get; set; }
}
