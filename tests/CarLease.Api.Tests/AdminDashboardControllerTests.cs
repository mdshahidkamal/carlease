using System.Net;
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

public class AdminDashboardControllerTests
{
    [Fact]
    public async Task GetBookingCounts_ReturnsCountsAcrossCustomersAndIgnoresOtherStatuses()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        await using var db = CreateDatabase(connection);
        var first = new Customer { CustomerName = "First", Phone = "111" };
        var second = new Customer { CustomerName = "Second", Phone = "222" };
        db.Bookings.AddRange(
            new Booking { Customer = first, BookingReference = "RLA", Status = "PENDING_REVIEW" },
            new Booking { Customer = second, BookingReference = "RLB", Status = "PENDING_REVIEW" },
            new Booking { Customer = first, BookingReference = "RLC", Status = "CONFIRMED" },
            new Booking { Customer = second, BookingReference = "RLD", Status = "ACTIVE" },
            new Booking { Customer = first, BookingReference = "RLE", Status = "COMPLETED" },
            new Booking { Customer = second, BookingReference = "RLF", Status = "REJECTED" });
        await db.SaveChangesAsync();

        var result = await CreateController(db, "Development", IPAddress.Loopback).GetBookingCounts(CancellationToken.None);

        var counts = Assert.IsType<AdminBookingCounts>(Assert.IsType<OkObjectResult>(result.Result).Value);
        Assert.Equal(2, counts.PendingReview);
        Assert.Equal(1, counts.Confirmed);
        Assert.Equal(1, counts.Active);
    }

    [Theory]
    [InlineData("127.0.0.1")]
    [InlineData("::1")]
    [InlineData("::ffff:127.0.0.1")]
    public async Task GetBookingCounts_EmptyDatabaseReturnsZerosForLoopback(string address)
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        await using var db = CreateDatabase(connection);
        var result = await CreateController(db, "Development", IPAddress.Parse(address)).GetBookingCounts(CancellationToken.None);
        var counts = Assert.IsType<AdminBookingCounts>(Assert.IsType<OkObjectResult>(result.Result).Value);
        Assert.Equal(new AdminBookingCounts(0, 0, 0), counts);
    }

    [Theory]
    [InlineData("Production", "127.0.0.1")]
    [InlineData("Development", "192.0.2.1")]
    [InlineData("Development", null)]
    public async Task GetBookingCounts_DeniesUnsupportedEnvironments(string environment, string? address)
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        await using var db = CreateDatabase(connection);
        var controller = CreateController(db, environment, address is null ? null : IPAddress.Parse(address));
        var result = await controller.GetBookingCounts(CancellationToken.None);
        Assert.IsType<NotFoundResult>(result.Result);
        Assert.IsType<NotFoundResult>((await controller.GetBookings(CancellationToken.None)).Result);
        Assert.IsType<NotFoundResult>((await controller.GetCompletedBookings(CancellationToken.None)).Result);
        Assert.IsType<NotFoundResult>((await controller.GetOperationalSummary(DateTimeOffset.UtcNow, DateTimeOffset.UtcNow.AddDays(1), CancellationToken.None)).Result);
    }

    [Fact]
    public async Task Dashboard_AllowsStagingReadsAndRequiresAdminScheme()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        await using var db = CreateDatabase(connection);
        var controller = CreateController(db, "Staging", IPAddress.Parse("192.0.2.1"));
        Assert.IsType<OkObjectResult>((await controller.GetBookingCounts(CancellationToken.None)).Result);
        var authorize = Assert.Single(typeof(AdminDashboardController).GetCustomAttributes(typeof(Microsoft.AspNetCore.Authorization.AuthorizeAttribute), true));
        Assert.Equal(AdminAuthController.DashboardPolicy, ((Microsoft.AspNetCore.Authorization.AuthorizeAttribute)authorize).Policy);
    }

    [Fact]
    public async Task GetOperationalSummary_UsesHalfOpenLocalDayAndStatusRules()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        await using var db = CreateDatabase(connection);
        var start = new DateTime(2026, 11, 1, 4, 0, 0, DateTimeKind.Utc);
        var end = start.AddHours(25);
        var customer = new Customer { CustomerName = "Example", Phone = "555" };
        db.Bookings.AddRange(
            new Booking { Customer = customer, BookingReference = "RLA", CreatedAtUtc = start, PickupDateTime = start, Status = "PENDING_REVIEW", EstimatedAmountDollars = 100m },
            new Booking { Customer = customer, BookingReference = "RLB", CreatedAtUtc = end.AddTicks(-1), PickupDateTime = end.AddTicks(-1), Status = "CONFIRMED", EstimatedAmountDollars = 10.12m },
            new Booking { Customer = customer, BookingReference = "RLC", CreatedAtUtc = start.AddTicks(-1), PickupDateTime = start.AddHours(1), Status = "ACTIVE", EstimatedAmountDollars = 20.23m },
            new Booking { Customer = customer, BookingReference = "RLD", CreatedAtUtc = end, PickupDateTime = start.AddHours(2), Status = "COMPLETED", EstimatedAmountDollars = 30.34m },
            new Booking { Customer = customer, BookingReference = "RLE", CreatedAtUtc = start, PickupDateTime = start.AddHours(3), Status = "REJECTED", EstimatedAmountDollars = 40m },
            new Booking { Customer = customer, BookingReference = "RLF", CreatedAtUtc = start, PickupDateTime = end, Status = "CONFIRMED", EstimatedAmountDollars = 50m },
            new Booking { Customer = customer, BookingReference = "RLG", CreatedAtUtc = start, PickupDateTime = start.AddTicks(-1), Status = "ACTIVE", EstimatedAmountDollars = 60m },
            new Booking { Customer = customer, BookingReference = "RLH", CreatedAtUtc = start, PickupDateTime = start.AddHours(4), Status = "NO_SHOW", EstimatedAmountDollars = 70m },
            new Booking { Customer = customer, BookingReference = "RLI", CreatedAtUtc = end, PickupDateTime = start.AddHours(5), Status = "AUTO_REJECTED", EstimatedAmountDollars = 80m },
            new Booking { Customer = customer, BookingReference = "RLJ", CreatedAtUtc = end, PickupDateTime = start.AddHours(6), Status = "USER_CANCELLED", EstimatedAmountDollars = 90m });
        await db.SaveChangesAsync();
        var result = await CreateController(db, "Development", IPAddress.Loopback).GetOperationalSummary(start, end, CancellationToken.None);
        var summary = Assert.IsType<AdminOperationalSummary>(Assert.IsType<OkObjectResult>(result.Result).Value);
        Assert.Equal(new AdminOperationalSummary(6, 5, 60.69m, 220.12m), summary);
    }

    [Fact]
    public async Task GetOperationalSummary_ExcludesMissingEstimatesButCountsBookings()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        await using var db = CreateDatabase(connection);
        var start = new DateTime(2026, 12, 19, 0, 0, 0, DateTimeKind.Utc);
        var customer = new Customer { CustomerName = "Example", Phone = "555" };
        db.Bookings.AddRange(
            new Booking { Customer = customer, BookingReference = "RLMISSING", CreatedAtUtc = start, PickupDateTime = start, Status = "CONFIRMED", EstimatedAmountDollars = null },
            new Booking { Customer = customer, BookingReference = "RLKNOWN", CreatedAtUtc = start, PickupDateTime = start, Status = "CONFIRMED", EstimatedAmountDollars = 12.34m });
        await db.SaveChangesAsync();

        var result = await CreateController(db, "Development", IPAddress.Loopback).GetOperationalSummary(start, start.AddDays(1), CancellationToken.None);
        Assert.Equal(new AdminOperationalSummary(2, 2, 12.34m, 12.34m), Assert.IsType<AdminOperationalSummary>(Assert.IsType<OkObjectResult>(result.Result).Value));
    }

    [Fact]
    public async Task GetOperationalSummary_ExcludesCancelledNewBookingEstimates()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        await using var db = CreateDatabase(connection);
        var start = new DateTime(2026, 12, 19, 0, 0, 0, DateTimeKind.Utc);
        var booking = new Booking { Customer = new Customer { CustomerName = "Example", Phone = "555" }, BookingReference = "RLFUTURE", CreatedAtUtc = start, PickupDateTime = start.AddDays(2), Status = BookingStatuses.PendingReview, EstimatedAmountDollars = 20.32m };
        db.Bookings.Add(booking);
        await db.SaveChangesAsync();
        var controller = CreateController(db, "Development", IPAddress.Loopback);
        var before = Assert.IsType<AdminOperationalSummary>(Assert.IsType<OkObjectResult>((await controller.GetOperationalSummary(start, start.AddDays(1), CancellationToken.None)).Result).Value);
        Assert.Equal(new AdminOperationalSummary(1, 0, 0m, 20.32m), before);
        booking.Status = BookingStatuses.UserCancelled;
        await db.SaveChangesAsync();
        var after = Assert.IsType<AdminOperationalSummary>(Assert.IsType<OkObjectResult>((await controller.GetOperationalSummary(start, start.AddDays(1), CancellationToken.None)).Result).Value);
        Assert.Equal(new AdminOperationalSummary(1, 0, 0m, 0m), after);
    }

    [Fact]
    public async Task GetOperationalSummary_EmptyAndInvalidIntervals()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        await using var db = CreateDatabase(connection);
        var controller = CreateController(db, "Development", IPAddress.Loopback);
        var start = new DateTimeOffset(2026, 3, 8, 5, 0, 0, TimeSpan.Zero);
        var empty = await controller.GetOperationalSummary(start, start.AddHours(23), CancellationToken.None);
        Assert.Equal(new AdminOperationalSummary(0, 0, 0m, 0m), Assert.IsType<AdminOperationalSummary>(Assert.IsType<OkObjectResult>(empty.Result).Value));
        Assert.IsType<BadRequestObjectResult>((await controller.GetOperationalSummary(null, start, CancellationToken.None)).Result);
        Assert.IsType<BadRequestObjectResult>((await controller.GetOperationalSummary(start, start, CancellationToken.None)).Result);
        Assert.IsType<BadRequestObjectResult>((await controller.GetOperationalSummary(start, start.AddHours(27), CancellationToken.None)).Result);
    }

    [Fact]
    public async Task GetBookings_ReturnsActualBookingAndCustomerFieldsAcrossStatuses()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        await using var db = CreateDatabase(connection);
        var customer = new Customer { CustomerName = "Example", Phone = "555" };
        var time = new DateTime(2026, 11, 25, 12, 0, 0, DateTimeKind.Utc);
        db.Bookings.AddRange(
            new Booking { Customer = customer, BookingReference = "RLA", Pickup = "Origin", Via = "Stop", Dropoff = "Destination", PickupDateTime = time, VehicleType = "Sedan", Status = "PENDING_REVIEW", PassengerCount = 2, BaggageCount = 1, Preferences = "Child seat", PaymentMethod = PaymentMethods.Zelle, EstimatedAmountDollars = 64.25m },
            new Booking { Customer = customer, BookingReference = "RLF", PickupDateTime = time.AddDays(1), Status = "PENDING_REVIEW" },
            new Booking { Customer = customer, BookingReference = "RLG", PickupDateTime = time.AddDays(1), Status = "PENDING_REVIEW" },
            new Booking { Customer = customer, BookingReference = "RLB", PickupDateTime = time.AddDays(2), Status = "CONFIRMED" },
            new Booking { Customer = customer, BookingReference = "RLH", PickupDateTime = time.AddDays(3), Status = "CONFIRMED" },
            new Booking { Customer = customer, BookingReference = "RLC", PickupDateTime = time.AddDays(4), Status = "ACTIVE" },
            new Booking { Customer = customer, BookingReference = "RLI", PickupDateTime = time.AddHours(1), Status = "ACTIVE" },
            new Booking { Customer = customer, BookingReference = "RLD", PickupDateTime = time.AddDays(5), Status = "REJECTED" },
            new Booking { Customer = customer, BookingReference = "RLE", PickupDateTime = time.AddDays(6), Status = "COMPLETED" });
        await db.SaveChangesAsync();
        var result = await CreateController(db, "Development", IPAddress.Loopback).GetBookings(CancellationToken.None);
        var bookings = Assert.IsType<List<AdminBooking>>(Assert.IsType<OkObjectResult>(result.Result).Value);
        Assert.Equal(new[] { "RLF", "RLG", "RLA", "RLH", "RLB", "RLC", "RLI", "RLD" }, bookings.Select(booking => booking.BookingReference));
        Assert.Equal(new[] { "PENDING_REVIEW", "PENDING_REVIEW", "PENDING_REVIEW", "CONFIRMED", "CONFIRMED", "ACTIVE", "ACTIVE", "REJECTED" }, bookings.Select(booking => booking.Status));
        var pending = bookings.Single(booking => booking.BookingReference == "RLA");
        Assert.Equal("Example", pending.CustomerName);
        Assert.Equal("555", pending.Phone);
        Assert.Equal(time, pending.PickupDateTime);
        Assert.Equal("Origin", pending.Pickup);
        Assert.Equal("Stop", pending.Via);
        Assert.Equal("Destination", pending.Dropoff);
        Assert.Equal("Sedan", pending.VehicleType);
        Assert.Equal(2, pending.PassengerCount);
        Assert.Equal(1, pending.BaggageCount);
        Assert.Equal("Child seat", pending.Preferences);
        Assert.Equal(PaymentMethods.Zelle, pending.PaymentMethod);
        Assert.Equal(64.25m, pending.EstimatedAmountDollars);
        Assert.Null(bookings.Single(booking => booking.BookingReference == "RLF").PaymentMethod);
        Assert.Null(bookings.Single(booking => booking.BookingReference == "RLF").EstimatedAmountDollars);
        var completedBooking = await db.Bookings.SingleAsync(booking => booking.BookingReference == "RLE");
        db.BookingStatusHistories.Add(new BookingStatusHistory { BookingId = completedBooking.Id, PreviousStatus = "ACTIVE", NewStatus = "COMPLETED", Reason = "ADMIN_STATUS_CHANGE", ChangedBy = "ADMIN:test", ChangedAtUtc = DateTime.UtcNow.AddMinutes(-1) });
        await db.SaveChangesAsync();
        var completed = await CreateController(db, "Development", IPAddress.Loopback).GetCompletedBookings(CancellationToken.None);
        var completedBookings = Assert.IsType<List<AdminBooking>>(Assert.IsType<OkObjectResult>(completed.Result).Value);
        Assert.Equal("RLE", Assert.Single(completedBookings).BookingReference);
        Assert.Null(completedBookings[0].EstimatedAmountDollars);
        Assert.All(completedBookings, booking => Assert.Equal("COMPLETED", booking.Status));
    }

    [Fact]
    public async Task GetCompletedBookings_UsesLatestCompletionTimeAndTrailingWeek()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        await using var db = CreateDatabase(connection);
        var now = DateTime.UtcNow;
        var customer = new Customer { CustomerName = "Example", Phone = "555" };
        var newest = new Booking { Customer = customer, BookingReference = "RLNEW", Status = "COMPLETED", PickupDateTime = now.AddDays(-30), PaymentMethod = PaymentMethods.CreditCard, EstimatedAmountDollars = 123.45m, ActualAmountDollars = 100m };
        var older = new Booking { Customer = customer, BookingReference = "RLOLD", Status = "COMPLETED", PickupDateTime = now, EstimatedAmountDollars = 75.50m };
        var expired = new Booking { Customer = customer, BookingReference = "RLEXPIRED", Status = "COMPLETED" };
        var noHistory = new Booking { Customer = customer, BookingReference = "RLUNKNOWN", Status = "COMPLETED" };
        var notCompleted = new Booking { Customer = customer, BookingReference = "RLACTIVE", Status = "ACTIVE" };
        var future = new Booking { Customer = customer, BookingReference = "RLFUTURE", Status = "COMPLETED" };
        db.Bookings.AddRange(newest, older, expired, noHistory, notCompleted, future);
        await db.SaveChangesAsync();
        BookingStatusHistory Completion(Booking booking, DateTime at) => new() { BookingId = booking.Id, PreviousStatus = "ACTIVE", NewStatus = "COMPLETED", Reason = "TEST", ChangedBy = "ADMIN:test", ChangedAtUtc = at };
        db.BookingStatusHistories.AddRange(Completion(newest, now.AddDays(-5)), Completion(newest, now.AddMinutes(-1)),
            Completion(older, now.AddDays(-6).AddHours(-23)), Completion(expired, now.AddDays(-7).AddMinutes(-1)),
            Completion(notCompleted, now.AddMinutes(-1)), Completion(future, now.AddMinutes(-2)), Completion(future, now.AddDays(1)));
        await db.SaveChangesAsync();

        var result = await CreateController(db, "Development", IPAddress.Loopback).GetCompletedBookings(CancellationToken.None);
        var bookings = Assert.IsType<List<AdminBooking>>(Assert.IsType<OkObjectResult>(result.Result).Value);
        Assert.Equal(new[] { "RLNEW", "RLOLD" }, bookings.Select(booking => booking.BookingReference));
        Assert.Equal(now.AddMinutes(-1), bookings[0].CompletedAtUtc);
        Assert.Equal(now.AddDays(-6).AddHours(-23), bookings[1].CompletedAtUtc);
        Assert.Equal(PaymentMethods.CreditCard, bookings[0].PaymentMethod);
        Assert.Null(bookings[1].PaymentMethod);
        Assert.Equal(123.45m, bookings[0].EstimatedAmountDollars);
        Assert.Equal(100m, bookings[0].ActualAmountDollars);
        Assert.Equal(75.50m, bookings[1].EstimatedAmountDollars);
        Assert.Null(bookings[1].ActualAmountDollars);
    }

    [DisposablePostgresFact]
    public async Task GetCompletedBookings_WorksOnPostgres()
    {
        var connectionString = Environment.GetEnvironmentVariable("CARLEASE_TEST_COMPLETED_POSTGRES")!;
        var connection = new Npgsql.NpgsqlConnectionStringBuilder(connectionString);
        if (connection.Host is not ("localhost" or "127.0.0.1") || connection.Database is null || !connection.Database.StartsWith("carlease_completed_test_", StringComparison.Ordinal))
            throw new InvalidOperationException("Completed ride tests require an isolated local carlease_completed_test_ database.");
        await using var db = new ApplicationDbContext(new DbContextOptionsBuilder<ApplicationDbContext>().UseNpgsql(connectionString).Options);
        Assert.True(await db.Database.EnsureCreatedAsync());
        var now = DateTime.UtcNow;
        var customer = new Customer { CustomerName = "Example", Phone = "555" };
        var recent = new Booking { Customer = customer, BookingReference = "RLRECENT", Status = "COMPLETED", PickupDateTime = now.AddDays(-30), PaymentMethod = PaymentMethods.Zelle };
        var older = new Booking { Customer = customer, BookingReference = "RLOLD", Status = "COMPLETED", PickupDateTime = now };
        var expired = new Booking { Customer = customer, BookingReference = "RLEXPIRED", Status = "COMPLETED", PickupDateTime = now };
        db.Bookings.AddRange(recent, older, expired);
        db.BookingStatusHistories.AddRange(
            new BookingStatusHistory { Booking = recent, PreviousStatus = "ACTIVE", NewStatus = "COMPLETED", Reason = "TEST", ChangedBy = "ADMIN:test", ChangedAtUtc = now.AddMinutes(-1) },
            new BookingStatusHistory { Booking = older, PreviousStatus = "ACTIVE", NewStatus = "COMPLETED", Reason = "TEST", ChangedBy = "ADMIN:test", ChangedAtUtc = now.AddDays(-6) },
            new BookingStatusHistory { Booking = expired, PreviousStatus = "ACTIVE", NewStatus = "COMPLETED", Reason = "TEST", ChangedBy = "ADMIN:test", ChangedAtUtc = now.AddDays(-8) });
        await db.SaveChangesAsync();
        var result = await CreateController(db, "Development", IPAddress.Loopback).GetCompletedBookings(CancellationToken.None);
        var bookings = Assert.IsType<List<AdminBooking>>(Assert.IsType<OkObjectResult>(result.Result).Value);
        Assert.Equal(new[] { "RLRECENT", "RLOLD" }, bookings.Select(booking => booking.BookingReference));
        Assert.All(bookings, booking => Assert.NotNull(booking.CompletedAtUtc));
        Assert.Equal(PaymentMethods.Zelle, bookings[0].PaymentMethod);
        Assert.Null(bookings[1].PaymentMethod);

        var admin = new AdminLogin { Username = "admin", NormalizedUsername = "ADMIN", MustChangePassword = false };
        var session = new AdminSession { AdminLogin = admin, SecurityStamp = admin.SecurityStamp, ExpiresAtUtc = DateTime.UtcNow.AddHours(1) };
        db.AdminSessions.Add(session);
        await db.SaveChangesAsync();
        var controller = CreateController(db, "Development", IPAddress.Loopback);
        controller.HttpContext.User = new System.Security.Claims.ClaimsPrincipal(new System.Security.Claims.ClaimsIdentity(
            [new System.Security.Claims.Claim(System.Security.Claims.ClaimTypes.NameIdentifier, session.Id.ToString())], AdminAuthController.Scheme));
        controller.Request.Host = new HostString("localhost", 5292);
        controller.Request.Headers.Origin = "http://localhost:5173";
        controller.Request.Headers["X-Admin-Request"] = "booking-payment";
        Assert.IsType<NotFoundObjectResult>(await controller.GetPaymentReceiptHtml("RLRECENT", false, CancellationToken.None));
        Assert.IsType<OkObjectResult>(await controller.UpdatePayment("RLRECENT", new(35.50m, PaymentMethods.Cash, null, PaymentMethods.Zelle), CancellationToken.None));
        Assert.IsType<OkObjectResult>(await controller.UpdatePayment("RLRECENT", new(35.50m, PaymentMethods.Cash, 35.50m, PaymentMethods.Cash), CancellationToken.None));
        Assert.IsType<ConflictObjectResult>(await controller.UpdatePayment("RLRECENT", new(40m, PaymentMethods.Zelle, null, PaymentMethods.Zelle), CancellationToken.None));
        var html = Assert.IsType<FileContentResult>(await controller.GetPaymentReceiptHtml("RLRECENT", true, CancellationToken.None));
        Assert.Equal("receipt-RLRECENT.html", html.FileDownloadName);
        var afterSave = await controller.GetCompletedBookings(CancellationToken.None);
        var recentAfterSave = Assert.IsType<List<AdminBooking>>(Assert.IsType<OkObjectResult>(afterSave.Result).Value).Single(item => item.BookingReference == "RLRECENT");
        Assert.True(recentAfterSave.HasHtmlReceipt);
        db.ChangeTracker.Clear();
        var updated = await db.Bookings.SingleAsync(booking => booking.BookingReference == "RLRECENT");
        Assert.Equal(35.50m, updated.ActualAmountDollars);
        Assert.Equal(PaymentMethods.Cash, updated.PaymentMethod);
        var receipt = await db.PaymentReceipts.SingleAsync();
        Assert.Equal(35.50m, receipt.PaidAmountDollars);
        Assert.Contains("$35.50", receipt.HtmlContent);
        Assert.Empty(receipt.ImageSvg);
        Assert.Null(receipt.PdfContent);
    }

    [Fact]
    public async Task GetBookings_EmptyDatabaseReturnsEmptyList()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        await using var db = CreateDatabase(connection);
        var result = await CreateController(db, "Development", IPAddress.IPv6Loopback).GetBookings(CancellationToken.None);
        Assert.Empty(Assert.IsType<List<AdminBooking>>(Assert.IsType<OkObjectResult>(result.Result).Value));
    }

    [Fact]
    public async Task GetFailedEmailNotifications_ReturnsMaskedRecipientAndFailureDetails()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        await using var db = CreateDatabase(connection);
        var booking = new Booking
        {
            BookingReference = "RLFAILED",
            Customer = new Customer { CustomerName = "Example", Email = "alex@example.com", Phone = "555" }
        };
        db.Bookings.Add(booking);
        await db.SaveChangesAsync();
        db.TransactionalEmailOutbox.Add(new TransactionalEmailOutbox
        {
            EventKey = $"{booking.Id:N}:BookingCreated:alex@example.com",
            BookingId = booking.Id,
            BookingReference = booking.BookingReference,
            EventType = BookingEmailEventTypes.BookingCreated,
            Recipient = "alex@example.com",
            Subject = "Booking received",
            Payload = "{}",
            Status = TransactionalEmailOutboxStatuses.Failed,
            AttemptCount = 3,
            LastError = "AmazonServiceException: SES rejected request"
        });
        await db.SaveChangesAsync();

        var result = await CreateController(db, "Development", IPAddress.Loopback)
            .GetFailedEmailNotifications(CancellationToken.None);

        var failure = Assert.Single(Assert.IsType<List<FailedEmailNotification>>(Assert.IsType<OkObjectResult>(result.Result).Value));
        Assert.Equal("RLFAILED", failure.BookingReference);
        Assert.Equal("a***@example.com", failure.MaskedRecipient);
        Assert.Equal(3, failure.AttemptCount);
        Assert.Equal("AmazonServiceException: SES rejected request", failure.LastError);
    }

    private static ApplicationDbContext CreateDatabase(SqliteConnection connection)
    {
        var db = new ApplicationDbContext(new DbContextOptionsBuilder<ApplicationDbContext>().UseSqlite(connection).Options);
        db.Database.EnsureCreated();
        return db;
    }

    private static AdminDashboardController CreateController(ApplicationDbContext db, string environment, IPAddress? address)
    {
        var accounts = new AdminAccountService(db, new PasswordHasher<AdminLogin>());
        var notifications = new BookingEmailNotificationService(
            Microsoft.Extensions.Options.Options.Create(new EmailNotificationOptions()), new BookingEmailTemplateService(),
            Microsoft.Extensions.Logging.Abstractions.NullLogger<BookingEmailNotificationService>.Instance);
        var controller = new AdminDashboardController(db, accounts, new TestEnvironment { EnvironmentName = environment }, new ConfigurationBuilder().Build(), notifications);
        var http = new DefaultHttpContext();
        http.Connection.RemoteIpAddress = address;
        controller.ControllerContext = new ControllerContext { HttpContext = http };
        return controller;
    }

    private sealed class DisposablePostgresFactAttribute : FactAttribute
    {
        public DisposablePostgresFactAttribute()
        {
            if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("CARLEASE_TEST_COMPLETED_POSTGRES")))
                Skip = "Set CARLEASE_TEST_COMPLETED_POSTGRES to an empty isolated local carlease_completed_test_ database.";
        }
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
