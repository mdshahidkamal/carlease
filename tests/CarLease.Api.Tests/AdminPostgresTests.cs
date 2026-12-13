using CarLease.Api.Data;
using CarLease.Api.Models;
using CarLease.Api.Services;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using Xunit;

namespace CarLease.Api.Tests;

public class AdminPostgresTests
{
    [PostgresFact]
    public async Task MigrationAndAccountFlow_WorkInPostgres()
    {
        var connectionString = Environment.GetEnvironmentVariable("CARLEASE_TEST_POSTGRES")!;
        var schema = "admin_test_" + Guid.NewGuid().ToString("N");
        await using var control = new NpgsqlConnection(connectionString);
        await control.OpenAsync();
        await using (var create = new NpgsqlCommand($"CREATE SCHEMA \"{schema}\"", control)) await create.ExecuteNonQueryAsync();
        try
        {
            var scoped = new NpgsqlConnectionStringBuilder(connectionString) { SearchPath = schema }.ConnectionString;
            var path = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..", "backend", "Data", "migrate-admin-login.sql"));
            var sql = await File.ReadAllTextAsync(path);
            await using var connection = new NpgsqlConnection(scoped);
            await connection.OpenAsync();
            await using (var migrate = new NpgsqlCommand(sql, connection))
            {
                await migrate.ExecuteNonQueryAsync();
                await migrate.ExecuteNonQueryAsync();
            }
            await using var db = new ApplicationDbContext(new DbContextOptionsBuilder<ApplicationDbContext>().UseNpgsql(scoped).Options);
            var accounts = new AdminAccountService(db, new PasswordHasher<AdminLogin>());
            await accounts.CreateAsync("test-admin", "temporary-password", CancellationToken.None);
            var admin = await accounts.AuthenticateAsync("TEST-ADMIN", "temporary-password", CancellationToken.None);
            Assert.NotNull(admin);
            var session = await accounts.CreateSessionAsync(admin, CancellationToken.None);
            var loaded = await accounts.FindSessionAsync(session.Id, CancellationToken.None);
            Assert.NotNull(loaded);
            Assert.True(await accounts.ChangePasswordAsync(loaded, "temporary-password", "new-long-password", CancellationToken.None));
            Assert.Null(await accounts.FindSessionAsync(session.Id, CancellationToken.None));
            Assert.NotNull(await accounts.AuthenticateAsync("test-admin", "new-long-password", CancellationToken.None));
        }
        finally
        {
            await using var drop = new NpgsqlCommand($"DROP SCHEMA \"{schema}\" CASCADE", control);
            await drop.ExecuteNonQueryAsync();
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
}
