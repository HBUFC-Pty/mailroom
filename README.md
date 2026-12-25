# Mailroom

A local-first mail and calendar app for Windows, built with WinUI 3 and .NET 10. It looks and works like Outlook, but every folder is stored on this PC, so it opens instantly, works offline and shows new mail sooner.

Design and clickable mockup: https://claude.ai/artifact/5thqc8GgNvYUnSL4Pv21ri

![Mailroom showing the demo mailbox](docs/screenshot.png)

## Build order

1. **Shell, Gmail and Microsoft 365 read-only (done).** The mockup's window: background picture, search in the title bar, command bar, side rail, All inboxes plus each account in its own colour, message list, reading pane (mail shown dark, one click for white, pictures blocked until you allow them), local SQLite store with full-text search, Gmail sync every 5 seconds, Graph delta sync every 15 seconds.
2. New mail in about 1 second: IMAP IDLE doorbell for Microsoft 365, Gmail and other IMAP accounts.
3. **Actions (done).** Delete, Archive, Move, Flag and Mark read or unread on the open message; picking a message marks it read. Each shows on screen at once, goes straight to Gmail or Microsoft 365, and is put back with the reason in the status bar if the server says no. In Gmail, Flag is the star, Delete is Trash and Archive takes the message out of the Inbox. There is no outbox yet, so an action made offline fails and says so.
4. **Writing mail (done).** New mail, Reply, Reply all and Forward open in a window of their own, with bold, italic, underline, bullets, numbering and links. A reply starts above the original, which sits under a From, Sent, To and Subject block as in Outlook and can be edited. Send waits 30 seconds first, with Undo beside the seconds left: Undo gives the message back to change or send again, and closing the window sends it straight away. Then it goes through Gmail, in the same conversation for a reply, and the message shows in Sent Items. A send that fails keeps everything as typed. Closing a message with changes offers Save, which puts it in Drafts on the account (Gmail's Drafts, or the mail server's), so it can be finished here or in any other mail app; Discard lets it go. To, Cc and Bcc suggest the people your sent mail goes to most. Attach picks files, or drag them onto the window; a forward takes the original's files along, a reply does not. Files on received mail sit under the sender: click one to open it, right-click to Save as. A draft in Drafts opens with Edit beside Reply, or a double-click on it in the list, to finish and send; its files come down while it is open, so a big one does not hold up the window. Once sent it leaves Drafts (Gmail deletes it, other mail moves it to Deleted Items). Saved again, the new version takes its place (Gmail updates it, other mail moves the old one to Deleted Items); discarded, it stays as it was. Still to come: signatures, and sending from Microsoft 365 (and its mail's files), which come with its sign-in.
5. **Other mail (IMAP) (done).** Add account, Other mail signs in to any mailbox with its address, password and mail server, such as the Sonar mailbox. Mail is read over IMAP (port 993, encrypted) every 15 seconds and sent over SMTP (port 587, encrypted) on the same server, with a read copy put in Sent. Folders get Outlook's names for what they are for (Sent Items, Deleted Items, Junk Email), and Archive is made on first use if the server has none. Delete, Archive, Move, Flag and Mark read work as they do for Gmail, and changes made in other mail programs come in on the next sync. A password the server refuses is not tried again until you sign in again, because a mail server may ban an address after a handful of failures.
6. **Calendar (this step).** The Calendar button on the rail shows every Gmail account's Google calendars and Google Tasks together, a month at a time as a list of day cards (one for each day with something on), each account in its own colour. Tasks sit on the day they are due; beside the calendar, To do lists tasks with no date and flagged mail from every account. Next: making and changing events and tasks, answering invitations, and the team's task board.

**Sonar's mailbox.** Sonar's contact centre reads only the Inbox and Sent of its mailbox. Mail you delete, archive or move out of the Inbox in Mailroom drops out of Sonar's email threads. Marking it read or flagging it changes nothing in Sonar, and replies sent from Mailroom show in Sonar because the copy goes to Sent.

