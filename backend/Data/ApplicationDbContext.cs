using CarLease.Api.Models;
using Microsoft.EntityFrameworkCore;

namespace CarLease.Api.Data;

public class ApplicationDbContext(DbContextOptions<ApplicationDbContext> options) : DbContext(options)
{
    public DbSet<Booking> Bookings => Set<Booking>();

    public DbSet<BookingStatusHistory> BookingStatusHistories => Set<BookingStatusHistory>();

    public DbSet<PaymentReceipt> PaymentReceipts => Set<PaymentReceipt>();

    public DbSet<TransactionalEmailOutbox> TransactionalEmailOutbox => Set<TransactionalEmailOutbox>();

    public DbSet<Vehicle> Vehicles => Set<Vehicle>();

    public DbSet<VehicleAudit> VehicleAudits => Set<VehicleAudit>();

    public DbSet<Customer> Customers => Set<Customer>();

    public DbSet<AuthOtpChallenge> AuthOtpChallenges => Set<AuthOtpChallenge>();

    public DbSet<CustomerSession> CustomerSessions => Set<CustomerSession>();

    public DbSet<AdminLogin> AdminLogins => Set<AdminLogin>();

    public DbSet<AdminSession> AdminSessions => Set<AdminSession>();

    public DbSet<SdlcDemoRecord> SdlcDemoRecords => Set<SdlcDemoRecord>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        var booking = modelBuilder.Entity<Booking>();
        booking.ToTable("Bookings", table => table.HasCheckConstraint("CK_Bookings_PaymentMethod", "\"PaymentMethod\" IS NULL OR \"PaymentMethod\" IN ('CASH', 'ZELLE', 'CREDIT_CARD')"));
        booking.HasKey(x => x.Id);
        booking.HasIndex(x => x.BookingReference).IsUnique();
        booking.Property(x => x.BookingReference).HasMaxLength(32);
        booking.Property(x => x.PaymentMethod).HasMaxLength(20);
        booking.Property(x => x.Pickup).HasMaxLength(500);
        booking.Property(x => x.Via).HasMaxLength(500);
        booking.Property(x => x.Dropoff).HasMaxLength(500);
        booking.Property(x => x.Preferences).HasMaxLength(1500);
        booking.Property(x => x.PickupTimeZoneId).HasMaxLength(100);
        booking.Property(x => x.EstimatedDistanceMiles).HasColumnName("EstimatedDistance_Miles").HasPrecision(12, 2);
        booking.Property(x => x.EstimatedAmountDollars).HasColumnName("EstimatedAmount_Dollars").HasPrecision(12, 2);
        booking.Property(x => x.ActualAmountDollars).HasColumnName("ActualAmount_Dollars").HasPrecision(12, 2);
        booking.HasIndex(x => x.CustomerId);
        booking.HasOne(x => x.Customer)
            .WithMany(x => x.Bookings)
            .HasForeignKey(x => x.CustomerId)
            .OnDelete(DeleteBehavior.Restrict);
        booking.HasIndex(x => x.VehicleId);
        booking.HasOne(x => x.Vehicle)
            .WithMany()
            .HasForeignKey(x => x.VehicleId)
            .OnDelete(DeleteBehavior.Restrict);

        var history = modelBuilder.Entity<BookingStatusHistory>();
        history.ToTable("BookingStatusHistory");
        history.HasKey(x => x.Id);
        history.Property(x => x.PreviousStatus).HasMaxLength(50).IsRequired();
        history.Property(x => x.NewStatus).HasMaxLength(50).IsRequired();
        history.Property(x => x.Reason).HasMaxLength(100).IsRequired();
        history.Property(x => x.ChangedBy).HasMaxLength(100).IsRequired();
        history.HasOne(x => x.Booking).WithMany().HasForeignKey(x => x.BookingId).OnDelete(DeleteBehavior.Restrict);

        var receipt = modelBuilder.Entity<PaymentReceipt>();
        receipt.HasKey(x => x.Id);
        receipt.HasIndex(x => x.BookingId).IsUnique();
        receipt.Property(x => x.PaidAmountDollars).HasPrecision(12, 2);
        receipt.Property(x => x.PaymentMethod).HasMaxLength(20).IsRequired();
        receipt.Property(x => x.ImageSvg).IsRequired();
        receipt.HasOne(x => x.Booking).WithMany().HasForeignKey(x => x.BookingId).OnDelete(DeleteBehavior.Restrict);
        receipt.HasOne<AdminLogin>().WithMany().HasForeignKey(x => x.IssuedByAdminId).OnDelete(DeleteBehavior.Restrict);

        var emailOutbox = modelBuilder.Entity<TransactionalEmailOutbox>();
        emailOutbox.ToTable("TransactionalEmailOutbox", table =>
        {
            table.HasCheckConstraint("CK_TransactionalEmailOutbox_Status", "\"Status\" IN ('PENDING', 'PROCESSING', 'SENT', 'FAILED')");
            table.HasCheckConstraint("CK_TransactionalEmailOutbox_AttemptCount", "\"AttemptCount\" >= 0");
        });
        emailOutbox.HasKey(x => x.Id);
        emailOutbox.Property(x => x.EventKey).HasMaxLength(320).IsRequired();
        emailOutbox.HasIndex(x => x.EventKey).IsUnique();
        emailOutbox.Property(x => x.BookingReference).HasMaxLength(32).IsRequired();
        emailOutbox.Property(x => x.EventType).HasMaxLength(64).IsRequired();
        emailOutbox.Property(x => x.Recipient).HasMaxLength(320).IsRequired();
        emailOutbox.Property(x => x.Subject).HasMaxLength(255).IsRequired();
        emailOutbox.Property(x => x.Payload).HasColumnType("text").IsRequired();
        emailOutbox.Property(x => x.Status).HasMaxLength(20).IsRequired();
        emailOutbox.Property(x => x.SesMessageId).HasMaxLength(256);
        emailOutbox.Property(x => x.LastError).HasColumnType("text");
        emailOutbox.HasIndex(x => new { x.Status, x.NextAttemptAtUtc, x.CreatedAtUtc });
        emailOutbox.HasOne<Booking>().WithMany().HasForeignKey(x => x.BookingId).OnDelete(DeleteBehavior.Restrict);

