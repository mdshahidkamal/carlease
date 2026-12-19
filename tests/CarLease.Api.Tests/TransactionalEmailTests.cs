using Amazon.Runtime;
using CarLease.Api.Data;
using CarLease.Api.Models;
using CarLease.Api.Services;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using System.Net;
using System.Text.Json;
using Xunit;

namespace CarLease.Api.Tests;

public class TransactionalEmailTests
{
    [Theory]
    [InlineData(BookingEmailEventTypes.BookingCreated, "Ride Request Has Been Received", "Pending Review")]
    [InlineData(BookingEmailEventTypes.UserCancelled, "Ride Has Been Cancelled", "Cancelled by You")]
    [InlineData(BookingEmailEventTypes.AdminRejected, "Update on Your Ride Request", "Rejected")]
    [InlineData(BookingEmailEventTypes.AdminConfirmed, "Ride Is Confirmed", "Confirmed")]
    [InlineData(BookingEmailEventTypes.RideActivated, "Ride Is Now Active", "Active")]
    [InlineData(BookingEmailEventTypes.RideCompleted, "Thank You for Riding With Us", "Completed")]
    public void Template_RendersAllLifecycleEventsAsBrandedHtmlAndPlainText(string eventType, string subjectText, string statusText)
    {
        var rendered = new BookingEmailTemplateService().Render(eventType, CreatePayload());

        Assert.Contains("Royal Limo Service", rendered.Subject);
        Assert.Contains(subjectText, rendered.Subject);
        Assert.Contains("Luxury Chauffeur Services", rendered.HtmlBody);
        Assert.Contains("alerts@royallimoservice.us", rendered.HtmlBody);
        Assert.Contains("https://royallimoservice.us", rendered.HtmlBody);
        Assert.Contains("Booking Reference", rendered.HtmlBody);
        Assert.Contains("RLMAIL", rendered.TextBody);
        Assert.Contains(statusText, rendered.TextBody);
    }

    [Fact]
    public void Template_UsesSavedPickupTimeZoneForDisplayedDateAndTime()
    {
        var snapshot = CreateSnapshot() with
        {
            PickupDateTime = new DateTime(2024, 1, 15, 17, 30, 0, DateTimeKind.Utc),
            PickupTimeZoneId = "America/New_York"
        };
        var rendered = new BookingEmailTemplateService().Render(
            BookingEmailEventTypes.BookingCreated,
            JsonSerializer.Serialize(snapshot, new JsonSerializerOptions(JsonSerializerDefaults.Web)));

        Assert.Contains("Monday, 15 January 2024", rendered.TextBody);
        Assert.Contains("12:30 PM (UTC-05:00)", rendered.TextBody);
    }

    [Theory]
    [InlineData("Asia/Calcutta")]
    [InlineData("Asia/Kolkata")]
    public void Template_UsesIndianPickupTimeZoneAcrossDateBoundary(string timeZoneId)
    {
        var snapshot = CreateSnapshot() with
        {
            PickupDateTime = new DateTime(2024, 1, 15, 20, 0, 0, DateTimeKind.Utc),
            PickupTimeZoneId = timeZoneId
        };
        var rendered = new BookingEmailTemplateService().Render(
            BookingEmailEventTypes.BookingCreated,
            JsonSerializer.Serialize(snapshot, new JsonSerializerOptions(JsonSerializerDefaults.Web)));

        Assert.Contains("Tuesday, 16 January 2024", rendered.TextBody);
        Assert.Contains("1:30 AM (UTC+05:30)", rendered.TextBody);
    }

    [Fact]
    public void Template_EscapesCustomerContentAndOmitsMissingRejectionReason()
    {
        var snapshot = CreateSnapshot() with { CustomerName = "<script>alert(1)</script>", Pickup = "<img src=x>", RejectionReason = null };
        var payload = JsonSerializer.Serialize(snapshot, new JsonSerializerOptions(JsonSerializerDefaults.Web));
        var rendered = new BookingEmailTemplateService().Render(BookingEmailEventTypes.AdminRejected, payload);

        Assert.DoesNotContain("<script>", rendered.HtmlBody);
        Assert.Contains("&lt;script&gt;", rendered.HtmlBody);
        Assert.Contains("&lt;img src=x&gt;", rendered.HtmlBody);
        Assert.DoesNotContain("Reason for rejection", rendered.HtmlBody);
        Assert.DoesNotContain("Reason for rejection", rendered.TextBody);

        var withReason = snapshot with { RejectionReason = "Vehicle unavailable" };
        var rejection = new BookingEmailTemplateService().Render(
            BookingEmailEventTypes.AdminRejected,
            JsonSerializer.Serialize(withReason, new JsonSerializerOptions(JsonSerializerDefaults.Web)));
        Assert.Contains("Vehicle unavailable", rejection.TextBody);
    }

