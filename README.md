# Mail

Mail is a desktop email client for Windows, macOS, and Linux. It brings multiple IMAP accounts into one inbox so you can read, organize, and send mail from a single window.

![Mail on Windows with the unified inbox and an HTML message open in the reading pane](docs/mail-screenshot.png)

## Why Mail?

- **One inbox for all your accounts.** Read incoming mail together or browse each account's folders separately. The unified inbox groups replies into conversations, including synced sent messages. You can turn grouping off in Settings.
- **Find messages quickly.** Sort by date, sender, or subject. Filter by unread status, flags, or attachments, and search the full text of downloaded messages, including sent replies in unified inbox conversations. Click the search icon beside a sender or type `from:alex@example.com invoice` to match an exact address and optional text. Refine results with `to:`, `subject:`, `has:attachment`, `is:unread`/`is:read`, `is:flagged`/`is:unflagged`, `after:2026-01-15`, `before:2026-02-01`, `newer:7d`, `older:30d`, `larger:2M`, and `smaller:500K`. Mail builds a local SQLite FTS5 index in the background. Search includes messages awaiting indexing and supports one- and two-character queries.
- **Update messages together.** Click Select and click rows, or use Ctrl-click (Cmd-click on macOS) to toggle individual rows and Shift-click to select a range. Choose All to select every matching row. You can then mark messages read or unread, add or remove flags, move, archive or delete. For a move, choose a destination for each account. Bulk deletion asks for confirmation and moves messages to Trash. If any account lacks a separate Trash folder, the operation stops before moving anything. The counter includes only matching messages in each conversation. Sent replies are included only when they match an active search.
- **Preview attachments.** Use the magnifier beside a PDF, PNG, JPEG, GIF, WebP or BMP to view it inside Mail. Navigate PDF pages, zoom, fit to the window or press Esc to close. Animated images show the first frame. Images over 40 megapixels and password-protected PDFs require an external viewer.
- **Write formatted emails.** Add links, lists, and attachments, save drafts to the selected account’s IMAP Drafts folder, and set a formatted signature for each account.
- **Recover work in progress.** Changes are saved locally every 15 seconds. Choose Save to sync the draft with the account. If sync fails, the local copy remains available. After an interruption, reopen the message from Local drafts. Saving copies attachments into the app's data folder. Discarding changes restores the draft you opened or removes a new autosave.
- **Undo send.** Cancel within five seconds to continue editing before SMTP submission.
- **Undo message actions.** If you archive, move, or delete one or more messages to Trash by mistake, restore them to their original folders within ten seconds using the Undo button in the status bar or Ctrl+Z. Permanent deletion from Trash cannot be undone.
- **Manage local storage.** On startup, Mail removes cached attachment files older than 30 days when no stored message or draft references them.
- **Control external images.** Mail blocks remote images by default. Allow them for an individual message or a trusted sender.
- **Keep track of new mail.** See unread counts and get notifications while Mail is running. On Windows, new mail appears under the name **Mail** with the app icon. Use the app in English or Russian with a light or dark theme.

## Install

See [what changed in Mail 0.5.11](docs/releases/v0.5.11.md).

