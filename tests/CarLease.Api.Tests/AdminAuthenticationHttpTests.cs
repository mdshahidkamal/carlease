using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using CarLease.Api.Controllers;
using CarLease.Api.Data;
using CarLease.Api.Models;
using CarLease.Api.Services;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace CarLease.Api.Tests;

public class AdminAuthenticationHttpTests
{
    [Fact]
    public async Task LoginPasswordChangeAndLogout_EnforceDashboardAccess()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = "Staging", ApplicationName = typeof(AdminAuthController).Assembly.FullName });
        builder.Configuration["Admin:AllowedOrigin"] = "https://admin.example.test";
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Services.AddControllers().AddApplicationPart(typeof(AdminAuthController).Assembly);
        builder.Services.AddDataProtection().UseEphemeralDataProtectionProvider();
        builder.Services.AddAdminAuthentication(builder.Environment);
        builder.Services.AddOptions<EmailNotificationOptions>();
        builder.Services.AddSingleton<BookingEmailTemplateService>();
        builder.Services.AddScoped<BookingEmailNotificationService>();
        builder.Services.AddDbContext<ApplicationDbContext>(options => options.UseSqlite(connection));
        builder.Services.AddRateLimiter(options => options.AddFixedWindowLimiter("admin-login", limiter =>
        {
            limiter.PermitLimit = 100;
            limiter.Window = TimeSpan.FromMinutes(10);
        }));
        await using var app = builder.Build();
        app.UseRateLimiter();
        app.UseAuthentication();
        app.UseAuthorization();
        app.MapControllers();
        using (var scope = app.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            await db.Database.EnsureCreatedAsync();
            await scope.ServiceProvider.GetRequiredService<AdminAccountService>().CreateAsync("test-admin", "temporary-password", CancellationToken.None);
            db.Bookings.Add(new Booking { BookingReference = "RLTEST", Status = "PENDING_REVIEW", Customer = new Customer { CustomerName = "Example", Phone = "555" } });
            await db.SaveChangesAsync();
        }
        await app.StartAsync();
        try
        {
            var address = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single();
            using var client = new HttpClient(new HttpClientHandler { UseCookies = false }) { BaseAddress = new Uri(address) };
            Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync("/api/admin/dashboard/booking-counts")).StatusCode);
            Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync("/api/admin/vehicles")).StatusCode);
            using var login = Request(HttpMethod.Post, "/api/admin/session", "login", null, new { username = "test-admin", password = "temporary-password" });
            using var initial = await client.SendAsync(login);
            Assert.Equal(HttpStatusCode.OK, initial.StatusCode);
            Assert.False((await initial.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("canChangeStatus").GetBoolean());
            var firstCookie = initial.Headers.GetValues("Set-Cookie").Single().Split(';')[0];
            Assert.Contains("secure", initial.Headers.GetValues("Set-Cookie").Single(), StringComparison.OrdinalIgnoreCase);
            using var beforeChange = Request(HttpMethod.Get, "/api/admin/dashboard/booking-counts", null, firstCookie);
            Assert.Equal(HttpStatusCode.Forbidden, (await client.SendAsync(beforeChange)).StatusCode);
            using var vehiclesBeforeChange = Request(HttpMethod.Get, "/api/admin/vehicles", null, firstCookie);
            Assert.Equal(HttpStatusCode.Forbidden, (await client.SendAsync(vehiclesBeforeChange)).StatusCode);
            using var beforeChangeWrite = Request(HttpMethod.Put, "/api/admin/dashboard/bookings/RLTEST/status", "booking-status", firstCookie, new { expectedStatus = "PENDING_REVIEW", status = "CONFIRMED" });
            beforeChangeWrite.Headers.Add("Origin", "https://admin.example.test");
            Assert.Equal(HttpStatusCode.Forbidden, (await client.SendAsync(beforeChangeWrite)).StatusCode);
            using var change = Request(HttpMethod.Post, "/api/admin/session/password", "password", firstCookie, new { currentPassword = "temporary-password", newPassword = "new-long-password" });
            Assert.Equal(HttpStatusCode.NoContent, (await client.SendAsync(change)).StatusCode);
            using var revoked = Request(HttpMethod.Get, "/api/admin/session", null, firstCookie);
            Assert.Equal(HttpStatusCode.Unauthorized, (await client.SendAsync(revoked)).StatusCode);
            using var secondLogin = Request(HttpMethod.Post, "/api/admin/session", "login", null, new { username = "test-admin", password = "new-long-password" });
            using var second = await client.SendAsync(secondLogin);
            Assert.Equal(HttpStatusCode.OK, second.StatusCode);
            Assert.True((await second.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("canChangeStatus").GetBoolean());
            var secondCookie = second.Headers.GetValues("Set-Cookie").Single().Split(';')[0];
            using var sessionRequest = Request(HttpMethod.Get, "/api/admin/session", null, secondCookie);
            using var sessionResponse = await client.SendAsync(sessionRequest);
            Assert.True((await sessionResponse.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("canChangeStatus").GetBoolean());
            using var dashboard = Request(HttpMethod.Get, "/api/admin/dashboard/booking-counts", null, secondCookie);
            Assert.Equal(HttpStatusCode.OK, (await client.SendAsync(dashboard)).StatusCode);
            using var vehicles = Request(HttpMethod.Get, "/api/admin/vehicles", null, secondCookie);
            Assert.Equal(HttpStatusCode.OK, (await client.SendAsync(vehicles)).StatusCode);
            var vehicleInput = new { vehicleName = "Lexus", make = "Lexus", model = "RX", type = "SUV", passengerCapacity = 3, luggageCapacity = 0, ratePerMile = 2m };
            using var untrustedVehicle = Request(HttpMethod.Post, "/api/admin/vehicles", "vehicle-master", secondCookie, vehicleInput);
            untrustedVehicle.Headers.Add("Origin", "https://evil.example");
            Assert.Equal(HttpStatusCode.BadRequest, (await client.SendAsync(untrustedVehicle)).StatusCode);
            using var createVehicle = Request(HttpMethod.Post, "/api/admin/vehicles", "vehicle-master", secondCookie, vehicleInput);
            createVehicle.Headers.Add("Origin", "https://admin.example.test");
            using var createResponse = await client.SendAsync(createVehicle);
            Assert.Equal(HttpStatusCode.Created, createResponse.StatusCode);
            var createdVehicle = await createResponse.Content.ReadFromJsonAsync<JsonElement>();
            var vehicleId = createdVehicle.GetProperty("id").GetGuid();
            var revision = createdVehicle.GetProperty("revision").GetGuid();
            var statusUrl = $"/api/admin/vehicles/{vehicleId}/status";
            using var longReason = Request(HttpMethod.Patch, statusUrl, "vehicle-master", secondCookie, new { isActive = false, revision, reason = new string('x', 501) });
            longReason.Headers.Add("Origin", "https://admin.example.test");
            Assert.Equal(HttpStatusCode.BadRequest, (await client.SendAsync(longReason)).StatusCode);
            using var deactivate = Request(HttpMethod.Patch, statusUrl, "vehicle-master", secondCookie, new { isActive = false, revision, reason = "Maintenance" });
            deactivate.Headers.Add("Origin", "https://admin.example.test");
            using var deactivateResponse = await client.SendAsync(deactivate);
            Assert.Equal(HttpStatusCode.OK, deactivateResponse.StatusCode);
            var inactive = await deactivateResponse.Content.ReadFromJsonAsync<JsonElement>();
            Assert.False(inactive.GetProperty("isActive").GetBoolean());
            Assert.Equal("Maintenance", inactive.GetProperty("deactivationReason").GetString());
            using var reactivate = Request(HttpMethod.Patch, statusUrl, "vehicle-master", secondCookie, new { isActive = true, revision = inactive.GetProperty("revision").GetGuid(), reason = (string?)null });
            reactivate.Headers.Add("Origin", "https://admin.example.test");
            using var reactivateResponse = await client.SendAsync(reactivate);
            Assert.Equal(HttpStatusCode.OK, reactivateResponse.StatusCode);
            Assert.True((await reactivateResponse.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("isActive").GetBoolean());
            using var anonymousWrite = Request(HttpMethod.Put, "/api/admin/dashboard/bookings/RLTEST/status", "booking-status", null, new { expectedStatus = "PENDING_REVIEW", status = "CONFIRMED" });
            anonymousWrite.Headers.Add("Origin", "https://admin.example.test");
            Assert.Equal(HttpStatusCode.Unauthorized, (await client.SendAsync(anonymousWrite)).StatusCode);
            using var crossOrigin = Request(HttpMethod.Put, "/api/admin/dashboard/bookings/RLTEST/status", "booking-status", secondCookie, new { expectedStatus = "PENDING_REVIEW", status = "CONFIRMED" });
            crossOrigin.Headers.Add("Origin", "https://evil.example");
            Assert.Equal(HttpStatusCode.BadRequest, (await client.SendAsync(crossOrigin)).StatusCode);
            using var update = Request(HttpMethod.Put, "/api/admin/dashboard/bookings/RLTEST/status", "booking-status", secondCookie, new { expectedStatus = "PENDING_REVIEW", status = "CONFIRMED" });
            update.Headers.Add("Origin", "https://admin.example.test");
            Assert.Equal(HttpStatusCode.NoContent, (await client.SendAsync(update)).StatusCode);
            using (var scope = app.Services.CreateScope())
            {
                var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
                Assert.Equal("CONFIRMED", (await db.Bookings.SingleAsync()).Status);
                Assert.Equal($"ADMIN:{(await db.AdminLogins.SingleAsync()).Id}", (await db.BookingStatusHistories.SingleAsync()).ChangedBy);
            }
            using var logout = Request(HttpMethod.Delete, "/api/admin/session", "logout", secondCookie);
            Assert.Equal(HttpStatusCode.NoContent, (await client.SendAsync(logout)).StatusCode);
            using var replay = Request(HttpMethod.Get, "/api/admin/dashboard/booking-counts", null, secondCookie);
            Assert.Equal(HttpStatusCode.Unauthorized, (await client.SendAsync(replay)).StatusCode);
        }
        finally
        {
            await app.StopAsync();
        }
    }

    private static HttpRequestMessage Request(HttpMethod method, string path, string? action, string? cookie, object? body = null)
    {
        var request = new HttpRequestMessage(method, path);
        if (action is not null) request.Headers.Add("X-Admin-Request", action);
        if (cookie is not null) request.Headers.Add("Cookie", cookie);
        if (body is not null) request.Content = JsonContent.Create(body);
        return request;
    }
}
