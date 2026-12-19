using System.Net;
using System.Security.Claims;
using Amazon.Runtime;
using Amazon.S3;
using Amazon.S3.Model;
using CarLease.Api.Controllers;
using CarLease.Api.Data;
using CarLease.Api.Models;
using CarLease.Api.Services;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace CarLease.Api.Tests;

public class VehicleImagesControllerTests
{
    [Fact]
    public async Task Upload_RejectsInvalidContent_AndAuditsValidUpload()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        await using var db = new ApplicationDbContext(new DbContextOptionsBuilder<ApplicationDbContext>().UseSqlite(connection).Options);
        await db.Database.EnsureCreatedAsync();
        var admin = new AdminLogin { Username = "admin", NormalizedUsername = "ADMIN", MustChangePassword = false };
        var session = new AdminSession { AdminLogin = admin, SecurityStamp = admin.SecurityStamp, ExpiresAtUtc = DateTime.UtcNow.AddHours(1) };
        var vehicle = new Vehicle { VehicleCode = "TEST", VehicleName = "Test", PassengerCapacity = 3 };
        db.AdminSessions.Add(session); db.Vehicles.Add(vehicle); await db.SaveChangesAsync();
        using var s3 = new FakeS3();
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["VehicleImages:Bucket"] = "test-bucket" }).Build();
        var http = new DefaultHttpContext(); http.Connection.RemoteIpAddress = IPAddress.Loopback;
        http.Request.Host = new HostString("localhost", 5000); http.Request.Headers.Origin = "http://localhost:5173";
        http.Request.Headers["X-Admin-Request"] = "vehicle-master";
        http.User = new ClaimsPrincipal(new ClaimsIdentity(new[] { new Claim(ClaimTypes.NameIdentifier, session.Id.ToString()) }, AdminAuthController.Scheme));
        var controller = new VehicleImagesController(db, new AdminAccountService(db, new PasswordHasher<AdminLogin>()), new TestEnvironment(), config, s3, NullLogger<VehicleImagesController>.Instance) { ControllerContext = new ControllerContext { HttpContext = http } };
        var bad = new byte[] { 1, 2, 3, 4 };
        Assert.IsType<BadRequestObjectResult>(await controller.Upload(vehicle.Id, new FormFile(new MemoryStream(bad), 0, bad.Length, "image", "fake.png"), vehicle.Revision, default));
        Assert.Null(s3.LastRequest);
        var truncatedPng = new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 };
        Assert.IsType<BadRequestObjectResult>(await controller.Upload(vehicle.Id, new FormFile(new MemoryStream(truncatedPng), 0, truncatedPng.Length, "image", "truncated.png"), vehicle.Revision, default));
        Assert.Null(s3.LastRequest);
        var png = Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mP8/x8AAwMCAO+/l1sAAAAASUVORK5CYII=");
        var oversized = (byte[])png.Clone();
        oversized[18] = 0x10;
        Assert.IsType<BadRequestObjectResult>(await controller.Upload(vehicle.Id, new FormFile(new MemoryStream(oversized), 0, oversized.Length, "image", "oversized.png"), vehicle.Revision, default));
        Assert.Null(s3.LastRequest);
        var revision = vehicle.Revision;
        Assert.IsType<OkObjectResult>(await controller.Upload(vehicle.Id, new FormFile(new MemoryStream(png), 0, png.Length, "image", "image.png"), revision, default));
        Assert.Equal("test-bucket", s3.LastRequest!.BucketName);
        Assert.StartsWith($"vehicle-images/{vehicle.Id:N}/", s3.LastRequest.Key);
        Assert.Equal("image/png", s3.LastRequest.ContentType);
        Assert.Equal(ServerSideEncryptionMethod.AES256, s3.LastRequest.ServerSideEncryptionMethod);
        Assert.Equal(s3.LastRequest.Key, vehicle.ImageKey);
        Assert.NotEqual(revision, vehicle.Revision);
        Assert.Equal("IMAGE", (await db.VehicleAudits.SingleAsync()).Action);
        Assert.IsType<ConflictObjectResult>(await controller.Upload(vehicle.Id, new FormFile(new MemoryStream(png), 0, png.Length, "image", "image.png"), revision, default));
    }

    private sealed class FakeS3() : AmazonS3Client(new BasicAWSCredentials("test", "test"), Amazon.RegionEndpoint.USEast1)
    {
        public PutObjectRequest? LastRequest { get; private set; }
        public override Task<PutObjectResponse> PutObjectAsync(PutObjectRequest request, CancellationToken cancellationToken = default)
        {
            LastRequest = request;
            return Task.FromResult(new PutObjectResponse());
        }
    }
    private sealed class TestEnvironment : IWebHostEnvironment
    {
        public string EnvironmentName { get; set; } = "Development";
        public string ApplicationName { get; set; } = "Tests";
        public string WebRootPath { get; set; } = "";
        public IFileProvider WebRootFileProvider { get; set; } = new NullFileProvider();
        public string ContentRootPath { get; set; } = "";
        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
    }
}
