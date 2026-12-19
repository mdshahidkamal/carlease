using System.Security.Claims;
using System.Text.Json;
using Amazon.S3;
using Amazon.S3.Model;
using CarLease.Api.Data;
using CarLease.Api.Models;
using CarLease.Api.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using StbImageSharp;

namespace CarLease.Api.Controllers;

[ApiController]
public class VehicleImagesController(ApplicationDbContext db, AdminAccountService accounts, IWebHostEnvironment environment, IConfiguration configuration, IAmazonS3 s3, ILogger<VehicleImagesController> logger) : ControllerBase
{
    private const int MaxBytes = 5 * 1024 * 1024;
    private const int MaxImageDimension = 4096;

    [HttpPost("api/admin/vehicles/{id:guid}/image")]
    [Authorize(Policy = AdminAuthController.DashboardPolicy)]
    [RequestSizeLimit(MaxBytes + 65536)]
    public async Task<IActionResult> Upload(Guid id, [FromForm] IFormFile image, [FromForm] Guid revision, CancellationToken cancellationToken)
    {
        if (!AdminAccess.IsAvailable(environment, HttpContext)) return NotFound();
        if (Request.Headers["X-Admin-Request"] != "vehicle-master" || !AdminAccess.IsTrustedOrigin(environment, HttpContext, configuration) ||
            !Guid.TryParse(User.FindFirstValue(ClaimTypes.NameIdentifier), out var sessionId)) return BadRequest(new { message = "A trusted admin session is required." });
        var session = await accounts.FindSessionAsync(sessionId, cancellationToken);
        if (session is null || session.AdminLogin.MustChangePassword) return Unauthorized();
        if (image is null || image.Length is <= 0 or > MaxBytes || revision == Guid.Empty) return BadRequest(new { message = "Choose a JPEG or PNG image up to 5 MB." });
        var bucket = configuration["VehicleImages:Bucket"];
        if (string.IsNullOrWhiteSpace(bucket)) return StatusCode(503, new { message = "Vehicle image storage is not configured." });
        var vehicle = await db.Vehicles.SingleOrDefaultAsync(v => v.Id == id, cancellationToken);
        if (vehicle is null) return NotFound();
        if (vehicle.Revision != revision) return Conflict(new { message = "Vehicle changed. Refresh and try again." });
        await using var content = new MemoryStream();
        await image.CopyToAsync(content, cancellationToken);
        var bytes = content.ToArray();
        var png = bytes.Length >= 8 && bytes.AsSpan(0, 8).SequenceEqual(new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 });
        var jpeg = bytes.Length >= 3 && bytes[0] == 0xff && bytes[1] == 0xd8 && bytes[2] == 0xff;
        if (content.Length > MaxBytes || (!png && !jpeg)) return BadRequest(new { message = "Only JPEG and PNG images up to 5 MB are supported." });
        try
        {
            content.Position = 0;
            var info = ImageInfo.FromStream(content);
            if (info is null || info.Value.Width <= 0 || info.Value.Height <= 0 || info.Value.Width > MaxImageDimension || info.Value.Height > MaxImageDimension)
                return BadRequest(new { message = "The image is invalid or exceeds 4096 by 4096 pixels." });
            content.Position = 0;
            _ = ImageResult.FromStream(content, ColorComponents.RedGreenBlueAlpha);
        }
        catch (InvalidOperationException)
        {
            return BadRequest(new { message = "The image could not be decoded." });
        }
        var prefix = (configuration["VehicleImages:Prefix"] ?? "vehicle-images").Trim('/');
        var key = $"{prefix}/{id:N}/{Guid.NewGuid():N}.{(png ? "png" : "jpg")}";
        content.Position = 0;
        await s3.PutObjectAsync(new PutObjectRequest { BucketName = bucket, Key = key, InputStream = content, ContentType = png ? "image/png" : "image/jpeg", ServerSideEncryptionMethod = ServerSideEncryptionMethod.AES256 }, cancellationToken);
        var before = JsonSerializer.Serialize(vehicle);
        vehicle.ImageKey = key;
        vehicle.UpdatedAt = DateTime.UtcNow;
        vehicle.UpdatedBy = session.AdminLoginId;
        vehicle.Revision = Guid.NewGuid();
        db.VehicleAudits.Add(new VehicleAudit { VehicleId = id, AdminId = session.AdminLoginId, Action = "IMAGE", BeforeJson = before, AfterJson = JsonSerializer.Serialize(vehicle) });
        try { await db.SaveChangesAsync(cancellationToken); }
        catch (DbUpdateConcurrencyException)
        {
            logger.LogWarning("Unreferenced vehicle image object {Key} requires cleanup after a concurrency conflict", key);
            return Conflict(new { message = "Vehicle changed. Refresh and try again." });
        }
        catch (DbUpdateException ex)
        {
            logger.LogError(ex, "Vehicle image object {Key} may require cleanup after a database failure", key);
            throw;
        }
        return Ok(vehicle);
    }

    [HttpGet("api/vehicles/{id:guid}/image")]
    public async Task<IActionResult> Get(Guid id, CancellationToken cancellationToken)
    {
        var key = await db.Vehicles.AsNoTracking().Where(v => v.Id == id && v.IsActive).Select(v => v.ImageKey).SingleOrDefaultAsync(cancellationToken);
        return await ReadImageAsync(key, cancellationToken);
    }

    [HttpGet("api/admin/vehicles/{id:guid}/image")]
    [Authorize(Policy = AdminAuthController.DashboardPolicy)]
    public async Task<IActionResult> GetAdminImage(Guid id, CancellationToken cancellationToken)
    {
        if (!AdminAccess.IsAvailable(environment, HttpContext)) return NotFound();
        var key = await db.Vehicles.AsNoTracking().Where(v => v.Id == id).Select(v => v.ImageKey).SingleOrDefaultAsync(cancellationToken);
        return await ReadImageAsync(key, cancellationToken);
    }

    private async Task<IActionResult> ReadImageAsync(string? key, CancellationToken cancellationToken)
    {
        if (key is null) return NotFound();
        var bucket = configuration["VehicleImages:Bucket"];
        if (string.IsNullOrWhiteSpace(bucket)) return StatusCode(503, new { message = "Vehicle image storage is not configured." });
        using var obj = await s3.GetObjectAsync(bucket, key, cancellationToken);
        if (obj.ContentLength > MaxBytes) return StatusCode(500, new { message = "The vehicle image is too large." });
        await using var buffer = new MemoryStream();
        await obj.ResponseStream.CopyToAsync(buffer, cancellationToken);
        if (buffer.Length > MaxBytes) return StatusCode(500, new { message = "The vehicle image is too large." });
        Response.Headers.XContentTypeOptions = "nosniff";
        Response.Headers.CacheControl = "no-store";
        return File(buffer.ToArray(), key.EndsWith(".png", StringComparison.Ordinal) ? "image/png" : "image/jpeg");
    }
}