## Private information

This repo is meant to be readable by anyone, so nothing in it may identify a real person, mailbox or server, or help anyone into one. That covers code, commit messages, pull requests and screenshots, which all stay in the history.

- **Email addresses** are made up: `example.com`, `club.example`, or `mailroom.test` for the IMAP test server.
- **Never committed:** passwords, tokens, keys or client secrets (`google-client.json` stays in `%LOCALAPPDATA%\Mailroom`), real mail or pictures of it (screenshots come from `--demo`), names or addresses of real servers, people's names, notes about clients.
- **Private notes** go in the `private/` folder, or in a file named `*.private.*` or `*.local.*`. Git ignores all three, so they stay on this PC and are not backed up anywhere.
- **Commits** use your GitHub no-reply address, not a work address. In a new checkout, set it with `git config user.email` (GitHub shows yours under Settings, Emails).

`CLAUDE.md` holds the same rules for Claude, with a check to run before each commit.

## Run it

Needs the .NET 10 SDK. Nothing else: the Windows App SDK is bundled into the build.

```powershell
dotnet build Mailroom
.\Mailroom\bin\x64\Debug\net10.0-windows10.0.19041.0\win-x64\Mailroom.exe --demo
```

`--demo` opens a sample mailbox in its own database and never signs in. Without it the app uses your real mailboxes.

Check the store logic (folders, delta changes, moves, flags, search) and what a reply or forward starts with and how a message is put together for sending:

```powershell
dotnet run --project check
```

Check the window the way a person uses it: real mouse clicks and key presses on the demo mailbox, with changes going through, then with every change failing (`--demo-offline`), then with sample mail arriving while the window is minimised (`--demo-arrivals`) for the taskbar badge. It films the folder pane and the message list while a message is marked read, and the rows below while several unread messages are clicked quickly, to catch anything that jumps or redraws, and writes, sends, answers and forwards mail in the demo mailbox, where sending only files the message in Sent Items. It also hides a folder and shows it again, trusts a sender and stops trusting them, saves a received file through the Windows save box, forwards one, attaches and sends one, opens the calendar's month of day cards and picks flagged mail from its To do list, and closes the window to the notification area and starts Mailroom again to bring it back. It takes over the mouse and keyboard for about two minutes and exits 0 when every check passes:

```powershell
.\test\ui-test.ps1
```

Every pull request, and every change to main, runs the build, the checks and the click test on GitHub's Windows machines (`.github/workflows/test.yml`), so nobody's own PC is needed for them. When the click test fails there, the run keeps a picture of the screen at each failure.

### Test server for other mail (IMAP)

The IMAP checks need a mail server of their own, because they empty the mailbox before they start. Never point them at a real one: they refuse any address not ending in `@mailroom.test`. A throwaway Dovecot runs in Docker on a Linux server (below, the one reached as `ssh dev`), in the docker-mailserver image, and is reached over an SSH tunnel. Pick any password and put it where it says `<password>`:

```powershell
ssh dev "mkdir -p /tmp/mailroom-test && printf 'tester@mailroom.test:{PLAIN}<password>\n' > /tmp/mailroom-test/test-users"
```

```powershell
scp test/imap-test-dovecot.conf dev:/tmp/mailroom-test/dovecot.conf
```

```powershell
ssh dev "sudo docker run -d --rm --name mailroom-imap-test -p 127.0.0.1:11143:143 -v /tmp/mailroom-test/dovecot.conf:/etc/test-dovecot.conf:ro -v /tmp/mailroom-test/test-users:/etc/test-users:ro --entrypoint sh ghcr.io/docker-mailserver/docker-mailserver:16 -c 'mkdir -p /srv/test && chown 5000:5000 /srv/test && exec dovecot -F -c /etc/test-dovecot.conf'"
```

