using System.ComponentModel.DataAnnotations;
using System.Security.Claims;
using System.Text.Json;
using CarLease.Api.Data;
using CarLease.Api.Models;
using CarLease.Api.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace CarLease.Api.Controllers;

[ApiController]
[Route("api/admin/vehicles")]
[Authorize(Policy = AdminAuthController.DashboardPolicy)]
[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
public class AdminVehiclesController(ApplicationDbContext db, AdminAccountService accounts, IWebHostEnvironment environment, IConfiguration configuration) : ControllerBase
{
    [HttpGet]
    public async Task<IActionResult> List(string? search, bool? active, int page = 1, int pageSize = 25, CancellationToken cancellationToken = default)
    {
        if (!AdminAccess.IsAvailable(environment, HttpContext)) return NotFound();
        if (page < 1 || pageSize is < 1 or > 100 || page > 100000) return BadRequest(new { message = "Invalid page or page size." });
        var query = db.Vehicles.AsNoTracking().AsQueryable();
        if (active.HasValue) query = query.Where(v => v.IsActive == active.Value);
        if (!string.IsNullOrWhiteSpace(search))
        {
            search = search.Trim().ToLowerInvariant();
            query = query.Where(v => v.VehicleName.ToLower().Contains(search) || v.VehicleCode.ToLower().Contains(search) || v.Id.ToString().Contains(search));
        }
        var total = await query.CountAsync(cancellationToken);
        var items = await query.OrderBy(v => v.VehicleName).ThenBy(v => v.Id).Skip((page - 1) * pageSize).Take(pageSize).ToListAsync(cancellationToken);
        return Ok(new { items, total, page, pageSize });
    }

    [HttpGet("{id:guid}")]
    public async Task<IActionResult> Get(Guid id, CancellationToken cancellationToken)
    {
        if (!AdminAccess.IsAvailable(environment, HttpContext)) return NotFound();
        var vehicle = await db.Vehicles.AsNoTracking().SingleOrDefaultAsync(v => v.Id == id, cancellationToken);
        if (vehicle is null) return NotFound();
        var existingBookings = await db.Bookings.CountAsync(b => b.VehicleId == id && (b.Status == "CONFIRMED" || b.Status == "ACTIVE"), cancellationToken);
        return Ok(new { vehicle, existingBookings });
    }

    [HttpPost]
    public async Task<IActionResult> Create(VehicleInput input, CancellationToken cancellationToken)
    {
        var admin = await GetAdminAsync(cancellationToken);
        if (admin is null) return BadRequest(new { message = "A trusted admin session is required." });
        if (!ValidInput(input)) return BadRequest(new { message = "Enter a valid name, make, model, type, capacities and per-mile rate." });
        var vehicle = new Vehicle { VehicleCode = $"V{Guid.NewGuid():N}"[..30], CreatedBy = admin.Value, UpdatedBy = admin.Value };
        Apply(vehicle, input);
        db.Vehicles.Add(vehicle);
        db.VehicleAudits.Add(Audit(vehicle, admin.Value, "CREATE", null));
        try { await db.SaveChangesAsync(cancellationToken); }
        catch (DbUpdateException ex) when (ex.InnerException is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation })
        { return Conflict(new { message = "A vehicle with this name or code already exists." }); }
        return CreatedAtAction(nameof(Get), new { id = vehicle.Id }, vehicle);
    }

    [HttpPut("{id:guid}")]
    public async Task<IActionResult> Update(Guid id, VehicleInput input, CancellationToken cancellationToken)
    {
        var admin = await GetAdminAsync(cancellationToken);
        if (admin is null) return BadRequest(new { message = "A trusted admin session is required." });
        if (!ValidInput(input) || input.Revision == Guid.Empty) return BadRequest(new { message = "Enter valid vehicle details and revision." });
        var vehicle = await db.Vehicles.SingleOrDefaultAsync(v => v.Id == id, cancellationToken);
        if (vehicle is null) return NotFound();
        if (vehicle.Revision != input.Revision) return Conflict(new { message = "Vehicle changed. Refresh and try again." });
        var before = JsonSerializer.Serialize(vehicle);
        Apply(vehicle, input);
        vehicle.UpdatedBy = admin.Value;
        vehicle.UpdatedAt = DateTime.UtcNow;
        vehicle.Revision = Guid.NewGuid();
        db.VehicleAudits.Add(Audit(vehicle, admin.Value, "UPDATE", before));
        try { await db.SaveChangesAsync(cancellationToken); }
        catch (DbUpdateConcurrencyException) { return Conflict(new { message = "Vehicle changed. Refresh and try again." }); }
        catch (DbUpdateException ex) when (ex.InnerException is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation })
        { return Conflict(new { message = "A vehicle with this name already exists." }); }
        return Ok(vehicle);
    }

    [HttpPatch("{id:guid}/status")]
    public async Task<IActionResult> SetStatus(Guid id, VehicleStatusInput input, CancellationToken cancellationToken)
    {
        var admin = await GetAdminAsync(cancellationToken);
        if (admin is null) return BadRequest(new { message = "A trusted admin session is required." });
        if (input.Revision == Guid.Empty || input.Reason?.Length > 500) return BadRequest(new { message = "Invalid status change." });
        var vehicle = await db.Vehicles.SingleOrDefaultAsync(v => v.Id == id, cancellationToken);
        if (vehicle is null) return NotFound();
        if (vehicle.Revision != input.Revision || vehicle.IsActive == input.IsActive) return Conflict(new { message = "Vehicle changed. Refresh and try again." });
        var before = JsonSerializer.Serialize(vehicle);
        vehicle.IsActive = input.IsActive;
        vehicle.DeactivationReason = input.IsActive ? null : Clean(input.Reason);
        vehicle.UpdatedBy = admin.Value;
        vehicle.UpdatedAt = DateTime.UtcNow;
        vehicle.Revision = Guid.NewGuid();
        db.VehicleAudits.Add(Audit(vehicle, admin.Value, input.IsActive ? "REACTIVATE" : "DEACTIVATE", before));
        try { await db.SaveChangesAsync(cancellationToken); }
        catch (DbUpdateConcurrencyException) { return Conflict(new { message = "Vehicle changed. Refresh and try again." }); }
        return Ok(vehicle);
    }

    private async Task<Guid?> GetAdminAsync(CancellationToken cancellationToken)
    {
        if (!AdminAccess.IsAvailable(environment, HttpContext) || Request.Headers["X-Admin-Request"] != "vehicle-master" || !AdminAccess.IsTrustedOrigin(environment, HttpContext, configuration)) return null;
        if (!Guid.TryParse(User.FindFirstValue(ClaimTypes.NameIdentifier), out var sessionId)) return null;
        var session = await accounts.FindSessionAsync(sessionId, cancellationToken);
        return session is null || session.AdminLogin.MustChangePassword ? null : session.AdminLoginId;
    }

    private static bool ValidInput(VehicleInput input) =>
        !string.IsNullOrWhiteSpace(input.VehicleName) && !string.IsNullOrWhiteSpace(input.Make) && !string.IsNullOrWhiteSpace(input.Model) &&
        !string.IsNullOrWhiteSpace(input.Type) && input.PassengerCapacity > 0 && input.LuggageCapacity >= 0 &&
        input.RatePerMile > 0 && input.RatePerMile <= 9999999999.99m && decimal.Round(input.RatePerMile, 2) == input.RatePerMile &&
        (input.Year is null || input.Year >= 1886 && input.Year <= DateTime.UtcNow.Year + 1);

    private static string? Clean(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();
    private static void Apply(Vehicle vehicle, VehicleInput input)
    {
        vehicle.VehicleName = input.VehicleName.Trim(); vehicle.Make = input.Make.Trim(); vehicle.Model = input.Model.Trim();
        vehicle.Type = input.Type.Trim(); vehicle.Year = input.Year; vehicle.PassengerCapacity = input.PassengerCapacity;
        vehicle.LuggageCapacity = input.LuggageCapacity; vehicle.RatePerMile = input.RatePerMile;
        vehicle.Description = Clean(input.Description); vehicle.RegistrationNumber = Clean(input.RegistrationNumber);
        vehicle.Colour = Clean(input.Colour); vehicle.Vin = Clean(input.Vin); vehicle.RegistrationExpiry = input.RegistrationExpiry;
    }
    private static VehicleAudit Audit(Vehicle vehicle, Guid admin, string action, string? before) => new()
    {
        VehicleId = vehicle.Id, AdminId = admin, Action = action, BeforeJson = before, AfterJson = JsonSerializer.Serialize(vehicle)
    };
}

public sealed class VehicleInput
{
    [Required, StringLength(100)] public string VehicleName { get; set; } = "";
    [Required, StringLength(100)] public string Make { get; set; } = "";
    [Required, StringLength(100)] public string Model { get; set; } = "";
    [Required, StringLength(100)] public string Type { get; set; } = "";
    public int? Year { get; set; }
    [Range(1, int.MaxValue)] public int PassengerCapacity { get; set; }
    [Range(0, int.MaxValue)] public int LuggageCapacity { get; set; }
    public decimal RatePerMile { get; set; }
    [StringLength(500)] public string? Description { get; set; }
    [StringLength(50)] public string? RegistrationNumber { get; set; }
    [StringLength(50)] public string? Colour { get; set; }
    [StringLength(50)] public string? Vin { get; set; }
    public DateOnly? RegistrationExpiry { get; set; }
    public Guid Revision { get; set; }
}
public sealed record VehicleStatusInput(bool IsActive, Guid Revision, [StringLength(500)] string? Reason);
