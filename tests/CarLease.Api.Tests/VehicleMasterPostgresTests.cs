using CarLease.Api.Data;
using CarLease.Api.Models;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using Xunit;

namespace CarLease.Api.Tests;

public class VehicleMasterPostgresTests
{
    [DisposablePostgresFact]
    public async Task MigrationsAndVehicleRowLock_WorkOnPostgres()
    {
        var connectionString = Environment.GetEnvironmentVariable("CARLEASE_TEST_POSTGRES")!;
        var connectionBuilder = new NpgsqlConnectionStringBuilder(connectionString);
        if (connectionBuilder.Host is not ("localhost" or "127.0.0.1") || !connectionBuilder.Database!.StartsWith("carlease_vm_test_", StringComparison.Ordinal))
            throw new InvalidOperationException("Vehicle migration tests require an isolated local carlease_vm_test_ database.");
        var root = Environment.GetEnvironmentVariable("CARLEASE_TEST_REPOSITORY_ROOT") ?? throw new InvalidOperationException("Set CARLEASE_TEST_REPOSITORY_ROOT.");
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        await using (var check = new NpgsqlCommand("SELECT count(*) FROM pg_tables WHERE schemaname = 'public'", connection))
            Assert.Equal(0L, (long)(await check.ExecuteScalarAsync())!);
        foreach (var script in new[] { "booking-schema.sql", "migrate-vehicle-rates.sql", "migrate-vehicle-master.sql", "migrate-vehicle-master.sql" })
        {
            var sql = await File.ReadAllTextAsync(Path.Combine(root, "backend", "Data", script));
            await using var command = new NpgsqlCommand(sql, connection);
            await command.ExecuteNonQueryAsync();
        }
        await using (var legacy = new NpgsqlCommand("""
            ALTER TABLE public."Bookings" DROP COLUMN "PaymentMethod";
            ALTER TABLE public."Bookings" DROP COLUMN "ActualAmount_Dollars";
            INSERT INTO public."Customers" ("Id", "CustomerName", "Phone") VALUES ('00000000-0000-0000-0000-000000000001', 'Legacy', '555');
            INSERT INTO public."Bookings" ("Id", "BookingReference", "CustomerId", "Pickup", "Dropoff", "PickupDateTime", "VehicleType", "PassengerCount")
            VALUES ('00000000-0000-0000-0000-000000000002', 'RLLEGACY', '00000000-0000-0000-0000-000000000001', 'A', 'B', now(), 'Sedan', 1);
            """, connection)) await legacy.ExecuteNonQueryAsync();
        var paymentMigration = await File.ReadAllTextAsync(Path.Combine(root, "backend", "Data", "migrate-booking-payment-method.sql"));
        for (var attempt = 0; attempt < 2; attempt++)
        {
            await using var migrate = new NpgsqlCommand(paymentMigration, connection);
            await migrate.ExecuteNonQueryAsync();
        }
        await using (var legacyPayment = new NpgsqlCommand("SELECT \"PaymentMethod\" FROM public.\"Bookings\" WHERE \"BookingReference\" = 'RLLEGACY'", connection))
            Assert.Equal(DBNull.Value, await legacyPayment.ExecuteScalarAsync());
        await using (var invalidPayment = new NpgsqlCommand("UPDATE public.\"Bookings\" SET \"PaymentMethod\" = 'OTHER' WHERE \"BookingReference\" = 'RLLEGACY'", connection))
        {
            var error = await Assert.ThrowsAsync<PostgresException>(() => invalidPayment.ExecuteNonQueryAsync());
            Assert.Equal(PostgresErrorCodes.CheckViolation, error.SqlState);
        }
        foreach (var script in new[] { "migrate-admin-login.sql", "migrate-payment-receipts.sql", "migrate-payment-receipts.sql" })
        {
            var sql = await File.ReadAllTextAsync(Path.Combine(root, "backend", "Data", script));
            await using var migrate = new NpgsqlCommand(sql, connection);
            await migrate.ExecuteNonQueryAsync();
        }
        await using (var receipt = new NpgsqlCommand("""
            INSERT INTO public."AdminLogins" ("Id", "Username", "NormalizedUsername", "PasswordHash", "SecurityStamp", "MustChangePassword", "IsActive", "CreatedAtUtc")
            VALUES ('00000000-0000-0000-0000-000000000003', 'test', 'TEST', 'test', '00000000-0000-0000-0000-000000000004', false, true, now());
            INSERT INTO public."PaymentReceipts" ("Id", "BookingId", "PaidAmountDollars", "PaymentMethod", "IssuedAtUtc", "IssuedByAdminId", "ImageSvg")
            VALUES ('00000000-0000-0000-0000-000000000005', '00000000-0000-0000-0000-000000000002', 12.50, 'CASH', now(), '00000000-0000-0000-0000-000000000003', '<svg/>');
            UPDATE public."Bookings" SET "Status" = 'COMPLETED' WHERE "BookingReference" = 'RLLEGACY';
            """, connection)) await receipt.ExecuteNonQueryAsync();
        var actualMigration = await File.ReadAllTextAsync(Path.Combine(root, "backend", "Data", "migrate-booking-actual-amount.sql"));
        for (var attempt = 0; attempt < 2; attempt++)
        {
            await using var migrate = new NpgsqlCommand(actualMigration, connection);
            await migrate.ExecuteNonQueryAsync();
        }
        await using (var actual = new NpgsqlCommand("SELECT \"ActualAmount_Dollars\", \"PaymentMethod\" FROM public.\"Bookings\" WHERE \"BookingReference\" = 'RLLEGACY'", connection))
        await using (var reader = await actual.ExecuteReaderAsync())
        {
            Assert.True(await reader.ReadAsync());
            Assert.Equal(12.50m, reader.GetDecimal(0));
            Assert.Equal("CASH", reader.GetString(1));
        }
        var options = new DbContextOptionsBuilder<ApplicationDbContext>().UseNpgsql(connectionString).Options;
        await using var first = new ApplicationDbContext(options);
        await using var second = new ApplicationDbContext(options);
        var vehicle = await first.Vehicles.SingleAsync(v => v.VehicleCode == "LEXUS_RX350");
        Assert.Equal(2m, vehicle.RatePerMile);
        Assert.NotEqual(Guid.Empty, vehicle.Revision);
        first.VehicleAudits.Add(new VehicleAudit { VehicleId = vehicle.Id, AdminId = Guid.NewGuid(), Action = "TEST", AfterJson = "{}" });
        await first.SaveChangesAsync();
        Assert.Equal(1, await first.VehicleAudits.CountAsync());
        first.ChangeTracker.Clear();
        await using var transaction = await first.Database.BeginTransactionAsync();
        var locked = await first.Vehicles.FromSqlInterpolated($"SELECT * FROM \"Vehicles\" WHERE \"Id\" = {vehicle.Id} FOR UPDATE").AsNoTracking().SingleOrDefaultAsync();
        Assert.NotNull(locked);
        Assert.True(locked.IsActive);
        await second.Database.OpenConnectionAsync();
        await second.Database.ExecuteSqlRawAsync("SET lock_timeout = '500ms'");
        var blocked = await Assert.ThrowsAsync<InvalidOperationException>(() => second.Vehicles.Where(v => v.Id == vehicle.Id).ExecuteUpdateAsync(s => s.SetProperty(v => v.IsActive, false)));
        Assert.Equal(PostgresErrorCodes.LockNotAvailable, Assert.IsType<PostgresException>(blocked.InnerException).SqlState);
        await transaction.CommitAsync();
        Assert.Equal(1, await second.Vehicles.Where(v => v.Id == vehicle.Id).ExecuteUpdateAsync(s => s.SetProperty(v => v.IsActive, false)));
        Assert.False(await first.Vehicles.AsNoTracking().Where(v => v.Id == vehicle.Id).Select(v => v.IsActive).SingleAsync());
    }

    private sealed class DisposablePostgresFactAttribute : FactAttribute
    {
        public DisposablePostgresFactAttribute()
        {
            if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("CARLEASE_TEST_POSTGRES")))
                Skip = "Set CARLEASE_TEST_POSTGRES to an empty isolated local carlease_vm_test_ database.";
        }
    }
}
