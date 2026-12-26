using System.Net;
using System.Text.Json;
using Mailroom;

var path = Path.Combine(Path.GetTempPath(), $"mailroom-check-{Guid.NewGuid():N}.db");
var s = new Store(path);
s.SeedDemo();

void Ok(bool cond, string what) { if (!cond) throw new Exception("FAIL: " + what); Console.WriteLine("ok   " + what); }
void Page(string folder, string json) { using var d = JsonDocument.Parse(json); s.ApplyDelta(folder, d.RootElement); }

Ok(s.Folders(1).Select(f => f.Name).SequenceEqual(["Inbox", "Drafts", "Sent Items", "Archive", "Deleted Items"]), "folders in Outlook order");
Ok(s.Folders(1)[0].Unread == 2, "inbox unread count from local rows");
Ok(s.Messages("inbox").Count == 6 && s.Messages("inbox")[0].Id == "demo1", "newest first");

// Read on another device: delta sends only id + isRead, other fields must survive.
Page("inbox", """{"value":[{"id":"demo1","isRead":true}]}""");
Ok(s.Folders(1)[0].Unread == 1 && s.Messages("inbox")[0].Subject == "Agenda for Monday", "partial change keeps fields");

// Moved to Archive: added there first, then reported removed from Inbox. Must not be lost.
Page("archive", """{"value":[{"id":"demo3","subject":"Quote for 40 training tops","isRead":true}]}""");
Page("inbox", """{"value":[{"id":"demo3","@removed":{"reason":"deleted"}}],"@odata.deltaLink":"next"}""");
Ok(s.Messages("archive").Single().Id == "demo3" && s.Messages("inbox").Count == 5, "move survives removal order");
Ok(s.FolderDeltas(1).Single(f => f.Id == "inbox").Delta == "next", "delta link saved");

Ok(s.Search("pitch").Single().Id == "demo4", "search by word");
Ok(s.Search("confir").Single().Id == "demo2", "search by prefix");
Ok(s.Search("\" AND NOT ( NEAR*").Count == 0, "search input is not FTS syntax");
Page("inbox", """{"value":[{"id":"demo4","subject":"Pitch 2 open again"}]}""");
Ok(s.Search("again").Single().Id == "demo4", "search follows edits");

// Actions: Graph answers a change or a move with the whole message; the demo sends just the changed fields.
s.ApplyOne("inbox", """{"id":"demo2","isRead":true,"flag":{"flagStatus":"flagged"}}""");
var d2 = s.Messages("inbox").Single(m => m.Id == "demo2");
Ok(d2.IsRead && d2.IsFlagged && d2.FolderId == "inbox" && d2.Subject == "Your booking is confirmed", "read and flag from a change answer");
s.ApplyOne("deleteditems", """{"id":"demo2","flag":null}""");
Ok(s.Messages("deleteditems").Single().IsFlagged && s.Messages("inbox").All(m => m.Id != "demo2"), "delete moves it, flag kept");
var noPref = s.Pref("order");
s.SetPref("order", "unread"); s.SetPref("order", "newest");
Ok(noPref == null && s.Pref("order") == "newest", "a choice is kept, the last one wins");

s.SaveFolders(1, [("inbox", "Inbox")]);
Ok(s.Folders(1).Count == 1 && s.Messages("archive").Count == 0, "deleted folder drops its mail");
Ok(s.AccountOf("demo1").Email == "demo@example.com", "message to account");

// Gmail: one message, several labels, one row per label folder.
s.AddAccount("g@example.com", "google:g@example.com");
s.SaveFolders(2, [("g2:INBOX", "Inbox"), ("g2:Label_1", "Club")]);
Msg G(string subject, bool read) => new("x", "Coach", subject, "See you at 9", DateTimeOffset.UtcNow, read);
s.SaveCopies(2, [("m1", ["g2:INBOX", "g2:Label_1", "g2:UNREAD"], G("Training moved", false))]);
Ok(s.Messages("g2:INBOX").Single().Id == "g2:INBOX/m1" && s.Messages("g2:Label_1").Count == 1, "gmail message shows under each label");
Ok(s.Inbox().Count == 5 && s.Inbox().Select(m => m.AccountId).Distinct().Count() == 2 && s.Messages("g2:Label_1")[0].AccountId == 2, "all inboxes: both accounts, tagged");
s.SaveBody("g2:INBOX/m1", "<p>body</p>");
s.SaveCopies(2, [("m1", ["g2:Label_1"], G("Training moved", true))]);
Ok(s.Messages("g2:INBOX").Count == 0 && s.Messages("g2:Label_1").Single().IsRead, "archived: leaves inbox, read state follows");
Ok(s.Body("g2:Label_1/m1") == "<p>body</p>", "cached body carries over a label change");
s.SaveCopies(2, [("m1", [], null)]);
Ok(s.Messages("g2:Label_1").Count == 0 && s.Folders(1).Count == 1, "deleted gmail message goes, other account untouched");
s.SaveCopies(2, [("m2", ["g2:INBOX", "g2:STARRED"], G("Kit order", true) with { IsFlagged = true })]);
Ok(s.Messages("g2:INBOX").Single() is { IsFlagged: true, FolderId: "g2:INBOX" }, "gmail star shows as flagged");
Ok(s.Cursor(2) == null, "new account has no cursor");
s.SetCursor(2, "12345");
Ok(s.Cursor(2) == "12345", "cursor saved");

// Hidden folders are this PC's own: the flag stays when the label list comes in again.
s.HideFolder("g2:Label_1", true);
s.SaveFolders(2, [("g2:INBOX", "Inbox"), ("g2:Label_1", "Club renamed")]);
Ok(s.Folders(2).Single(f => f.Id == "g2:Label_1") is { Hidden: true, Name: "Club renamed" } && !s.Folders(2).Single(f => f.Id == "g2:INBOX").Hidden, "hidden folder stays hidden through a folder sync");
s.HideFolder("g2:Label_1", false);
Ok(!s.Folders(2).Any(f => f.Hidden), "hidden folder shown again");

// A collapsed account is this PC's own too: it stays collapsed when the account signs in again.
s.CollapseAccount(2, true);
s.AddAccount("g@example.com", "google:g@example.com");
Ok(s.Accounts() is [{ Collapsed: false }, { Id: 2, Collapsed: true }], "collapsed account stays collapsed through a sign-in");
s.CollapseAccount(2, false);
Ok(!s.Accounts().Any(a => a.Collapsed), "collapsed account expanded again");

