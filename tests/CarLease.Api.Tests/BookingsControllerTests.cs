using CarLease.Api.Controllers;
using CarLease.Api.Data;
using CarLease.Api.DTOs;
using CarLease.Api.Models;
using CarLease.Api.Services;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Storage;
using Npgsql;
using Xunit;

namespace CarLease.Api.Tests;

public class BookingsControllerTests
{
    [Theory]
    [InlineData("missing")]
    [InlineData("invalid")]
    [InlineData("expired")]
    [InlineData("revoked")]
    public async Task CustomerBookings_RejectInvalidSession(string scenario)
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        await using var db = CreateDatabase(connection);
        var (controller, _, _) = await CreateAuthenticatedController(db);
        if (scenario == "missing") controller.Request.Headers.Remove("Cookie");
        if (scenario == "invalid") controller.Request.Headers.Cookie = $"{AuthController.SessionCookieName}=invalid";
        if (scenario == "expired") { (await db.CustomerSessions.SingleAsync()).ExpiresAtUtc = DateTime.UtcNow.AddMinutes(-1); await db.SaveChangesAsync(); }
        if (scenario == "revoked") { (await db.CustomerSessions.SingleAsync()).RevokedAtUtc = DateTime.UtcNow; await db.SaveChangesAsync(); }