Download the installer for your platform from [GitHub Releases](https://github.com/sysadminanywhere/mail/releases). The installers include the .NET runtime.

| Platform | File to download | What to do |
| --- | --- | --- |
| Windows x64 | `Mail-<version>-win-x64-setup.exe` | Run the installer, then open **Mail** from the Start menu. HTML messages use the Microsoft Edge WebView2 Runtime. |
| macOS with Apple silicon | `Mail-<version>-osx-arm64.pkg` | Open the package and follow the prompts. Launch **Mail** from **Applications**. |
| macOS with Intel | `Mail-<version>-osx-x64.pkg` | Open the package and follow the prompts. Launch **Mail** from **Applications**. |
| Linux x64 | `Mail-<version>-linux-x64.deb` | On Ubuntu 24.04 or a compatible Debian-based distribution, open the package in your software installer or install it from a terminal. |

On Linux, open a terminal in the download folder and run the following command with the actual name of the downloaded file. Mail uses your desktop's Secret Service, such as GNOME Keyring or KWallet, to store your password.

```bash
sudo apt install "./Mail-<version>-linux-x64.deb"
```

On macOS, Gatekeeper may block the downloaded package because it is unsigned and unnotarized.

## Add your first account

1. Open Mail and go to **Settings → Add account**.
2. Enter your name, email address, and sign-in details. Choose a provider preset or enter your provider's IMAP and SMTP settings. Use an app password if your provider requires one.
3. Select **Test connection**, then **Save** to start syncing.

Mail uses encrypted IMAP and SMTP connections. It supports passwords and app passwords, and offers Microsoft sign-in for Outlook.com and Exchange Online in Microsoft 365.

### Microsoft sign-in

1. [Register a public desktop application in Microsoft Entra](https://learn.microsoft.com/en-us/entra/identity-platform/scenario-desktop-app-registration). For both work and personal accounts, choose **Accounts in any organizational directory and personal Microsoft accounts**. Under **Mobile and desktop applications**, register the system-browser redirect URI `http://localhost`.
2. Add the **delegated** Exchange Online permissions [IMAP.AccessAsUser.All and SMTP.Send](https://learn.microsoft.com/en-us/exchange/client-developer/legacy-protocols/how-to-authenticate-an-imap-pop-smtp-application-by-using-oauth/). Copy the **Application (client) ID**. The registration does not need a client secret.
3. In Mail, select **Outlook.com** for personal mail or **Microsoft 365** for a work or school mailbox. Select **Use Microsoft sign-in (OAuth)**, enter the client ID and the mailbox's Microsoft sign-in username, and choose **Sign in with Microsoft**. Complete the sign-in in your browser, then test the connection and save.
4. The mailbox must allow IMAP access and authenticated SMTP submission. For personal mail, see [Outlook.com mail settings](https://support.microsoft.com/en-us/outlook/pop-imap-and-smtp-settings-for-outlook-com). For work mail, see [Exchange Online SMTP AUTH settings](https://learn.microsoft.com/en-us/exchange/clients-and-mobile-in-exchange-online/authenticated-client-smtp-submission).

Mail stores the Microsoft token cache in the system credential store. If Microsoft requires consent again, open the account editor and repeat sign-in, then save.

### Checking for new mail

Mail checks each account at startup and every 10 minutes by default. In the account editor, you can change the interval or disable startup and periodic checks separately. With IMAP IDLE enabled, a supporting server can announce new Inbox messages while Mail is running. Periodic checks also cover the other folders and servers that do not support IDLE. Mail uses CONDSTORE and QRESYNC when the server supports them to catch up with changes. Deletions announced through IDLE trigger an Inbox update.

## Reading and organizing mail

Right-click a message to change its read status, flag, move, archive or delete it. Drag a message onto another folder in the same account to move it.

Enable **Compact list** in Settings to hide preview lines. Use the reading pane zoom controls in the status bar to adjust the message from 50% to 200%. Click the percentage to restore 100%. Both settings persist between sessions.

| Shortcut | Action |
| --- | --- |
| R / A / F | Reply / reply all / forward the open message |
| S | Flag or unflag the open message |
| V | Mark the open message read or unread |
| E | Archive the open message |
| Ctrl+M | Move the open message |
| Delete | Delete the open message or move selected messages to Trash |
| Ctrl+Z | Undo the last archive, move, or delete |
| J / K | Open the next newer / older message in a conversation |
| Ctrl+N | New message |
| Ctrl+F or / | Focus search |
| F5 | Refresh mail |
| Ctrl+A in the list | Select all matching messages |
| Esc in selection mode | Leave selection mode |
| Ctrl+Plus / Ctrl+Minus / Ctrl+0 | Zoom in / out / reset |
| ? | Show the keyboard shortcut reference |

On macOS use Command in place of Ctrl. Editing fields keep their normal text shortcuts. Press `?` or click the question-mark button in the folder pane to open the full shortcut reference.

## Performance tests

See [Measuring the unified inbox](docs/inbox-benchmark.md) for reproducible local tests with 100,000 and 500,000 messages.

## Update Mail

Mail checks for updates at startup. To check manually, go to **Settings → Updates → Check for updates**. When an update is available, choose **Download and install**, follow the installer prompts, and reopen Mail.
