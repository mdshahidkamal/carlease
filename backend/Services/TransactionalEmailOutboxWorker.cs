using Microsoft.Extensions.Options;

namespace CarLease.Api.Services;

public sealed class TransactionalEmailOutboxWorker(
    IServiceScopeFactory scopeFactory,
    IOptions<EmailNotificationOptions> options,
    ILogger<TransactionalEmailOutboxWorker> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!options.Value.TransactionalNotificationsEnabled)
        {
            logger.LogInformation("Transactional booking email notifications are disabled.");
            return;
        }

        var interval = TimeSpan.FromSeconds(Math.Max(1, options.Value.PollingIntervalSeconds));
        using var timer = new PeriodicTimer(interval);
        do
        {
            try
            {
                for (var sent = 0; sent < Math.Clamp(options.Value.BatchSize, 1, 100); sent++)
                {
                    await using var scope = scopeFactory.CreateAsyncScope();
                    var processor = scope.ServiceProvider.GetRequiredService<TransactionalEmailOutboxProcessor>();
                    if (!await processor.ProcessNextAsync(stoppingToken))
                        break;
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception exception)
            {
                logger.LogError(exception, "Transactional email outbox processing failed; the worker will retry on its next polling interval.");
            }
        } while (await timer.WaitForNextTickAsync(stoppingToken));
    }
}
