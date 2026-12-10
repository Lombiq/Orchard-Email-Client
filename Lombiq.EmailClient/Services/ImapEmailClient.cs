using Lombiq.EmailClient.Constants;
using Lombiq.EmailClient.Models;
using MailKit;
using MailKit.Net.Imap;
using MailKit.Search;
using Microsoft.Extensions.Options;
using MimeKit;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Threading.Tasks;
using UniqueId = MailKit.UniqueId;

namespace Lombiq.EmailClient.Services;

public class ImapEmailClient : IEmailClient
{
    private readonly Dictionary<uint, MimeMessage> _downloadedMessages = [];
    private readonly ImapSettings _imapSettings;
    private ImapClient? _imapClient;
    private bool _isDisposed;

    private string ImapSettingsHost => _imapSettings.Host ?? throw new InvalidOperationException("Missing IMAP host configuration.");

    public ImapEmailClient(IOptionsSnapshot<ImapSettings> imapSettings) =>
        _imapSettings = imapSettings.Value;

    public async Task<IEnumerable<EmailMessage>> GetEmailsAsync(EmailFilterParameters parameters)
    {
        ArgumentNullException.ThrowIfNull(parameters);

        await InitializeImapClientAndConnectIfNeededAsync();
        if (await OpenFolderAsync() is not { } folder) return [];

        var searchQuery = BuildSearchQuery(parameters);

        var uids = (await folder.SearchAsync(searchQuery ?? SearchQuery.All)).Select(uniqueId => uniqueId.Id).ToList();

        // Not using UID range search if we're on localhost as it's not supported by some dev servers. UIDs are filtered
        // in memory.
        uids = IsLocalhost() ? uids.Where(uid => uid > parameters.AfterImapUniqueId).ToList() : uids;
        if (uids.Count == 0) return [];

        var messages = new List<EmailMessage>();
        foreach (var uid in uids)
        {
            var mimeMessage = await GetOrDownloadMessageByUniqueIdAsync(uid, folder);
            if (mimeMessage == null) continue;

            messages.Add(MapToEmailMessage(mimeMessage, folder.FullName, uid));
        }

        return messages;
    }

    public async Task<Stream> GetAttachmentStreamAsync(
        EmailMessage emailMessage,
        AttachmentMetadata attachmentMetadata)
    {
        ArgumentNullException.ThrowIfNull(emailMessage);
        ArgumentNullException.ThrowIfNull(attachmentMetadata);

        ValidateImapProtocol(emailMessage);
        var message = await GetOrDownloadMessageByUniqueIdAsync(emailMessage.Metadata.ImapUniqueId);

        var attachmentEntity = message?.Attachments.FirstOrDefault(attachment =>
            attachment.ContentDisposition?.FileName == attachmentMetadata.FileName);

        return await SaveAttachmentToMemoryAsync(attachmentEntity);
    }

    private async Task<MimeMessage?> GetOrDownloadMessageByUniqueIdAsync(uint uid, IMailFolder? openedFolder = null)
    {
        if (_downloadedMessages.TryGetValue(uid, out var message))
        {
            return message;
        }

        if (openedFolder == null)
        {
            await InitializeImapClientAndConnectIfNeededAsync();
            openedFolder = await OpenFolderAsync();

            if (openedFolder == null)
            {
                return null;
            }
        }

        var uniqueId = new UniqueId(uid);
        _downloadedMessages.Add(uid, await openedFolder.GetMessageAsync(uniqueId));

        return message;
    }

    private SearchQuery? BuildSearchQuery(EmailFilterParameters parameters)
    {
        SearchQuery? searchQuery = null;

        // Not using UID range search if we're on localhost as it's not supported by some dev servers.
        if (!IsLocalhost() && parameters.AfterImapUniqueId > 0)
        {
            searchQuery = SearchQuery.Uids(
                new UniqueIdRange(new UniqueId(parameters.AfterImapUniqueId + 1), UniqueId.MaxValue));
        }

        if (!string.IsNullOrEmpty(parameters.Subject))
        {
            searchQuery = searchQuery == null
                ? SearchQuery.SubjectContains(parameters.Subject)
                : searchQuery.And(SearchQuery.SubjectContains(parameters.Subject));
        }

        return searchQuery;
    }