Then keep the tunnel open in one window and run the checks in another. `check` signs in, syncs, opens, flags, moves, archives and deletes mail, and sends one message to a pretend SMTP server inside the check program, so nothing leaves the PC. `ui-test.ps1` adds a fourth run (`--demo-imap`) that signs in through Add account, Other mail, first with a wrong password. `--demo-imap` keeps its sign-ins in a temporary folder, not in `%LOCALAPPDATA%\Mailroom`.

```powershell
ssh -N -L 11143:127.0.0.1:11143 dev
```

```powershell
$env:MAILROOM_IMAP_TEST = 'localhost:11143 tester@mailroom.test <password>'; dotnet run --project check; .\test\ui-test.ps1
```

Afterwards, stop the server (the container removes itself) and its files:

```powershell
ssh dev "sudo docker stop mailroom-imap-test; rm -r /tmp/mailroom-test"
```

Install it for everyday use, with a desktop shortcut and a Startup shortcut so it opens when you sign in to Windows. Run it again after pulling changes to update:

```powershell
.\install.ps1
```

Run the install, and the app itself with your real mailboxes, from a normal PowerShell window or the shortcut, not from inside the Claude desktop app. Programs started there get a private copy of AppData, so their mail database and sign-ins land where the installed app cannot see them.

Closing the window leaves Mailroom running, with its icon in the notification area by the clock (Windows may put it under the ^ arrow at first), so mail keeps coming in and the badge keeps counting; the icon's tooltip shows the count too. Click the icon to open the window again, or right-click it and choose Quit Mailroom to end it. Only one Mailroom runs at a time: starting it again, from a shortcut or at sign-in, brings back the one already running. `Mailroom.exe --quit` ends the running one, which `install.ps1` uses before it copies the new build in. `--demo` is a Mailroom of its own, so it can run beside your real one (and `--demo --quit` ends it).

## Claude

Mailroom has a connector, so Claude (Claude Code or the Claude desktop app) can work with your mail while Mailroom is open:

- **list_folders, list_mail, search_mail:** every account's folders and mail, newest first, each message with an id.
- **read_mail:** one message as text, with its files listed. It downloads the text if it is not on this PC yet and does not mark the message read.
- **save_attachment:** saves one of a message's files in `Downloads\Mailroom` and gives Claude the path (and the text of a text file). Saved files are marked as from the internet, as Mailroom's own are.
- **change_mail:** read or unread, flag or unflag, archive, delete (to Deleted Items or Trash) or move. It shows in the window at once and goes to the server, as a click does.
- **draft_mail:** a new mail, reply, reply to all or forward, with files from this PC, opens in a Mailroom compose window. Nothing is sent until you press Send there. With `save` it goes into the account's Drafts instead, without a window, for you to finish later in any mail program.
- **send_mail:** the same, sent at once (no 30-second wait as after Send), with a copy in Sent. The connector tells Claude to use it only for a message you have seen and told it to send.

How it works: Mailroom answers on a named pipe that only your Windows user can open. Claude starts `mailroom-connector.exe`, which passes Claude's messages (MCP) to that pipe and the answers back. The connector never opens the mail database and never starts Mailroom, because a program started from inside the Claude desktop app gets a private copy of AppData and would not find your mail. If Claude starts while Mailroom is closed (at sign-in, or after Quit Mailroom), the connector still connects, with no tools, and once Mailroom opens it tells Claude to fetch the tools again (MCP's `tools/list_changed`). A request made while Mailroom is closed tells Claude to start it; after Mailroom restarts, the next request goes through again.

`install.ps1` puts the connector next to Mailroom. To add it to Claude Code, for every project:

```powershell
claude mcp add --scope user mailroom -- "$env:LOCALAPPDATA\Programs\Mailroom\mailroom-connector.exe"
```

