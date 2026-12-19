using Amazon.Runtime;
using CarLease.Api.Data;
using CarLease.Api.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using System.Net;
using System.Net.Http;
using System.Text.Json;

namespace CarLease.Api.Services;

public sealed class TransactionalEmailOutboxProcessor(
    ApplicationDbContext db,
    ITransactionalEmailSender sender,
    BookingEmailTemplateService templates,
    IOptions<EmailNotificationOptions> options,
    ILogger<TransactionalEmailOutboxProcessor> logger)
{
    private readonly EmailNotificationOptions settings = options.Value;

    public async Task<bool> ProcessNextAsync(CancellationToken cancellationToken)
    {
        var now = DateTime.UtcNow;
        var staleBefore = now.AddMinutes(-Math.Max(1, settings.ProcessingLeaseMinutes));
        var maximumAttempts = Math.Max(1, settings.MaximumRetryAttempts);
        var exhausted = await db.TransactionalEmailOutbox.AsNoTracking()
            .Where(item => item.Status == TransactionalEmailOutboxStatuses.Processing &&
                item.ProcessingStartedAtUtc < staleBefore && item.AttemptCount >= maximumAttempts)
            .OrderBy(item => item.CreatedAtUtc)
            .Select(item => new { item.Id, item.BookingReference, item.EventType, item.Recipient, item.ProcessingStartedAtUtc, item.AttemptCount })
            .FirstOrDefaultAsync(cancellationToken);
        if (exhausted is not null)
        {
            const string error = "The processing lease expired after the maximum attempts; SES acceptance could not be confirmed.";
            var failed = await db.TransactionalEmailOutbox
                .Where(item => item.Id == exhausted.Id && item.Status == TransactionalEmailOutboxStatuses.Processing &&
                    item.ProcessingStartedAtUtc == exhausted.ProcessingStartedAtUtc && item.AttemptCount == exhausted.AttemptCount)
                .ExecuteUpdateAsync(setters => setters
                    .SetProperty(item => item.Status, TransactionalEmailOutboxStatuses.Failed)
                    .SetProperty(item => item.ProcessingStartedAtUtc, (DateTime?)null)
                    .SetProperty(item => item.LastError, error), cancellationToken);
            if (failed == 1)
            {
                logger.LogError(
                    "Booking email processing lease expired at the retry limit. BookingReference {BookingReference} EventType {EventType} Recipient {Recipient} NotificationStatus {NotificationStatus} AttemptCount {AttemptCount} FailedAtUtc {FailedAtUtc} Error {Error}",
                    exhausted.BookingReference, exhausted.EventType, BookingEmailNotificationService.MaskAddress(exhausted.Recipient),
                    TransactionalEmailOutboxStatuses.Failed, exhausted.AttemptCount, DateTime.UtcNow, error);
                return true;
            }
        }

        var candidate = await db.TransactionalEmailOutbox.AsNoTracking()
            .Where(item =>
                (item.Status == TransactionalEmailOutboxStatuses.Pending && item.AttemptCount < maximumAttempts && item.NextAttemptAtUtc <= now) ||
                (item.Status == TransactionalEmailOutboxStatuses.Processing && item.AttemptCount < maximumAttempts && item.ProcessingStartedAtUtc < staleBefore))
            .OrderBy(item => item.CreatedAtUtc)
            .Select(item => new { item.Id, item.Status, item.NextAttemptAtUtc, item.ProcessingStartedAtUtc })
            .FirstOrDefaultAsync(cancellationToken);
        if (candidate is null)
            return false;

        var claimedAt = DateTime.UtcNow;
        var claimed = await db.TransactionalEmailOutbox
            .Where(item => item.Id == candidate.Id && item.Status == candidate.Status &&
                item.NextAttemptAtUtc == candidate.NextAttemptAtUtc && item.ProcessingStartedAtUtc == candidate.ProcessingStartedAtUtc)
            .ExecuteUpdateAsync(setters => setters
                .SetProperty(item => item.Status, TransactionalEmailOutboxStatuses.Processing)
                .SetProperty(item => item.ProcessingStartedAtUtc, claimedAt)
                .SetProperty(item => item.AttemptCount, item => item.AttemptCount + 1), cancellationToken);
        if (claimed != 1)
            return false;

        var notification = await db.TransactionalEmailOutbox.AsNoTracking()
            .SingleAsync(item => item.Id == candidate.Id, cancellationToken);
        RenderedBookingEmail rendered;
        try
        {
            rendered = templates.Render(notification.EventType, notification.Payload);
        }
        catch (Exception exception) when (exception is JsonException or InvalidOperationException or ArgumentOutOfRangeException)
        {
            await MarkFailureAsync(notification, claimedAt, exception, cancellationToken);
            return true;
        }

        string? messageId;
        try
        {
            messageId = await sender.SendAsync(
                new TransactionalEmailMessage(notification.Recipient, notification.Subject, rendered.HtmlBody, rendered.TextBody, rendered.Attachment),
                cancellationToken);
        }
        catch (Exception exception) when (exception is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            await MarkFailureAsync(notification, claimedAt, exception, cancellationToken);
            return true;
        }

        var markedSent = await MarkSentAsync(notification.Id, claimedAt, messageId, cancellationToken);
        if (markedSent != 1)
        {
            logger.LogWarning(
                "SES accepted a booking email but the outbox lease was no longer owned. BookingReference {BookingReference} EventType {EventType} Recipient {Recipient} SesMessageId {SesMessageId} AttemptCount {AttemptCount} TimestampUtc {TimestampUtc}",
                notification.BookingReference, notification.EventType, BookingEmailNotificationService.MaskAddress(notification.Recipient),
                messageId, notification.AttemptCount, DateTime.UtcNow);
            return true;
        }

        logger.LogInformation(
            "Sent booking email. BookingReference {BookingReference} EventType {EventType} Recipient {Recipient} SesMessageId {SesMessageId} NotificationStatus {NotificationStatus} AttemptCount {AttemptCount} SentAtUtc {SentAtUtc}",
            notification.BookingReference, notification.EventType, BookingEmailNotificationService.MaskAddress(notification.Recipient),
            messageId, TransactionalEmailOutboxStatuses.Sent, notification.AttemptCount, DateTime.UtcNow);
        return true;
    }

    private Task<int> MarkSentAsync(Guid id, DateTime claimedAt, string? messageId, CancellationToken cancellationToken) =>
        db.TransactionalEmailOutbox
            .Where(item => item.Id == id && item.Status == TransactionalEmailOutboxStatuses.Processing && item.ProcessingStartedAtUtc == claimedAt)
            .ExecuteUpdateAsync(setters => setters
                .SetProperty(item => item.Status, TransactionalEmailOutboxStatuses.Sent)
                .SetProperty(item => item.SentAtUtc, DateTime.UtcNow)
                .SetProperty(item => item.SesMessageId, messageId)
                .SetProperty(item => item.ProcessingStartedAtUtc, (DateTime?)null)
                .SetProperty(item => item.LastError, (string?)null), cancellationToken);

    private async Task MarkFailureAsync(
        TransactionalEmailOutbox notification,
        DateTime claimedAt,
        Exception exception,
        CancellationToken cancellationToken)
    {
        var transient = IsTransient(exception);
        var shouldRetry = transient && notification.AttemptCount < Math.Max(1, settings.MaximumRetryAttempts);
        var status = shouldRetry ? TransactionalEmailOutboxStatuses.Pending : TransactionalEmailOutboxStatuses.Failed;
        var now = DateTime.UtcNow;
        var error = DescribeError(exception, notification.Recipient);
        var retryMinutes = Math.Min(
            Math.Max(0, settings.RetryDelayMinutes) * Math.Pow(2, Math.Min(Math.Max(0, notification.AttemptCount - 1), 10)),
            TimeSpan.FromDays(1).TotalMinutes);
        var nextAttemptAtUtc = shouldRetry ? now.Add(TimeSpan.FromMinutes(retryMinutes)) : now;

        var updated = await db.TransactionalEmailOutbox
            .Where(item => item.Id == notification.Id && item.Status == TransactionalEmailOutboxStatuses.Processing && item.ProcessingStartedAtUtc == claimedAt)
            .ExecuteUpdateAsync(setters => setters
                .SetProperty(item => item.Status, status)
                .SetProperty(item => item.ProcessingStartedAtUtc, (DateTime?)null)
                .SetProperty(item => item.NextAttemptAtUtc, nextAttemptAtUtc)
                .SetProperty(item => item.LastError, error), cancellationToken);
        if (updated != 1)
            return;

        if (shouldRetry)
        {
            logger.LogWarning(
                "Booking email delivery failed and will be retried. BookingReference {BookingReference} EventType {EventType} Recipient {Recipient} NotificationStatus {NotificationStatus} AttemptCount {AttemptCount} NextAttemptAtUtc {NextAttemptAtUtc} ErrorType {ErrorType} ErrorCode {ErrorCode} Error {Error}",
                notification.BookingReference, notification.EventType, BookingEmailNotificationService.MaskAddress(notification.Recipient),
                status, notification.AttemptCount, nextAttemptAtUtc, exception.GetType().Name, GetErrorCode(exception), error);
            return;
        }

        logger.LogError(
            "Booking email delivery permanently failed. BookingReference {BookingReference} EventType {EventType} Recipient {Recipient} NotificationStatus {NotificationStatus} AttemptCount {AttemptCount} ErrorType {ErrorType} ErrorCode {ErrorCode} Error {Error}",
            notification.BookingReference, notification.EventType, BookingEmailNotificationService.MaskAddress(notification.Recipient),
            status, notification.AttemptCount, exception.GetType().Name, GetErrorCode(exception), error);
    }

    private static bool IsTransient(Exception exception) => exception switch
    {
        AmazonServiceException aws => aws.StatusCode is HttpStatusCode.TooManyRequests or HttpStatusCode.RequestTimeout or HttpStatusCode.GatewayTimeout ||
            (int)aws.StatusCode >= 500 ||
            aws.ErrorCode?.Contains("Throttl", StringComparison.OrdinalIgnoreCase) == true ||
            aws.ErrorCode?.Contains("TooManyRequests", StringComparison.OrdinalIgnoreCase) == true ||
            aws.ErrorCode?.Contains("ServiceUnavailable", StringComparison.OrdinalIgnoreCase) == true ||
            aws.ErrorCode?.Contains("InternalServiceError", StringComparison.OrdinalIgnoreCase) == true,
        HttpRequestException => true,
        TimeoutException => true,
        TaskCanceledException => true,
        _ => false
    };

    private static string? GetErrorCode(Exception exception) => exception is AmazonServiceException aws ? aws.ErrorCode : null;

    private static string DescribeError(Exception exception, string recipient)
    {
        var message = exception.Message.Replace(recipient, "[redacted]", StringComparison.OrdinalIgnoreCase)
            .ReplaceLineEndings(" ");
        var description = $"{exception.GetType().Name}: {message}";
        return description.Length <= 2000 ? description : description[..2000];
    }
}