        Assert.IsType<UnauthorizedObjectResult>((await controller.GetMyBookings(CancellationToken.None)).Result);
        Assert.IsType<UnauthorizedObjectResult>((await controller.GetMyBooking("RLEARL", CancellationToken.None)).Result);
        Assert.IsType<UnauthorizedObjectResult>(await controller.Cancel("RLEARL", new(BookingStatuses.PendingReview), CancellationToken.None));
    }

    [Fact]
    public async Task CustomerReceipts_AreVisibleOnlyToTheirOwner()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        await using var db = CreateDatabase(connection);
        var (controller, _, customer) = await CreateAuthenticatedController(db);
        var other = new Customer { CustomerName = "Other", Phone = "222" };
        var own = new Booking { Customer = customer, BookingReference = "RLOWN", Status = "COMPLETED", ActualAmountDollars = 20m };
        var foreign = new Booking { Customer = other, BookingReference = "RLOTHER", Status = "COMPLETED", ActualAmountDollars = 30m };
        var unpaid = new Booking { Customer = customer, BookingReference = "RLUNPAID", Status = "COMPLETED" };
        var active = new Booking { Customer = customer, BookingReference = "RLACTIVE", Status = "ACTIVE", ActualAmountDollars = 40m };
        var legacy = new Booking { Customer = customer, BookingReference = "RLLEGACY", Status = "COMPLETED", ActualAmountDollars = 10m };
        var admin = new AdminLogin { Username = "admin", NormalizedUsername = "ADMIN" };
        db.AddRange(own, foreign, unpaid, active, legacy, admin);
        db.PaymentReceipts.AddRange(
            new PaymentReceipt { Booking = own, PaidAmountDollars = 20, PaymentMethod = "CASH", IssuedAtUtc = DateTime.UtcNow, IssuedByAdminId = admin.Id, ImageSvg = "<svg>own</svg>", PdfContent = [1, 2, 3], HtmlContent = "<html>own</html>" },
            new PaymentReceipt { Booking = foreign, PaidAmountDollars = 30, PaymentMethod = "ZELLE", IssuedAtUtc = DateTime.UtcNow, IssuedByAdminId = admin.Id, ImageSvg = "<svg>other</svg>", PdfContent = [4, 5, 6], HtmlContent = "<html>other</html>" },
            new PaymentReceipt { Booking = unpaid, PaidAmountDollars = 20, PaymentMethod = "CASH", IssuedAtUtc = DateTime.UtcNow, IssuedByAdminId = admin.Id, ImageSvg = "<svg>unpaid</svg>", PdfContent = [7], HtmlContent = "<html>unpaid</html>" },
            new PaymentReceipt { Booking = active, PaidAmountDollars = 40, PaymentMethod = "CASH", IssuedAtUtc = DateTime.UtcNow, IssuedByAdminId = admin.Id, ImageSvg = "<svg>active</svg>", PdfContent = [8], HtmlContent = "<html>active</html>" },
            new PaymentReceipt { Booking = legacy, PaidAmountDollars = 10, PaymentMethod = "CASH", IssuedAtUtc = DateTime.UtcNow, IssuedByAdminId = admin.Id, ImageSvg = "<svg>legacy</svg>" });
        await db.SaveChangesAsync();
        var list = Assert.IsType<OkObjectResult>(await controller.GetMyReceipts(CancellationToken.None));
        var serialized = System.Text.Json.JsonSerializer.Serialize(list.Value);
        Assert.Contains("RLOWN", serialized);
        Assert.DoesNotContain("RLOTHER", serialized);
        Assert.DoesNotContain("RLUNPAID", serialized);
        Assert.DoesNotContain("RLACTIVE", serialized);
        foreach (var reference in new[] { "RLUNPAID", "RLACTIVE" })
            Assert.IsType<NotFoundObjectResult>(await controller.GetMyReceiptHtml(reference, false, CancellationToken.None));
        var summaries = System.Text.Json.JsonSerializer.SerializeToElement(list.Value);
        Assert.True(summaries.EnumerateArray().Single(item => item.GetProperty("BookingReference").GetString() == "RLOWN").GetProperty("HasHtmlReceipt").GetBoolean());
        Assert.False(summaries.EnumerateArray().Single(item => item.GetProperty("BookingReference").GetString() == "RLLEGACY").GetProperty("HasHtmlReceipt").GetBoolean());
        Assert.IsType<NotFoundObjectResult>(await controller.GetMyReceiptHtml("RLLEGACY", false, CancellationToken.None));
        var html = Assert.IsType<FileContentResult>(await controller.GetMyReceiptHtml("RLOWN", true, CancellationToken.None));
        Assert.Equal("receipt-RLOWN.html", html.FileDownloadName);
        Assert.Equal("<html>own</html>", System.Text.Encoding.UTF8.GetString(html.FileContents));
        Assert.IsType<NotFoundObjectResult>(await controller.GetMyReceiptHtml("RLOTHER", false, CancellationToken.None));
        controller.Request.Headers.Remove("Cookie");
        Assert.IsType<UnauthorizedObjectResult>(await controller.GetMyReceiptHtml("RLOWN", false, CancellationToken.None));
        Assert.IsType<UnauthorizedObjectResult>(await controller.GetMyReceipts(CancellationToken.None));
    }

    [Theory]
    [InlineData("PENDING_REVIEW")]
    [InlineData("CONFIRMED")]
    public async Task Cancel_UpdatesOwnedBookingAndWritesHistory(string initialStatus)
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        await using var db = CreateDatabase(connection);
        var (controller, _, customer) = await CreateAuthenticatedController(db, enableNotifications: true);
        var booking = new Booking { Customer = customer, BookingReference = "RLCANCEL", Status = initialStatus, PickupDateTime = DateTime.UtcNow.AddDays(1) };
        db.Bookings.Add(booking);
        await db.SaveChangesAsync();
        var before = DateTime.UtcNow;

        Assert.IsType<NoContentResult>(await controller.Cancel(booking.BookingReference, new(initialStatus), CancellationToken.None));

        db.ChangeTracker.Clear();
        Assert.Equal(BookingStatuses.UserCancelled, (await db.Bookings.SingleAsync()).Status);
        var history = Assert.Single(await db.BookingStatusHistories.ToListAsync());
        Assert.Equal(booking.Id, history.BookingId);
        Assert.Equal(initialStatus, history.PreviousStatus);
        Assert.Equal(BookingStatuses.UserCancelled, history.NewStatus);
        Assert.Equal("CUSTOMER_CANCELLATION", history.Reason);
        Assert.Equal($"CUSTOMER:{customer.Id}", history.ChangedBy);
        Assert.InRange(DateTime.SpecifyKind(history.ChangedAtUtc, DateTimeKind.Utc), before, DateTime.UtcNow);
        var details = Assert.IsType<CustomerBookingDetails>(Assert.IsType<OkObjectResult>((await controller.GetMyBooking(booking.BookingReference, CancellationToken.None)).Result).Value);
        var list = Assert.IsType<List<CustomerBookingSummary>>(Assert.IsType<OkObjectResult>((await controller.GetMyBookings(CancellationToken.None)).Result).Value);
        Assert.Equal(BookingStatuses.UserCancelled, details.Status);
        Assert.Empty(list);
        var notifications = await db.TransactionalEmailOutbox.ToListAsync();
        Assert.Equal(2, notifications.Count);
        Assert.All(notifications, notification => Assert.Equal(BookingEmailEventTypes.UserCancelled, notification.EventType));
        Assert.Contains(notifications, notification => notification.Recipient == "alex@example.com");
        Assert.Contains(notifications, notification => notification.Recipient == "alerts@royallimoservice.us");
        Assert.All(notifications, notification => Assert.Contains(initialStatus, notification.Payload));
    }

    [Theory]
    [InlineData("ACTIVE")]
    [InlineData("COMPLETED")]
    [InlineData("REJECTED")]
    [InlineData("AUTO_REJECTED")]
    [InlineData("USER_CANCELLED")]
    public async Task Cancel_RejectsIneligibleStatus(string status)
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        await using var db = CreateDatabase(connection);
        var (controller, _, customer) = await CreateAuthenticatedController(db, enableNotifications: true);
        db.Bookings.Add(new Booking { Customer = customer, BookingReference = "RLTEST", Status = status });
        await db.SaveChangesAsync();

        Assert.IsType<BadRequestObjectResult>(await controller.Cancel("RLTEST", new(status), CancellationToken.None));
        db.ChangeTracker.Clear();
        Assert.Equal(status, (await db.Bookings.SingleAsync()).Status);
        Assert.Empty(await db.BookingStatusHistories.ToListAsync());
        Assert.Empty(await db.TransactionalEmailOutbox.ToListAsync());
    }

    [Fact]
    public async Task Cancel_RejectsOtherCustomerAndStaleStatus()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        await using var db = CreateDatabase(connection);
        var (controller, _, customer) = await CreateAuthenticatedController(db);
        var other = new Customer { CustomerName = "Other", Phone = "222" };
        db.Bookings.AddRange(new Booking { Customer = customer, BookingReference = "RLOWN", Status = "CONFIRMED" },
            new Booking { Customer = other, BookingReference = "RLOTHER", Status = "PENDING_REVIEW" });
        await db.SaveChangesAsync();

        Assert.IsType<NotFoundObjectResult>(await controller.Cancel("RLOTHER", new("PENDING_REVIEW"), CancellationToken.None));
        Assert.IsType<NotFoundObjectResult>(await controller.Cancel("MISSING", new("PENDING_REVIEW"), CancellationToken.None));
        Assert.IsType<ConflictObjectResult>(await controller.Cancel("RLOWN", new("PENDING_REVIEW"), CancellationToken.None));
        db.ChangeTracker.Clear();
        Assert.Equal("CONFIRMED", (await db.Bookings.SingleAsync(x => x.BookingReference == "RLOWN")).Status);
        Assert.Equal("PENDING_REVIEW", (await db.Bookings.SingleAsync(x => x.BookingReference == "RLOTHER")).Status);
        Assert.Empty(await db.BookingStatusHistories.ToListAsync());
    }

    [Fact]
    public async Task Cancel_RollsBackStatusWhenHistoryInsertFails()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        await using var db = CreateDatabase(connection);
        var (controller, _, customer) = await CreateAuthenticatedController(db, enableNotifications: true);
        db.Bookings.Add(new Booking { Customer = customer, BookingReference = "RLTEST", Status = "PENDING_REVIEW" });
        await db.SaveChangesAsync();
        await db.Database.ExecuteSqlRawAsync("CREATE TRIGGER reject_history BEFORE INSERT ON \"BookingStatusHistory\" BEGIN SELECT RAISE(ABORT, 'history failure'); END;");

        await Assert.ThrowsAsync<DbUpdateException>(() => controller.Cancel("RLTEST", new("PENDING_REVIEW"), CancellationToken.None));
        db.ChangeTracker.Clear();
        Assert.Equal("PENDING_REVIEW", (await db.Bookings.SingleAsync()).Status);
        Assert.Empty(await db.BookingStatusHistories.ToListAsync());
        Assert.Empty(await db.TransactionalEmailOutbox.ToListAsync());
    }

    [Fact]
    public async Task Cancel_ReturnsConflictWhenConditionalUpdateDoesNotApply()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        await using var db = CreateDatabase(connection);
        var (controller, _, customer) = await CreateAuthenticatedController(db, enableNotifications: true);
        db.Bookings.Add(new Booking { Customer = customer, BookingReference = "RLTEST", Status = "PENDING_REVIEW" });
        await db.SaveChangesAsync();
        await db.Database.ExecuteSqlRawAsync("CREATE TRIGGER skip_cancel BEFORE UPDATE OF \"Status\" ON \"Bookings\" BEGIN SELECT RAISE(IGNORE); END;");

        Assert.IsType<ConflictObjectResult>(await controller.Cancel("RLTEST", new("PENDING_REVIEW"), CancellationToken.None));
        db.ChangeTracker.Clear();
        Assert.Equal("PENDING_REVIEW", (await db.Bookings.SingleAsync()).Status);
        Assert.Empty(await db.BookingStatusHistories.ToListAsync());
        Assert.Empty(await db.TransactionalEmailOutbox.ToListAsync());
    }

    [Fact]
    public async Task CustomerBookings_ReturnsOwnBookingsAcrossStatusesAndDetailsOnlyForOwner()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        await using var db = CreateDatabase(connection);
        var (controller, _, customer) = await CreateAuthenticatedController(db);
        var other = new Customer { CustomerName = "Other", Phone = "+1 404 555 0111", Email = "other@example.com" };
        var pickup = DateTime.UtcNow.AddDays(1);
        db.Bookings.AddRange(
            new Booking { Customer = customer, BookingReference = "RLLATE", Pickup = "A", Dropoff = "B", PickupDateTime = pickup.AddHours(1) },
            new Booking { Customer = customer, BookingReference = "RLEARL", Pickup = "Origin", Via = "Stop", Dropoff = "Destination", PickupDateTime = pickup, VehicleType = "Sedan", PassengerCount = 2, KidsCount = 1, BaggageCount = 2, EstimatedDistanceMiles = 7.4m, EstimatedAmountDollars = 0m, Preferences = "Child seat" },
            new Booking { Customer = customer, BookingReference = "RLDONE", Status = "CONFIRMED", PickupDateTime = pickup.AddHours(-2) },
            new Booking { Customer = customer, BookingReference = "RLREJX", Status = "REJECTED", PickupDateTime = pickup.AddHours(-1) },
            new Booking { Customer = customer, BookingReference = "RLACTV", Status = "ACTIVE", PickupDateTime = pickup.AddHours(-2) },
            new Booking { Customer = customer, BookingReference = "RLCOMP", Status = "COMPLETED", PickupDateTime = pickup },
            new Booking { Customer = other, BookingReference = "RLOTHR", PickupDateTime = pickup });
        await db.SaveChangesAsync();

        var bookings = Assert.IsType<List<CustomerBookingSummary>>(Assert.IsType<OkObjectResult>((await controller.GetMyBookings(CancellationToken.None)).Result).Value);
        Assert.Equal(new[] { "RLLATE", "RLEARL", "RLDONE", "RLREJX", "RLACTV" }.OrderBy(x => x), bookings.Select(x => x.BookingReference).OrderBy(x => x));
        var detail = Assert.IsType<CustomerBookingDetails>(Assert.IsType<OkObjectResult>((await controller.GetMyBooking("RLEARL", CancellationToken.None)).Result).Value);
        Assert.Equal("RLEARL", detail.BookingReference);
        Assert.Equal("Origin", detail.Pickup);
        Assert.Equal("Stop", detail.Via);
        Assert.Equal("Destination", detail.Dropoff);
        Assert.Equal(pickup, detail.PickupDateTime);
        Assert.Equal("PENDING_REVIEW", detail.Status);
        Assert.Equal("Sedan", detail.VehicleType);
        Assert.Equal(2, detail.PassengerCount);
        Assert.Equal(1, detail.KidsCount);
        Assert.Equal(2, detail.BaggageCount);
        Assert.Equal(7.4m, detail.EstimatedDistanceMiles);
        Assert.Equal(0m, detail.EstimatedAmountDollars);
        Assert.Equal("Child seat", detail.Preferences);
        Assert.Null(detail.PaymentMethod);
        var completed = Assert.IsType<CustomerBookingDetails>(Assert.IsType<OkObjectResult>((await controller.GetMyBooking("RLCOMP", CancellationToken.None)).Result).Value);
        Assert.Equal("COMPLETED", completed.Status);
        Assert.Null(completed.EstimatedAmountDollars);
        Assert.IsType<NotFoundObjectResult>((await controller.GetMyBooking("RLOTHR", CancellationToken.None)).Result);
        Assert.IsType<NotFoundObjectResult>((await controller.GetMyBooking("MISSING", CancellationToken.None)).Result);
    }

    [Fact]
    public async Task GetMyBookings_LimitsAfterFilteringAndOrdering()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        await using var db = CreateDatabase(connection);
        var (controller, _, customer) = await CreateAuthenticatedController(db);
        var other = new Customer { CustomerName = "Other", Phone = "+1 404 555 0111" };
        var pickup = new DateTime(2026, 11, 25, 12, 0, 0, DateTimeKind.Utc);
        var pendingOlder = new Booking { Customer = customer, BookingReference = "RLPEND2", Status = "PENDING_REVIEW", PickupDateTime = pickup.AddHours(3), CreatedAtUtc = pickup.AddHours(1) };
        var pendingNewer = new Booking { Customer = customer, BookingReference = "RLPEND1", Status = "PENDING_REVIEW", PickupDateTime = pickup.AddHours(2), CreatedAtUtc = pickup.AddHours(2) };
        var confirmed1 = new Booking { Customer = customer, BookingReference = "RLCONF1", Status = "CONFIRMED", PickupDateTime = pickup.AddHours(-2), CreatedAtUtc = pickup };
        var confirmed2 = new Booking { Customer = customer, BookingReference = "RLCONF2", Status = "CONFIRMED", PickupDateTime = pickup.AddHours(-1), CreatedAtUtc = pickup };
        var active1 = new Booking { Customer = customer, BookingReference = "RLACTV1", Status = "ACTIVE", PickupDateTime = pickup, CreatedAtUtc = pickup };
        var active2 = new Booking { Customer = customer, BookingReference = "RLACTV2", Status = "ACTIVE", PickupDateTime = pickup.AddHours(1), CreatedAtUtc = pickup };
        var completed = new Booking { Customer = customer, BookingReference = "RLCOMP", Status = "COMPLETED", PickupDateTime = pickup, CreatedAtUtc = pickup };
        var cancelled = new Booking { Customer = customer, BookingReference = "RLCANCEL", Status = "USER_CANCELLED", PickupDateTime = pickup, CreatedAtUtc = pickup };
        var otherBooking = new Booking { Customer = other, BookingReference = "RLOTHER", Status = "PENDING_REVIEW", PickupDateTime = pickup, CreatedAtUtc = pickup };
        db.Bookings.AddRange(pendingOlder, pendingNewer, confirmed1, confirmed2, active1, active2, completed, cancelled, otherBooking);
        db.BookingStatusHistories.AddRange(
            new BookingStatusHistory { Booking = confirmed1, ChangedAtUtc = pickup.AddHours(6) },
            new BookingStatusHistory { Booking = confirmed1, ChangedAtUtc = pickup.AddHours(-1) },
            new BookingStatusHistory { Booking = confirmed2, ChangedAtUtc = pickup.AddHours(5) },
            new BookingStatusHistory { Booking = active1, ChangedAtUtc = pickup.AddHours(4) },
            new BookingStatusHistory { Booking = active2, ChangedAtUtc = pickup.AddHours(3) },
            new BookingStatusHistory { Booking = completed, ChangedAtUtc = pickup.AddHours(10) },
            new BookingStatusHistory { Booking = cancelled, ChangedAtUtc = pickup.AddHours(9) },
            new BookingStatusHistory { Booking = otherBooking, ChangedAtUtc = pickup.AddHours(8) });
        await db.SaveChangesAsync();

        var result = await controller.GetMyBookings(CancellationToken.None);
        var bookings = Assert.IsType<List<CustomerBookingSummary>>(Assert.IsType<OkObjectResult>(result.Result).Value);
        Assert.Equal(new[] { "RLCONF1", "RLCONF2", "RLACTV1", "RLACTV2", "RLPEND1" }, bookings.Select(x => x.BookingReference));
    }

    [PostgresFact]
    public async Task GetMyBookings_OrdersByLatestHistoryOnPostgres()
    {
        var connectionString = Environment.GetEnvironmentVariable("CARLEASE_TEST_POSTGRES")!;
        var schema = "customer_bookings_test_" + Guid.NewGuid().ToString("N");
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        await using (var command = new NpgsqlCommand($"CREATE SCHEMA \"{schema}\"", connection)) await command.ExecuteNonQueryAsync();
        try
        {
            var scopedConnection = new NpgsqlConnectionStringBuilder(connectionString) { SearchPath = schema }.ConnectionString;
            await using var db = new ApplicationDbContext(new DbContextOptionsBuilder<ApplicationDbContext>().UseNpgsql(scopedConnection).Options);
            await db.GetService<IRelationalDatabaseCreator>().CreateTablesAsync();
            var (controller, _, customer) = await CreateAuthenticatedController(db);
            var date = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
            var withHistory = new Booking { Customer = customer, BookingReference = "HISTORY", CreatedAtUtc = date, PickupDateTime = date };
            var withoutHistory = new Booking { Customer = customer, BookingReference = "NEW", CreatedAtUtc = date.AddDays(2), PickupDateTime = date };
            db.Bookings.AddRange(withHistory, withoutHistory);
            db.BookingStatusHistories.AddRange(
                new BookingStatusHistory { Booking = withHistory, ChangedAtUtc = date.AddDays(3) },
                new BookingStatusHistory { Booking = withHistory, ChangedAtUtc = date.AddDays(1) });
            await db.SaveChangesAsync();

            var result = await controller.GetMyBookings(CancellationToken.None);
            var bookings = Assert.IsType<List<CustomerBookingSummary>>(Assert.IsType<OkObjectResult>(result.Result).Value);
            Assert.Equal(new[] { "HISTORY", "NEW" }, bookings.Select(x => x.BookingReference));
        }
        finally
        {
            await using var command = new NpgsqlCommand($"DROP SCHEMA \"{schema}\" CASCADE", connection);
            await command.ExecuteNonQueryAsync();
        }
    }

    private sealed class PostgresFactAttribute : FactAttribute
    {
        public PostgresFactAttribute()
        {
            if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("CARLEASE_TEST_POSTGRES")))
                Skip = "Set CARLEASE_TEST_POSTGRES to a disposable PostgreSQL test database to run integration tests.";
        }
    }

    [Fact]
    public async Task GetMyBookings_ReturnsEmptyListWhenNoneExist()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        await using var db = CreateDatabase(connection);
        var (controller, _, _) = await CreateAuthenticatedController(db);
        var result = await controller.GetMyBookings(CancellationToken.None);
        Assert.Empty(Assert.IsType<List<CustomerBookingSummary>>(Assert.IsType<OkObjectResult>(result.Result).Value));
    }

    [Fact]
    public async Task Create_ReturnsUnauthorized_WhenNoSessionCookieIsSent()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        await using var db = CreateDatabase(connection);
        var controller = CreateController(db);

        var result = await controller.Create(CreateRequest(), CancellationToken.None);

        Assert.IsType<UnauthorizedObjectResult>(result.Result);
        Assert.Empty(await db.Bookings.ToListAsync());
    }

    [Fact]
    public async Task Create_AssociatesBookingWithAuthenticatedCustomer()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        await using var db = CreateDatabase(connection);
        var (controller, vehicle, customer) = await CreateAuthenticatedController(db, enableNotifications: true);
        var request = CreateRequest();
        request.VehicleId = vehicle.Id;
        request.PickupAtUtc = DateTimeOffset.UtcNow.AddDays(1).AddMinutes(5).ToOffset(TimeSpan.FromHours(-5));
        request.Pickup = "  Pickup address  ";
        request.PickupPlaceId = "pickup-id";
        request.PickupLatitude = 33.749;
        request.PickupLongitude = -84.388;
        request.Via = "  Stop address  ";
        request.Dropoff = "  Dropoff address  ";
        request.DropoffPlaceId = "dropoff-id";
        request.DropoffLatitude = 33.64;
        request.DropoffLongitude = -84.427;
        request.EstimatedDistanceMiles = 7.386m;
        request.PassengerCount = 2;
        request.KidsCount = 1;
        request.BaggageCount = 2;
        request.Preferences = "  Child seat  ";

        var result = await controller.Create(request, CancellationToken.None);

        var response = Assert.IsType<ObjectResult>(result.Result);
        Assert.Equal(StatusCodes.Status201Created, response.StatusCode);
        db.ChangeTracker.Clear();
        var booking = Assert.Single(await db.Bookings.ToListAsync());
        Assert.Equal(customer.Id, booking.CustomerId);
        Assert.Equal(vehicle.Id, booking.VehicleId);
        Assert.Equal(vehicle.VehicleName, booking.VehicleType);
        Assert.Matches("^RL[ABCDEFGHJKLMNPQRSTUVWXYZ23456789]{4}$", booking.BookingReference);
        Assert.Equal(request.PickupAtUtc.Value.UtcDateTime, booking.PickupDateTime);
        Assert.Equal("Pickup address", booking.Pickup);
        Assert.Equal(request.PickupPlaceId, booking.PickupPlaceId);
        Assert.Equal(request.PickupLatitude, booking.PickupLatitude);
        Assert.Equal(request.PickupLongitude, booking.PickupLongitude);
        Assert.Equal("Stop address", booking.Via);
        Assert.Equal("Dropoff address", booking.Dropoff);
        Assert.Equal(request.DropoffPlaceId, booking.DropoffPlaceId);
        Assert.Equal(request.DropoffLatitude, booking.DropoffLatitude);
        Assert.Equal(request.DropoffLongitude, booking.DropoffLongitude);
        Assert.Equal(7.39m, booking.EstimatedDistanceMiles);
        Assert.Equal(14.78m, booking.EstimatedAmountDollars);
        Assert.Equal(2, booking.PassengerCount);
        Assert.Equal(1, booking.KidsCount);
        Assert.Equal(2, booking.BaggageCount);
        Assert.Equal("Child seat", booking.Preferences);
        Assert.Equal("PENDING_REVIEW", booking.Status);
        var notifications = await db.TransactionalEmailOutbox.ToListAsync();
        Assert.Equal(2, notifications.Count);
        Assert.All(notifications, notification => Assert.Equal(BookingEmailEventTypes.BookingCreated, notification.EventType));
        Assert.Contains(notifications, notification => notification.Recipient == customer.Email);
        Assert.Contains(notifications, notification => notification.Recipient == "alerts@royallimoservice.us");
        Assert.All(notifications, notification => Assert.Contains(booking.BookingReference, notification.Subject));
    }

    [Theory]
    [InlineData(PaymentMethods.Cash)]
    [InlineData(PaymentMethods.Zelle)]
    [InlineData(PaymentMethods.CreditCard)]
    public async Task Create_PersistsPaymentMethodAndReturnsItInRideDetails(string paymentMethod)
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        await using var db = CreateDatabase(connection);
        var (controller, vehicle, _) = await CreateAuthenticatedController(db);
        var request = CreateRequest();
        request.VehicleId = vehicle.Id;
        request.PaymentMethod = paymentMethod;

        var result = await controller.Create(request, CancellationToken.None);
        Assert.Equal(StatusCodes.Status201Created, Assert.IsType<ObjectResult>(result.Result).StatusCode);
        db.ChangeTracker.Clear();
        var booking = await db.Bookings.SingleAsync();
        Assert.Equal(paymentMethod, booking.PaymentMethod);
        var details = Assert.IsType<CustomerBookingDetails>(Assert.IsType<OkObjectResult>((await controller.GetMyBooking(booking.BookingReference, CancellationToken.None)).Result).Value);
        Assert.Equal(paymentMethod, details.PaymentMethod);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("cash")]
    [InlineData("OTHER")]
    public async Task Create_RejectsMissingOrUnsupportedPaymentMethod(string? paymentMethod)
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        await using var db = CreateDatabase(connection);
        var (controller, vehicle, _) = await CreateAuthenticatedController(db);
        var request = CreateRequest();
        request.VehicleId = vehicle.Id;
        request.PaymentMethod = paymentMethod;

        Assert.IsType<BadRequestObjectResult>((await controller.Create(request, CancellationToken.None)).Result);
        Assert.Empty(await db.Bookings.ToListAsync());
    }

    [Theory]
    [InlineData("Asia/Calcutta")]
    [InlineData("Asia/Kolkata")]
    [InlineData("America/New_York")]
    [InlineData("UTC")]
    public async Task Create_AcceptsAndPersistsBrowserTimeZone(string timeZoneId)
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        await using var db = CreateDatabase(connection);
        var (controller, vehicle, _) = await CreateAuthenticatedController(db);
        var request = CreateRequest();
        request.VehicleId = vehicle.Id;
        request.PickupTimeZoneId = timeZoneId;

        var result = await controller.Create(request, CancellationToken.None);

        Assert.Equal(StatusCodes.Status201Created, Assert.IsType<ObjectResult>(result.Result).StatusCode);
        Assert.Equal(timeZoneId, (await db.Bookings.SingleAsync()).PickupTimeZoneId);
    }

    [Fact]
    public async Task Create_RejectsInvalidTimeZone()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        await using var db = CreateDatabase(connection);
        var (controller, vehicle, _) = await CreateAuthenticatedController(db);
        var request = CreateRequest();
        request.VehicleId = vehicle.Id;
        request.PickupTimeZoneId = "Invalid/TimeZone";

        Assert.IsType<BadRequestObjectResult>((await controller.Create(request, CancellationToken.None)).Result);
        Assert.Empty(await db.Bookings.ToListAsync());
    }

    [Fact]
    public async Task Create_SkipsInvalidCustomerEmailButKeepsAdminAlert()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        await using var db = CreateDatabase(connection);
        var (controller, vehicle, customer) = await CreateAuthenticatedController(db, enableNotifications: true);
        customer.Email = "invalid-address";
        await db.SaveChangesAsync();
        var request = CreateRequest();
        request.VehicleId = vehicle.Id;

        var result = await controller.Create(request, CancellationToken.None);

        Assert.Equal(StatusCodes.Status201Created, Assert.IsType<ObjectResult>(result.Result).StatusCode);
        var notification = Assert.Single(await db.TransactionalEmailOutbox.ToListAsync());
        Assert.Equal("alerts@royallimoservice.us", notification.Recipient);
    }

    [Theory]
    [InlineData(null)]
    [InlineData(-1d)]
    [InlineData(10000000000d)]
    public async Task Create_RejectsMissingOrInvalidDistance(double? miles)
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        await using var db = CreateDatabase(connection);
        var (controller, vehicle, _) = await CreateAuthenticatedController(db);
        var request = CreateRequest();
        request.VehicleId = vehicle.Id;
        request.EstimatedDistanceMiles = miles is null ? null : (decimal)miles.Value;

        var result = await controller.Create(request, CancellationToken.None);

        Assert.IsType<BadRequestObjectResult>(result.Result);
        Assert.Empty(await db.Bookings.ToListAsync());
    }

    [Fact]
    public async Task Create_PersistsManualLocationsAndZeroDistance()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        await using var db = CreateDatabase(connection);
        var (controller, vehicle, _) = await CreateAuthenticatedController(db);
        var request = CreateRequest();
        request.VehicleId = vehicle.Id;
        request.EstimatedDistanceMiles = 0m;

        var result = await controller.Create(request, CancellationToken.None);

        Assert.Equal(StatusCodes.Status201Created, Assert.IsType<ObjectResult>(result.Result).StatusCode);
        db.ChangeTracker.Clear();
        var booking = Assert.Single(await db.Bookings.ToListAsync());
        Assert.Equal(0m, booking.EstimatedDistanceMiles);
        Assert.Equal(0m, booking.EstimatedAmountDollars);
        Assert.Null(booking.PickupPlaceId);
        Assert.Null(booking.PickupLatitude);
        Assert.Null(booking.Via);
        Assert.Null(booking.DropoffPlaceId);
        Assert.Null(booking.DropoffLongitude);
    }

    [Theory]
    [InlineData(2, 7.385, 14.78)]
    [InlineData(3, 7.385, 22.17)]
    [InlineData(2.5, 1.01, 2.53)]
    public async Task Create_UsesSelectedVehicleRateAndRoundsToCents(double rate, double miles, double expected)
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        await using var db = CreateDatabase(connection);
        var (controller, vehicle, _) = await CreateAuthenticatedController(db);
        vehicle.RatePerMile = (decimal)rate;
        await db.SaveChangesAsync();
        var request = CreateRequest();
        request.VehicleId = vehicle.Id;
        request.EstimatedDistanceMiles = (decimal)miles;

        var result = await controller.Create(request, CancellationToken.None);

        Assert.Equal(StatusCodes.Status201Created, Assert.IsType<ObjectResult>(result.Result).StatusCode);
        vehicle.RatePerMile = 9m;
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        var booking = await db.Bookings.SingleAsync();
        Assert.Equal((decimal)expected, booking.EstimatedAmountDollars);
        var details = await controller.GetMyBooking(booking.BookingReference, CancellationToken.None);
        Assert.Equal((decimal)expected, Assert.IsType<CustomerBookingDetails>(Assert.IsType<OkObjectResult>(details.Result).Value).EstimatedAmountDollars);
    }

    [Theory]
    [InlineData(null, 7.4)]
    [InlineData(0d, 7.4)]
    [InlineData(3d, 9999999999.99)]
    public async Task Create_RejectsMissingRateOrExcessiveEstimate(double? rate, double miles)
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        await using var db = CreateDatabase(connection);
        var (controller, vehicle, _) = await CreateAuthenticatedController(db, enableNotifications: true);
        vehicle.RatePerMile = rate is null ? null : (decimal)rate.Value;
        await db.SaveChangesAsync();
        var request = CreateRequest();
        request.VehicleId = vehicle.Id;
        request.EstimatedDistanceMiles = (decimal)miles;

        var result = await controller.Create(request, CancellationToken.None);

        Assert.IsType<BadRequestObjectResult>(result.Result);
        Assert.Empty(await db.Bookings.ToListAsync());
        Assert.Empty(await db.TransactionalEmailOutbox.ToListAsync());
    }

    [Theory]
    [InlineData("missing")]
    [InlineData("inactive")]
    [InlineData("passengers")]
    [InlineData("baggage")]
    [InlineData("missing-baggage")]
    [InlineData("zero-passengers")]
    [InlineData("past")]
    [InlineData("under-24h")]
    [InlineData("no-time")]
    public async Task Create_RejectsInvalidVehicleCapacityOrTime(string scenario)
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        await using var db = CreateDatabase(connection);
        var (controller, vehicle, _) = await CreateAuthenticatedController(db);
        var request = CreateRequest();
        request.VehicleId = vehicle.Id;
        switch (scenario)
        {
            case "missing": request.VehicleId = Guid.NewGuid(); break;
            case "inactive": vehicle.IsActive = false; await db.SaveChangesAsync(); break;
            case "passengers": request.PassengerCount = vehicle.PassengerCapacity + 1; break;
            case "baggage": request.BaggageCount = vehicle.LuggageCapacity + 1; break;
            case "missing-baggage": request.BaggageCount = null; break;
            case "zero-passengers": request.PassengerCount = 0; break;
            case "past": request.PickupAtUtc = DateTimeOffset.UtcNow.AddMinutes(-2); break;
            case "under-24h": request.PickupAtUtc = DateTimeOffset.UtcNow.AddHours(23).AddMinutes(50); break;
            case "no-time": request.PickupAtUtc = null; break;
        }
        var result = await controller.Create(request, CancellationToken.None);
        Assert.IsType<BadRequestObjectResult>(result.Result);
        Assert.Empty(await db.Bookings.ToListAsync());
    }

    [Theory]
    [InlineData(3, 3, 3, 3, true)]
    [InlineData(4, 3, 3, 3, false)]
    [InlineData(4, 3, 4, 3, true)]
    [InlineData(2, 4, 4, 3, false)]
    [InlineData(4, 4, 7, 6, true)]
    [InlineData(5, 4, 7, 6, true)]
    [InlineData(7, 6, 7, 6, true)]
    [InlineData(8, 2, 7, 6, false)]
    [InlineData(7, 7, 7, 6, false)]
    [InlineData(2, 0, 3, 3, true)]
    public async Task Create_EnforcesBothConfiguredCapacities(int passengers, int bags, int capacity, int luggage, bool eligible)
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        await using var db = CreateDatabase(connection);
        var (controller, vehicle, _) = await CreateAuthenticatedController(db);
        vehicle.PassengerCapacity = capacity;
        vehicle.LuggageCapacity = luggage;
        await db.SaveChangesAsync();
        var request = CreateRequest();
        request.VehicleId = vehicle.Id;
        request.PassengerCount = passengers;
        request.BaggageCount = bags;
        request.Preferences = "Lexus RX350 and a child seat";
        var result = await controller.Create(request, CancellationToken.None);
        if (eligible)
        {
            Assert.Equal(StatusCodes.Status201Created, Assert.IsType<ObjectResult>(result.Result).StatusCode);
            Assert.Equal(request.Preferences, (await db.Bookings.SingleAsync()).Preferences);
        }
        else
        {
            Assert.IsType<BadRequestObjectResult>(result.Result);
            Assert.Empty(await db.Bookings.ToListAsync());
        }
    }

    [Fact]
    public async Task Create_AcceptsTwentyFourHourLeadAndMaximumCapacities()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        await using var db = CreateDatabase(connection);
        var (controller, vehicle, _) = await CreateAuthenticatedController(db);
        var now = DateTimeOffset.UtcNow.AddHours(24).AddMinutes(1);
        var request = CreateRequest();
        request.VehicleId = vehicle.Id;
        request.PickupAtUtc = new DateTimeOffset(now.Year, now.Month, now.Day, now.Hour, now.Minute, 0, TimeSpan.Zero);
        request.PassengerCount = vehicle.PassengerCapacity;
        request.BaggageCount = vehicle.LuggageCapacity;
        var result = await controller.Create(request, CancellationToken.None);
        Assert.Equal(StatusCodes.Status201Created, Assert.IsType<ObjectResult>(result.Result).StatusCode);
    }

    [Fact]
    public async Task Vehicles_ReturnsOnlyActiveVehiclesInNameOrder()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        await using var db = CreateDatabase(connection);
        db.Vehicles.AddRange(
            new Vehicle { VehicleName = "SUV", PassengerCapacity = 6, LuggageCapacity = 4 },
            new Vehicle { VehicleName = "Sedan", PassengerCapacity = 3, LuggageCapacity = 2, RatePerMile = 2m },
            new Vehicle { VehicleName = "Inactive", PassengerCapacity = 1, IsActive = false });
        await db.SaveChangesAsync();
        var result = Assert.IsType<OkObjectResult>(await new VehiclesController(db).Get(CancellationToken.None));
        var json = System.Text.Json.JsonSerializer.Serialize(result.Value);
        Assert.Contains("Sedan", json);
        Assert.Contains("SUV", json);
        Assert.DoesNotContain("Inactive", json);
        Assert.True(json.IndexOf("SUV", StringComparison.Ordinal) < json.IndexOf("Sedan", StringComparison.Ordinal));
        Assert.Contains("\"PassengerCapacity\":3", json);
        Assert.Contains("\"LuggageCapacity\":2", json);
        Assert.Contains("\"RatePerMile\":2", json);
        Assert.Contains("\"RatePerMile\":null", json);
    }

    private static async Task<(BookingsController Controller, Vehicle Vehicle, Customer Customer)> CreateAuthenticatedController(
        ApplicationDbContext db, bool enableNotifications = false)
    {
        var customer = new Customer { CustomerName = "Alex", Email = "alex@example.com", Phone = "+1 404 555 0100" };
        var vehicle = new Vehicle { VehicleName = "Sedan", PassengerCapacity = 3, LuggageCapacity = 2, RatePerMile = 2m };
        const string sessionToken = "test-session-token";
        db.CustomerSessions.Add(new CustomerSession
        {
            Customer = customer,
            TokenHash = AuthTokenHash.HashSessionToken(sessionToken),
            ExpiresAtUtc = DateTime.UtcNow.AddDays(1)
        });
        db.Vehicles.Add(vehicle);
        await db.SaveChangesAsync();
        var controller = CreateController(db, enableNotifications);
        controller.ControllerContext.HttpContext.Request.Headers.Cookie = $"{AuthController.SessionCookieName}={sessionToken}";
        return (controller, vehicle, customer);
    }

    private static ApplicationDbContext CreateDatabase(SqliteConnection connection)
    {
        var options = new DbContextOptionsBuilder<ApplicationDbContext>()
            .UseSqlite(connection)
            .Options;
        var db = new ApplicationDbContext(options);
        db.Database.EnsureCreated();
        return db;
    }

    private static BookingsController CreateController(ApplicationDbContext db, bool enableNotifications = false)
    {
        var settings = new EmailNotificationOptions { TransactionalNotificationsEnabled = enableNotifications };
        var notifications = new BookingEmailNotificationService(
            Microsoft.Extensions.Options.Options.Create(settings), new BookingEmailTemplateService(),
            Microsoft.Extensions.Logging.Abstractions.NullLogger<BookingEmailNotificationService>.Instance);
        var controller = new BookingsController(db, notifications);
        controller.ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() };
        return controller;
    }

    private static CreateBookingRequest CreateRequest() => new()
    {
        Pickup = "Pickup address",
        Dropoff = "Dropoff address",
        EstimatedDistanceMiles = 7.4m,
        PickupAtUtc = DateTimeOffset.UtcNow.AddDays(1).AddMinutes(5),
        VehicleId = Guid.NewGuid(),
        PassengerCount = 1,
        BaggageCount = 0,
        PaymentMethod = PaymentMethods.Cash
    };
}