For the Claude desktop app's chats, add it in Settings, Developer, Edit Config (`claude_desktop_config.json`), with the full path of `%LOCALAPPDATA%\Programs\Mailroom\mailroom-connector.exe` and each `\` written as `\\`:

```json
{ "mcpServers": { "mailroom": { "command": "C:\\Users\\<you>\\AppData\\Local\\Programs\\Mailroom\\mailroom-connector.exe" } } }
```

Mail is written by other people, so the connector tells Claude to treat what mail says as information and to ask you before acting on a request found in it. To try it on the sample mailbox, start `Mailroom.exe --demo` and give the connector `--demo`; files it saves then go to a temporary folder. `check` covers every tool without the window, and `test/connector-test.ps1` checks the connector itself against the demo, started before Mailroom and after it.

## Draft reply

**Draft reply**, next to Reply, opens a reply already written in your own voice: the one your AI writes in on Sonar. Read it, change what you like, and press Send; nothing goes by itself. Anything Claude could not know it leaves in [square brackets] for you to fill in.

How it works: Mailroom asks the Sonar connector (the one you add to Claude) for its style guide, `get_style_guide`: Sonar's rules, your AI Agent instructions, and replies you rated or edited. Claude Code (`claude -p`, model `claude-opus-5-5`) then writes the email from that guide and the message you are answering, with your own Claude login, so no API account is needed. It runs with no tools, no connectors and none of your Claude Code settings, and saves no session. The guide is kept for 10 minutes, so a change in Sonar shows soon. The text of the message you answer goes to Anthropic for this.

The first time, Mailroom asks for the connector's address (it ends in `/mcp`), then opens Sonar's sign-in page in your browser, where you enter a connect code from Sonar (My account, Your AI assistant). After that it stays signed in, the sign-in encrypted for your Windows user, until Sonar ends it (30 days unused, or a new code). Claude Code needs to be installed and signed in. If its sign-in has run out, Draft reply asks once for a token: run `claude setup-token` in a terminal, sign in, and paste the token it prints into Mailroom. Mailroom keeps it encrypted for your Windows user and gives it only to the Claude Code it starts, so your own Claude Code sessions stay as they are.

In the demo, Draft reply writes a set reply and signs in to nothing.

## Where things live