// Sender addresses, for trusted senders: from Graph's from, from Gmail's From, and looked up later for older mail.
Ok(s.Messages("inbox").Single(m => m.Id == "demo1").SenderEmail == "sender@example.com", "graph from address stored");
s.SaveCopies(2, [("m3", ["g2:INBOX", "g2:Label_1"], G("Fixtures", false) with { SenderEmail = "coach@club.example" })]);
s.SaveCopies(2, [("m3", ["g2:INBOX"], G("Fixtures", true))]);
Ok(s.Messages("g2:INBOX").Single(m => m.Id == "g2:INBOX/m3").SenderEmail == "coach@club.example", "sender address carries over a label change");
s.SaveCopies(2, [("m4", ["g2:INBOX", "g2:Label_1"], G("Old mail", true))]);
s.SetSenderEmail("g2:Label_1/m4", "old@club.example");
Ok(s.Messages("g2:INBOX").Single(m => m.Id == "g2:INBOX/m4").SenderEmail == "old@club.example", "address looked up later lands on every copy");
s.SaveBody("g2:INBOX/m3", "<p>x</p>");
Ok(s.Unfetched(2).Order().SequenceEqual(["g2:INBOX/m2", "g2:INBOX/m4"]), "fetch ahead: inbox mail whose text is not stored, label copies left");
s.Trust("Coach@Club.example", true);
Ok(s.IsTrusted("coach@club.example") && !s.IsTrusted("other@club.example") && !s.IsTrusted(""), "trusted by address, any case");
s.Trust("coach@club.example", false);
Ok(!s.IsTrusted("coach@club.example"), "stop trusting");

// The message list is updated row by row: the result must equal the new list, whatever came in, went or changed.
Msg R(string id, bool read = true) => new(id, "", "", "", default, read);
var rows = new System.Collections.ObjectModel.ObservableCollection<Msg>([R("a"), R("b"), R("c"), R("d")]);
List<Msg> next = [R("new"), R("a", false), R("c"), R("e"), R("d")];
Rows.Sync(rows, next, m => m.Id);
Ok(rows.SequenceEqual(next), "list rows: new on top, one gone, one changed");
next = [R("d"), R("new"), R("a")];
Rows.Sync(rows, next, m => m.Id);
Ok(rows.SequenceEqual(next), "list rows: reordered");

