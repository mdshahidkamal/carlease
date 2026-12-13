using System.Security.Claims;
using CarLease.Api.Controllers;
using CarLease.Api.Models;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Identity;

namespace CarLease.Api.Services;

public static class AdminAuthenticationExtensions
{
    public static IServiceCollection AddAdminAuthentication(this IServiceCollection services, IWebHostEnvironment environment)
    {
        services.AddAuthentication(AdminAuthController.Scheme).AddCookie(AdminAuthController.Scheme, options =>
        {
            options.Cookie.Name = "carlease_admin";
            options.Cookie.HttpOnly = true;
            options.Cookie.SameSite = SameSiteMode.Strict;
            options.Cookie.SecurePolicy = environment.IsDevelopment() ? CookieSecurePolicy.SameAsRequest : CookieSecurePolicy.Always;
            options.ExpireTimeSpan = TimeSpan.FromHours(8);
            options.SlidingExpiration = false;
            options.Events = new CookieAuthenticationEvents
            {
                OnRedirectToLogin = context => { context.Response.StatusCode = StatusCodes.Status401Unauthorized; return Task.CompletedTask; },
                OnRedirectToAccessDenied = context => { context.Response.StatusCode = StatusCodes.Status403Forbidden; return Task.CompletedTask; },
                OnValidatePrincipal = async context =>
                {
                    var id = context.Principal?.FindFirstValue(ClaimTypes.NameIdentifier);
                    if (!Guid.TryParse(id, out var sessionId))
                    {
                        context.RejectPrincipal();
                        return;
                    }
                    var accounts = context.HttpContext.RequestServices.GetRequiredService<AdminAccountService>();
                    var session = await accounts.FindSessionAsync(sessionId, context.HttpContext.RequestAborted);
                    if (session is null || context.Principal!.HasClaim(AdminAuthController.ReadyClaim, "true") == session.AdminLogin.MustChangePassword)
                        context.RejectPrincipal();
                }
            };
        });
        services.AddAuthorization(options => options.AddPolicy(AdminAuthController.DashboardPolicy, policy =>
        {
            policy.AddAuthenticationSchemes(AdminAuthController.Scheme);
            policy.RequireAuthenticatedUser();
            policy.RequireClaim(AdminAuthController.ReadyClaim, "true");
        }));
        services.AddScoped<IPasswordHasher<AdminLogin>, PasswordHasher<AdminLogin>>();
        services.AddScoped<AdminAccountService>();
        return services;
    }
}
