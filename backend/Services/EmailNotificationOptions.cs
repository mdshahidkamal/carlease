namespace CarLease.Api.Services;

public sealed class EmailNotificationOptions
{
    public bool TransactionalNotificationsEnabled { get; set; }
    public string FromDisplayName { get; set; } = "Royal Limo Service";
    public string AdminNotificationEmail { get; set; } = "alerts@royallimoservice.us";
    public int MaximumRetryAttempts { get; set; } = 3;
    public int RetryDelayMinutes { get; set; } = 5;
    public int PollingIntervalSeconds { get; set; } = 15;
    public int ProcessingLeaseMinutes { get; set; } = 5;
    public int BatchSize { get; set; } = 10;
}
