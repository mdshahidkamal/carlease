namespace CarLease.Api.Services;

public interface ITransactionalEmailSender
{
    Task<string?> SendAsync(TransactionalEmailMessage message, CancellationToken cancellationToken);
}

public sealed record TransactionalEmailMessage(
    string Recipient,
    string Subject,
    string HtmlBody,
    string TextBody,
    TransactionalEmailAttachment? Attachment = null);

public sealed record TransactionalEmailAttachment(string FileName, string ContentType, byte[] Content);