        var vehicle = modelBuilder.Entity<Vehicle>();
        vehicle.HasKey(x => x.Id);
        vehicle.Property(x => x.VehicleCode).HasMaxLength(30).IsRequired();
        vehicle.Property(x => x.VehicleName).HasMaxLength(100).IsRequired();
        vehicle.Property(x => x.Make).HasMaxLength(100);
        vehicle.Property(x => x.Model).HasMaxLength(100);
        vehicle.Property(x => x.Type).HasMaxLength(100);
        vehicle.Property(x => x.RegistrationNumber).HasMaxLength(50);
        vehicle.Property(x => x.Colour).HasMaxLength(50);
        vehicle.Property(x => x.Vin).HasMaxLength(50);
        vehicle.Property(x => x.Description).HasMaxLength(500);
        vehicle.Property(x => x.ImageKey).HasMaxLength(512);
        vehicle.Property(x => x.DeactivationReason).HasMaxLength(500);
        vehicle.Property(x => x.RatePerMile).HasPrecision(12, 2);
        vehicle.Property(x => x.Revision).IsConcurrencyToken();
        var vehicleAudit = modelBuilder.Entity<VehicleAudit>();
        vehicleAudit.ToTable("VehicleAudit");
        vehicleAudit.HasKey(x => x.Id);
        vehicleAudit.Property(x => x.Action).HasMaxLength(32).IsRequired();
        vehicleAudit.HasOne<Vehicle>().WithMany().HasForeignKey(x => x.VehicleId).OnDelete(DeleteBehavior.Restrict);

        var customer = modelBuilder.Entity<Customer>();
        customer.HasKey(x => x.Id);
        customer.Property(x => x.CustomerName).HasMaxLength(120).IsRequired();
        customer.Property(x => x.Phone).HasMaxLength(30).IsRequired();
        customer.Property(x => x.Email).HasMaxLength(160);
        customer.HasIndex(x => x.Phone).IsUnique();
        customer.HasIndex(x => x.Email).IsUnique().HasFilter("\"Email\" IS NOT NULL");

        var otpChallenge = modelBuilder.Entity<AuthOtpChallenge>();
        otpChallenge.HasKey(x => x.Id);
        otpChallenge.Property(x => x.Email).HasMaxLength(160).IsRequired();
        otpChallenge.Property(x => x.Purpose).HasMaxLength(16).IsRequired();
        otpChallenge.Property(x => x.OtpHash).IsRequired();
        otpChallenge.Property(x => x.RegistrationName).HasMaxLength(120);
        otpChallenge.Property(x => x.RegistrationPhone).HasMaxLength(30);
        otpChallenge.HasIndex(x => new { x.Email, x.RequestedAtUtc });

        var customerSession = modelBuilder.Entity<CustomerSession>();
        customerSession.HasKey(x => x.Id);
        customerSession.Property(x => x.TokenHash).IsRequired();
        customerSession.HasIndex(x => x.TokenHash).IsUnique();
        customerSession.HasIndex(x => new { x.CustomerId, x.ExpiresAtUtc });
        customerSession.HasOne(x => x.Customer)
            .WithMany()
            .HasForeignKey(x => x.CustomerId)
            .OnDelete(DeleteBehavior.Cascade);

        var admin = modelBuilder.Entity<AdminLogin>();
        admin.HasKey(x => x.Id);
        admin.Property(x => x.Username).HasMaxLength(128).IsRequired();
        admin.Property(x => x.NormalizedUsername).HasMaxLength(128).IsRequired();
        admin.Property(x => x.PasswordHash).HasMaxLength(512).IsRequired();
        admin.Property(x => x.SecurityStamp).IsConcurrencyToken();
        admin.HasIndex(x => x.NormalizedUsername).IsUnique();

        var adminSession = modelBuilder.Entity<AdminSession>();
        adminSession.HasKey(x => x.Id);
        adminSession.HasIndex(x => new { x.AdminLoginId, x.ExpiresAtUtc });
        adminSession.HasOne(x => x.AdminLogin).WithMany().HasForeignKey(x => x.AdminLoginId).OnDelete(DeleteBehavior.Cascade);

        var sdlcDemoRecord = modelBuilder.Entity<SdlcDemoRecord>();
        sdlcDemoRecord.HasNoKey();
        sdlcDemoRecord.ToTable("sdlc_demo_records");
        sdlcDemoRecord.Property(x => x.Id).HasColumnName("id");
        sdlcDemoRecord.Property(x => x.Message).HasColumnName("message");
        sdlcDemoRecord.Property(x => x.Environment).HasColumnName("environment");
        sdlcDemoRecord.Property(x => x.CreatedAtUtc).HasColumnName("created_at_utc");
    }
}
