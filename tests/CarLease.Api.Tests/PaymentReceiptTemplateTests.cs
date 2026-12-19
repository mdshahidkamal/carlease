using CarLease.Api.Models;
using CarLease.Api.Services;
using Xunit;

namespace CarLease.Api.Tests;

public class PaymentReceiptTemplateTests
{
    private static Booking Booking() => new()
    {
        BookingReference = "RLTEST",
        Customer = new Customer { CustomerName = "Alex & <Guest>", Phone = "555", Email = "test@example.com" },
        Pickup = "Airport <Terminal>", Dropoff = "Hotel", VehicleType = "Sedan",
        PickupDateTime = new DateTime(2026, 12, 20, 10, 30, 0, DateTimeKind.Utc),
        CreatedAtUtc = new DateTime(2026, 12, 18, 12, 0, 0, DateTimeKind.Utc),
        PassengerCount = 2, EstimatedAmountDollars = 100m, PaymentMethod = "ZELLE"
    };

    [Fact]
    public void WebTemplate_EmbedsArtworkAndEscapesReceiptValues()
    {
        var receipt = new PaymentReceipt { PaidAmountDollars = 130.20m, PaymentMethod = "CASH", IssuedAtUtc = DateTime.UtcNow };
        var html = PaymentReceiptTemplate.RenderWeb(Booking(), receipt);
        Assert.Contains("data:image/jpeg;base64,", html);
        Assert.Contains("Alex &amp; &lt;Guest&gt;", html);
        Assert.Contains("Airport &lt;Terminal&gt;", html);
        Assert.Contains("$130.20", html);
        Assert.Contains(">Paid<", html);
        Assert.DoesNotContain("{{", html);
        Assert.DoesNotContain("<script", html, StringComparison.OrdinalIgnoreCase);
    }

    [ReceiptBrowserFact]
    public async Task WebTemplate_RendersStandaloneOnDesktopAndMobile()
    {
        var booking = Booking();
        booking.Pickup = new string('A', 200);
        var receipt = new PaymentReceipt { PaidAmountDollars = 9999999999.99m, PaymentMethod = "CASH", IssuedAtUtc = DateTime.UtcNow };
        var html = PaymentReceiptTemplate.RenderWeb(booking, receipt);
        using var playwright = await Microsoft.Playwright.Playwright.CreateAsync();
        await using var browser = await playwright.Chromium.LaunchAsync(new Microsoft.Playwright.BrowserTypeLaunchOptions { ExecutablePath = Environment.GetEnvironmentVariable("CARLEASE_TEST_RECEIPT_BROWSER"), ChromiumSandbox = true });
        var page = await browser.NewPageAsync(new Microsoft.Playwright.BrowserNewPageOptions { ViewportSize = new() { Width = 768, Height = 1100 }, JavaScriptEnabled = false });
        await page.RouteAsync("**/*", route => route.AbortAsync());
        await page.SetContentAsync(html);
        Assert.True(await page.Locator(".banner").EvaluateAsync<bool>("image => image.complete && image.naturalWidth > 0"));
        Assert.True(await page.EvaluateAsync<bool>("() => document.documentElement.scrollWidth <= document.documentElement.clientWidth"));
        await page.SetViewportSizeAsync(320, 900);
        Assert.True(await page.EvaluateAsync<bool>("() => document.documentElement.scrollWidth <= document.documentElement.clientWidth"));
        Assert.Contains("9,999,999,999.99", await page.Locator(".amount").InnerTextAsync());

        var output = Environment.GetEnvironmentVariable("CARLEASE_TEST_WEB_RECEIPT_OUTPUT");
        if (!string.IsNullOrWhiteSpace(output))
        {
            var sample = PaymentReceiptTemplate.RenderWeb(Booking(), new PaymentReceipt { PaidAmountDollars = 130.20m, PaymentMethod = "CASH", IssuedAtUtc = DateTime.UtcNow });
            await File.WriteAllTextAsync(output, sample);
            await page.SetViewportSizeAsync(768, 1100);
            await page.SetContentAsync(sample);
            await page.Locator("main.receipt").ScreenshotAsync(new() { Path = Path.ChangeExtension(output, ".png") });
        }
    }

    }

    internal sealed class ReceiptBrowserFactAttribute : FactAttribute
    {
        public ReceiptBrowserFactAttribute()
        {
            if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("CARLEASE_TEST_RECEIPT_BROWSER")))
                Skip = "Set CARLEASE_TEST_RECEIPT_BROWSER to a local Chromium executable to test HTML rendering.";
        }
    }
