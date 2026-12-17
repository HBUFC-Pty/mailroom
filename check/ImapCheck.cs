using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using MailKit;
using MailKit.Net.Imap;
using MailKit.Security;
using Mailroom;
using Microsoft.Identity.Client.Extensions.Msal;
using MimeKit;
using MimeKit.Utils;

// ImapSync against a real IMAP server and a pretend SMTP server on this PC, which takes one message and keeps what it was sent.
// MAILROOM_IMAP_TEST = "<host:port> <user> <password>" of a throwaway server on this PC (README: Test server); it is emptied first.
static class ImapCheck
{
    public static async Task RunAsync(string spec, Action<bool, string> Ok)
    {
        var (server, user, password) = (spec.Split(' ')[0], spec.Split(' ')[1], spec.Split(' ')[2]);
        if (!user.EndsWith("@mailroom.test")) throw new Exception("MAILROOM_IMAP_TEST must name a test mailbox (...@mailroom.test): these checks empty it first.");
        var dir = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), $"mailroom-imap-{Guid.NewGuid():N}")).FullName;
        var s = new Store(Path.Combine(dir, "mail.db"));
        var imap = new ImapSync(s, dir);
        var smtp = new TcpListener(IPAddress.Loopback, 0);
        smtp.Start();
        var sent = Smtp(smtp);

        // Another mail program on the same mailbox: it sets mail up and checks what Mailroom did there.
        using var other = new ImapClient();
        await other.ConnectAsync(server.Split(':')[0], int.Parse(server.Split(':')[1]), SecureSocketOptions.None);
        await other.AuthenticateAsync(user, password);
        var root = other.GetFolder(other.PersonalNamespaces[0]);
        async Task<IList<IMailFolder>> All() => await other.GetFoldersAsync(other.PersonalNamespaces[0]);
        foreach (var f in (await All()).Where(f => !f.Attributes.HasFlag(FolderAttributes.NoSelect)))
        {
            await f.OpenAsync(FolderAccess.ReadWrite);
            if (f.Count > 0) { await f.StoreAsync(UniqueIdRange.All, new StoreFlagsRequest(StoreAction.Add, MessageFlags.Deleted) { Silent = true }); await f.ExpungeAsync(); }
            await f.CloseAsync();
        }
        foreach (var f in (await All()).Where(f => f.FullName != "INBOX" && !f.Attributes.HasFlag(FolderAttributes.Sent) && !f.Attributes.HasFlag(FolderAttributes.Trash)
            && !f.Attributes.HasFlag(FolderAttributes.Drafts) && !f.Attributes.HasFlag(FolderAttributes.Junk)).OrderByDescending(f => f.FullName.Length))
            await f.DeleteAsync();

        byte[] pdf = [37, 80, 68, 70, 45, 49, 46, 52, 0, 255, 10];
        var now = DateTimeOffset.UtcNow;
        MimeMessage Mail(string from, string subject, string text, string? html = null, bool withFiles = false)
        {
            var b = new BodyBuilder { TextBody = text, HtmlBody = html };
            if (withFiles)
            {
                b.LinkedResources.Add("logo.png", new byte[] { 137, 80, 78, 71 }).ContentId = "logo@club";
                b.Attachments.Add("Quote.pdf", pdf, new ContentType("application", "pdf"));
            }
            var m = new MimeMessage { Subject = subject, Body = b.ToMessageBody(), MessageId = MimeUtils.GenerateMessageId("club.example") };
            m.From.Add(MailboxAddress.Parse(from));
            m.To.Add(MailboxAddress.Parse(user));
            return m;
        }
        await other.Inbox.AppendAsync(Mail("Coach Sam <sam@club.example>", "Training moved", "See you at 9 on pitch 2."), MessageFlags.None, now.AddHours(-3));
        await other.Inbox.AppendAsync(Mail("Kit Supplier <kit@club.example>", "Quote for 40 tops", "Quote attached.",
            "<p>Quote attached.</p><img src=\"cid:logo@club\">", true), MessageFlags.Flagged, now.AddHours(-2));
        await other.Inbox.AppendAsync(Mail("Ünïcode Sender <u@club.example>", "Ümlaut subject", "Grüße"), MessageFlags.Seen, now.AddHours(-1));
        var club = await root.CreateAsync("Club", true);
        var fixtures = await club!.CreateAsync("Fixtures", true);
        var leagueMail = Mail("League <league@club.example>", "Fixtures for May", "Saturday 10:00");
        leagueMail.Headers.Add("List-Unsubscribe", "<mailto:leave@club.example>, <https://league.example.com/u/7>");
        leagueMail.Headers.Add("List-Unsubscribe-Post", "List-Unsubscribe=One-Click");
        await fixtures!.AppendAsync(leagueMail, MessageFlags.None, now.AddHours(-4));

        // Signing in: a wrong password and an unknown server are refused with a reason, the right one adds the account.
        async Task<string> Refused(ImapSync.Login l)
        {
            try { await imap.AddAccountAsync(user, l); return "accepted"; }
            catch (SignInNeededException) { return "password"; }
            catch (HttpRequestException) { return "server"; }
        }
        Ok(await Refused(new(server, "wrong", "")) == "password" && await Refused(new("localhost:1", password, "")) == "server" && s.Accounts().Count == 0, "imap: a wrong password or server is refused, nothing added");
        await imap.AddAccountAsync(user, new(server, password, "Tester", $"localhost:{((IPEndPoint)smtp.LocalEndpoint).Port}"));
        var a = s.Accounts().Single();
        Ok(ImapSync.Owns(a) && a.Email == user, "imap: account added");

        await imap.SyncAsync(a);
        var names = s.Folders(a.Id).Select(f => f.Name).ToList();
        Ok(names[0] == "Inbox" && new[] { "Drafts", "Sent Items", "Deleted Items", "Junk Email", "Club", "Club/Fixtures" }.All(names.Contains) && names.Count == 7, "imap: folders, with Outlook names for their uses");
        Msg In(string subject, string folder = "Inbox") => s.Messages(s.Folders(a.Id).Single(f => f.Name == folder).Id).Single(m => m.Subject == subject);
        var inbox = s.Messages("i1:INBOX");
        Ok(inbox.Select(m => m.Subject).SequenceEqual(["Ümlaut subject", "Quote for 40 tops", "Training moved"]), "imap: inbox newest first");
        Ok(inbox[2] is { Sender: "Coach Sam", SenderEmail: "sam@club.example", IsRead: false, IsFlagged: false } && inbox[2].Preview.Contains("See you at 9")
            && inbox[1] is { IsRead: false, IsFlagged: true } && inbox[0] is { Sender: "Ünïcode Sender", IsRead: true }, "imap: sender, preview, read and flag");
        Ok(In("Fixtures for May", "Club/Fixtures").Id == "i1/Club%2FFixtures/1", "imap: a subfolder's mail, its name escaped in the id");

        // Fetched ahead: Inbox mail's text is on this PC before it is opened, and stays unread on the server (checked below).
        // Mail over 2 MB waits to be opened, and other folders are left.
        await other.Inbox.AppendAsync(Mail("Big <big@club.example>", "Big file", new string('x', 2_100_000)), MessageFlags.None, now.AddHours(-5));
        await imap.SyncAsync(a);
        await imap.PrefetchAsync(a);
        Ok(s.Messages("i1:INBOX").Count == 4 && s.Messages("i1:INBOX").All(m => (s.Body(m.Id) == null) == (m.Subject == "Big file"))
            && s.Body(In("Fixtures for May", "Club/Fixtures").Id) == null, "imap: inbox text fetched ahead, big mail and other folders left");

        // Opening: the body and the files, without marking it read.
        var quote = In("Quote for 40 tops");
        Ok((await imap.BodyAsync(quote.Id)).Contains("Quote attached.") && s.Files(quote.Id)!.Single() is { Name: "Quote.pdf", Type: "application/pdf" } f1 && f1.Size == pdf.Length,
            "imap: body and its file, the picture in the text left out");
        Ok((await imap.FileAsync(quote.Id, s.Files(quote.Id)![0])).SequenceEqual(pdf), "imap: file downloads byte for byte");
        Ok((await imap.BodyAsync(In("Training moved").Id)).StartsWith("<pre") , "imap: plain text mail shown as text");
        var league = In("Fixtures for May", "Club/Fixtures").Id;
        Ok(await imap.UnsubAsync(league) == "POST https://league.example.com/u/7\nmailto:leave@club.example\nhttps://league.example.com/u/7" && s.Unsub(league)!.StartsWith("POST ")
            && await imap.UnsubAsync(In("Training moved").Id) == "" && !(await There(fixtures!, "Fixtures for May")).Flags!.Value.HasFlag(MessageFlags.Seen),
            "imap: a list's unsubscribe headers, read without marking it read");
        async Task<IMessageSummary> There(IMailFolder f, string subject)
        {
            await f.OpenAsync(FolderAccess.ReadOnly);
            return (await f.FetchAsync(0, -1, MessageSummaryItems.UniqueId | MessageSummaryItems.Flags | MessageSummaryItems.Envelope | MessageSummaryItems.Headers)).Single(m => m.Envelope?.Subject == subject);
        }
        Ok(!(await There(other.Inbox, "Quote for 40 tops")).Flags!.Value.HasFlag(MessageFlags.Seen), "imap: reading leaves it unread on the server");

        // Changes from Mailroom reach the server; changes elsewhere come back on the next sync.
        await imap.ChangeAsync(In("Training moved"), true, null, null);
        await imap.ChangeAsync(quote, null, false, null);
        Ok((await There(other.Inbox, "Training moved")).Flags!.Value.HasFlag(MessageFlags.Seen) && In("Training moved").IsRead, "imap: mark read");
        Ok(!(await There(other.Inbox, "Quote for 40 tops")).Flags!.Value.HasFlag(MessageFlags.Flagged) && !In("Quote for 40 tops").IsFlagged, "imap: unflag");
        var flagged = (await There(other.Inbox, "Ümlaut subject")).UniqueId;
        var gone = (await There(other.Inbox, "Training moved")).UniqueId;
        var big = (await There(other.Inbox, "Big file")).UniqueId;
        await other.Inbox.OpenAsync(FolderAccess.ReadWrite);
        await other.Inbox.StoreAsync(flagged, new StoreFlagsRequest(StoreAction.Add, MessageFlags.Flagged));
        await other.Inbox.StoreAsync([gone, big], new StoreFlagsRequest(StoreAction.Add, MessageFlags.Deleted));
        await other.Inbox.ExpungeAsync();
        await imap.SyncAsync(a);
        Ok(In("Ümlaut subject").IsFlagged && s.Messages("i1:INBOX").All(m => m.Subject is not ("Training moved" or "Big file")), "imap: a flag and a delete made elsewhere come in");

        // Moves: Archive (made on first use), Deleted Items, and into a folder by its id.
        await imap.ChangeAsync(In("Quote for 40 tops"), null, null, "archive");
        await imap.ChangeAsync(In("Ümlaut subject"), null, null, "deleteditems");
        await imap.ChangeAsync(In("Fixtures for May", "Club/Fixtures"), null, null, "i1:INBOX");
        await imap.SyncAsync(a);
        Ok(In("Quote for 40 tops", "Archive") != null && (await There(await root.GetSubfolderAsync("Archive"), "Quote for 40 tops")) != null, "imap: archive makes Archive and moves it there");
        Ok(In("Ümlaut subject", "Deleted Items").IsFlagged && s.Messages("i1:INBOX").Select(m => m.Subject).SequenceEqual(["Fixtures for May"]), "imap: delete goes to Deleted Items, move into Inbox");

        // Forward: the original's headers and files with their contents.
        var o = await imap.OriginalAsync(In("Quote for 40 tops", "Archive"), true);
        Ok(o.From.Contains("kit@club.example") && o.Subject == "Quote for 40 tops" && o.MessageId!.StartsWith('<') && o.MessageId.EndsWith("@club.example>")
            && o.Files!.Single() is { Name: "Quote.pdf" } of && of.Data!.SequenceEqual(pdf), "imap: original for a forward, with its file");

        // Send: by SMTP, Bcc delivered but not shown, then a read copy in Sent.
        await imap.SendAsync(new Draft(a.Id, "Ana <ana@club.example>", "cc@club.example", "boss@club.example", "Hello from Mailroom", "<p>Hi</p>", "Hi",
            Files: [new("1", "a.txt", "text/plain", 2, [104, 105])]));
        var (rcpt, data, auth) = await sent;
        Ok(rcpt.SequenceEqual(["ana@club.example", "cc@club.example", "boss@club.example"]) && auth, "smtp: signed in, sent to To, Cc and Bcc");
        var head = data.Split("\r\n\r\n")[0]; // header names are not case sensitive: MimeKit writes Message-Id
        Ok(!Regex.IsMatch(head, "^Bcc:", RegexOptions.Multiline | RegexOptions.IgnoreCase) && Regex.IsMatch(head, "^Message-ID: <", RegexOptions.Multiline | RegexOptions.IgnoreCase)
            && Regex.IsMatch(head, "^Date: ", RegexOptions.Multiline)
            && data.Contains("From: \"Tester\" <" + user + ">"), "smtp: no Bcc in what goes out, Message-ID and Date added");
        var copy = await There((await All()).Single(f => f.Attributes.HasFlag(FolderAttributes.Sent)), "Hello from Mailroom");
        await imap.SyncAsync(a);
        Ok(copy.Flags!.Value.HasFlag(MessageFlags.Seen) && copy.Headers?["Bcc"] == "boss@club.example" && In("Hello from Mailroom", "Sent Items").IsRead, "smtp: a read copy in Sent, Bcc kept there");

        // Drafts: saved in the server's Drafts, marked as a draft, Bcc kept. Once its text is on this PC it opens again from its
        // headers alone, the file's contents left to come after.
        await imap.SaveDraftAsync(new Draft(a.Id, "Ana <ana@club.example>", "", "boss@club.example", "Half written", "<p>So far</p>", "So far",
            Files: [new("1", "a.txt", "text/plain", 2, [104, 105])]));
        var draft = await There((await All()).Single(f => f.Attributes.HasFlag(FolderAttributes.Drafts)), "Half written");
        await imap.SyncAsync(a);
        var dm = In("Half written", "Drafts");
        await imap.BodyAsync(dm.Id);
        var od = await imap.OriginalAsync(dm, true);
        Ok(draft.Flags!.Value.HasFlag(MessageFlags.Draft) && draft.Headers?["Bcc"] == "boss@club.example" && od.To.Contains("ana@club.example") && od.Bcc == "boss@club.example"
            && od.Html.Contains("So far") && od.Files!.Single() is { Name: "a.txt", Data: null } df && (await imap.FileAsync(dm.Id, df)).SequenceEqual(new byte[] { 104, 105 }),
            "imap: a draft saved in Drafts, opened again from its headers, its file after");

        // A folder made again gets new uids (UIDVALIDITY): its mail loads afresh instead of matching the old uids.
        var lists = await root.CreateAsync("Lists", true);
        await lists!.AppendAsync(Mail("Old <old@club.example>", "Old list mail", "x"), MessageFlags.None);
        await imap.SyncAsync(a);
        await lists!.DeleteAsync();
        lists = await root.CreateAsync("Lists", true);
        await lists!.AppendAsync(Mail("New <new@club.example>", "New list mail", "x"), MessageFlags.None);
        await imap.SyncAsync(a);
        var listMail = s.Messages(s.Folders(a.Id).Single(f => f.Name == "Lists").Id);
        Ok(listMail.Count == 1 && listMail[0].Subject == "New list mail", "imap: a folder made again loads afresh");
        await lists!.DeleteAsync();
        await imap.SyncAsync(a);
        Ok(s.Folders(a.Id).All(f => f.Name != "Lists"), "imap: a deleted folder goes, with its mail");

        // A stored password the server stops taking is tried once, then left alone until signed in again (each try counts
        // towards a ban). The server waits about 2 s before saying no, so a quick second answer means it was not asked.
        var dir2 = Directory.CreateDirectory(Path.Combine(dir, "stale")).FullName;
        Storage.Create(new StorageCreationPropertiesBuilder("imap.logins", dir2).Build())
            .WriteData(JsonSerializer.SerializeToUtf8Bytes(new Dictionary<string, ImapSync.Login> { [user] = new(server, "changed", "") }));
        var stale = new ImapSync(s, dir2);
        async Task<long> Refusal()
        {
            var t = System.Diagnostics.Stopwatch.StartNew();
            try { await stale.SyncAsync(a); } catch (SignInNeededException) { return t.ElapsedMilliseconds; }
            return -1;
        }
        var (first, second) = (await Refusal(), await Refusal());
        Ok(first >= 1000 && second is >= 0 and < 300, $"imap: a refused password is not tried again ({first} ms, then {second} ms)");
        await stale.AddAccountAsync(user, new(server, password, "Tester"));
        Ok(await Refusal() == -1, "imap: signing in again clears it");

        await other.DisconnectAsync(true);
        smtp.Stop();
    }

    // Enough SMTP for one message: AUTH PLAIN, the envelope, DATA.
    static async Task<(List<string> Rcpt, string Data, bool Auth)> Smtp(TcpListener l)
    {
        using var c = await l.AcceptTcpClientAsync();
        var io = c.GetStream();
        var r = new StreamReader(io, Encoding.ASCII);
        var w = new StreamWriter(io, Encoding.ASCII) { NewLine = "\r\n", AutoFlush = true };
        List<string> rcpt = [];
        var data = new StringBuilder();
        var auth = false;
        await w.WriteLineAsync("220 test");
        for (string? line; (line = await r.ReadLineAsync()) != null;)
        {
            if (line.StartsWith("EHLO")) await w.WriteLineAsync("250-test\r\n250 AUTH PLAIN");
            else if (line.StartsWith("AUTH PLAIN"))
            {
                if (line.Trim() == "AUTH PLAIN") { await w.WriteLineAsync("334 "); await r.ReadLineAsync(); }
                auth = true;
                await w.WriteLineAsync("235 ok");
            }
            else if (line.StartsWith("RCPT TO:<")) { rcpt.Add(line[9..line.IndexOf('>')]); await w.WriteLineAsync("250 ok"); }
            else if (line == "DATA")
            {
                await w.WriteLineAsync("354 go");
                for (string? d; (d = await r.ReadLineAsync()) is not (null or ".");) data.Append(d).Append("\r\n");
                await w.WriteLineAsync("250 queued");
            }
            else if (line == "QUIT") { await w.WriteLineAsync("221 bye"); break; }
            else await w.WriteLineAsync("250 ok");
        }
        return (rcpt, data.ToString(), auth);
    }
}
