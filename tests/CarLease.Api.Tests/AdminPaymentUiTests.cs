using System.Text.Json;
using Microsoft.Playwright;
using Xunit;

namespace CarLease.Api.Tests;

public class AdminPaymentUiTests
{
    [AdminPaymentUiFact]
    public async Task CompletedPayment_HidesUnpaidLinksAndDownloadsOnEverySave()
    {
        var baseUrl = Environment.GetEnvironmentVariable("CARLEASE_TEST_ADMIN_UI_URL")!;
        using var playwright = await Playwright.CreateAsync();
        await using var browser = await playwright.Chromium.LaunchAsync(new BrowserTypeLaunchOptions
        {
            ExecutablePath = Environment.GetEnvironmentVariable("CARLEASE_TEST_RECEIPT_BROWSER"),
            Headless = true
        });
        var page = await browser.NewPageAsync(new BrowserNewPageOptions { AcceptDownloads = true, ViewportSize = new() { Width = 1440, Height = 900 } });
        var paymentRequests = new List<string>();
        await page.RouteAsync("**/api/**", async route =>
        {
            var path = new Uri(route.Request.Url).AbsolutePath;
            object body = path switch
            {
                "/api/admin/session" => new { canChangeStatus = true, mustChangePassword = false },
                "/api/admin/dashboard/booking-counts" => new { pendingReview = 0, confirmed = 0, active = 0 },
                "/api/admin/dashboard/operational-summary" => new { bookings = 0, pickups = 0, estimatedRevenueDollars = 0, newBookingEstimatesDollars = 0 },
                "/api/admin/dashboard/bookings" => Array.Empty<object>(),
                "/api/admin/dashboard/completed-bookings" => new[] { new { bookingReference = "RLTEST", customerName = "Example", phone = "555", pickupDateTime = "2026-01-01T10:00:00Z", completedAtUtc = "2026-01-01T12:00:00Z", pickup = "A", via = (string?)null, dropoff = "B", vehicleType = "Sedan", status = "COMPLETED", passengerCount = 1, baggageCount = 0, preferences = (string?)null, paymentMethod = (string?)null, actualAmountDollars = (decimal?)null, estimatedAmountDollars = 25m } },
                "/api/admin/dashboard/bookings/RLTEST/payment" => PaymentResponse(route.Request.PostData ?? ""),
                _ => new { }
            };
            await route.FulfillAsync(new RouteFulfillOptions { Status = path == "/api/auth/me" ? 401 : 200, ContentType = "application/json", Body = JsonSerializer.Serialize(body) });
        });

        object PaymentResponse(string request)
        {
            paymentRequests.Add(request);
            return new
            {
                emailQueued = true,
                receiptHtml = paymentRequests.Count == 3 ? "" : $"<!DOCTYPE html><html><body>Receipt {paymentRequests.Count}</body></html>",
                hasHtmlReceipt = true
            };
        }

        await page.GotoAsync($"{baseUrl.TrimEnd('/')}/admin");
        await page.Locator(".admin-status-nav").GetByRole(AriaRole.Button, new() { Name = "Completed Rides", Exact = true }).ClickAsync();
        await page.Locator(".admin-table").GetByRole(AriaRole.Button, new() { Name = "RLTEST" }).ClickAsync();
        var dialog = page.Locator("dialog[open]");
        Assert.Equal(0, await dialog.Locator("a").CountAsync());
        Assert.Equal("25.00", await dialog.GetByLabel("Amount received (USD)").InputValueAsync());
        await dialog.GetByLabel("Cash", new() { Exact = true }).CheckAsync();

        for (var i = 1; i <= 2; i++)
        {
            var download = await page.RunAndWaitForDownloadAsync(() => dialog.GetByRole(AriaRole.Button, new() { Name = "Save payment" }).ClickAsync());
            Assert.Equal("receipt-RLTEST.html", download.SuggestedFilename);
            using var reader = new StreamReader(await download.CreateReadStreamAsync());
            Assert.Equal($"<!DOCTYPE html><html><body>Receipt {i}</body></html>", await reader.ReadToEndAsync());
            await dialog.GetByRole(AriaRole.Link, new() { Name = "View receipt (HTML)" }).WaitForAsync();
            var htmlDownload = await dialog.GetByRole(AriaRole.Link, new() { Name = "Download receipt (HTML)" }).GetAttributeAsync("href");
            Assert.StartsWith("blob:", htmlDownload);
            Assert.Equal(2, await dialog.Locator("a").CountAsync());
        }
        using var secondRequest = JsonDocument.Parse(paymentRequests[1]);
        Assert.Equal(25m, secondRequest.RootElement.GetProperty("expectedActualAmountDollars").GetDecimal());
        Assert.Equal("CASH", secondRequest.RootElement.GetProperty("expectedPaymentMethod").GetString());

        await dialog.GetByRole(AriaRole.Button, new() { Name = "Save payment" }).ClickAsync();
        await dialog.GetByText("Payment was saved, but the HTML download could not be started. Use the receipt link below.").WaitForAsync();
        var fallback = await dialog.GetByRole(AriaRole.Link, new() { Name = "Download receipt (HTML)" }).GetAttributeAsync("href");
        Assert.EndsWith("/api/admin/dashboard/bookings/RLTEST/receipt/html?download=true", fallback);
        Assert.Equal(3, paymentRequests.Count);
    }
}

internal sealed class AdminPaymentUiFactAttribute : FactAttribute
{
    public AdminPaymentUiFactAttribute()
    {
        if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("CARLEASE_TEST_RECEIPT_BROWSER")) ||
            string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("CARLEASE_TEST_ADMIN_UI_URL")))
            Skip = "Set CARLEASE_TEST_RECEIPT_BROWSER and CARLEASE_TEST_ADMIN_UI_URL to run the admin browser test.";
    }
}
