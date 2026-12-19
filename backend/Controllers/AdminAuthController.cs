using System.ComponentModel.DataAnnotations;
using System.Net;
using System.Security.Claims;
using CarLease.Api.Services;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.EntityFrameworkCore;

namespace CarLease.Api.Controllers;

[ApiController]
[Route("api/admin/session")]
[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
public class AdminAuthController(AdminAccountService accounts, IWebHostEnvironment environment) : ControllerBase
{
    public const string Scheme = "AdminCookie";
    public const string DashboardPolicy = "AdminDashboard";
    public const string ReadyClaim = "admin_ready";

    [HttpGet]
    public IActionResult Session()
    {
        if (!AdminAccess.IsAvailable(environment, HttpContext)) return NotFound();
        if (!AdminAccess.IsAuthenticated(User)) return Unauthorized();
        return Ok(new { canChangeStatus = User.HasClaim(ReadyClaim, "true"), mustChangePassword = !User.HasClaim(ReadyClaim, "true") });
    }

    [HttpPost]
    [EnableRateLimiting("admin-login")]
    public async Task<IActionResult> Login(AdminLoginRequest request, CancellationToken cancellationToken)
    {
        if (!AdminAccess.IsAvailable(environment, HttpContext)) return NotFound();
        if (Request.Headers["X-Admin-Request"] != "login") return BadRequest();
        var admin = await accounts.AuthenticateAsync(request.Username, request.Password, cancellationToken);
        if (admin is null) return Unauthorized(new { message = "Invalid username or password." });
        var session = await accounts.CreateSessionAsync(admin, cancellationToken);
        var claims = new List<Claim> { new(ClaimTypes.Name, admin.Username), new(ClaimTypes.NameIdentifier, session.Id.ToString()) };
        if (!admin.MustChangePassword) claims.Add(new Claim(ReadyClaim, "true"));
        await HttpContext.SignInAsync(Scheme, new ClaimsPrincipal(new ClaimsIdentity(claims, Scheme)), new AuthenticationProperties { IsPersistent = false });
        return Ok(new { canChangeStatus = !admin.MustChangePassword, mustChangePassword = admin.MustChangePassword });
    }

    [HttpPost("password")]
    [Authorize(AuthenticationSchemes = Scheme)]
    [EnableRateLimiting("admin-login")]
    public async Task<IActionResult> ChangePassword(AdminPasswordRequest request, CancellationToken cancellationToken)
    {
        if (!AdminAccess.IsAvailable(environment, HttpContext)) return NotFound();
        if (Request.Headers["X-Admin-Request"] != "password") return BadRequest();
        if (!AdminAccountService.ValidPassword(request.NewPassword)) return BadRequest(new { message = "New password must be 12-128 characters and not blank." });
        if (!Guid.TryParse(User.FindFirstValue(ClaimTypes.NameIdentifier), out var sessionId)) return Unauthorized();
        var session = await accounts.FindSessionAsync(sessionId, cancellationToken);
        if (session is null) return Unauthorized();
        try
        {
            if (!await accounts.ChangePasswordAsync(session, request.CurrentPassword, request.NewPassword, cancellationToken))
                return BadRequest(new { message = "Current password is incorrect or the new password is unchanged." });
        }
        catch (DbUpdateConcurrencyException)
        {
            return Conflict(new { message = "The account changed. Please sign in again." });
        }
        await HttpContext.SignOutAsync(Scheme);
        return NoContent();
    }

    [HttpDelete]
    public async Task<IActionResult> Logout(CancellationToken cancellationToken)
    {
        if (!AdminAccess.IsAvailable(environment, HttpContext)) return NotFound();
        if (Request.Headers["X-Admin-Request"] != "logout") return BadRequest();
        if (Guid.TryParse(User.FindFirstValue(ClaimTypes.NameIdentifier), out var sessionId))
        {
            var session = await accounts.FindSessionAsync(sessionId, cancellationToken);
            if (session is not null) await accounts.RevokeSessionAsync(session, cancellationToken);
        }
        await HttpContext.SignOutAsync(Scheme);
        return NoContent();
    }
}

public record AdminLoginRequest([Required, MaxLength(128)] string Username, [Required, MaxLength(128)] string Password);
public record AdminPasswordRequest([Required, MaxLength(128)] string CurrentPassword, [Required, MaxLength(128)] string NewPassword);

public static class AdminAccess
{
    public static bool IsLocalDevelopment(IWebHostEnvironment environment, HttpContext context)
    {
        var remoteIp = context.Connection.RemoteIpAddress;
        if (remoteIp?.IsIPv4MappedToIPv6 == true) remoteIp = remoteIp.MapToIPv4();
        return environment.IsDevelopment() && remoteIp is not null && IPAddress.IsLoopback(remoteIp);
    }

    public static bool IsAvailable(IWebHostEnvironment environment, HttpContext context) =>
        environment.IsStaging() || IsLocalDevelopment(environment, context);

    public static bool IsAuthenticated(ClaimsPrincipal user) =>
        user.Identities.Any(identity => identity.IsAuthenticated && identity.AuthenticationType == AdminAuthController.Scheme);

    public static bool IsTrustedOrigin(IWebHostEnvironment environment, HttpContext context, IConfiguration configuration)
    {
        var value = context.Request.Headers.Origin.ToString();
        if (!Uri.TryCreate(value, UriKind.Absolute, out var origin) ||
            (origin.Scheme != Uri.UriSchemeHttp && origin.Scheme != Uri.UriSchemeHttps) ||
            !string.IsNullOrEmpty(origin.UserInfo) || origin.AbsolutePath != "/" ||
            !string.IsNullOrEmpty(origin.Query) || !string.IsNullOrEmpty(origin.Fragment)) return false;
        if (environment.IsDevelopment()) return IsLoopbackHost(context.Request.Host.Host) && IsLoopbackHost(origin.Host);
        return environment.IsStaging() &&
            Uri.TryCreate(configuration["Admin:AllowedOrigin"], UriKind.Absolute, out var frontend) &&
            frontend.Scheme == Uri.UriSchemeHttps && string.IsNullOrEmpty(frontend.UserInfo) &&
            frontend.AbsolutePath == "/" && string.IsNullOrEmpty(frontend.Query) && string.IsNullOrEmpty(frontend.Fragment) &&
            string.Equals(origin.GetLeftPart(UriPartial.Authority), frontend.GetLeftPart(UriPartial.Authority), StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsLoopbackHost(string host) =>
        string.Equals(host, "localhost", StringComparison.OrdinalIgnoreCase) ||
        (IPAddress.TryParse(host.Trim('[', ']'), out var address) && IPAddress.IsLoopback(address));
}
