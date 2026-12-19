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

public class AdminVehiclesControllerTests
{
    [Fact]
    public async Task CreateUpdateAndDeactivate_PreserveBookingSnapshotAndAuditChanges()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        await using var db = new ApplicationDbContext(new DbContextOptionsBuilder<ApplicationDbContext>().UseSqlite(connection).Options);
        await db.Database.EnsureCreatedAsync();
        var admin = new AdminLogin { Username = "admin", NormalizedUsername = "ADMIN", MustChangePassword = false };
        var session = new AdminSession { AdminLogin = admin, SecurityStamp = admin.SecurityStamp, ExpiresAtUtc = DateTime.UtcNow.AddHours(1) };
        db.AdminSessions.Add(session);
        await db.SaveChangesAsync();
        var controller = Controller(db, session);
        var input = new VehicleInput { VehicleName = "Lexus", Make = "Lexus", Model = "RX", Type = "SUV", PassengerCapacity = 3, LuggageCapacity = 0, RatePerMile = 2m };
        var created = Assert.IsType<Vehicle>(Assert.IsType<CreatedAtActionResult>(await controller.Create(input, default)).Value);
        Assert.True(created.IsActive);
        Assert.Equal(admin.Id, created.CreatedBy);
        var initialRevision = created.Revision;
        db.Bookings.Add(new Booking { BookingReference = "RLSNAPSHOT", Customer = new Customer { CustomerName = "Test", Phone = "555" }, VehicleId = created.Id, VehicleType = created.VehicleName, Status = "CONFIRMED" });
        await db.SaveChangesAsync();
        input.VehicleName = "New name"; input.Revision = initialRevision;
        Assert.IsType<OkObjectResult>(await controller.Update(created.Id, input, default));
        Assert.IsType<ConflictObjectResult>(await controller.SetStatus(created.Id, new VehicleStatusInput(false, initialRevision, "maintenance"), default));
        Assert.IsType<OkObjectResult>(await controller.SetStatus(created.Id, new VehicleStatusInput(false, created.Revision, "maintenance"), default));
        Assert.False(created.IsActive);
        Assert.Equal("Lexus", (await db.Bookings.SingleAsync()).VehicleType);
        Assert.Equal(new[] { "CREATE", "UPDATE", "DEACTIVATE" }, await db.VehicleAudits.OrderBy(a => a.ChangedAtUtc).Select(a => a.Action).ToArrayAsync());
        Assert.All(await db.VehicleAudits.ToListAsync(), a => Assert.Equal(admin.Id, a.AdminId));
    }

    [Fact]
    public async Task Create_RejectsInvalidInputAndUntrustedOriginWithoutAudit()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        await using var db = new ApplicationDbContext(new DbContextOptionsBuilder<ApplicationDbContext>().UseSqlite(connection).Options);
        await db.Database.EnsureCreatedAsync();
        var admin = new AdminLogin { Username = "admin", NormalizedUsername = "ADMIN", MustChangePassword = false };
        var session = new AdminSession { AdminLogin = admin, SecurityStamp = admin.SecurityStamp, ExpiresAtUtc = DateTime.UtcNow.AddHours(1) };
        db.AdminSessions.Add(session); await db.SaveChangesAsync();
        var controller = Controller(db, session);
        Assert.IsType<BadRequestObjectResult>(await controller.Create(new VehicleInput(), default));
        controller.Request.Headers.Origin = "https://evil.example";
        var input = new VehicleInput { VehicleName = "Lexus", Make = "Lexus", Model = "RX", Type = "SUV", PassengerCapacity = 3, RatePerMile = 2m };
        Assert.IsType<BadRequestObjectResult>(await controller.Create(input, default));
        Assert.Empty(await db.VehicleAudits.ToListAsync());
        Assert.Empty(await db.Vehicles.ToListAsync());
    }

    [Fact]
    public async Task Create_RollsBackVehicleWhenAuditInsertFails()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        await using var db = new ApplicationDbContext(new DbContextOptionsBuilder<ApplicationDbContext>().UseSqlite(connection).Options);
        await db.Database.EnsureCreatedAsync();
        var admin = new AdminLogin { Username = "admin", NormalizedUsername = "ADMIN", MustChangePassword = false };
        var session = new AdminSession { AdminLogin = admin, SecurityStamp = admin.SecurityStamp, ExpiresAtUtc = DateTime.UtcNow.AddHours(1) };
        db.AdminSessions.Add(session); await db.SaveChangesAsync();
        await db.Database.ExecuteSqlRawAsync("CREATE TRIGGER RejectVehicleAudit BEFORE INSERT ON VehicleAudit BEGIN SELECT RAISE(ABORT, 'audit unavailable'); END;");
        var input = new VehicleInput { VehicleName = "Lexus", Make = "Lexus", Model = "RX", Type = "SUV", PassengerCapacity = 3, RatePerMile = 2m };
        await Assert.ThrowsAsync<DbUpdateException>(() => Controller(db, session).Create(input, default));
        db.ChangeTracker.Clear();
        Assert.Empty(await db.Vehicles.ToListAsync());
        Assert.Empty(await db.VehicleAudits.ToListAsync());
    }

    private static AdminVehiclesController Controller(ApplicationDbContext db, AdminSession session)
    {
        var http = new DefaultHttpContext();
        http.Connection.RemoteIpAddress = IPAddress.Loopback;
        http.Request.Host = new HostString("localhost", 5000);
        http.Request.Headers.Origin = "http://localhost:5173";
        http.Request.Headers["X-Admin-Request"] = "vehicle-master";
        http.User = new ClaimsPrincipal(new ClaimsIdentity(new[] { new Claim(ClaimTypes.NameIdentifier, session.Id.ToString()) }, AdminAuthController.Scheme));
        return new AdminVehiclesController(db, new AdminAccountService(db, new PasswordHasher<AdminLogin>()), new TestEnvironment(), new ConfigurationBuilder().Build()) { ControllerContext = new ControllerContext { HttpContext = http } };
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
