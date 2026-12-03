# Mail

Mail is a desktop email client for Windows, macOS, and Linux, built with .NET 10 and Avalonia. Use one inbox for multiple IMAP accounts, compose and send through SMTP, and search mail cached on your computer.

![Mail on Windows showing the unified inbox, sort and filter controls, and an HTML message in the reading pane](docs/mail-screenshot.png)

## Install

Download the installer for your platform from [GitHub Releases](https://github.com/sysadminanywhere/mail/releases). Portable builds are available under **Actions → Desktop distribution → Artifacts**.

| Platform | Installer | Installation |
| --- | --- | --- |
| Windows x64 | `Mail-<version>-win-x64-setup.exe` | Run the installer for the current Windows user. HTML mail uses the Microsoft Edge WebView2 Runtime. |
| macOS Apple Silicon | `Mail-<version>-osx-arm64.pkg` | Open the package to install Mail in `/Applications`. |
| macOS Intel | `Mail-<version>-osx-x64.pkg` | Open the package to install Mail in `/Applications`. |
| Linux x64 | `Mail-<version>-linux-x64.deb` | On Ubuntu 24.04 or a compatible Debian-based system, run `sudo apt install ./Mail-<version>-linux-x64.deb`. |

The installers include the .NET runtime. The Linux package declares the desktop, HTML rendering, and password-tool dependencies. The Linux session needs a running Secret Service provider, such as GNOME Keyring or KWallet. The macOS application has an ad hoc signature and the installer is unsigned and unnotarized. Gatekeeper may block opening a downloaded package.

## Update Mail

Mail checks GitHub Releases at startup and shows an in-app notification when a newer compatible installer is available. You can also use **Settings → Updates → Check for updates**. Select **Download and install** to download the installer and verify the SHA-256 checksum published by GitHub before opening it. Follow the installer prompts and restart Mail after installation. On Linux, if your desktop has no package installer associated with Debian packages, open the installer folder and install the downloaded package with `sudo apt install /absolute/path/to/package.deb`.

Automatic `main` builds update in build-number order. A manually tagged release takes precedence over `main` builds with the same application version. A higher application version takes precedence over either kind of build.

## Run in Visual Studio

1. Open **`Mail.sln`** through **File → Open → Project/Solution**.
2. Select **Mail.App** as the startup project and choose the **Debug** configuration.
3. Press **F5** to run with the debugger or **Ctrl+F5** to run without it. The Mail.App launch profile runs the project from the open solution.

You need Visual Studio 2026 with the **.NET desktop development** workload and the .NET 10 SDK. The repository's `.vsconfig` lists the required Visual Studio components.

To build and run from PowerShell, use these commands.

```powershell
dotnet build Mail.sln
dotnet run --project src/Mail.App
```

## Builds and releases

Every push to `main` builds and checks the four installers. Once all packaging jobs pass, GitHub Actions publishes them together under a tag such as `v0.2.0-main.42`. That tag points to the exact commit built by the workflow. Rerunning the same workflow keeps the tag and uploads any missing installers. A manually pushed tag matching `v<version>` also publishes a release.

The application version appears in **Settings** and comes from the `Version` property in [Mail.App.csproj](src/Mail.App/Mail.App.csproj). The Windows job also checks a clean install and an in-place upgrade from 0.1.0.

Run the regression checks locally with `dotnet run --project tests/Mail.SmokeTests -c Release`.

## Solution structure

| Project | Purpose |
| --- | --- |
| `src/Mail.App` | Avalonia interface, MVVM, English and Russian localization, and themes |
| `src/Mail.Core` | Domain models and interfaces |
| `src/Mail.Infrastructure` | SQLite storage, IMAP, SMTP, and platform credential storage |

## Local data

| Platform | Profile directory | Password storage |
| --- | --- | --- |
| Windows | `%LocalAppData%\MailApp` | DPAPI-protected `secrets.dat` in the profile |
| macOS | `~/Library/Application Support/MailApp` | Keychain |
| Linux | `$XDG_DATA_HOME/MailApp` or `~/.local/share/MailApp` | Secret Service |

The profile contains `mail.db`, `settings.json`, cached attachments and any crash log. Set `MAILAPP_DATA_DIRECTORY` to use a separate profile directory. Existing Windows profiles continue to use their original location.

## Set up an account

1. Open **Settings** and select **Add account**.
2. Enter your display name, email address, username, and app password. Choose a provider preset or enter the IMAP and SMTP hosts and ports manually. Some providers reject regular account passwords and require an app password.
3. Select **Test connection**, then **Save** to start the first sync.

In **Settings**, you can change the language and theme or edit and remove accounts. Select **Edit signature** in the account editor to format the signature, add links, or preview it. Mail inserts the account's signature in new messages, replies, and forwards. You can edit or remove it before sending.

IMAP and SMTP require encrypted connections. Select **Implicit TLS** when the server starts TLS immediately. Clear it to require STARTTLS before authentication.

## Compose and send

- **Cc** and **Bcc** open separate recipient fields. Separate multiple addresses with commas or semicolons.
- The formatting toolbar supports font size, bold, italics, underlining, strikethrough, paragraph alignment, and bulleted or numbered lists. Place the caret inside a link and use the link button to edit it. Use `Ctrl+B`, `Ctrl+I`, `Ctrl+U`, and `Ctrl+K` for text styles and links (`⌘` on macOS). Attach files with the picker or drop them into the composer. Outgoing mail includes HTML and plain-text versions.
- **Save draft** (`Ctrl+S`) closes the composer and saves the message, including formatting, on this computer. **Send** (`Ctrl+Enter`) sends the message. Closing the composer after editing prompts you to save or discard your changes. Open saved messages with **Local drafts** at the bottom of the account sidebar. Attachments are referenced by their original paths, so keep the files in place until you send the message.
- Forwarding includes the message text and regular attachments. Mail downloads missing attachment files over IMAP before opening the composer.
- After SMTP accepts a message, Mail attempts to save an IMAP copy in **Sent**. If the copy fails, the status bar confirms that the message was sent and reports the missing copy.

## Read and organize mail

- The reading pane has **Reply all** and **Move to folder**. Replies respect `Reply-To` and include `In-Reply-To` and `References` when the original message ID is available. You can move messages between folders in the same account.
- **Archive message** and **Move to junk** use the corresponding account folders. **Not junk** returns a message to **Inbox**. Mail reports when it cannot identify the destination folder.
- **Save message as EML** downloads the original from IMAP, including its headers, formatting, and attachments.
- You can open individual attachments, save them one at a time, or save them all to a folder. When saving all attachments, Mail adds a numeric suffix to files with duplicate names.
- HTML messages retain the sender's formatting, including tables and embedded images. Plain-text messages wrap to the width of the reading pane.
- External images are blocked by default. **Show images** loads supported images, including SVGs, responsive image sources, and common CSS backgrounds, in the open message. **Always show from this sender** saves permission for the sender's address. **Block images from this sender** revokes that permission.
- Use the folder-plus button beside **Accounts** to create a top-level IMAP folder. The pencil renames a selected regular folder. Both actions are unavailable during sync. Click an account header to collapse or expand its folders. Mail remembers that state.
- Sort by date, sender, or subject in either direction. Mail remembers the sort order and keeps the open message on screen when you change it. Combine sorting with the unread, flagged, and attachment filters or with search. Search covers subjects, senders, and previews, plus the full text of downloaded messages.

## Sync and notifications

Mail syncs the full message history for all available folders and removes deleted server folders from the local cache after a successful folder listing. For previously configured accounts, older messages that were skipped by earlier versions appear after the next sync. The list shows all matching messages. Message bodies and attachments are downloaded on demand.

While Mail is running, it shows in-app notifications for new unread inbox messages. The window title shows the total unread inbox count across enabled accounts.

## Current limitations

OAuth, conversation threading, IMAP draft sync, and POP3 are currently unavailable.
