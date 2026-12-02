# Mail

A Windows email client built with .NET 10, WPF, and WPF UI. It supports multiple accounts and a unified **All Inboxes** view.

![Mail on Windows showing the account sidebar, a sample inbox, and the reading pane](docs/mail-screenshot.png)

## Run in Visual Studio

1. Open **`Mail.sln`** through **File → Open → Project/Solution**.
2. Select **Mail.App** as the startup project and choose the **Debug** configuration.
3. Press **F5** to run with the debugger or **Ctrl+F5** to run without it. The Mail.App launch profile runs the project from the open solution.

You need Visual Studio 2026 with the **.NET desktop development** workload, the .NET 10 SDK, and Microsoft Edge WebView2 Runtime for displaying HTML messages. The repository's `.vsconfig` lists the required Visual Studio components.

To build and run from PowerShell, use these commands.

```powershell
dotnet build Mail.sln
dotnet run --project src/Mail.App
```

## Windows downloads

Every push to `main` builds a portable Windows x64 distribution and a Windows x64 installer. In GitHub, go to **Actions → Windows distribution → latest successful run → Artifacts**. The portable artifact is named `Mail-<version>-win-x64-<commit-sha>`. Build artifacts are retained for 30 days.

Pushing a tag named `v<version>` that matches the application version publishes `Mail-<version>-win-x64-setup.exe` under **Releases**. The installer installs Mail for the current Windows user and adds a Start menu shortcut.

To use the portable build, extract the entire archive and run `Mail.App.exe`. The .NET runtime is included. HTML messages require Microsoft Edge WebView2 Runtime.

The application version appears in **Settings** and is set by the `Version` property in `src/Mail.App/Mail.App.csproj`.

The distribution workflow runs regression checks before packaging and verifies a clean install and an in-place upgrade from 0.1.0 before uploading artifacts. To run the regression checks locally, use `dotnet run --project tests/Mail.SmokeTests -c Release`.

## Solution structure

| Project | Purpose |
| --- | --- |
| `src/Mail.App` | WPF interface, MVVM, English and Russian localization, and themes |
| `src/Mail.Core` | Domain models and interfaces |
| `src/Mail.Infrastructure` | SQLite storage, IMAP, SMTP, and Windows DPAPI |

## Local data

| Data | Location |
| --- | --- |
| Mail database | `%LocalAppData%\MailApp\mail.db` |
| App passwords, encrypted with Windows DPAPI for the current user | `%LocalAppData%\MailApp\secrets.dat` |
| Settings | `%LocalAppData%\MailApp\settings.json` |
| Error log | `%LocalAppData%\MailApp\crash.log` |

## Set up an account

1. Open **Settings** and select **Add account**.
2. Enter your display name, email address, username, and app password. Choose a provider preset or enter the IMAP and SMTP hosts and ports manually. Some providers reject regular account passwords and require an app password.
3. Select **Test connection**, then **Save** to start the first sync.

In **Settings**, you can change the language and theme or edit and remove accounts. The account editor lets you set a plain-text signature for new messages, replies, and forwards. You can edit or remove the signature before sending.

IMAP and SMTP require encrypted connections. Select **Implicit TLS** when the server starts TLS immediately. Clear it to require STARTTLS before authentication.

## Compose and send

- Expand **Cc and Bcc** to add more recipients. Separate multiple addresses with commas or semicolons.
- Use the formatting toolbar for bold, italic, underlined text, and bulleted or numbered lists. Drafts retain formatting. Outgoing email includes HTML and plain-text versions.
- **Save draft** closes the composer and saves the message on this computer. Closing the composer after editing prompts you to save or discard your changes. Open saved messages with **Local drafts** at the bottom of the account sidebar. Attachments are referenced by their original paths, so keep the files in place until you send the message.
- Forwarding includes the message text and regular attachments. Mail downloads missing attachment files over IMAP before opening the composer.
- After SMTP accepts a message, Mail attempts to save an IMAP copy in **Sent**. If the copy fails, the status bar confirms that the message was sent and reports the missing copy.

## Read and organize mail

- The reading pane has **Reply all** and **Move to folder**. Replies respect `Reply-To` and include `In-Reply-To` and `References` when the original message ID is available. You can move messages between folders in the same account.
- **Archive message** and **Move to junk** use the corresponding account folders. **Not junk** returns a message to **Inbox**. Mail reports when it cannot identify the destination folder.
- **Save message as EML** downloads the original from IMAP, including its headers, formatting, and attachments.
- You can open individual attachments, save them one at a time, or save them all to a folder. When saving all attachments, Mail adds a numeric suffix to files with duplicate names.
- HTML messages retain the sender's formatting, including tables and embedded images. Plain-text messages wrap to the width of the reading pane.
- External images are blocked by default. **Show images** loads supported images, including SVGs, responsive image sources, and common CSS backgrounds, in the open message. **Always show from this sender** saves permission for the sender's address. **Block images from this sender** revokes that permission.
- The buttons beside **Accounts** create a top-level folder or rename the selected regular folder on the IMAP server. Click an account header to collapse or expand its folders. Mail remembers that state.
- Filter the message list by unread, flagged, or attachment status. Search and filters can be used together. Case-insensitive search matches subjects, senders, and previews of locally synced messages. It also searches the full text of messages whose bodies have already been downloaded, including HTML-only messages.

## Sync and notifications

Mail syncs the full message history for all available folders and removes deleted server folders from the local cache after a successful folder listing. For previously configured accounts, older messages that were skipped by earlier versions appear after the next sync. The list shows all matching messages. Message bodies and attachments are downloaded on demand.

While Mail is running, Windows can show notifications for new unread messages in the inbox. The taskbar badge shows the total number of unread inbox messages across enabled accounts.

## Current limitations

OAuth, conversation threading, IMAP draft sync, and POP3 are currently unavailable.
