using Amazon.SimpleEmailV2;
using Amazon.SimpleEmailV2.Model;
using Microsoft.Extensions.Options;
using System.Net.Mail;

namespace CarLease.Api.Services;

public sealed class SesTransactionalEmailSender(
    IAmazonSimpleEmailServiceV2 ses,
    IConfiguration configuration,
    IOptions<EmailNotificationOptions> options) : ITransactionalEmailSender
{
    public async Task<string?> SendAsync(TransactionalEmailMessage email, CancellationToken cancellationToken)
    {
        var configuredSender = configuration["Auth:EmailFrom"];
        if (!MailAddress.TryCreate(configuredSender, out var senderAddress))
            throw new InvalidOperationException("Configure Auth:EmailFrom with a verified Amazon SES sender address.");

        using var attachmentContent = email.Attachment is null ? null : new MemoryStream(email.Attachment.Content, writable: false);
        var result = await ses.SendEmailAsync(new SendEmailRequest
        {
            FromEmailAddress = $"{options.Value.FromDisplayName} <{senderAddress.Address}>",
            ReplyToAddresses = [senderAddress.Address],
            Destination = new Destination { ToAddresses = [email.Recipient] },
            Content = new EmailContent
            {
                Simple = new Message
                {
                    Subject = new Content { Data = email.Subject, Charset = "UTF-8" },
                    Body = new Body
                    {
                        Html = new Content { Data = email.HtmlBody, Charset = "UTF-8" },
                        Text = new Content { Data = email.TextBody, Charset = "UTF-8" }
                    },
                    Attachments = email.Attachment is null ? null :
                    [
                        new Amazon.SimpleEmailV2.Model.Attachment
                        {
                            FileName = email.Attachment.FileName,
                            ContentType = email.Attachment.ContentType,
                            ContentDisposition = "ATTACHMENT",
                            ContentTransferEncoding = "BASE64",
                            RawContent = attachmentContent
                        }
                    ]
                }
            }
        }, cancellationToken);

        return result.MessageId;
    }
}
