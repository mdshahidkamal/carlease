namespace CarLease.Api.Models;

public class Vehicle
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string VehicleCode { get; set; } = string.Empty;
    public string VehicleName { get; set; } = string.Empty;
    public string? Make { get; set; }
    public string? Model { get; set; }
    public int? Year { get; set; }
    public string? Type { get; set; }
    public string? RegistrationNumber { get; set; }
    public string? Colour { get; set; }
    public string? Vin { get; set; }
    public DateOnly? RegistrationExpiry { get; set; }
    public string? Description { get; set; }
    public string? ImageKey { get; set; }
    public int PassengerCapacity { get; set; }
    public int LuggageCapacity { get; set; }
    public decimal? RatePerMile { get; set; }
    public bool IsActive { get; set; } = true;
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    public DateTime UpdatedAt { get; set; } = DateTime.UtcNow;
    public Guid? CreatedBy { get; set; }
    public Guid? UpdatedBy { get; set; }
    public string? DeactivationReason { get; set; }
    public Guid Revision { get; set; } = Guid.NewGuid();
}