    private static EmailMessage MapToEmailMessage(MimeMessage message, string folderName, uint uid)
    {
        var emailMessage = new EmailMessage
        {
            Metadata = new EmailMetadata
            {
                GlobalMessageId = message.MessageId,
                Protocol = Protocols.Imap,
                ImapUniqueId = uid,
                FolderName = folderName,
                IsReply = !string.IsNullOrEmpty(message.InReplyTo),
            },
            Header = new EmailHeader
            {
                Subject = message.Subject,
                Sender = CreateEmailAddresses(message.From.Mailboxes).FirstOrDefault(),
                SentDateUtc = message.Date.UtcDateTime,
            },
            Content = new EmailContent
            {
                Body = new EmailBody
                {
                    Body = message.TextBody ?? message.HtmlBody,
                    IsHtml = !string.IsNullOrEmpty(message.HtmlBody),
                },
            },
        };

        emailMessage.Header.To.AddRange(CreateEmailAddresses(message.To.Mailboxes));
        emailMessage.Header.Cc.AddRange(CreateEmailAddresses(message.Cc.Mailboxes));
        emailMessage.Header.Bcc.AddRange(CreateEmailAddresses(message.Bcc.Mailboxes));

        emailMessage.Content.Attachments.AddRange(message.Attachments
            .OfType<MimePart>()
            .Select(attachment => new AttachmentMetadata
            {
                FileName = attachment.FileName,
                MimeType = attachment.ContentType.MimeType,
                Size = attachment.Content?.Stream?.Length ?? 0,
            }));

        return emailMessage;
    }

    private static IEnumerable<EmailAddress> CreateEmailAddresses(IEnumerable<MailboxAddress> mailboxes) =>
        mailboxes.Select(m => new EmailAddress { DisplayName = m.Name, Address = m.Address });

    private async Task<IMailFolder?> OpenFolderAsync(string? folderName = null)
    {
        if (_imapClient == null) throw new InvalidOperationException("The IMAP client has not been initialized.");

        var folder = string.IsNullOrEmpty(folderName)
            ? _imapClient.Inbox
            : await _imapClient.GetFolderAsync(folderName);
        await folder.OpenAsync(FolderAccess.ReadOnly);

        return folder;
    }

    private async Task InitializeImapClientAndConnectIfNeededAsync()
    {
        if (_imapClient?.IsConnected ?? false) return;

        _imapClient = new ImapClient();
        var host = ImapSettingsHost;
        await _imapClient.ConnectAsync(host, _imapSettings.Port, _imapSettings.UseSsl);

        var username = _imapSettings.RequireAuthentication
            ? _imapSettings.Username ?? throw new InvalidOperationException("Missing IMAP username configuration.")
            : "user";
        var password = _imapSettings.RequireAuthentication
            ? _imapSettings.Password ?? throw new InvalidOperationException("Missing IMAP password configuration.")
            : string.Empty;
        await _imapClient.AuthenticateAsync(username, password);
    }

    private static void ValidateImapProtocol(EmailMessage emailMessage)
    {
        if (emailMessage.Metadata.Protocol != Protocols.Imap)
        {
            throw new InvalidOperationException("The email message protocol is not IMAP.");
        }
    }

    private static async Task<MemoryStream> SaveAttachmentToMemoryAsync(MimeEntity? attachment)
    {
        var stream = new MemoryStream();
        if (attachment is MessagePart { Message: { } rfc822Message })
        {
            await rfc822Message.WriteToAsync(stream);
        }
        else if (attachment is not null)
        {
            var part = (MimePart)attachment;

            if (part.Content is { } content)
            {
                await content.DecodeToAsync(stream);
            }
        }

        stream.Position = 0;

        return stream;
    }

    private bool IsLocalhost() =>
        Dns.GetHostAddresses(ImapSettingsHost).Exists(IPAddress.IsLoopback);

    #region IDisposable

    public void Dispose()
    {
        Dispose(disposing: true);
        GC.SuppressFinalize(this);
    }

    protected virtual void Dispose(bool disposing)
    {
        if (_isDisposed) return;

        if (disposing)
        {
            if (_imapClient?.IsConnected ?? false) _imapClient.Disconnect(quit: true);

            _imapClient?.Dispose();
        }

        _isDisposed = true;
    }

    #endregion
}