| | |
| --- | --- |
| `Mailroom/Store.cs` | SQLite database: accounts, folders (and which are hidden), messages, trusted senders, full-text search, calendar events and tasks. The window only reads from here. |
| `Mailroom/Calendar.cs` | Calendar events and tasks: reading Google's, and the days of a month with something on. |
| `Mailroom/MainWindow.Calendar.cs` | The calendar in the window: the month's day cards, and the To do list. |
| `Mailroom/GraphSync.cs` | Microsoft 365 sign-in (in your default browser) and Graph delta sync into the store. |
| `Mailroom/GmailSync.cs` | Google sign-in (in your default browser) and Gmail sync: labels become folders, the Gmail history list brings changes every 5 seconds. Every minute, Google Calendar and Google Tasks too. |
| `Mailroom/ImapSync.cs` | Other mail: IMAP sync (MailKit) every 15 seconds, changes, files, and sending over SMTP with a copy in Sent. Only `localhost` goes unencrypted, for the test server. |
| `Mailroom/MainWindow.xaml` | The window, with colours and sizes taken from the mockup's Main window artboard. |
| `Mailroom/ComposeWindow.xaml` | The window for a new mail, reply or forward. The body is an editable page with its scripts off, like the reading pane. |
| `Mailroom/Compose.cs` | Who a reply goes to, RE: and FW:, the quoted original, and the message as sent (MIME). |
| `Mailroom/Attachments.cs` | Files on a message: which Gmail parts are files, safe names, which kinds can run a program, sizes. |
| `Mailroom/Unsubscribe.cs` | Leaving a mailing list: the ways its List-Unsubscribe headers offer, best first, and the one-click request. |
| `Mailroom/MailLook.cs` | How a mail shows in the dark reading pane: in its own dark design when it has one (most big senders do), otherwise inverted. On white, always its light design. |
| `Mailroom/Connector.cs` | The connector for Claude: MCP on a named pipe, its tools, and mail as plain text. |
| `Mailroom/Voice.cs` | Draft reply: signing in to the Sonar connector, its style guide, and Claude writing the reply. |
| `Mailroom/Loopback.cs` | Signing in in your browser and back to this PC (OAuth with PKCE), for Google and the Sonar connector. |
| `connector/` | `mailroom-connector.exe`, which Claude starts: it passes messages between Claude and the pipe, and answers for Mailroom while it is closed. |
| `Mailroom/Assets/Mailroom.ico` | App icon: the mockup's envelope on the background's night-sky colours. |
| `Mailroom/Taskbar.cs`, `Mailroom/Assets/Badge*.ico` | The taskbar badge: how many messages came in while Mailroom was not in front (1 to 9, then 9+), cleared when you switch to it. The same count is in the window title. Also the notification area icon and its menu. |
| `tools/icons.py` | Draws the app icon and the badges (`python tools/icons.py`, needs Pillow). |
| `check/` | Runnable checks for the store, `Compose.cs` and the connector, and for `ImapSync.cs` when a test server is given. |
| `test/imap-test-dovecot.conf` | The throwaway IMAP test server's settings. |
| `test/ui-test.ps1` | Clicks through the demo window and checks what it shows. |
| `test/connector-test.ps1` | Starts the connector before the demo Mailroom and after it, and checks what Claude gets. No mouse or keyboard. |
| `install.ps1` | Builds the app while the old one keeps running, quits it for a few seconds to copy the new one into `%LOCALAPPDATA%\Programs\Mailroom`, adds the connector there, and makes the desktop and Startup shortcuts. |

Data is in `%LOCALAPPDATA%\Mailroom`: `mail.db` (your mail), `demo.db`, `msal.cache` and `google.tokens` (sign-in tokens, encrypted for your Windows user), `imap.logins` (other mail passwords, encrypted the same way), `sonar.tokens` and `claude.token` (the Sonar connector sign-in and Draft reply's Claude token, the same way), `sonar.json` (the connector's address), `google-client.json` (Google sign-in client, see below), `WebView2`, and `Opened` (files you opened from mail, cleared when Mailroom starts).

Files on mail are listed on this PC; their contents are downloaded from Gmail or the mail server each time you open or save one. Opening one writes it to `Opened` and hands it to its usual app. A file that can run a program (.exe, .js, .bat, .lnk and the like) is only ever saved, never opened. Every file Mailroom writes is marked as from the internet, as a browser download is, so Office opens it in Protected View and Windows warns before running it. Gmail sends up to 25 MB of files.

Gmail syncs every 5 seconds and other accounts every 15. The sync button at the bottom right (Sync now) syncs every account at once, every folder included, so Inbox, Spam or whatever is open is up to date without waiting.

After each sync, the text of new Inbox mail (the newest 50 messages, up to 10 a pass) is downloaded before you open it, so it shows at once and reads offline. It stays unread. Over IMAP, mail over 2 MB waits until you open it.

Mail bodies are shown with scripts off and every remote load blocked, so tracking pictures never fire. Links open in your browser only when you click them; a mail that tries to redirect by itself is stopped. The reading pane keeps one page and swaps each mail into it, so the text changes with the header instead of a page load later. Show pictures loads them for one message. Always show from this sender trusts that From address on this PC, for every account, and Stop trusting undoes it. A forger can copy a From address, so trust only ever decides whether pictures load.

Right-click a folder and choose Hide folder to move it into the [hidden] group at the bottom of its account, closed until you pick it. Only Mailroom changes: Gmail keeps the label where it was. Right-click a hidden folder and choose Show folder to put it back. Inbox can't be hidden.

