using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using Mail.Core;
using Mail.Core.Abstractions;
using Mail.Core.Domain;
using Mail.Infrastructure.Security;
using MailKit;
using MailKit.Net.Imap;
using MailKit.Net.Smtp;
using MailKit.Search;
using MailKit.Security;
using Microsoft.Extensions.Logging;
using MimeKit;
using MimeKit.Utils;
using IMailService = Mail.Core.Abstractions.IMailService;
using IMailStore = Mail.Core.Abstractions.IMailStore;
using MailFolder = Mail.Core.Domain.MailFolder;
using MessageSummary = Mail.Core.Domain.MessageSummary;

namespace Mail.Infrastructure.Mail;

public sealed partial class ImapMailService : IMailService
{
    private const int FetchChunkSize = 100;
    private static readonly TimeSpan FullSyncInterval = TimeSpan.FromMinutes(30);
    private static readonly TimeSpan QuickResyncFullSyncInterval = TimeSpan.FromDays(1);
    private const long MaxCachedAttachmentSize = 25 * 1024 * 1024;

    private readonly IMailStore _store;
    private readonly ICredentialStore _credentials;
    private readonly MicrosoftMailOAuth _microsoftOAuth;
    private readonly ILogger<ImapMailService> _logger;
    private readonly SemaphoreSlim _folderSyncGate = new(1, 1);

    public ImapMailService(
        IMailStore store,
        ICredentialStore credentials,
        ILogger<ImapMailService> logger,
        MicrosoftMailOAuth? microsoftOAuth = null)
    {
        _store = store;
        _credentials = credentials;
        _logger = logger;
        _microsoftOAuth = microsoftOAuth ?? new MicrosoftMailOAuth(credentials);
    }

}
