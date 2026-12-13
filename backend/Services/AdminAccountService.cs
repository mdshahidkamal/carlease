using CarLease.Api.Data;
using CarLease.Api.Models;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;

namespace CarLease.Api.Services;

public class AdminAccountService(ApplicationDbContext db, IPasswordHasher<AdminLogin> hasher)
{
    private static readonly AdminLogin DummyAccount = new();
    private static readonly string DummyHash = new PasswordHasher<AdminLogin>().HashPassword(DummyAccount, Guid.NewGuid().ToString());

    public static bool ValidUsername(string username) => username.Length is >= 3 and <= 128 &&
        username.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '_' or '-');

    public static bool ValidPassword(string password) => password.Length is >= 12 and <= 128 && !string.IsNullOrWhiteSpace(password);

    public async Task CreateAsync(string username, string password, CancellationToken cancellationToken)
    {
        if (!ValidUsername(username)) throw new ArgumentException("Username must be 3-128 ASCII letters, digits, dots, underscores or hyphens.");
        if (!ValidPassword(password)) throw new ArgumentException("Password must be 12-128 characters and not blank.");
        var normalized = username.ToUpperInvariant();
        if (await db.AdminLogins.AnyAsync(a => a.NormalizedUsername == normalized, cancellationToken))
            throw new InvalidOperationException("An admin account with that username already exists.");
        var admin = new AdminLogin { Username = username, NormalizedUsername = normalized };
        admin.PasswordHash = hasher.HashPassword(admin, password);
        db.AdminLogins.Add(admin);
        await db.SaveChangesAsync(cancellationToken);
    }

    public async Task<AdminLogin?> AuthenticateAsync(string username, string password, CancellationToken cancellationToken)
    {
        var normalized = username.ToUpperInvariant();
        var admin = await db.AdminLogins.SingleOrDefaultAsync(a => a.NormalizedUsername == normalized, cancellationToken);
        var result = hasher.VerifyHashedPassword(admin ?? DummyAccount, admin?.PasswordHash ?? DummyHash, password);
        return admin is not null && admin.IsActive && result != PasswordVerificationResult.Failed ? admin : null;
    }

    public Task<AdminSession?> FindSessionAsync(Guid id, CancellationToken cancellationToken) => db.AdminSessions
        .Include(s => s.AdminLogin)
        .SingleOrDefaultAsync(s => s.Id == id && s.RevokedAtUtc == null && s.ExpiresAtUtc > DateTime.UtcNow &&
            s.AdminLogin.IsActive && s.SecurityStamp == s.AdminLogin.SecurityStamp, cancellationToken);

    public async Task<AdminSession> CreateSessionAsync(AdminLogin admin, CancellationToken cancellationToken)
    {
        var session = new AdminSession { AdminLoginId = admin.Id, SecurityStamp = admin.SecurityStamp, ExpiresAtUtc = DateTime.UtcNow.AddHours(8) };
        db.AdminSessions.Add(session);
        await db.SaveChangesAsync(cancellationToken);
        return session;
    }

    public async Task<bool> ChangePasswordAsync(AdminSession session, string currentPassword, string newPassword, CancellationToken cancellationToken)
    {
        var admin = session.AdminLogin;
        if (hasher.VerifyHashedPassword(admin, admin.PasswordHash, currentPassword) == PasswordVerificationResult.Failed ||
            hasher.VerifyHashedPassword(admin, admin.PasswordHash, newPassword) != PasswordVerificationResult.Failed)
            return false;
        admin.PasswordHash = hasher.HashPassword(admin, newPassword);
        admin.SecurityStamp = Guid.NewGuid();
        admin.MustChangePassword = false;
        await db.SaveChangesAsync(cancellationToken);
        return true;
    }

    public async Task RevokeSessionAsync(AdminSession session, CancellationToken cancellationToken)
    {
        session.RevokedAtUtc = DateTime.UtcNow;
        await db.SaveChangesAsync(cancellationToken);
    }
}