    [Fact]
    public async Task NotificationService_QueuesOneCustomerAndAdminAlertPerBookingEvent()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        await using var db = CreateDatabase(connection);
        var booking = CreateBooking("customer@example.com");
        db.Bookings.Add(booking);
        await db.SaveChangesAsync();
        var service = CreateNotificationService(enabled: true);

        await service.EnqueueBookingCreatedAsync(db, booking, CancellationToken.None);
        await service.EnqueueBookingCreatedAsync(db, booking, CancellationToken.None);
        await db.SaveChangesAsync();

        var notifications = await db.TransactionalEmailOutbox.OrderBy(item => item.Recipient).ToListAsync();
        Assert.Equal(2, notifications.Count);
        Assert.Equal(2, notifications.Select(item => item.EventKey).Distinct().Count());
        Assert.Contains(notifications, item => item.Recipient == "customer@example.com");
        Assert.Contains(notifications, item => item.Recipient == "alerts@royallimoservice.us");
        Assert.All(notifications, item => Assert.Equal(BookingEmailEventTypes.BookingCreated, item.EventType));
        Assert.All(notifications, item =>
        {
            var snapshot = JsonSerializer.Deserialize<BookingEmailSnapshot>(item.Payload, new JsonSerializerOptions(JsonSerializerDefaults.Web));
            Assert.Equal("Pickup & destination", snapshot?.Pickup);
        });
    }

    [Fact]
    public async Task NotificationService_ContinuesWhenOtpVerificationIsDisabled()
    {
        var configuration = new Microsoft.Extensions.Configuration.ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Auth:EmailVerificationEnabled"] = "false",
                ["Email:TransactionalNotificationsEnabled"] = "true"
            }).Build();
        var options = new EmailNotificationOptions
        {
            TransactionalNotificationsEnabled = configuration.GetValue<bool>("Email:TransactionalNotificationsEnabled")
        };
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        await using var db = CreateDatabase(connection);
        var booking = CreateBooking("customer@example.com");
        db.Bookings.Add(booking);
        await db.SaveChangesAsync();

        await CreateNotificationService(options).EnqueueBookingCreatedAsync(db, booking, CancellationToken.None);
        await db.SaveChangesAsync();

        Assert.Equal(2, await db.TransactionalEmailOutbox.CountAsync());
    }

    [Fact]
    public async Task OutboxProcessor_RetriesTransientSesFailureThenMarksMessageSent()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        await using var db = CreateDatabase(connection);
        var notification = await AddOutboxEntryAsync(db);
        var sender = new FakeTransactionalEmailSender
        {
            Exception = new AmazonServiceException("SES unavailable") { StatusCode = HttpStatusCode.ServiceUnavailable }
        };
        var processor = CreateProcessor(db, sender);

        Assert.True(await processor.ProcessNextAsync(CancellationToken.None));
        db.ChangeTracker.Clear();
        var retry = await db.TransactionalEmailOutbox.SingleAsync(item => item.Id == notification.Id);
        Assert.Equal(TransactionalEmailOutboxStatuses.Pending, retry.Status);
        Assert.Equal(1, retry.AttemptCount);
        Assert.NotNull(retry.LastError);
        Assert.True(retry.NextAttemptAtUtc > DateTime.UtcNow);

        retry.NextAttemptAtUtc = DateTime.UtcNow.AddMinutes(-1);
        await db.SaveChangesAsync();
        sender.Exception = null;
        Assert.True(await processor.ProcessNextAsync(CancellationToken.None));
        db.ChangeTracker.Clear();
        var sent = await db.TransactionalEmailOutbox.SingleAsync(item => item.Id == notification.Id);
        Assert.Equal(TransactionalEmailOutboxStatuses.Sent, sent.Status);
        Assert.Equal(2, sent.AttemptCount);
        Assert.Equal("ses-message-id", sent.SesMessageId);
        Assert.NotNull(sent.SentAtUtc);
        Assert.Equal(2, sender.SendCount);
    }

    [Fact]
    public async Task OutboxProcessor_MarksPermanentFailureVisibleAndDoesNotSendTwice()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        await using var db = CreateDatabase(connection);
        var notification = await AddOutboxEntryAsync(db);
        var sender = new FakeTransactionalEmailSender
        {
            Exception = new AmazonServiceException("SES rejected request") { StatusCode = HttpStatusCode.BadRequest }
        };
        var processor = CreateProcessor(db, sender, maxAttempts: 1);

        Assert.True(await processor.ProcessNextAsync(CancellationToken.None));
        Assert.False(await processor.ProcessNextAsync(CancellationToken.None));
        db.ChangeTracker.Clear();

        var failed = await db.TransactionalEmailOutbox.SingleAsync(item => item.Id == notification.Id);
        Assert.Equal(TransactionalEmailOutboxStatuses.Failed, failed.Status);
        Assert.Equal(1, failed.AttemptCount);
        Assert.Contains("AmazonServiceException", failed.LastError);
        Assert.Equal(1, sender.SendCount);
    }

    [Fact]
    public async Task OutboxProcessor_FailsExpiredLeaseAtRetryLimitWithoutResending()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        await using var db = CreateDatabase(connection);
        var notification = await AddOutboxEntryAsync(db);
        notification.Status = TransactionalEmailOutboxStatuses.Processing;
        notification.AttemptCount = 3;
        notification.ProcessingStartedAtUtc = DateTime.UtcNow.AddMinutes(-10);
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        var sender = new FakeTransactionalEmailSender();

        Assert.True(await CreateProcessor(db, sender, maxAttempts: 3).ProcessNextAsync(CancellationToken.None));
        db.ChangeTracker.Clear();
        var failed = await db.TransactionalEmailOutbox.SingleAsync(item => item.Id == notification.Id);
        Assert.Equal(TransactionalEmailOutboxStatuses.Failed, failed.Status);
        Assert.Contains("SES acceptance could not be confirmed", failed.LastError);
        Assert.Equal(3, failed.AttemptCount);
        Assert.Equal(0, sender.SendCount);
    }

    private static ApplicationDbContext CreateDatabase(SqliteConnection connection)
    {
        var db = new ApplicationDbContext(new DbContextOptionsBuilder<ApplicationDbContext>().UseSqlite(connection).Options);
        db.Database.EnsureCreated();
        return db;
    }

    private static BookingEmailNotificationService CreateNotificationService(bool enabled = false) =>
        CreateNotificationService(new EmailNotificationOptions { TransactionalNotificationsEnabled = enabled });

    private static BookingEmailNotificationService CreateNotificationService(EmailNotificationOptions options) =>
        new(Options.Create(options), new BookingEmailTemplateService(), NullLogger<BookingEmailNotificationService>.Instance);

    private static TransactionalEmailOutboxProcessor CreateProcessor(
        ApplicationDbContext db, FakeTransactionalEmailSender sender, int maxAttempts = 3) =>
        new(db, sender, new BookingEmailTemplateService(),
            Options.Create(new EmailNotificationOptions { MaximumRetryAttempts = maxAttempts, RetryDelayMinutes = 1 }),
            NullLogger<TransactionalEmailOutboxProcessor>.Instance);

    private static async Task<TransactionalEmailOutbox> AddOutboxEntryAsync(ApplicationDbContext db)
    {
        var booking = CreateBooking("customer@example.com");
        db.Bookings.Add(booking);
        await db.SaveChangesAsync();
        var snapshot = CreateSnapshot();
        var notification = new TransactionalEmailOutbox
        {
            EventKey = $"{booking.Id:N}:{BookingEmailEventTypes.BookingCreated}:customer@example.com",
            BookingId = booking.Id,
            BookingReference = booking.BookingReference,
            EventType = BookingEmailEventTypes.BookingCreated,
            Recipient = "customer@example.com",
            Subject = new BookingEmailTemplateService().GetSubject(BookingEmailEventTypes.BookingCreated, snapshot),
            Payload = JsonSerializer.Serialize(snapshot, new JsonSerializerOptions(JsonSerializerDefaults.Web)),
            NextAttemptAtUtc = DateTime.UtcNow
        };
        db.TransactionalEmailOutbox.Add(notification);
        await db.SaveChangesAsync();
        return notification;
    }

    private static Booking CreateBooking(string? email) => new()
    {
        BookingReference = "RLMAIL",
        Pickup = "Pickup & destination",
        Dropoff = "Drop-off",
        PickupDateTime = DateTime.UtcNow.AddDays(1),
        VehicleType = "Sedan",
        PassengerCount = 2,
        KidsCount = 1,
        BaggageCount = 2,
        EstimatedDistanceMiles = 8.5m,
        Customer = new Customer { CustomerName = "Alex", Email = email, Phone = "555" }
    };

    private static string CreatePayload() =>
        JsonSerializer.Serialize(CreateSnapshot(), new JsonSerializerOptions(JsonSerializerDefaults.Web));

    private static BookingEmailSnapshot CreateSnapshot() => new(
        "RLMAIL", "Alex", "Pickup & destination", "Midpoint", "Drop-off",
        DateTime.SpecifyKind(DateTime.UtcNow.AddDays(1), DateTimeKind.Utc), "UTC", "Sedan", 2, 1, 2, 8.5m,
        "PENDING_REVIEW", "PENDING_REVIEW", null);

    private sealed class FakeTransactionalEmailSender : ITransactionalEmailSender
    {
        public Exception? Exception { get; set; }
        public int SendCount { get; private set; }

        public Task<string?> SendAsync(TransactionalEmailMessage message, CancellationToken cancellationToken)
        {
            SendCount++;
            if (Exception is not null)
                throw Exception;
            return Task.FromResult<string?>("ses-message-id");
        }
    }
}
