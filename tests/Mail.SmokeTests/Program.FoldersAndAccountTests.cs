using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.RegularExpressions;
using Avalonia;
using Mail.App;
using Mail.App.Html;
using Mail.App.Localization;
using Mail.App.Services;
using Mail.App.ViewModels;
using Mail.Core;
using Mail.Core.Abstractions;
using Mail.Core.Domain;
using Mail.Infrastructure.Data;
using Mail.Infrastructure.Mail;
using Mail.Infrastructure.Security;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Data.Sqlite;
using MimeKit;

internal static partial class Program
{
    private static async Task CheckFolderManagementAsync(SqliteMailStore store)
    {
        var loc = LocalizationService.Instance;
        var foldersAccount = new MailAccount { Id = Guid.NewGuid(), EmailAddress = "folders@example.test" };
        await store.SaveAccountAsync(foldersAccount);
        try
        {
            var projects = new MailFolder
            {
                AccountId = foldersAccount.Id, FullName = "Projects", DisplayName = "Projects", Role = FolderRole.Other,
            };
            projects.Id = await store.SaveFolderAsync(projects);
            var trash = new MailFolder
            {
                AccountId = foldersAccount.Id, FullName = "Trash", DisplayName = "Trash", Role = FolderRole.Trash,
            };
            trash.Id = await store.SaveFolderAsync(trash);
            var junk = new MailFolder
            {
                AccountId = foldersAccount.Id, FullName = "Junk", DisplayName = "Junk", Role = FolderRole.Junk,
            };
            junk.Id = await store.SaveFolderAsync(junk);

            var projectUnread = await store.UpsertMessageAsync(new MessageSummary
            {
                AccountId = foldersAccount.Id, FolderId = projects.Id, Uid = 1, Subject = "Unread project",
            });
            var projectFlagged = await store.UpsertMessageAsync(new MessageSummary
            {
                AccountId = foldersAccount.Id, FolderId = projects.Id, Uid = 2, Subject = "Flagged project",
                IsRead = true, IsFlagged = true,
            });
            await store.SaveBodyAsync(new MessageBody { MessageId = projectUnread, Text = "Keep cached body" });
            var trashFirst = await store.UpsertMessageAsync(new MessageSummary
            {
                AccountId = foldersAccount.Id, FolderId = trash.Id, Uid = 1, Subject = "Trash one",
            });
            var trashSecond = await store.UpsertMessageAsync(new MessageSummary
            {
                AccountId = foldersAccount.Id, FolderId = trash.Id, Uid = 2, Subject = "Trash two",
            });
            await store.SaveBodyAsync(new MessageBody { MessageId = trashFirst, Text = "Deleted with trash" });
            await store.SaveBodyAsync(new MessageBody { MessageId = trashSecond, Text = "Deleted with trash too" });
            var junkMessage = await store.UpsertMessageAsync(new MessageSummary
            {
                AccountId = foldersAccount.Id, FolderId = junk.Id, Uid = 1, Subject = "Junk one",
            });
            await store.SaveBodyAsync(new MessageBody { MessageId = junkMessage, Text = "Deleted with junk" });
            await store.RefreshFolderCountsAsync(projects.Id);
            await store.RefreshFolderCountsAsync(trash.Id);
            await store.RefreshFolderCountsAsync(junk.Id);
            Check((await store.GetFolderAsync(projects.Id)) is { UnreadCount: 1, TotalCount: 2 });
            Check((await store.GetFolderAsync(trash.Id)) is { UnreadCount: 2, TotalCount: 2 });
            Check((await store.GetFolderAsync(junk.Id)) is { UnreadCount: 1, TotalCount: 1 });

            var folderService = new ImapMailService(store, new Credentials(), NullLogger<ImapMailService>.Instance);
            foreach (var (operation, forbiddenFolder) in new (Func<Task>, MailFolder)[]
                     {
                         (() => folderService.DeleteFolderAsync(foldersAccount, trash), trash),
                         (() => folderService.DeleteFolderAsync(
                             new MailAccount { Id = Guid.NewGuid() }, projects), projects),
                         (() => folderService.EmptyFolderAsync(foldersAccount, projects), projects),
                         (() => folderService.MarkFolderReadAsync(
                             new MailAccount { Id = Guid.NewGuid() }, projects), projects),
                     })
            {
                var rejected = false;
                try
                {
                    await operation();
                }
                catch (InvalidOperationException)
                {
                    rejected = true;
                }
                Check(rejected && forbiddenFolder.Id != 0);
            }

            var service = DispatchProxy.Create<IMailService, FolderProbe>();
            var probe = (FolderProbe)service;
            var confirmations = new List<(string Message, string Title)>();
            var confirmResult = false;
            using var vm = new MainViewModel(store, service, new Credentials(), null!, null!,
                NullLogger<MainViewModel>.Instance,
                confirm: (message, title) =>
                {
                    confirmations.Add((message, title));
                    return Task.FromResult(confirmResult);
                });
            var reload = typeof(MainViewModel).GetMethod("ReloadSidebarAsync",
                BindingFlags.Instance | BindingFlags.NonPublic)!;
            var load = typeof(MainViewModel).GetMethod("LoadMessagesAsync",
                BindingFlags.Instance | BindingFlags.NonPublic)!;

            async Task SelectAsync(MailFolder folder)
            {
                await (Task)reload.Invoke(vm, new object?[] { false, folder.Id, null })!;
                await (Task)load.Invoke(vm, new object?[] { false, null })!;
            }

            await SelectAsync(projects);
            Check(vm.SelectedSidebarItem?.Folder?.Id == projects.Id);
            Check(vm.IsFolderSelected && !vm.IsSpecialFolderSelected && vm.EmptyFolderLabel.Length == 0);
            Check(vm.DeleteFolderCommand.CanExecute(null) && vm.MarkFolderReadCommand.CanExecute(null) &&
                !vm.EmptyFolderCommand.CanExecute(null));
            Check(vm.Messages.Count == 2 && vm.Messages.Any(row => row.IsUnread));

            vm.SelectedSidebarItem = SidebarItem.CreateFolder(foldersAccount, trash);
            Check(!vm.DeleteFolderCommand.CanExecute(null) && vm.EmptyFolderCommand.CanExecute(null) &&
                vm.MarkFolderReadCommand.CanExecute(null) && vm.IsSpecialFolderSelected &&
                vm.EmptyFolderLabel == loc["EmptyTrash"]);
            vm.SelectedSidebarItem = SidebarItem.CreateFolder(foldersAccount, junk);
            Check(vm.EmptyFolderLabel == loc["EmptyJunk"]);
            vm.SelectedSidebarItem = SidebarItem.CreateUnified(0);
            Check(!vm.DeleteFolderCommand.CanExecute(null) && !vm.MarkFolderReadCommand.CanExecute(null) &&
                !vm.EmptyFolderCommand.CanExecute(null) && !vm.IsFolderSelected && !vm.IsSpecialFolderSelected);
            vm.IsSyncing = true;
            Check(!vm.DeleteFolderCommand.CanExecute(null) && !vm.MarkFolderReadCommand.CanExecute(null) &&
                !vm.EmptyFolderCommand.CanExecute(null));
            vm.IsSyncing = false;

            await SelectAsync(projects);
            probe.ThrowOn = nameof(IMailService.MarkFolderReadAsync);
            await vm.MarkFolderReadCommand.ExecuteAsync(null);
            Check(vm.StatusText.StartsWith(loc["ErrorTitle"], StringComparison.Ordinal) &&
                (await store.GetFolderAsync(projects.Id)) is { UnreadCount: 1 } &&
                await store.GetMessageAsync(projectUnread) is { IsRead: false });
            probe.ThrowOn = null;
            await vm.MarkFolderReadCommand.ExecuteAsync(null);
            Check(probe.Calls.Last() is { Method: nameof(IMailService.MarkFolderReadAsync) } markReadCall &&
                markReadCall.Folder.Id == projects.Id);
            Check((await store.GetFolderAsync(projects.Id)) is { UnreadCount: 0, TotalCount: 2 });
            Check(await store.GetMessageAsync(projectUnread) is { IsRead: true, IsFlagged: false });
            Check(await store.GetMessageAsync(projectFlagged) is { IsRead: true, IsFlagged: true });
            Check(await store.GetBodyAsync(projectUnread) is { Text: "Keep cached body" });
            Check(vm.Messages.Count == 2 && vm.Messages.All(row => !row.IsUnread));
            Check(vm.SidebarItems.Single(item => item.Folder?.Id == projects.Id).Unread == 0);
            Check(vm.StatusText == loc.Format("FolderMarkedRead", "Projects"));

            await SelectAsync(trash);
            confirmResult = false;
            await vm.EmptyFolderCommand.ExecuteAsync(null);
            Check(confirmations.Last() == (loc["EmptyTrashConfirm"], loc["EmptyTrash"]) &&
                !probe.Calls.Any(call => call.Method == nameof(IMailService.EmptyFolderAsync)) &&
                await store.GetMessageAsync(trashFirst) is not null);
            confirmResult = true;
            await vm.EmptyFolderCommand.ExecuteAsync(null);
            Check(probe.Calls.Last() is { Method: nameof(IMailService.EmptyFolderAsync) } trashCall &&
                trashCall.Folder.Id == trash.Id);
            Check(await store.GetMessageAsync(trashFirst) is null && await store.GetMessageAsync(trashSecond) is null);
            Check(await store.GetBodyAsync(trashFirst) is null && await store.GetBodyAsync(trashSecond) is null);
            Check((await store.GetFolderAsync(trash.Id)) is { UnreadCount: 0, TotalCount: 0 });
            Check(vm.Messages.Count == 0 && vm.StatusText == loc.Format("FolderEmptied", "Trash"));

            await SelectAsync(junk);
            confirmResult = false;
            await vm.EmptyFolderCommand.ExecuteAsync(null);
            Check(confirmations.Last() == (loc["EmptyJunkConfirm"], loc["EmptyJunk"]));
            confirmResult = true;
            await vm.EmptyFolderCommand.ExecuteAsync(null);
            Check(probe.Calls.Last() is { Method: nameof(IMailService.EmptyFolderAsync) } junkCall &&
                junkCall.Folder.Id == junk.Id &&
                await store.GetMessageAsync(junkMessage) is null &&
                (await store.GetFolderAsync(junk.Id)) is { UnreadCount: 0, TotalCount: 0 } &&
                vm.StatusText == loc.Format("FolderEmptied", "Junk"));

            await SelectAsync(projects);
            confirmResult = false;
            await vm.DeleteFolderCommand.ExecuteAsync(null);
            Check(confirmations.Last() == (loc.Format("DeleteFolderConfirm", "Projects"), loc["DeleteFolder"]) &&
                !probe.Calls.Any(call => call.Method == nameof(IMailService.DeleteFolderAsync)) &&
                await store.GetFolderAsync(projects.Id) is not null);
            probe.ThrowOn = nameof(IMailService.DeleteFolderAsync);
            confirmResult = true;
            await vm.DeleteFolderCommand.ExecuteAsync(null);
            Check(vm.StatusText.StartsWith(loc["ErrorTitle"], StringComparison.Ordinal) &&
                await store.GetFolderAsync(projects.Id) is not null);
            probe.ThrowOn = null;
            await vm.DeleteFolderCommand.ExecuteAsync(null);
            Check(probe.Calls.Last() is { Method: nameof(IMailService.DeleteFolderAsync) } deleteCall &&
                deleteCall.Folder.Id == projects.Id);
            Check(await store.GetFolderAsync(projects.Id) is null &&
                await store.GetMessageAsync(projectUnread) is null &&
                await store.GetMessageAsync(projectFlagged) is null &&
                await store.GetAccountAsync(foldersAccount.Id) is not null);
            Check(vm.SelectedSidebarItem?.IsUnified == true && vm.IsFolderSelected == false);
            Check(vm.SidebarItems.All(item => item.Folder?.Id != projects.Id));
            Check(vm.StatusText == loc["FolderDeleted"]);

            var duplicateJunk = new MailFolder
            {
                AccountId = foldersAccount.Id, FullName = "Spam", DisplayName = "Spam", Role = FolderRole.Junk,
            };
            duplicateJunk.Id = await store.SaveFolderAsync(duplicateJunk);
            await (Task)reload.Invoke(vm, new object?[] { false, duplicateJunk.Id, null })!;
            Check(vm.SelectedSidebarItem?.Folder?.Id == duplicateJunk.Id);
            Check(vm.DeleteFolderCommand.CanExecute(null));
            Check(vm.SidebarItems.Single(item => item.Folder?.Id == duplicateJunk.Id).Title == "Spam");
            confirmResult = true;
            await vm.DeleteFolderCommand.ExecuteAsync(null);
            Check(probe.Calls.Last() is { Method: nameof(IMailService.DeleteFolderAsync) } duplicateJunkCall &&
                duplicateJunkCall.Folder.Id == duplicateJunk.Id);
            Check(await store.GetFolderAsync(duplicateJunk.Id) is null);
            await (Task)reload.Invoke(vm, new object?[] { false, junk.Id, null })!;
            Check(vm.SelectedSidebarItem?.Folder?.Id == junk.Id && !vm.DeleteFolderCommand.CanExecute(null));
        }
        finally
        {
            await store.DeleteAccountAsync(foldersAccount.Id);
        }

        Console.WriteLine("Folder management deletes folders, marks folders read and empties Trash/Junk with confirmation.");
    }
    private static async Task CheckMicrosoftOAuthAsync(SqliteMailStore store, MailAccount legacy)
    {
        await using (var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = AppPaths.DatabasePath,
        }.ToString()))
        {
            await connection.OpenAsync();
            await using var command = connection.CreateCommand();
            command.CommandText = "ALTER TABLE Accounts DROP COLUMN MicrosoftClientId;";
            await command.ExecuteNonQueryAsync();
        }
        await store.InitializeAsync();
        Check(await store.GetAccountAsync(legacy.Id) is { MicrosoftClientId: null } preserved &&
            preserved.EmailAddress == legacy.EmailAddress);
        var account = new MailAccount
        {
            MicrosoftClientId = Guid.NewGuid(), EmailAddress = "fixture@outlook.com", UserName = "fixture@outlook.com",
            ImapHost = "outlook.office365.com", SmtpHost = "smtp-mail.outlook.com", SmtpPort = 587, SmtpUseSsl = false,
        };
        await store.SaveAccountAsync(account);
        var roundTrip = (await store.GetAccountAsync(account.Id))!;
        Check(roundTrip.MicrosoftClientId == account.MicrosoftClientId && MicrosoftMailOAuth.SupportsServers(roundTrip));

        var folder = new MailFolder { AccountId = account.Id, FullName = "INBOX", Role = FolderRole.Inbox };
        folder.Id = await store.SaveFolderAsync(folder);
        var messageId = await store.UpsertMessageAsync(new MessageSummary { AccountId = account.Id, FolderId = folder.Id, Uid = 1 });
        var joined = (await store.GetUnifiedInboxAsync(null)).Single(message => message.Message.Id == messageId);
        Check(joined.Account.MicrosoftClientId == account.MicrosoftClientId && joined.Folder.FullName == "INBOX");

        var mailKit = DispatchProxy.Create<MailKit.IMailService, AuthenticationProbe>();
        var recorder = (AuthenticationProbe)mailKit;
        await MicrosoftMailOAuth.AuthenticateAsync(mailKit, roundTrip, "fixture-token", CancellationToken.None);
        Check(recorder.Method == "XOAUTH2");
        await MicrosoftMailOAuth.AuthenticateAsync(mailKit, legacy, "fixture-password", CancellationToken.None);
        Check(recorder.Method == "password");

        var credentials = new Credentials();
        var editor = new AccountEditorViewModel(store, credentials, DispatchProxy.Create<IMailService, PartialSync>(),
            new MicrosoftMailOAuth(credentials));
        editor.Load(null);
        editor.EmailAddress = "fixture@outlook.com";
        Check(editor.UseMicrosoftOAuth && editor.SmtpHost == "smtp-mail.outlook.com");
        await editor.SaveCommand.ExecuteAsync(null);
        Check(editor.SavedAccount is null && editor.StatusMessage.Contains("application (client) ID", StringComparison.Ordinal));

        roundTrip.SmtpHost = "unrelated.example.test";
        try
        {
            await MicrosoftMailOAuth.AuthenticateAsync(mailKit, roundTrip, "fixture-token", CancellationToken.None);
            Check(false);
        }
        catch (InvalidOperationException ex) when (ex.Message.Contains("requires the Outlook", StringComparison.Ordinal))
        {
            Check(recorder.Method == "password");
        }

        await store.DeleteAccountAsync(account.Id);
        Console.WriteLine("Microsoft OAuth account settings round-trip and XOAUTH2 is restricted to Microsoft mail servers.");
    }
}
