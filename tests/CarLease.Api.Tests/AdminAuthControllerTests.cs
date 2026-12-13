using System.Net;
using System.Security.Claims;
using CarLease.Api.Controllers;
using CarLease.Api.Data;
using CarLease.Api.Models;
using CarLease.Api.Services;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.FileProviders;
using Xunit;

namespace CarLease.Api.Tests;

public class AdminAuthControllerTests
{
    [Fact]
    public async Task CreateAndLogin_UsesPasswordHashAndRequiresPasswordChange()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        await using var db = CreateDatabase(connection);
        var accounts = new AdminAccountService(db, new PasswordHasher<AdminLogin>());
        await accounts.CreateAsync("test-admin", "temporary-password", CancellationToken.None);
        var stored = await db.AdminLogins.SingleAsync();
        Assert.DoesNotContain("temporary-password", stored.PasswordHash);
        await Assert.ThrowsAsync<InvalidOperationException>(() => accounts.CreateAsync("TEST-ADMIN", "temporary-password", CancellationToken.None));
        var auth = new RecordingAuthentication();
        var controller = CreateController(accounts, auth);
        Assert.IsType<UnauthorizedObjectResult>(await controller.Login(new("unknown", "temporary-password"), CancellationToken.None));
        Assert.IsType<UnauthorizedObjectResult>(await controller.Login(new("test-admin", "wrong"), CancellationToken.None));
        Assert.Null(auth.Principal);
        Assert.IsType<OkObjectResult>(await controller.Login(new("TEST-ADMIN", "temporary-password"), CancellationToken.None));
        Assert.True(AdminAccess.IsAuthenticated(auth.Principal!));
        Assert.False(auth.Principal!.HasClaim(AdminAuthController.ReadyClaim, "true"));
        controller.HttpContext.User = auth.Principal;
        var result = Assert.IsType<OkObjectResult>(controller.Session());
        Assert.Equal(true, result.Value!.GetType().GetProperty("mustChangePassword")!.GetValue(result.Value));
        Assert.Equal(false, result.Value.GetType().GetProperty("canChangeStatus")!.GetValue(result.Value));
    }

    [Fact]
    public async Task PasswordChange_RevokesSessionsAndRequiresNewPassword()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        await using var db = CreateDatabase(connection);
        var accounts = new AdminAccountService(db, new PasswordHasher<AdminLogin>());
        await accounts.CreateAsync("test-admin", "temporary-password", CancellationToken.None);
        var auth = new RecordingAuthentication();
        var controller = CreateController(accounts, auth);
        await controller.Login(new("test-admin", "temporary-password"), CancellationToken.None);
        controller.HttpContext.User = auth.Principal!;
        var oldId = Guid.Parse(auth.Principal!.FindFirstValue(ClaimTypes.NameIdentifier)!);
        var otherSession = await accounts.CreateSessionAsync(await db.AdminLogins.SingleAsync(), CancellationToken.None);
        controller.Request.Headers["X-Admin-Request"] = "password";
        Assert.IsType<BadRequestObjectResult>(await controller.ChangePassword(new("wrong", "new-long-password"), CancellationToken.None));
        Assert.IsType<BadRequestObjectResult>(await controller.ChangePassword(new("temporary-password", "temporary-password"), CancellationToken.None));
        Assert.IsType<NoContentResult>(await controller.ChangePassword(new("temporary-password", "new-long-password"), CancellationToken.None));
        Assert.Null(await accounts.FindSessionAsync(oldId, CancellationToken.None));
        Assert.Null(await accounts.FindSessionAsync(otherSession.Id, CancellationToken.None));
        controller.Request.Headers["X-Admin-Request"] = "login";
        Assert.IsType<UnauthorizedObjectResult>(await controller.Login(new("test-admin", "temporary-password"), CancellationToken.None));
        Assert.IsType<OkObjectResult>(await controller.Login(new("test-admin", "new-long-password"), CancellationToken.None));
        Assert.True(auth.Principal!.HasClaim(AdminAuthController.ReadyClaim, "true"));
        controller.HttpContext.User = auth.Principal;
        var newId = Guid.Parse(auth.Principal.FindFirstValue(ClaimTypes.NameIdentifier)!);
        controller.Request.Headers["X-Admin-Request"] = "logout";
        Assert.IsType<NoContentResult>(await controller.Logout(CancellationToken.None));
        Assert.Null(await accounts.FindSessionAsync(newId, CancellationToken.None));
    }

    [Fact]
    public async Task DisabledAccountsAndExpiredSessionsAreRejected()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        await using var db = CreateDatabase(connection);
        var accounts = new AdminAccountService(db, new PasswordHasher<AdminLogin>());
        await accounts.CreateAsync("test-admin", "temporary-password", CancellationToken.None);
        var admin = await db.AdminLogins.SingleAsync();
        var session = await accounts.CreateSessionAsync(admin, CancellationToken.None);
        session.ExpiresAtUtc = DateTime.UtcNow.AddSeconds(-1);
        await db.SaveChangesAsync();
        Assert.Null(await accounts.FindSessionAsync(session.Id, CancellationToken.None));
        var activeSession = await accounts.CreateSessionAsync(admin, CancellationToken.None);
        admin.IsActive = false;
        await db.SaveChangesAsync();
        Assert.Null(await accounts.AuthenticateAsync("test-admin", "temporary-password", CancellationToken.None));
        Assert.Null(await accounts.FindSessionAsync(activeSession.Id, CancellationToken.None));
    }

    [Fact]
    public async Task MissingHeaderAndProductionAreDenied()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        await using var db = CreateDatabase(connection);
        var accounts = new AdminAccountService(db, new PasswordHasher<AdminLogin>());
        var controller = CreateController(accounts, new RecordingAuthentication());
        controller.Request.Headers.Remove("X-Admin-Request");
        Assert.IsType<BadRequestResult>(await controller.Login(new("test-admin", "test-password"), CancellationToken.None));
        controller = CreateController(accounts, new RecordingAuthentication(), "Production");
        Assert.IsType<NotFoundResult>(controller.Session());
        Assert.IsType<NotFoundResult>(await controller.Login(new("test-admin", "test-password"), CancellationToken.None));
        Assert.IsType<NotFoundResult>(await controller.Logout(CancellationToken.None));
    }

    private static ApplicationDbContext CreateDatabase(SqliteConnection connection)
    {
        var db = new ApplicationDbContext(new DbContextOptionsBuilder<ApplicationDbContext>().UseSqlite(connection).Options);
        db.Database.EnsureCreated();
        return db;
    }

    private static AdminAuthController CreateController(AdminAccountService accounts, RecordingAuthentication auth, string environment = "Staging")
    {
        var services = new ServiceCollection().AddSingleton<IAuthenticationService>(auth).BuildServiceProvider();
        var http = new DefaultHttpContext { RequestServices = services };
        http.Connection.RemoteIpAddress = IPAddress.Parse("192.0.2.1");
        http.Request.Headers["X-Admin-Request"] = "login";
        return new AdminAuthController(accounts, new TestEnvironment { EnvironmentName = environment }) { ControllerContext = new ControllerContext { HttpContext = http } };
    }

    private sealed class RecordingAuthentication : IAuthenticationService
    {
        public ClaimsPrincipal? Principal { get; private set; }
        public Task<AuthenticateResult> AuthenticateAsync(HttpContext context, string? scheme) => Task.FromResult(AuthenticateResult.NoResult());
        public Task ChallengeAsync(HttpContext context, string? scheme, AuthenticationProperties? properties) => Task.CompletedTask;
        public Task ForbidAsync(HttpContext context, string? scheme, AuthenticationProperties? properties) => Task.CompletedTask;
        public Task SignInAsync(HttpContext context, string? scheme, ClaimsPrincipal principal, AuthenticationProperties? properties) { Principal = principal; return Task.CompletedTask; }
        public Task SignOutAsync(HttpContext context, string? scheme, AuthenticationProperties? properties) { Principal = null; return Task.CompletedTask; }
    }

    private sealed class TestEnvironment : IWebHostEnvironment
    {
        public string EnvironmentName { get; set; } = "Staging";
        public string ApplicationName { get; set; } = "Tests";
        public string WebRootPath { get; set; } = "";
        public IFileProvider WebRootFileProvider { get; set; } = new NullFileProvider();
        public string ContentRootPath { get; set; } = "";
        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
    }
}