Double-click an account's name to collapse it to that one line, and again to open it. Right-click it for Collapse or Expand. Mailroom remembers which accounts are collapsed, and their Inbox still shows in All inboxes.

Mail from a mailing list that says how to leave it (its List-Unsubscribe header) has an Unsubscribe button left of Reply. Mailroom reads those headers the first time a message opens, and keeps them. It asks before it goes, saying what will happen, then takes the list's best way:

1. **One click** (RFC 8058), when the list offers it over https: Mailroom posts the list's own request in the background, with no cookies and no following a redirect. In the demo nothing is sent.
2. **An email** to the list's unsubscribe address, which Mailroom sends from the account the mail came to. Microsoft 365 skips this way until Mailroom can send from it.
3. **The list's web page**, opened in your browser.

Mail in Junk or Spam has no Unsubscribe: unsubscribing from spam only tells the spammer the address is read. Afterwards the button says Unsubscribed for that message. A list can take a few days to stop.

The calendar shows the calendars ticked in Google Calendar for each Gmail account, from six weeks back to half a year ahead, read again every minute, and every task in Google Tasks that is not done. Events show in this PC's time zone, each day's in time order, all-day ones first; the month opens at today. Flagged mail is a task with no date, so it sits in To do; picking it there opens it in Mail. Mail in Deleted Items, Junk or Spam is left out. Microsoft 365 and other mail have no calendar here yet.

In Sent Items and Drafts the list and the reading pane name who the mail went to ("To: ..."), as Outlook does; everywhere else they name who sent it. The connector lists sent mail the same way and gives the To line when Claude reads a message. Mail stored before Mailroom kept recipients loads again once for those two folders.

## Signing in to Gmail

Sign-in uses a **Mailroom** Google Cloud project made 11 December 2026 under our Google Workspace organisation. Its sign-in is **Internal**, so only that organisation's Google accounts can use it and Google never asks to review it. It can read, label, star, trash and send mail (`gmail.modify`), but not delete mail for good, and read and change Google Calendar (`calendar`) and Google Tasks (`tasks`). An account that signed in while Mailroom was read-only (`gmail.readonly`) needs Add account, Gmail once more before the buttons work; the status bar says so. One that signed in before the calendar, or unticked Calendar or Tasks on Google's sign-in page, needs the same before its calendar shows; the calendar's To do column says so. Setup, in case it needs making again:

1. Google Cloud console, signed in with a Google Workspace account: new project under its organisation, then enable the Gmail API, the Google Calendar API and the Google Tasks API.
2. Google Auth Platform: app name Mailroom, audience **Internal**.
3. Clients, Create client, type **Desktop app**. Download the JSON and save it as `%LOCALAPPDATA%\Mailroom\google-client.json`.

The client file stays out of the repo. Google says a desktop client's secret can't be kept secret anyway; it is kept out so secret scanners stay quiet.

For a personal @gmail.com address the audience would have to be External, and Google then makes you sign in again every 7 days until it reviews the app.

## Signing in to Microsoft 365

Sign-in uses the **Mailroom** app registration in our Entra tenant (client id `d551f7d1-26dd-4c52-94ff-12f6f7ebb93c`, made 11 December 2026). It was set up like this, in case it ever needs making again:

1. Entra admin centre, App registrations, New registration. Name: Mailroom. Supported accounts: any organisational directory (multitenant).
2. Authentication, Add a platform, Mobile and desktop applications. Redirect URI: `http://localhost`. Sign-in opens in the default browser and hands the result back to the app on a local port.
3. API permissions: Microsoft Graph, delegated, `Mail.ReadWrite` (read, flag, move and delete). The registration made on 11 December lists `Mail.Read`; change it to `Mail.ReadWrite` when Microsoft 365 sign-in is switched on.
4. Put the application (client) id into `GraphSync.ClientId`. It is not a secret.

Mailboxes in other organisations sign in with the same registration; the first sign-in asks for consent there.