// A database from before the flag column: Gmail mail that has a Starred copy comes up flagged, the rest does not.
var old = Path.Combine(Path.GetTempPath(), $"mailroom-old-{Guid.NewGuid():N}.db");
using (var c = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={old}"))
{
    c.Open();
    var cmd = c.CreateCommand();
    cmd.CommandText = """
        CREATE TABLE folders(id TEXT PRIMARY KEY, account_id INTEGER NOT NULL, name TEXT NOT NULL, delta TEXT);
        CREATE TABLE messages(n INTEGER PRIMARY KEY, id TEXT NOT NULL UNIQUE, folder_id TEXT NOT NULL,
            sender TEXT, subject TEXT, preview TEXT, received TEXT, is_read INTEGER NOT NULL DEFAULT 0, body TEXT);
        INSERT INTO folders VALUES('g1:INBOX', 1, 'Inbox', NULL), ('g1:STARRED', 1, 'Starred', NULL);
        INSERT INTO messages(id, folder_id) VALUES('g1:INBOX/a', 'g1:INBOX'), ('g1:STARRED/a', 'g1:STARRED'), ('g1:INBOX/b', 'g1:INBOX');
        """;
    cmd.ExecuteNonQuery();
}
var o = new Store(old).Messages("g1:INBOX");
Ok(o.Single(m => m.Id == "g1:INBOX/a").IsFlagged && !o.Single(m => m.Id == "g1:INBOX/b").IsFlagged, "older database: starred mail comes up flagged");

// Writing mail: who a reply goes to, the subject, threading, and the message as sent.
var orig = new Original("Coach Sam <sam@club.example>", "", "me@club.example, Ana <ana@club.example>", "\"Lee, Kim\" <kim@club.example>; Me Too <ME@club.example>",
    "Training moved", DateTimeOffset.UtcNow, "<p>See you at 9</p>", "<id1@mail>", "<id0@mail>", "t1");
var reply = Compose.Start(Compose.Kind.Reply, 1, "me@club.example", orig);
Ok(reply is { To: "Coach Sam <sam@club.example>", Cc: "", Subject: "RE: Training moved", InReplyTo: "<id1@mail>", References: "<id0@mail> <id1@mail>", ThreadId: "t1" }, "reply: to the sender, RE:, threaded");
Ok(reply.Html.Contains("<b>From:</b> Coach Sam &lt;sam@club.example&gt;") && reply.Html.EndsWith("<p>See you at 9</p>"), "reply: original quoted under a From block");
var all = Compose.Start(Compose.Kind.ReplyAll, 1, "me@club.example", orig);
Ok(all is { To: "Coach Sam <sam@club.example>; Ana <ana@club.example>", Cc: "\"Lee, Kim\" <kim@club.example>" }, "reply all: everyone but me, a comma in a name kept quoted");
Ok(Compose.Start(Compose.Kind.Reply, 1, "me@club.example", orig with { Subject = "re: Training moved", ReplyTo = "desk@club.example" }) is { To: "desk@club.example", Subject: "re: Training moved" }, "reply: Reply-To wins, no second RE:");
Ok(Compose.Start(Compose.Kind.Reply, 1, "me@club.example", orig with { From = "Me <me@club.example>" }).To == "me@club.example; Ana <ana@club.example>", "reply to my own mail goes to its recipients");
Ok(Compose.Start(Compose.Kind.Forward, 1, "me@club.example", orig) is { To: "", Subject: "FW: Training moved", InReplyTo: null, ThreadId: null }, "forward: empty To, FW:, own thread");
Ok(Compose.Start(Compose.Kind.Reply, 1, "me@club.example", orig with { From = "not an address" }).To == "not an address", "a From that does not parse is kept for you to fix");
var draftSaved = orig with { Subject = "RE: Kit", Bcc = "boss@club.example", InReplyTo = "<id0@mail>", Files = [new("1", "Plan.pdf", "application/pdf", 8, [1])] };
Ok(Compose.Start(Compose.Kind.Draft, 1, "me@club.example", draftSaved) is { To: "me@club.example, Ana <ana@club.example>", Bcc: "boss@club.example", Subject: "RE: Kit", Html: "<p>See you at 9</p>", InReplyTo: "<id0@mail>", References: "<id0@mail>", ThreadId: "t1", Files.Count: 1 },
    "a draft opens as it was saved, in its conversation");
Ok(Compose.Start(Compose.Kind.Draft, 1, "me@club.example", draftSaved with { InReplyTo = null }).ThreadId == null, "a draft of new mail starts its own conversation");
var threw = false;
try { Compose.Parse("ok@club.example; nope"); } catch (FormatException) { threw = true; }
Ok(threw && Compose.Parse(" a@x.example; B <b@x.example>, ").Count == 2, "address boxes: ; or , between, a bad one refused");

var mime = Compose.Mime(new Draft(1, "Ana <ana@club.example>", "", "boss@club.example", "Ünïcode subject, long enough to need folding into several encoded words",
    "<p>Hi</p>", "Hi", "<id1@mail>", "<id0@mail> <id1@mail>"), new System.Net.Mail.MailAddress("me@club.example", "Me, Myself"));
string Part(string type) => System.Text.Encoding.UTF8.GetString(Convert.FromBase64String(mime.Split($"Content-Type: {type}; charset=utf-8\r\nContent-Transfer-Encoding: base64\r\n\r\n")[1].Split("\r\n--")[0]));
Ok(mime.Contains("From: \"Me, Myself\" <me@club.example>\r\n") && mime.Contains("To: \"Ana\" <ana@club.example>\r\n") && mime.Contains("Bcc: boss@club.example\r\n"), "mime: addresses, Bcc kept for Gmail");
Ok(mime.Contains("In-Reply-To: <id1@mail>\r\nReferences: <id0@mail> <id1@mail>\r\n"), "mime: threading headers");
var subject = mime.Split("Subject: ")[1].Split("\r\nIn-Reply-To")[0];
Ok(subject.Split("\r\n ").All(w => w.StartsWith("=?UTF-8?B?") && w.Length <= 75)
    && string.Concat(subject.Split("\r\n ").Select(w => System.Text.Encoding.UTF8.GetString(Convert.FromBase64String(w[10..^2])))) == "Ünïcode subject, long enough to need folding into several encoded words", "mime: subject in short encoded words that read back whole");
Ok(Part("text/plain") == "Hi" && Part("text/html") == "<p>Hi</p>" && mime.EndsWith("--\r\n"), "mime: text and HTML parts");
Ok(!Compose.Mime(new Draft(1, "a@x.example", "", "", "Evil\r\nBcc: x@y.example", "", ""), new("me@club.example")).Contains("\r\nBcc:"), "mime: a line break in the subject cannot add a header");
Ok(Compose.Mime(new Draft(1, "Gus Fie", "ana@club.example; b", "", "Half done", "", ""), new("me@club.example")) is var half && half.Contains("\r\nTo: Gus Fie\r\n")
    && half.Contains("\r\nCc: ana@club.example; b\r\n"), "mime: a draft keeps an address still being typed, as typed");

// A draft from another mail server opens from its headers alone (its text is on this PC): they read as a whole message's do.
var heads = new MimeKit.HeaderList { { "From", "Me <me@club.example>" }, { "To", "Ana <ana@club.example>, ben@club.example" }, { "Bcc", "boss@club.example" },
    { "Subject", "Ümlaut draft" }, { "In-Reply-To", "<id1@mail>" }, { "References", "<id0@mail> <id1@mail>" } };
Ok(ImapSync.Headers(heads) is { Subject: "Ümlaut draft", InReplyTo: "id1@mail" } hm && hm.To.Mailboxes.Select(b => b.Address).SequenceEqual(["ana@club.example", "ben@club.example"])
    && hm.Bcc.ToString() == "boss@club.example" && hm.References.SequenceEqual(["id0@mail", "id1@mail"]), "imap: a draft's headers alone read as its whole message's");

// Attachments: the text first inside multipart/mixed, then each file; a name in another language survives.
byte[] pdf = [37, 80, 68, 70, 0, 255, 1, 2];
var withFiles = Compose.Mime(new Draft(1, "a@x.example", "", "", "Files", "<p>Hi</p>", "Hi", Files: [new("1", "Plan.pdf", "application/pdf", pdf.Length, pdf), new("2", "Übersicht \"neu\".pdf", "application/pdf", 3, [1, 2, 3])]), new("me@club.example"));
var mixed = withFiles.Split("multipart/mixed; boundary=\"")[1].Split('"')[0];
var parts = withFiles.Split("\r\n--" + mixed);
Ok(parts.Length == 5 && parts[1].Contains("Content-Type: multipart/alternative") && parts[1].Contains("text/html") && parts[4] == "--\r\n", "mime with files: text first, then each file, closed");
Ok(parts[2].Contains("Content-Disposition: attachment; filename=\"Plan.pdf\"") && Convert.FromBase64String(parts[2].Split("\r\n\r\n")[1]).SequenceEqual(pdf), "mime with files: the file reads back byte for byte");
Ok(parts[3].Contains("filename*=utf-8''%C3%9Cbersicht%20%22neu%22.pdf") && Uri.UnescapeDataString(parts[3].Split("filename*=utf-8''")[1].Split("\r\n")[0]) == "Übersicht \"neu\".pdf", "mime with files: a name in another language, encoded");
Ok(Compose.Start(Compose.Kind.Forward, 1, "me@club.example", orig with { Files = [new("1", "Plan.pdf", "application/pdf", 8, pdf)] }).Files!.Single().Name == "Plan.pdf"
    && Compose.Start(Compose.Kind.Reply, 1, "me@club.example", orig with { Files = [new("1", "Plan.pdf", "application/pdf", 8, pdf)] }).Files == null, "forward carries the files, a reply does not");

// Which Gmail parts are files: named parts, not a picture the text shows in place.
using (var g = JsonDocument.Parse("""
    {"partId":"","mimeType":"multipart/mixed","parts":[
      {"partId":"0","mimeType":"multipart/related","parts":[
        {"partId":"0.0","mimeType":"text/html","filename":"","body":{"size":40,"data":"PGltZyBzcmM9ImNpZDpsb2dvQHgiPg"}},
        {"partId":"0.1","mimeType":"image/png","filename":"logo.png","headers":[{"name":"Content-ID","value":"<logo@x>"}],"body":{"size":900,"attachmentId":"A"}}]},
      {"partId":"1","mimeType":"application/pdf","filename":"Quote.pdf","body":{"size":52000,"attachmentId":"B"}},
      {"partId":"2","mimeType":"image/png","filename":"photo.png","headers":[{"name":"Content-ID","value":"<photo@x>"}],"body":{"size":7,"data":"AQID"}}]}
    """))
{
    var found = Files.FromGmail(g.RootElement, "<img src=\"cid:logo@x\">");
    Ok(found.Select(f => f.Name).SequenceEqual(["Quote.pdf", "photo.png"]) && found[0] is { Id: "1", Size: 52000, Type: "application/pdf" }, "gmail files: named parts, pictures in the text left out");
    Ok(Files.GmailPart(g.RootElement, "2")?.GetProperty("body").GetProperty("data").GetString() == "AQID", "gmail files: a part found again by its id");
}
Ok(Files.SafeName("..\\..\\x/y:z.pdf") == ".._.._x_y_z.pdf" && Files.SafeName("CON.txt") == "_CON.txt" && Files.SafeName("bill.pdf. . ") == "bill.pdf" && Files.SafeName(" ") == "attachment", "file names made safe to save");
Ok(Files.Runs("invoice.pdf.exe") && Files.Runs("Run.JS") && Files.Runs("x.exe. ") && !Files.Runs("Quote.pdf") && !Files.Runs("notes"), "files that run programs are told apart");
Ok(Files.Size(900) == "900 bytes" && Files.Size(52000) == "51 KB" && Files.Size(5_400_000) == $"{5.1:0.#} MB", "file sizes, in this PC's number format");
var marked = Path.Combine(Path.GetTempPath(), $"mailroom-mark-{Guid.NewGuid():N}.pdf");
File.WriteAllBytes(marked, pdf);
Files.MarkFromInternet(marked);
Ok(File.ReadAllText(marked + ":Zone.Identifier").Contains("ZoneId=3") && File.ReadAllBytes(marked).SequenceEqual(pdf), "saved files are marked as from the internet");
File.Delete(marked);

// The file list is kept per message and follows Gmail label changes; null means not looked at yet.
s.SaveCopies(2, [("m5", ["g2:INBOX", "g2:Label_1"], G("Kit invoice", false))]);
Ok(s.Files("g2:INBOX/m5") == null, "files not looked at yet");
s.SaveFiles("g2:Label_1/m5", [new("1", "Invoice.pdf", "application/pdf", 8)]);
s.SaveCopies(2, [("m5", ["g2:INBOX"], G("Kit invoice", true))]);
Ok(s.Files("g2:INBOX/m5")!.Single() is { Name: "Invoice.pdf", Data: null }, "file list on every copy, kept through a label change");
var demo = new Store(Path.Combine(Path.GetTempPath(), $"mailroom-demo-{Guid.NewGuid():N}.db"));
demo.SeedDemo();
Ok(demo.Files("demo3")!.Single() is { Name: "Quote 40 training tops.pdf", Data.Length: > 100 } && demo.Files("demo1")!.Count == 0, "demo mail has sample files");
demo.DemoSent(new Draft(1, "ana@club.example", "", "", "With a file", "<p>x</p>", "x", Files: [new("9", "a.txt", "text/plain", 2, [104, 105])]));
Ok(demo.Messages("sentitems").Single(m => m.Subject == "With a file") is var sent && demo.Files(sent.Id)!.Single() is { Id: "1", Name: "a.txt", Data: [104, 105] }, "demo send keeps the file in Sent Items");

// Sent mail and drafts name who they went to; other mail who sent it. A change that leaves the recipients out keeps them.
Ok(sent.Who == "To: ana@club.example" && demo.Messages("inbox")[0] is { Outgoing: false } im && im.Who == im.Sender, "sent mail names who it went to, inbox mail who sent it");
demo.ApplyOne("drafts", """{"id":"d1","subject":"Fixtures","from":{"emailAddress":{"name":"Demo","address":"demo@example.com"}},"toRecipients":[{"emailAddress":{"name":"Ana","address":"ana@club.example"}},{"emailAddress":{"name":"","address":"ben@club.example"}}]}""");
demo.ApplyOne("drafts", """{"id":"d1","isRead":true}""");
Ok(demo.Message("d1") is { Who: "To: Ana, ben@club.example", Outgoing: true }, "a draft names its recipients, kept through a change");
Ok(demo.SentTo("d1") == "Ana <ana@club.example>; ben@club.example" && demo.SentTo("draft-demo1") == "Gus Field <gus@club.example>", "a demo draft opens to whom it was going");
demo.DemoSent(new Draft(1, "Gus Field <gus@club.example>", "", "", "Kit list", "<p>x</p>", "x", Files: [new("9", "a.txt", "text/plain", 2, [104, 105])]), "drafts");
demo.DemoSent(new Draft(1, "Gus Fie", "", "", "", "<p>y</p>", "y"), "drafts");
Ok(demo.Messages("drafts").Single(m => m.Subject == "Kit list") is var savedDraft && savedDraft.Who == "To: Gus Field" && demo.Files(savedDraft.Id)!.Single() is { Data: [104, 105] }
    && demo.Messages("drafts").Any(m => m.Subject == "(no subject)") && demo.Messages("sentitems").All(m => m.Subject != "Kit list"), "a demo draft saved in Drafts, with its file; one half typed saves too");
Ok(GmailSync.Names("\"Ana Smith\" <ana@club.example>, ben@club.example") == "Ana Smith, ben@club.example" && GmailSync.Names(null) == "", "gmail To header to names");
// Spam against Gmail's lists: s1 unchanged, s2 read elsewhere, s3 unread again, s4 gone, s5 new; the rest stays as it is.
var spamHere = new Dictionary<string, (bool, bool)> { ["g1:SPAM/s1"] = (false, false), ["g1:SPAM/s2"] = (false, false), ["g1:SPAM/s3"] = (true, false), ["g1:SPAM/s4"] = (true, false), ["g1:SPAM/s6"] = (true, false) };
Ok(GmailSync.SpamToFetch(spamHere, ["s1", "s2", "s3", "s5", "s6"], ["s1", "s3", "s5"]).Order().SequenceEqual(["s2", "s3", "s4", "s5"]), "gmail spam: new, gone and read elsewhere are fetched again");

// Gmail leaves a binned draft its DRAFT label, and other mail its own: in the bin or Spam a message shows only there.
Ok(GmailSync.Shown(["DRAFT", "TRASH"]).SequenceEqual(["TRASH"]) && GmailSync.Shown(["UNREAD", "SPAM", "Label_1"]).SequenceEqual(["SPAM"])
    && GmailSync.Shown(["INBOX", "STARRED", "Label_1"]).SequenceEqual(["INBOX", "STARRED", "Label_1"]), "gmail: a binned draft shows in Deleted Items only, mail in Spam in Spam only");
// Stored before that (7 a binned draft, 8 a draft, 9 labelled spam): the copies elsewhere go when the store opens. Another Gmail
// account's 7 stays, and so do both of a mail server's, which numbers each folder's mail from 1.
var binnedPath = Path.Combine(Path.GetTempPath(), $"mailroom-binned-{Guid.NewGuid():N}.db");
var bins = new Store(binnedPath);
foreach (var (id, a) in new[] { (1, "g1"), (2, "g2"), (3, "i3") })
{
    bins.AddAccount($"{a}@example.com", a);
    bins.SaveFolders(id, [(a + ":DRAFT", "Drafts"), (a + ":Label_1", "Club"), (a + ":TRASH", "Deleted Items"), (a + ":SPAM", "Spam")]);
}
bins.SaveCopies(1, [("7", ["g1:DRAFT", "g1:TRASH"], G("Binned", true)), ("8", ["g1:DRAFT"], G("Draft", true)), ("9", ["g1:Label_1", "g1:SPAM"], G("Spam", false))]);
bins.SaveCopies(2, [("7", ["g2:DRAFT"], G("Draft", true))]);
foreach (var f in new[] { "DRAFT", "TRASH" }) bins.ApplyOne("i3:" + f, $$"""{"id":"i3/{{f}}/7"}""");
using (var bc = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={binnedPath}"))
{
    bc.Open();
    using var cmd = bc.CreateCommand();
    cmd.CommandText = "PRAGMA user_version = 0"; // as a store from before that change
    cmd.ExecuteNonQuery();
}
var tidy = new Store(binnedPath);
Ok(string.Join(" ", tidy.Accounts().SelectMany(a => tidy.Folders(a.Id)).SelectMany(f => tidy.Messages(f.Id)).Select(m => m.Id).Order(StringComparer.Ordinal))
    == "g1:DRAFT/8 g1:SPAM/9 g1:TRASH/7 g2:DRAFT/7 i3/DRAFT/7 i3/TRASH/7", "older store: a draft already in the bin leaves Drafts, nothing else goes");

// Mail stored before recipients (names), then To and Cc addresses, were kept: Sent loads again (a Gmail account fills it, then
// carries on), the rest stays.
foreach (var column in new[] { "recipients", "to_cc" })
{
    var preTo = Path.Combine(Path.GetTempPath(), $"mailroom-preto-{Guid.NewGuid():N}.db");
    var pre = new Store(preTo);
    pre.AddAccount("g@example.com", "google:g@example.com");
    pre.SaveFolders(1, [("g1:INBOX", "Inbox"), ("g1:SENT", "Sent Items")]);
    pre.SaveCopies(1, [("a", ["g1:INBOX"], G("Training moved", true)), ("b", ["g1:SENT"], G("Kit order", true))]);
    pre.SetCursor(1, "12345");
    pre.SetDelta("g1:INBOX", "filled");
    pre.SetDelta("g1:SENT", "filled");
    using (var pc = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={preTo}"))
    {
        pc.Open();
        using var cmd = pc.CreateCommand();
        cmd.CommandText = $"ALTER TABLE messages DROP COLUMN {column}"; // as a store from before that change
        cmd.ExecuteNonQuery();
    }
    var up = new Store(preTo);
    Ok(up.Messages("g1:SENT").Count == 0 && up.Messages("g1:INBOX").Count == 1 && up.Cursor(1) == "fill:12345"
        && up.FolderDeltas(1).ToDictionary(f => f.Id, f => f.Delta) is { } ds && ds["g1:SENT"] == null && ds["g1:INBOX"] == "filled", $"older store without {column}: Sent loads again, Inbox and history stay");
}

// Who mail goes to, for suggestions in the compose window: To and Cc of Sent Items, most messages first, then the most recent;
// one a message, under the newest name used. The account's own address and mail in other folders are left out.
var ppl = new Store(Path.Combine(Path.GetTempPath(), $"mailroom-people-{Guid.NewGuid():N}.db"));
ppl.AddAccount("me@club.example", "me");
ppl.SaveFolders(1, [("inbox", "Inbox"), ("sentitems", "Sent Items")]);
string Who(string name, string address) => $$$"""{"emailAddress":{"name":"{{{name}}}","address":"{{{address}}}"}}""";
void Mail(string id, int day, string folder, string to, string cc = "") =>
    ppl.ApplyOne(folder, $$"""{"id":"{{id}}","receivedDateTime":"2026-12-0{{day}}T10:00:00Z","toRecipients":[{{to}}],"ccRecipients":[{{cc}}]}""");
Mail("p0", 1, "sentitems", Who("Dan Moss", "dan@club.example"));
Mail("p1", 2, "sentitems", Who("", "ben@club.example") + "," + Who("Ana", "ana@club.example"));
Mail("p2", 3, "sentitems", Who("Ana Smith", "Ana@club.example") + "," + Who("Ana Smith", "ana@club.example"), Who("Ben Jones", "ben@club.example") + "," + Who("Me", "me@club.example"));
Mail("p3", 4, "sentitems", Who("Cara Lee", "cara@club.example"));
Mail("p4", 5, "inbox", Who("Eve Hart", "eve@club.example"));
Ok(string.Join(" | ", ppl.People().Select(p => $"{p.Name} {p.Address.ToLowerInvariant()} {p.Sent}"))
    == "Ana Smith ana@club.example 2 | Ben Jones ben@club.example 2 | Cara Lee cara@club.example 1 | Dan Moss dan@club.example 1", "people mail goes to, ranked");
string[] Pairs(string json) => JsonSerializer.Deserialize<string[][]>(json)!.Select(p => $"{p[0]} <{p[1]}>").ToArray();
Ok(Pairs(GmailSync.ToCc("\"Ana Smith\" <ana@club.example>", "ben@club.example, =?UTF-8?B?w4l2ZQ==?= <eve@club.example>")).SequenceEqual(["Ana Smith <ana@club.example>", " <ben@club.example>", "Éve <eve@club.example>"])
    && GmailSync.ToCc("ana@club.example", null) == """[["","ana@club.example"]]""", "gmail To and Cc kept as addresses");
Ok(demo.People().Take(3).Select(p => p.Shown).SequenceEqual(["Ana Smith", "Ben Jones", "Cara Lee"]) && demo.People()[0].Sent == 4, "the demo has people to suggest, Ana with the demo's own send");

var ranked = new List<Person> { new("Ana Smith", "ana@club.example", 9), new("Ben Jones", "ben@club.example", 7), new("", "bookings@club.example", 5),
    new("Cara Lee", "cara@club.example", 3), new("Dan O'Neil", "dan@club.example", 2), new("Eve Hart", "eve@club.example", 1) };
string Shown(string field) => string.Join(",", Compose.Suggest(ranked, field).Select(p => p.Shown));
Ok(Shown("") == "Ana Smith,Ben Jones,bookings@club.example,Cara Lee,Dan O'Neil", "suggestions: the 5 people mail goes to most when nothing is typed");
Ok(Shown("b") == "Ben Jones,bookings@club.example" && Shown("B") == Shown("b"), "suggestions: a name or address starting with what is typed, most sent first");
Ok(Shown("ana@club.example; Ben Jones <ben@club.example>; ") == "bookings@club.example,Cara Lee,Dan O'Neil,Eve Hart", "suggestions: who is in the box already is left out");
Ok(Shown("x@club.example, h") == "Eve Hart" && Shown("neil") == "Dan O'Neil" && Shown("ana s") == "Ana Smith" && Shown("zz") == "", "suggestions: surnames count, and only the address being typed");
Ok(Shown("ana@club.") == "Ana Smith" && Shown("Ana@Club.example") == "" && Shown("x@club.example; ben@club.example") == "", "suggestions: none for an address typed in full");
Ok(Compose.Pick("ana@club.example; be", ranked[1]) == "ana@club.example; Ben Jones <ben@club.example>; " && Compose.Pick("", ranked[2]) == "bookings@club.example; "
    && Compose.Pick("c", new("Lee, Cara", "cara@club.example", 1)) == "\"Lee, Cara\" <cara@club.example>; "
    && Compose.Parse(Compose.Pick("ana@club.example; be", ranked[1])).Count == 2, "picking a suggestion puts it in place of what was typed, ready to send");

// The connector Claude talks to, on the demo mailbox: MCP a line at a time, mail from the store, changes and drafts handed to the
// window (here a stand-in that writes down what it was asked).
var changes = new List<string>();
Draft? drafted = null;
bool sending = false, saving = false;
var downloads = Path.Combine(Path.GetTempPath(), $"mailroom-downloads-{Guid.NewGuid():N}");
var con = new Connector(demo, downloads, new(
    m => Task.FromResult((demo.Body(m.Id) ?? "", demo.Files(m.Id) ?? [])),
    (m, a) => Task.FromResult(a.Data!),
    (m, read, flag, to) => { changes.Add($"{m.Id} {read} {flag} {to}"); return Task.FromResult<string?>(null); },
    (kind, m, from, fill, send, save) =>
    {
        (sending, saving) = (send, save);
        drafted = fill(Compose.Start(kind, from?.Id ?? 1, "demo@example.com", m == null ? null
            : new Original($"{m.Sender} <sender@example.com>", "", "demo@example.com", "", m.Subject, m.Received, demo.Body(m.Id) ?? "", "<x@demo.example.com>")));
        return Task.FromResult<string?>(null);
    }));
async Task<System.Text.Json.Nodes.JsonNode> Rpc(string method, object? args = null) =>
    System.Text.Json.Nodes.JsonNode.Parse((await con.Handle(JsonSerializer.Serialize(new { jsonrpc = "2.0", id = 7, method, @params = args })))!)!;
async Task<string> Tool(string name, object args)
{
    var r = (await Rpc("tools/call", new { name, arguments = args }))["result"]!;
    return ((bool)r["isError"]! ? "ERROR " : "") + (string)r["content"]![0]!["text"]!;
}
Ok((string?)(await Rpc("initialize", new { protocolVersion = "2025-06-18" }))["result"]!["protocolVersion"] == "2025-06-18"
    && (string?)(await Rpc("initialize", new { protocolVersion = "1999-01-01" }))["result"]!["protocolVersion"] == "2025-11-25", "connector: answers in Claude's MCP version, or its own newest");
Ok(await con.Handle("""{"jsonrpc":"2.0","method":"notifications/initialized"}""") == null
    && (int?)(await Rpc("resources/list"))["error"]!["code"] == -32601 && (await con.Handle("{nope"))!.Contains("-32700"), "connector: no answer to a notification, errors for an unknown method and for bad JSON");
Ok((await Rpc("tools/list"))["result"]!["tools"]!.AsArray().Select(t => (string?)t!["name"]).SequenceEqual(["list_folders", "list_mail", "search_mail", "read_mail", "save_attachment", "change_mail", "draft_mail", "send_mail"]), "connector: lists its tools");
Ok((await Tool("list_folders", new { })).Contains("Sent Items  [folder: sentitems]"), "connector: folders with their ids");
var unread = await Tool("list_mail", new { unread_only = true });
Ok(unread.Split('\n').Count(l => l.StartsWith('[')) == 2 && unread.Contains("[demo1]") && unread.Contains("From: Weekly planning <sender@example.com> | Agenda for Monday | in demo@example.com"), "connector: unread mail across inboxes, with ids");
Ok((await Tool("search_mail", new { query = "booking", limit = 5 })).Contains("[demo2]") && (await Tool("list_mail", new { folder = "nope" })) == "No mail.", "connector: search, and an empty folder");
var read = await Tool("read_mail", new { id = "demo1" });
Ok(read.Contains("Subject: Agenda for Monday") && read.Contains("Hi all,\n\nThree items for Monday:\n\n- Fixtures list\n- Kit order") && !read.Contains("<p") && changes.Count == 0 && !demo.Message("demo1")!.IsRead, "connector: reads a message as text without marking it read");
Ok((await Tool("read_mail", new { id = "x" })).StartsWith("ERROR There is no message") && (await Tool("read_mail", new { })).StartsWith("ERROR id is needed"), "connector: a wrong or missing id says so");
var saved = await Tool("save_attachment", new { id = "demo3", name = "Quote 40 training tops.pdf" });
var savedPath = Path.Combine(downloads, "Quote 40 training tops.pdf");
Ok(saved.StartsWith("Saved: " + savedPath) && File.ReadAllBytes(savedPath).SequenceEqual(demo.Files("demo3")![0].Data!) && File.ReadAllText(savedPath + ":Zone.Identifier").Contains("ZoneId=3")
    && (await Tool("save_attachment", new { id = "demo3", name = "Quote 40 training tops.pdf" })).Contains("Quote 40 training tops (2).pdf"), "connector: saves a file, marked from the internet, without overwriting");
Ok((await Tool("save_attachment", new { id = "demo3", name = "x.exe" })).StartsWith("ERROR That message has no file called x.exe. Its files: Quote 40 training tops.pdf"), "connector: names the files when asked for one that is not there");
Ok(await Tool("change_mail", new { id = "demo4", action = "archive" }) == "Done: archive, \"Pitch 2 closed on Saturday\"."
    && await Tool("change_mail", new { id = "demo4", action = "move", folder = "sentitems" }) != "" && await Tool("change_mail", new { id = "demo2", action = "flag" }) != ""
    && changes.SequenceEqual(["demo4   archive", "demo4   sentitems", "demo2  True "]), "connector: archive, move and flag go to the window");
Ok((await Tool("change_mail", new { id = "demo4", action = "move", folder = "g9:INBOX" })).StartsWith("ERROR For move") && (await Tool("change_mail", new { id = "demo4", action = "shred" })).StartsWith("ERROR action is one of"), "connector: no move to another account's folder, no unknown action");
var opened = await Tool("draft_mail", new { mode = "reply", id = "demo1", text = "Thanks,\r\n\r\nSee you at <b>9</b>" });
Ok(opened.Contains("Nothing is sent until the user presses Send") && !sending && drafted is { Subject: "RE: Agenda for Monday", To: "Weekly planning <sender@example.com>" }
    && drafted.Html.StartsWith("<div>Thanks,</div><div><br></div><div>See you at &lt;b&gt;9&lt;/b&gt;</div><div><br></div>") && drafted.Html.Contains("Three items for Monday"), "connector: a reply opens with Claude's text above the original");
var attach = Path.Combine(Path.GetTempPath(), $"mailroom-attach-{Guid.NewGuid():N}.txt");
File.WriteAllText(attach, "hi");
await Tool("draft_mail", new { to = "ana@club.example", subject = "Plan", text = "Here it is.", attach = new[] { attach } });
Ok(drafted is { To: "ana@club.example", Subject: "Plan", Html: "<div>Here it is.</div>", InReplyTo: null } && drafted.Files!.Single() is { Name: var n, Data: [104, 105] } && n == Path.GetFileName(attach), "connector: new mail with a file from this PC");
Ok((await Tool("draft_mail", new { text = "x", attach = new[] { "notes.txt" } })).StartsWith("ERROR attach takes full paths")
    && (await Tool("draft_mail", new { text = "x", from = "nobody@example.com" })).StartsWith("ERROR Mailroom has no account"), "connector: a file by full path only, from an account it has");
Ok(await Tool("draft_mail", new { to = "ana@club.example", subject = "Plan", save = true, text = "Here: https://club.example/plan?a=1&b=2. \"https://club.example\"" })
        == "Saved in Drafts to ana@club.example: \"Plan\". Nothing is sent." && saving && !sending
    && drafted!.Html.StartsWith("<html>") && drafted.Html.Contains("<div>Here: <a href=\"https://club.example/plan?a=1&amp;b=2\">https://club.example/plan?a=1&amp;b=2</a>. &quot;<a href=\"https://club.example\">https://club.example</a>&quot;</div>")
    && drafted.Text == "Here: https://club.example/plan?a=1&b=2. \"https://club.example\"", "connector: with save, a message goes to Drafts as a whole page, its web addresses as links and unchanged");
var answered = await Tool("send_mail", new { mode = "reply", id = "demo1", text = "Thanks", save = true });
Ok(answered == "Sent as a reply to \"Agenda for Monday\". A copy is in Sent." && sending && drafted is { Subject: "RE: Agenda for Monday", InReplyTo: "<x@demo.example.com>" }
    && drafted.Html.StartsWith("<html>") && drafted.Html.Contains("<div>Thanks</div>") && drafted.Text.StartsWith("Thanks") && drafted.Text.Contains("Three items for Monday"), "connector: send_mail sends a reply as a whole page, with a plain-text copy");
Ok(await Tool("send_mail", new { to = "ana@club.example", subject = "Plan", text = "Here it is." }) == "Sent to ana@club.example: \"Plan\". A copy is in Sent."
    && (await Tool("send_mail", new { to = "ana@club.example", text = "x" })).StartsWith("ERROR subject is needed"), "connector: new mail sends with a subject, not without");
Ok(Compose.Check(new Draft(1, "ana@club.example", "", "", "Plan", "")) == null && Compose.Check(new Draft(1, "", "", "", "Plan", "")) == "Add who it goes to."
    && Compose.Check(new Draft(1, "not an address", "", "", "Plan", ""))!.StartsWith("Check the addresses"), "compose: what stops a message going");
File.Delete(attach);
Directory.Delete(downloads, true);
Ok(Connector.Text("<p>One &amp; two</p><p>Three<br>four</p><ul><li>a</li><li>b</li></ul>") == "One & two\n\nThree\nfour\n\n- a\n- b"
    && Connector.Text("<a href=\"https://x.example/a\">the plan</a> <a href=\"mailto:a@x.example\">Ana</a> <a href=\"https://x.example\">https://x.example</a>") == "the plan (https://x.example/a) Ana https://x.example"
    && Connector.Text("<pre style=\"white-space:pre-wrap\">line 1\n\n\n\nline  2 &lt;ok&gt;</pre>") == "line 1\n\nline 2 <ok>"
    && Connector.Text("<style>p{color:red}</style><p>Hi</p>") == "Hi", "connector: mail as text, lists, links and plain text kept readable");

// Draft reply: the voice goes in the system prompt, the email in the user turn, its sender and subject escaped so they cannot
// break out of the tag; the draft's lines go in above the quote as the compose window writes them.
var (vs, vu) = Voice.Prompt("{\"hard_rule\":\"Warm and short.\"}", "me@club.example", "Ana \"A\" <ana@club.example>", "Kit <order>", "When can we collect?");
Ok(vs.Contains("me@club.example") && vs.Contains("<style_guide>\n{\"hard_rule\":\"Warm and short.\"}\n</style_guide>") && !vs.Contains("When can we")
    && vu.Contains("from=\"Ana &quot;A&quot; &lt;ana@club.example&gt;\" subject=\"Kit &lt;order&gt;\"") && vu.Contains("\nWhen can we collect?\n</email>")
    && Connector.Html("Hi Ana,\n\nSaturday.") == "<div>Hi Ana,</div><div><br></div><div>Saturday.</div>", "draft reply: voice in the system prompt, the email quoted as data");

// Dark reading pane: mail with its own dark design shows in it, with its colour-scheme rules settled for the look; other mail is inverted.
const string designed = "<style>.top{background:#fff}@media (prefers-color-scheme: dark){.top{background:#292929}}@media screen and (prefers-color-scheme:light){.x{color:#000}}</style><div class=top>Hi</div>";
Ok(MailLook.Class(designed, light: false) == "own" && MailLook.Fit(designed, light: false).Contains("@media (min-width:0px){.top{background:#292929}}")
    && MailLook.Fit(designed, light: false).Contains("@media screen and (max-width:0px){.x")
    && MailLook.Class(designed, light: true) == "" && MailLook.Fit(designed, light: true).Contains("@media (max-width:0px){.top")
    && MailLook.Class("<p>Plain mail</p>", light: false) == "inv" && MailLook.Fit("<p>Plain mail</p>", light: false) == "<p>Plain mail</p>"
    && MailLook.Class("<style>@media (prefers-color-scheme: light){p{color:#000}}</style>", light: false) == "inv"
    && MailLook.Fit(new string('x', 2_000_000), light: false).StartsWith("<p>This message is too large"), "dark pane: own dark design, else inverted; colour-scheme rules settled");

// Unsubscribe: the ways a list offers, best first; one click only with its Post header, https and a host name.
const string listHeader = "<https://news.example.com/u?id=7>, <mailto:leave@club.example?subject=Remove%20me&body=a+b>";
Ok(Unsubscribe.Ways(listHeader, "List-Unsubscribe=One-Click") == "POST https://news.example.com/u?id=7\nmailto:leave@club.example?subject=Remove%20me&body=a+b\nhttps://news.example.com/u?id=7"
    && Unsubscribe.Ways(listHeader, null) == "mailto:leave@club.example?subject=Remove%20me&body=a+b\nhttps://news.example.com/u?id=7"
    && Unsubscribe.Ways("<http://news.example.com/u>", "List-Unsubscribe=One-Click") == "http://news.example.com/u"
    && Unsubscribe.Ways("<https://127.0.0.1/u>, <https://intranet/u>", "List-Unsubscribe=One-Click") == "https://127.0.0.1/u"
    && Unsubscribe.Ways(null, null) == "" && Unsubscribe.Ways("not a link", null) == "", "unsubscribe: one click, then email, then the web page");
Ok(Unsubscribe.Mailto("mailto:leave@club.example?subject=Remove%20me&body=a+b") == ("leave@club.example", "Remove me", "a+b")
    && Unsubscribe.Mailto("mailto:leave@club.example") == ("leave@club.example", "", ""), "unsubscribe: a mailto link's address, subject and text");
var posted = new List<HttpRequestMessage>();
var bodies = new List<string>();
var answerWith = HttpStatusCode.OK;
await Unsubscribe.OneClickAsync("https://news.example.com/u?id=7", new Answer(async r => { posted.Add(r); bodies.Add(await r.Content!.ReadAsStringAsync()); return new(answerWith); }));
answerWith = HttpStatusCode.Found; // a redirect is not followed, and is not a yes
var redirected = "";
try { await Unsubscribe.OneClickAsync("https://news.example.com/u?id=7", new Answer(r => Task.FromResult(new HttpResponseMessage(answerWith)))); } catch (HttpRequestException e) { redirected = e.Message; }
Ok(posted.Single() is { Method.Method: "POST" } p && p.RequestUri!.ToString() == "https://news.example.com/u?id=7" && bodies.Single() == "List-Unsubscribe=One-Click"
    && p.Content!.Headers.ContentType!.MediaType == "application/x-www-form-urlencoded" && p.Headers.UserAgent.ToString() == "Mailroom/1.0" && !p.Headers.Contains("Cookie")
    && redirected == "news.example.com answered 302 Found.", "unsubscribe: the one-click POST, and a redirect counts as failed");
// Kept per message, and none for mail in Junk or Spam. The demo has a newsletter that leaves by email and a desk that leaves in one click.
demo.SaveFolders(1, [("inbox", "Inbox"), ("drafts", "Drafts"), ("sentitems", "Sent Items"), ("archive", "Archive"), ("deleteditems", "Deleted Items"), ("junkemail", "Junk Email")]);
demo.ApplyOne("junkemail", """{"id":"j1","subject":"You won"}""");
demo.SetUnsub("j1", "POST https://spam.example.com/u");
Ok(demo.Unsub("demo5")!.StartsWith("mailto:unsubscribe@example.com") && demo.Unsub("demo2")!.StartsWith("POST https://example.com/") && demo.Unsub("demo1") == ""
    && demo.Unsub("j1") == "" && demo.Unsub("new1") == null, "unsubscribe: kept per message, none in Junk");

// Calendar: Google's events and tasks, what is stored, and the days a month's cards show.
using (var ev = JsonDocument.Parse("""
    {"items":[
      {"id":"e1","summary":"Training","location":"Pitch 1","start":{"dateTime":"2026-12-14T18:00:00+02:00"},"end":{"dateTime":"2026-12-14T19:30:00+02:00"}},
      {"id":"e2","summary":"Tournament","start":{"date":"2026-12-19"},"end":{"date":"2026-12-21"}},
      {"id":"e3","status":"cancelled"},
      {"id":"e4","start":{"dateTime":"2026-12-15T09:00:00Z"},"end":{"dateTime":"2026-12-15T10:00:00Z"}}],
     "tasks":[{"id":"t1","title":"Book the minibus"},{"id":"t2","title":"Kit order","notes":"40 tops","due":"2026-12-16T00:00:00.000Z"}]}
    """))
{
    var got = ev.RootElement.GetProperty("items").EnumerateArray().Select(e => Cal.FromGoogle(2, "c1", "Club", e)).ToList();
    var training = new DateTimeOffset(2026, 12, 14, 18, 0, 0, TimeSpan.FromHours(2)).LocalDateTime;
    Ok(got[2] == null && got[0] is { Id: "c1/e1", Title: "Training", Calendar: "Club", AllDay: false, Location: "Pitch 1" } e1 && e1.Start == training && e1.End == training.AddMinutes(90)
        && got[1] is { AllDay: true, When: "all day" } e2 && e2.Start == new DateTime(2026, 12, 19) && e2.End == new DateTime(2026, 12, 21) && got[3]!.Title == "(no title)",
        "calendar: Google events, timed ones in this PC's time, all-day ones by date, cancelled ones left out");
    var gtasks = ev.RootElement.GetProperty("tasks").EnumerateArray().Select(t => Cal.FromGoogleTask(2, "l1", t)).ToList();
    Ok(gtasks[0] is { Id: "l1/t1", Due: null, Detail: "" } && gtasks[1] is { Title: "Kit order", Detail: "40 tops", Mail: false } && gtasks[1].Due == new DateTime(2026, 12, 16), "calendar: Google tasks, due on a day or not at all");

    Ok(s.SaveCalendar(2, got.OfType<CalEvent>().ToList(), gtasks) && !s.SaveCalendar(2, got.OfType<CalEvent>().Reverse().ToList(), gtasks), "calendar: stored, and the same again changes nothing");
    var week = s.Events(new DateTime(2026, 12, 14), new DateTime(2026, 12, 21)).Where(e => e.AccountId == 2).ToList();
    Ok(week.Count == 3 && week.Single(e => e.Id == "c1/e1") == got[0] && week.Single(e => e.Id == "c1/e2") == got[1], "calendar: a week's events read back as they came");
    Ok(s.Events(new DateTime(2026, 12, 21), new DateTime(2026, 12, 22)).All(e => e.Id != "c1/e2") && s.Events(new DateTime(2026, 12, 20), new DateTime(2026, 12, 21)).Any(e => e.Id == "c1/e2"),
        "calendar: an all-day event ends at midnight before its end date");
    Ok(s.SaveCalendar(2, [got[0]! with { Title = "Training moved" }], []) && s.Events(new DateTime(2026, 12, 14), new DateTime(2026, 12, 21)).Where(e => e.AccountId == 2).Single().Title == "Training moved"
        && s.Tasks().All(t => t.AccountId != 2 || t.Mail), "calendar: a change replaces what was stored for that account");
    s.SaveCalendar(2, got.OfType<CalEvent>().ToList(), gtasks);

    // Flagged mail is a task too: once per message however many labels it has, and not once it is in the bin.
    s.SaveFolders(2, [("g2:INBOX", "Inbox"), ("g2:Label_1", "Club renamed"), ("g2:TRASH", "Deleted Items")]);
    s.SaveCopies(2, [("m6", ["g2:INBOX", "g2:Label_1"], G("Pitch booking", false) with { IsFlagged = true }), ("m7", ["g2:TRASH", "g2:Label_1"], G("Old flag", true) with { IsFlagged = true })]);
    var todo = s.Tasks().Where(t => t.AccountId == 2).ToList();
    Ok(todo.Count(t => t.Title == "Pitch booking") == 1 && todo.Single(t => t.Title == "Pitch booking") is { Mail: true, Due: null, Detail: "Coach", Id: "g2:INBOX/m6" }
        && todo.All(t => t.Title != "Old flag") && todo.Count(t => !t.Mail) == 2, "calendar: flagged mail is a task, once, and not from the bin");
}
CalEvent At(string id, DateTime from, DateTime to, bool allDay = false) => new(id, 1, "", id, from, to, allDay);
var dec = new DateTime(2026, 12, 1);
var month = Cal.Month(dec.AddDays(13), [At("late", dec.AddDays(13).AddHours(18), dec.AddDays(13).AddHours(19)), At("early", dec.AddDays(13).AddHours(9), dec.AddDays(13).AddHours(10)),
    At("away", dec.AddDays(13), dec.AddDays(15), true), At("night", dec.AddDays(30).AddHours(22), dec.AddMonths(1).AddHours(2)), At("nov", dec.AddDays(-2), dec.AddDays(-1), true)],
    [new("t", 1, "Kit order", dec.AddDays(20)), new("u", 1, "No date", null)]);
Ok(month.Select(d => d.Day.Day).SequenceEqual([14, 15, 21, 31]) && month[0].Events.Select(e => e.Id).SequenceEqual(["away", "early", "late"]) && month[1].Events.Single().Id == "away"
    && month[2] is { Events.Count: 0, Due: [{ Title: "Kit order" }] } && month[3].Events.Single().Id == "night",
    "calendar: a month's days with something on, all-day first then by time, a two-day event on both days, nothing from other months");
Ok(demo.Events(DateTime.Today, DateTime.Today.AddDays(1)).Select(e => e.Title).Order().SequenceEqual(["Kit fitting", "Training"])
    && demo.Tasks().Single(t => t.Due == null).Title == "Book the minibus" && demo.Tasks().Single(t => t.Due != null).Due == DateTime.Today.AddDays(2), "calendar: the demo has events today and tasks");

// IMAP and SMTP against a throwaway server on this PC, when one is given (README: Test server).
if (Environment.GetEnvironmentVariable("MAILROOM_IMAP_TEST") is { Length: > 0 } imapTest) await ImapCheck.RunAsync(imapTest, Ok);
else Console.WriteLine("skip imap: set MAILROOM_IMAP_TEST to run the IMAP checks");

Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
File.Delete(path);
File.Delete(old);
File.Delete(binnedPath);
Console.WriteLine("all checks passed");

// A web server stand-in: each request gets the answer given, and nothing leaves this PC.
sealed class Answer(Func<HttpRequestMessage, Task<HttpResponseMessage>> answer) : HttpMessageHandler
{
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) => answer(request);
}
