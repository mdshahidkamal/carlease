using System.Net;
using System.Security.Claims;
using CarLease.Api.Controllers;
using CarLease.Api.Data;
using CarLease.Api.Models;
using CarLease.Api.Services;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.FileProviders;
using Xunit;

namespace CarLease.Api.Tests;

public class AdminBookingStatusTests
{
    [Theory]
    [InlineData("PENDING_REVIEW", "CONFIRMED")]
    [InlineData("PENDING_REVIEW", "REJECTED")]
    [InlineData("CONFIRMED", "ACTIVE")]
    [InlineData("CONFIRMED", "REJECTED")]
    [InlineData("ACTIVE", "COMPLETED")]
    public async Task UpdateStatus_PersistsAllowedTransition(string initial, string next)
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        await using var db = CreateDatabase(connection);
        db.Bookings.Add(new Booking { BookingReference = "RLTEST", Status = initial, Customer = new Customer { CustomerName = "Example", Email = "customer@example.com", Phone = "555" } });
        await db.SaveChangesAsync();
        var request = new UpdateAdminBookingStatus(initial, next)
        {
            RejectionReason = next == "REJECTED" ? "Vehicle unavailable" : null
        };
        var result = await Controller(db, "Staging", notificationsEnabled: true)
            .UpdateStatus("RLTEST", request, CancellationToken.None);
        Assert.IsType<NoContentResult>(result);
        db.ChangeTracker.Clear();
        var booking = await db.Bookings.SingleAsync();
        Assert.Equal(next, booking.Status);
        var history = await db.BookingStatusHistories.SingleAsync();
        Assert.Equal(booking.Id, history.BookingId);
        Assert.Equal(initial, history.PreviousStatus);
        Assert.Equal(next, history.NewStatus);
        Assert.Equal("ADMIN_STATUS_CHANGE", history.Reason);
        Assert.Equal($"ADMIN:{(await db.AdminLogins.SingleAsync()).Id}", history.ChangedBy);
        Assert.True(history.ChangedAtUtc <= DateTime.UtcNow && history.ChangedAtUtc > DateTime.UtcNow.AddMinutes(-1));
        var notifications = await db.TransactionalEmailOutbox.ToListAsync();
        Assert.Single(notifications);
        Assert.Equal(next switch
        {
            "REJECTED" => BookingEmailEventTypes.AdminRejected,
            "CONFIRMED" => BookingEmailEventTypes.AdminConfirmed,
            "ACTIVE" => BookingEmailEventTypes.RideActivated,
            "COMPLETED" => BookingEmailEventTypes.RideCompleted,
            _ => throw new InvalidOperationException()
        }, notifications[0].EventType);
        if (next == "REJECTED")
            Assert.Contains("Vehicle unavailable", new BookingEmailTemplateService().Render(notifications[0].EventType, notifications[0].Payload).TextBody);
        Assert.Empty(await db.PaymentReceipts.ToListAsync());
        Assert.Null(booking.ActualAmountDollars);
    }

    [Fact]
    public async Task UpdateStatus_CompletedBookingDisappearsFromDashboard()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        await using var db = CreateDatabase(connection);
        db.Bookings.Add(new Booking { BookingReference = "RLTEST", Status = "ACTIVE", PaymentMethod = PaymentMethods.Cash, Customer = new Customer { CustomerName = "Example", Phone = "555" } });
        await db.SaveChangesAsync();
        var controller = Controller(db);
        var before = await controller.GetBookings(CancellationToken.None);
        Assert.Single(Assert.IsType<List<AdminBooking>>(Assert.IsType<OkObjectResult>(before.Result).Value));
        Assert.IsType<NoContentResult>(await controller.UpdateStatus("RLTEST", new("ACTIVE", "COMPLETED"), CancellationToken.None));
        var after = await controller.GetBookings(CancellationToken.None);
        Assert.Empty(Assert.IsType<List<AdminBooking>>(Assert.IsType<OkObjectResult>(after.Result).Value));
        controller.Request.Headers["X-Admin-Request"] = "booking-payment";
        Assert.IsType<OkObjectResult>(await controller.UpdatePayment("RLTEST", new(12m, PaymentMethods.Zelle, null, PaymentMethods.Cash), CancellationToken.None));
        var completed = await controller.GetCompletedBookings(CancellationToken.None);
        var completedBooking = Assert.Single(Assert.IsType<List<AdminBooking>>(Assert.IsType<OkObjectResult>(completed.Result).Value));
        Assert.Equal("RLTEST", completedBooking.BookingReference);
        Assert.Equal(PaymentMethods.Zelle, completedBooking.PaymentMethod);
        Assert.Equal(12m, completedBooking.ActualAmountDollars);
        Assert.True(completedBooking.HasHtmlReceipt);
        db.ChangeTracker.Clear();
        var booking = await db.Bookings.SingleAsync();
        Assert.Equal("COMPLETED", booking.Status);
        Assert.Equal(PaymentMethods.Zelle, booking.PaymentMethod);
        Assert.Equal(12m, booking.ActualAmountDollars);
        var receipt = await db.PaymentReceipts.SingleAsync();
        Assert.Equal(PaymentMethods.Zelle, receipt.PaymentMethod);
        Assert.Contains("Zelle", receipt.HtmlContent);
        Assert.Contains("$12.00", receipt.HtmlContent);
        Assert.Contains("Total Amount", receipt.HtmlContent);
        Assert.Empty(receipt.ImageSvg);
        Assert.Null(receipt.PdfContent);
        var html = Assert.IsType<FileContentResult>(await controller.GetPaymentReceiptHtml("RLTEST", false, CancellationToken.None));
        Assert.Equal("text/html; charset=utf-8", html.ContentType);
        Assert.Equal(receipt.HtmlContent, System.Text.Encoding.UTF8.GetString(html.FileContents));
        Assert.Contains("sandbox", controller.Response.Headers.ContentSecurityPolicy.ToString());
        Assert.Equal("nosniff", controller.Response.Headers.XContentTypeOptions.ToString());
        var htmlDownload = Assert.IsType<FileContentResult>(await controller.GetPaymentReceiptHtml("RLTEST", true, CancellationToken.None));
        Assert.Equal("receipt-RLTEST.html", htmlDownload.FileDownloadName);
    }

    [Fact]
    public async Task UnpaidCompletedRide_CannotDownloadReceiptEvenIfReceiptRowExists()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        await using var db = CreateDatabase(connection);
        var booking = new Booking { BookingReference = "RLTEST", Status = "COMPLETED", EstimatedAmountDollars = 100m, Customer = new Customer { CustomerName = "Example", Phone = "555" } };
        db.Bookings.Add(booking);
        await db.SaveChangesAsync();
        var controller = Controller(db);
        Assert.IsType<NotFoundObjectResult>(await controller.GetPaymentReceiptHtml("RLTEST", false, CancellationToken.None));
        Assert.Empty(await db.PaymentReceipts.ToListAsync());
        db.PaymentReceipts.Add(new PaymentReceipt { Booking = booking, PaidAmountDollars = 100m, PaymentMethod = "CASH", IssuedAtUtc = DateTime.UtcNow, IssuedByAdminId = (await db.AdminLogins.SingleAsync()).Id, ImageSvg = "<svg />", PdfContent = [1, 2, 3], HtmlContent = "<html>unpaid</html>" });
        await db.SaveChangesAsync();
        Assert.IsType<NotFoundObjectResult>(await controller.GetPaymentReceiptHtml("RLTEST", false, CancellationToken.None));
        Assert.Null((await db.Bookings.SingleAsync()).ActualAmountDollars);
    }

    [Fact]
    public async Task CompletedPayment_SavesReturnsAndEmailsSameHtml()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        await using var db = CreateDatabase(connection);
        db.Bookings.Add(new Booking { BookingReference = "RLTEST", Status = "COMPLETED", EstimatedAmountDollars = 100m, Customer = new Customer { CustomerName = "Example", Phone = "555", Email = "customer@example.com" } });
        await db.SaveChangesAsync();
        var controller = Controller(db, notificationsEnabled: true);
        Assert.IsType<NotFoundObjectResult>(await controller.GetPaymentReceiptHtml("RLTEST", false, CancellationToken.None));
        controller.Request.Headers["X-Admin-Request"] = "booking-payment";
        var saved = Assert.IsType<OkObjectResult>(await controller.UpdatePayment("RLTEST", new(125.50m, "CASH", null, null), CancellationToken.None));
        var response = System.Text.Json.JsonSerializer.SerializeToElement(saved.Value);
        var responseHtml = response.GetProperty("receiptHtml").GetString();
        Assert.False(response.TryGetProperty("receiptPdf", out _));
        Assert.False(response.TryGetProperty("receiptSvg", out _));
        db.ChangeTracker.Clear();
        var receipt = await db.PaymentReceipts.SingleAsync();
        var html = Assert.IsType<FileContentResult>(await controller.GetPaymentReceiptHtml("RLTEST", false, CancellationToken.None));
        Assert.Equal(receipt.HtmlContent, responseHtml);
        Assert.Equal(responseHtml, System.Text.Encoding.UTF8.GetString(html.FileContents));
        Assert.Empty(receipt.ImageSvg);
        Assert.Null(receipt.PdfContent);
        var queued = await db.TransactionalEmailOutbox.SingleAsync();
        var attachment = new BookingEmailTemplateService().Render(queued.EventType, queued.Payload).Attachment;
        Assert.NotNull(attachment);
        Assert.Equal("text/html", attachment.ContentType);
        Assert.Equal(html.FileContents, attachment.Content);
        Assert.Equal(125.50m, (await db.Bookings.SingleAsync()).ActualAmountDollars);
    }

    [Fact]
    public async Task UpdatePayment_UpdatesExistingReceiptAndRejectsStaleEdits()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        await using var db = CreateDatabase(connection);
        db.Bookings.Add(new Booking { BookingReference = "RLTEST", Status = "COMPLETED", Customer = new Customer { CustomerName = "Example", Email = "customer@example.com", Phone = "555" } });
        await db.SaveChangesAsync();
        var controller = Controller(db, notificationsEnabled: true);
        controller.Request.Headers["X-Admin-Request"] = "booking-payment";
        Assert.IsType<OkObjectResult>(await controller.UpdatePayment("RLTEST", new(25m, "CASH", null, null), CancellationToken.None));
        var legacyReceipt = await db.PaymentReceipts.SingleAsync();
        legacyReceipt.ImageSvg = "<svg>legacy</svg>";
        legacyReceipt.PdfContent = [1, 2, 3];
        await db.SaveChangesAsync();
        Assert.IsType<OkObjectResult>(await controller.UpdatePayment("RLTEST", new(30m, "ZELLE", 25m, "CASH"), CancellationToken.None));
        Assert.IsType<ConflictObjectResult>(await controller.UpdatePayment("RLTEST", new(40m, "CASH", 25m, "CASH"), CancellationToken.None));
        db.ChangeTracker.Clear();
        var booking = await db.Bookings.SingleAsync();
        Assert.Equal(30m, booking.ActualAmountDollars);
        Assert.Equal("ZELLE", booking.PaymentMethod);
        var receipt = await db.PaymentReceipts.SingleAsync();
        Assert.Equal(30m, receipt.PaidAmountDollars);
        Assert.Equal("ZELLE", receipt.PaymentMethod);
        Assert.Contains("$30.00", receipt.HtmlContent);
        Assert.Equal("<svg>legacy</svg>", receipt.ImageSvg);
        Assert.Equal(new byte[] { 1, 2, 3 }, receipt.PdfContent);
        Assert.Equal(2, await db.TransactionalEmailOutbox.CountAsync());
    }

    [Fact]
    public async Task UpdatePayment_UnchangedSaveRegeneratesAndQueuesNewReceipt()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        await using var db = CreateDatabase(connection);
        db.Bookings.Add(new Booking { BookingReference = "RLTEST", Status = "COMPLETED", Customer = new Customer { CustomerName = "Example", Email = "customer@example.com", Phone = "555" } });
        await db.SaveChangesAsync();
        var controller = Controller(db, notificationsEnabled: true);
        controller.Request.Headers["X-Admin-Request"] = "booking-payment";

        var first = Assert.IsType<OkObjectResult>(await controller.UpdatePayment("RLTEST", new(25m, "CASH", null, null), CancellationToken.None));
        var firstResponseHtml = System.Text.Json.JsonSerializer.SerializeToElement(first.Value).GetProperty("receiptHtml").GetString();
        var firstReceipt = await db.PaymentReceipts.SingleAsync();
        var firstId = firstReceipt.Id;
        var firstHtml = firstReceipt.HtmlContent;
        (await db.Customers.SingleAsync()).CustomerName = "Changed customer";
        await db.SaveChangesAsync();
        var beforeResave = Assert.IsType<FileContentResult>(await controller.GetPaymentReceiptHtml("RLTEST", false, CancellationToken.None));
        Assert.Equal(firstHtml, System.Text.Encoding.UTF8.GetString(beforeResave.FileContents));
        var second = Assert.IsType<OkObjectResult>(await controller.UpdatePayment("RLTEST", new(25m, "CASH", 25m, "CASH"), CancellationToken.None));
        var secondHtml = System.Text.Json.JsonSerializer.SerializeToElement(second.Value).GetProperty("receiptHtml").GetString();
        Assert.IsType<ConflictObjectResult>(await controller.UpdatePayment("RLTEST", new(25m, "CASH", null, null), CancellationToken.None));
        Assert.Equal(firstHtml, firstResponseHtml);
        Assert.NotEqual(firstHtml, secondHtml);
        db.ChangeTracker.Clear();
        var receipt = await db.PaymentReceipts.SingleAsync();
        Assert.Equal(firstId, receipt.Id);
        Assert.Equal(secondHtml, receipt.HtmlContent);
        Assert.Empty(receipt.ImageSvg);
        Assert.Null(receipt.PdfContent);
        Assert.NotEqual(firstHtml, receipt.HtmlContent);
        Assert.Contains("Changed customer", receipt.HtmlContent);
        var queued = await db.TransactionalEmailOutbox.OrderBy(item => item.CreatedAtUtc).ToListAsync();
        Assert.Equal(2, queued.Count);
        var templates = new BookingEmailTemplateService();
        Assert.Equal(firstHtml, System.Text.Encoding.UTF8.GetString(templates.Render(queued[0].EventType, queued[0].Payload).Attachment!.Content));
        Assert.Equal(secondHtml, System.Text.Encoding.UTF8.GetString(templates.Render(queued[1].EventType, queued[1].Payload).Attachment!.Content));
    }

    [Theory]
    [InlineData(0, "CASH")]
    [InlineData(-1, "CASH")]
    [InlineData(1.001, "CASH")]
    [InlineData(10, "OTHER")]
    public async Task UpdateStatus_RejectsInvalidPayment(decimal amount, string method)
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        await using var db = CreateDatabase(connection);
        db.Bookings.Add(new Booking { BookingReference = "RLTEST", Status = "ACTIVE", Customer = new Customer { CustomerName = "Example", Phone = "555" } });
        await db.SaveChangesAsync();
        var controller = Controller(db);
        Assert.IsType<BadRequestObjectResult>(await controller.UpdatePayment("RLTEST", new(10m, "CASH", null, null), CancellationToken.None));
        controller.Request.Headers["X-Admin-Request"] = "booking-payment";
        Assert.IsType<BadRequestObjectResult>(await controller.UpdatePayment("RLTEST", new(amount, method, null, null), CancellationToken.None));
        Assert.IsType<ConflictObjectResult>(await controller.UpdatePayment("RLTEST", new(10m, "CASH", null, null), CancellationToken.None));
        Assert.Equal("ACTIVE", (await db.Bookings.SingleAsync()).Status);
        Assert.Empty(await db.PaymentReceipts.ToListAsync());
    }

    [Fact]
    public async Task UpdateStatus_ReceiptIsEscapedAndNotDuplicatedOnRetry()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        await using var db = CreateDatabase(connection);
        var customer = new Customer { CustomerName = "Example & <Guest>", Phone = "555" };
        db.Bookings.Add(new Booking { BookingReference = "RLTEST", Status = "COMPLETED", Pickup = "A & B", Dropoff = "<C>", Customer = customer });
        await db.SaveChangesAsync();
        var controller = Controller(db);
        controller.Request.Headers["X-Admin-Request"] = "booking-payment";
        var request = new UpdateCompletedPayment(25m, "CASH", null, null);
        Assert.IsType<OkObjectResult>(await controller.UpdatePayment("RLTEST", request, CancellationToken.None));
        Assert.IsType<ConflictObjectResult>(await controller.UpdatePayment("RLTEST", request, CancellationToken.None));
        var html = Assert.Single(await db.PaymentReceipts.ToListAsync()).HtmlContent;
        Assert.Contains("Example &amp; &lt;Guest&gt;", html);
        Assert.Contains("A &amp; B", html);
        customer.CustomerName = "Changed";
        await db.SaveChangesAsync();
        Assert.Equal(html, (await db.PaymentReceipts.SingleAsync()).HtmlContent);
    }

    [Fact]
    public async Task UpdatePayment_EmailQueueFailureRollsBackPayment()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        await using var db = CreateDatabase(connection);
        db.Bookings.Add(new Booking { BookingReference = "RLTEST", Status = "COMPLETED", Customer = new Customer { CustomerName = "Example", Phone = "555", Email = "customer@example.com" } });
        await db.SaveChangesAsync();
        var controller = Controller(db, notificationsEnabled: true);
        controller.Request.Headers["X-Admin-Request"] = "booking-payment";
        await db.Database.ExecuteSqlRawAsync("CREATE TRIGGER reject_email BEFORE INSERT ON \"TransactionalEmailOutbox\" BEGIN SELECT RAISE(FAIL, 'email failed'); END;");
        await Assert.ThrowsAsync<DbUpdateException>(() => controller.UpdatePayment("RLTEST", new(25m, "CASH", null, null), CancellationToken.None));
        db.ChangeTracker.Clear();
        Assert.Null((await db.Bookings.SingleAsync()).ActualAmountDollars);
        Assert.Empty(await db.PaymentReceipts.ToListAsync());
        Assert.Empty(await db.TransactionalEmailOutbox.ToListAsync());
    }

    [Fact]
    public async Task UpdateStatus_ReceiptFailureRollsBackCompletion()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        await using var db = CreateDatabase(connection);
        db.Bookings.Add(new Booking { BookingReference = "RLTEST", Status = "COMPLETED", Customer = new Customer { CustomerName = "Example", Phone = "555" } });
        await db.SaveChangesAsync();
        var controller = Controller(db);
        controller.Request.Headers["X-Admin-Request"] = "booking-payment";
        await db.Database.ExecuteSqlRawAsync("CREATE TRIGGER reject_receipt BEFORE INSERT ON \"PaymentReceipts\" BEGIN SELECT RAISE(FAIL, 'receipt failed'); END;");
        await Assert.ThrowsAsync<DbUpdateException>(() => controller.UpdatePayment("RLTEST", new(25m, "CASH", null, null), CancellationToken.None));
        db.ChangeTracker.Clear();
        var booking = await db.Bookings.SingleAsync();
        Assert.Equal("COMPLETED", booking.Status);
        Assert.Null(booking.ActualAmountDollars);
        Assert.Null(booking.PaymentMethod);
        Assert.Empty(await db.PaymentReceipts.ToListAsync());
    }

    [Theory]
    [InlineData("PENDING_REVIEW", "ACTIVE")]
    [InlineData("CONFIRMED", "COMPLETED")]
    [InlineData("ACTIVE", "REJECTED")]
    [InlineData("COMPLETED", "ACTIVE")]
    [InlineData("REJECTED", "CONFIRMED")]
    [InlineData("USER_CANCELLED", "CONFIRMED")]
    [InlineData("NO_SHOW", "COMPLETED")]
    [InlineData("PENDING_REVIEW", "DECLINED")]
    public async Task UpdateStatus_RejectsInvalidTransitions(string initial, string next)
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        await using var db = CreateDatabase(connection);
        db.Bookings.Add(new Booking { BookingReference = "RLTEST", Status = initial, Customer = new Customer { CustomerName = "Example", Email = "customer@example.com", Phone = "555" } });
        await db.SaveChangesAsync();
        var result = await Controller(db, notificationsEnabled: true).UpdateStatus("RLTEST", new(initial, next), CancellationToken.None);
        Assert.IsType<BadRequestObjectResult>(result);
        db.ChangeTracker.Clear();
        Assert.Equal(initial, (await db.Bookings.SingleAsync()).Status);
        Assert.Empty(await db.TransactionalEmailOutbox.ToListAsync());
    }

    [Fact]
    public async Task UpdateStatus_RejectsStaleAndMissingBooking()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        await using var db = CreateDatabase(connection);
        db.Bookings.Add(new Booking { BookingReference = "RLTEST", Status = "REJECTED", Customer = new Customer { CustomerName = "Example", Email = "customer@example.com", Phone = "555" } });
        await db.SaveChangesAsync();
        var controller = Controller(db, notificationsEnabled: true);
        Assert.IsType<ConflictObjectResult>(await controller.UpdateStatus("RLTEST", new("PENDING_REVIEW", "CONFIRMED"), CancellationToken.None));
        Assert.IsType<NotFoundObjectResult>(await controller.UpdateStatus("MISSING", new("PENDING_REVIEW", "CONFIRMED"), CancellationToken.None));
        db.ChangeTracker.Clear();
        Assert.Equal("REJECTED", (await db.Bookings.SingleAsync()).Status);
        Assert.Empty(await db.BookingStatusHistories.ToListAsync());
        Assert.Empty(await db.TransactionalEmailOutbox.ToListAsync());
    }

    [Theory]
    [InlineData("Production", "127.0.0.1", true)]
    [InlineData("Development", "192.0.2.1", true)]
    [InlineData("Development", null, true)]
    [InlineData("Development", "127.0.0.1", false)]
    [InlineData("Staging", "127.0.0.1", false)]
    public async Task UpdateStatus_RejectsDisallowedRequests(string environment, string? address, bool header)
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        await using var db = CreateDatabase(connection);
        db.Bookings.Add(new Booking { BookingReference = "RLTEST", Status = "PENDING_REVIEW", Customer = new Customer { CustomerName = "Example", Phone = "555" } });
        await db.SaveChangesAsync();
        var controller = Controller(db, environment, address, header);
        var result = await controller.UpdateStatus("RLTEST", new("PENDING_REVIEW", "CONFIRMED"), CancellationToken.None);
        if (header) Assert.IsType<NotFoundResult>(result); else Assert.IsType<BadRequestObjectResult>(result);
        db.ChangeTracker.Clear();
        Assert.Equal("PENDING_REVIEW", (await db.Bookings.SingleAsync()).Status);
    }

    [Theory]
    [InlineData("evil.example", "http://localhost:5173")]
    [InlineData("localhost", "https://evil.example")]
    [InlineData("localhost", "null")]
    public async Task UpdateStatus_RejectsNonLocalHostOrOrigin(string host, string origin)
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        await using var db = CreateDatabase(connection);
        var controller = Controller(db);
        controller.Request.Host = new HostString(host);
        controller.Request.Headers.Origin = origin;
        Assert.IsType<BadRequestObjectResult>(await controller.UpdateStatus("RLTEST", new("PENDING_REVIEW", "CONFIRMED"), CancellationToken.None));
    }

    [Theory]
    [InlineData("https://evil.example")]
    [InlineData("http://admin.example.test")]
    [InlineData("https://admin.example.test.evil.example")]
    [InlineData("https://admin.example.test:444")]
    [InlineData("null")]
    public async Task UpdateStatus_RejectsUntrustedStagingOrigin(string origin)
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        await using var db = CreateDatabase(connection);
        var controller = Controller(db, "Staging");
        controller.Request.Headers.Origin = origin;
        Assert.IsType<BadRequestObjectResult>(await controller.UpdateStatus("RLTEST", new("PENDING_REVIEW", "CONFIRMED"), CancellationToken.None));
    }

    [Fact]
    public async Task UpdateStatus_AuditFailureRollsBackStatus()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        await using var db = CreateDatabase(connection);
        db.Bookings.Add(new Booking { BookingReference = "RLTEST", Status = "PENDING_REVIEW", Customer = new Customer { CustomerName = "Example", Phone = "555" } });
        await db.SaveChangesAsync();
        var controller = Controller(db, "Staging", notificationsEnabled: true);
        await db.Database.ExecuteSqlRawAsync("CREATE TRIGGER reject_history BEFORE INSERT ON \"BookingStatusHistory\" BEGIN SELECT RAISE(FAIL, 'audit failed'); END;");
        await Assert.ThrowsAsync<DbUpdateException>(() => controller.UpdateStatus("RLTEST", new("PENDING_REVIEW", "CONFIRMED"), CancellationToken.None));
        db.ChangeTracker.Clear();
        Assert.Equal("PENDING_REVIEW", (await db.Bookings.SingleAsync()).Status);
        Assert.Empty(await db.BookingStatusHistories.ToListAsync());
        Assert.Empty(await db.TransactionalEmailOutbox.ToListAsync());
    }

    private static ApplicationDbContext CreateDatabase(SqliteConnection connection)
    {
        var db = new ApplicationDbContext(new DbContextOptionsBuilder<ApplicationDbContext>().UseSqlite(connection).Options);
        db.Database.EnsureCreated();
        return db;
    }

    private static AdminDashboardController Controller(ApplicationDbContext db, string environment = "Development", string? address = "127.0.0.1", bool header = true, bool notificationsEnabled = false)
    {
        var admin = new AdminLogin { Username = "test-admin", NormalizedUsername = "TEST-ADMIN", MustChangePassword = false };
        var session = new AdminSession { AdminLogin = admin, SecurityStamp = admin.SecurityStamp, ExpiresAtUtc = DateTime.UtcNow.AddHours(1) };
        db.AdminSessions.Add(session);
        db.SaveChanges();
        var http = new DefaultHttpContext();
        http.User = new ClaimsPrincipal(new ClaimsIdentity(new[] { new Claim(ClaimTypes.NameIdentifier, session.Id.ToString()) }, AdminAuthController.Scheme));
        http.Connection.RemoteIpAddress = address is null ? null : IPAddress.Parse(address);
        http.Request.Host = new HostString("localhost", 5292);
        http.Request.Headers.Origin = environment == "Staging" ? "https://admin.example.test" : "http://localhost:5173";
        if (header) http.Request.Headers["X-Admin-Request"] = "booking-status";
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["Admin:AllowedOrigin"] = "https://admin.example.test" }).Build();
        var accounts = new AdminAccountService(db, new PasswordHasher<AdminLogin>());
        var settings = new EmailNotificationOptions { TransactionalNotificationsEnabled = notificationsEnabled };
        var notifications = new BookingEmailNotificationService(
            Microsoft.Extensions.Options.Options.Create(settings), new BookingEmailTemplateService(),
            Microsoft.Extensions.Logging.Abstractions.NullLogger<BookingEmailNotificationService>.Instance);
        return new AdminDashboardController(db, accounts, new TestEnvironment { EnvironmentName = environment }, configuration, notifications) { ControllerContext = new ControllerContext { HttpContext = http } };
    }

    private sealed class TestEnvironment : IWebHostEnvironment
    {
        public string EnvironmentName { get; set; } = "Development";
        public string ApplicationName { get; set; } = "Tests";
        public string WebRootPath { get; set; } = "";
        public IFileProvider WebRootFileProvider { get; set; } = new NullFileProvider();
        public string ContentRootPath { get; set; } = "";
        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
    }
}
