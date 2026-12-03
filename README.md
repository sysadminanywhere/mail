# Mail

Mail is a desktop email client for Windows, macOS, and Linux. It brings multiple IMAP accounts into one inbox so you can read, organize, and send mail from a single window.

![Mail on Windows with the unified inbox and an HTML message open in the reading pane](docs/mail-screenshot.png)

## Why Mail?

- **One inbox for all your accounts.** Read incoming mail together or browse each account's folders separately. The unified inbox groups replies into conversations, including synced sent messages. You can turn grouping off in Settings.
- **Find messages quickly.** Sort by date, sender, or subject. Filter by unread status, flags, or attachments, and search the full text of downloaded messages, including sent replies in unified inbox conversations.
- **Write formatted emails.** Add links, lists, and attachments, save local drafts, and set a formatted signature for each account.
- **Control external images.** Mail blocks remote images by default. Allow them for an individual message or a trusted sender.
- **Keep track of new mail.** See unread counts and get in-app notifications while Mail is running. Use the app in English or Russian with a light or dark theme.

## Install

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

Mail uses encrypted IMAP and SMTP connections and supports passwords and app passwords. Providers that require OAuth-only sign-in are currently unsupported.

## Update Mail

Mail checks for updates at startup. To check manually, go to **Settings → Updates → Check for updates**. When an update is available, choose **Download and install**, follow the installer prompts, and reopen Mail.
