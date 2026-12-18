using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using MailKit;
using MailKit.Net.Imap;
using MailKit.Net.Smtp;
using MailKit.Security;
using Microsoft.Identity.Client.Extensions.Msal;
using MimeKit;
using MimeKit.Utils;

namespace Mailroom;

// Any other mail server: read over IMAP (folders as the server has them), sent over SMTP.
// Folder ids are "i<account>:<folder>", message ids "i<account>/<folder>/<uid>", the folder name escaped so neither holds a stray '/'.
public sealed class ImapSync(Store store, string? dir = null)
{
    // The server (host, or host:port), password and the name mail is sent under. Smtp is the sending server when it is not Host on 587.
    public sealed record Login(string Host, string Password, string Name, string? Smtp = null);

    const int FirstFill = 300; // newest messages per folder on the first sync
    // Outlook names for the folders a server marks for a use (RFC 6154); other folders keep their own names.
    static readonly (FolderAttributes Use, string Name)[] Uses =
        [(FolderAttributes.Sent, "Sent Items"), (FolderAttributes.Drafts, "Drafts"), (FolderAttributes.Trash, "Deleted Items"), (FolderAttributes.Junk, "Junk Email"), (FolderAttributes.Archive, "Archive")];

    // Encrypted for this Windows user (DPAPI), like google.tokens.
    readonly Storage logins = Storage.Create(new StorageCreationPropertiesBuilder("imap.logins", dir ?? Paths.Data).Build());
    readonly Dictionary<long, (ImapClient Client, SemaphoreSlim Lock)> open = [];
    // Accounts whose password the server refused: not tried again until signed in again, as a server that bans after a few
    // failures (some allow only a handful a week) would otherwise lock this PC out within minutes of 15 s syncs.
    // ponytail: kept in memory, so a restart tries once more
    readonly HashSet<long> refused = [];
    readonly HashSet<string> big = []; // mail too big to fetch ahead (PrefetchAsync); ponytail: in memory, so asked again after a restart
    const string Refused = "The server did not accept the address and password. Choose Add account, then Other mail, and sign in again.";
    TaskCompletionSource kick = new();

    public event Action? Changed;
    public event Action<string>? Status;

    public static bool Owns(Account a) => a.HomeId.StartsWith("imap:");

    // Signs in once to check the password, then keeps it and adds the account.
    public async Task AddAccountAsync(string email, Login login, CancellationToken ct = default)
    {
        await Guard(async () =>
        {
            using var c = new ImapClient();
            await Connect(c, email, login, ct);
            await c.DisconnectAsync(true, ct);
            return 0;
        });
        var all = Logins();
        all[email] = login;
        logins.WriteData(JsonSerializer.SerializeToUtf8Bytes(all));
        store.AddAccount(email, "imap:" + email);
        lock (refused) refused.Remove(store.Accounts().Single(x => x.HomeId == "imap:" + email).Id);
        kick.TrySetResult();
    }

    public void SyncNow() => kick.TrySetResult(); // a pass now, or straight after the one under way

    // ponytail: polls every 15 s like Microsoft 365; the IMAP IDLE doorbell (build step 2) brings new mail in about 1 s
    public async Task RunAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            foreach (var a in store.Accounts().Where(Owns))
            {
                try
                {
                    await SyncAsync(a, ct);
                    await PrefetchAsync(a);
                    Status?.Invoke($"{a.Email}: up to date at {DateTime.Now:HH:mm:ss}");
                }
                catch (SignInNeededException e) { GmailSync.Log($"{a.Email}: {e.Message}"); Status?.Invoke($"{a.Email}: {e.Message}"); }
                catch (HttpRequestException e) { GmailSync.Log($"{a.Email}: {e.Message}"); Status?.Invoke($"{a.Email}: offline or busy, showing stored mail"); }
                catch (Exception e) when (e is not OperationCanceledException) { GmailSync.Log($"{a.Email}: {e}"); Status?.Invoke($"{a.Email}: sync error, see sync.log"); }
            }
            await Task.WhenAny(Task.Delay(TimeSpan.FromSeconds(15), ct), kick.Task);
            kick = new();
        }
    }

    public Task SyncAsync(Account a, CancellationToken ct = default) => With(a, async c =>
    {
        var folders = (await c.GetFoldersAsync(c.PersonalNamespaces[0], cancellationToken: ct)).Prepend(c.Inbox)
            .Where(f => !f.Attributes.HasFlag(FolderAttributes.NoSelect) && !f.Attributes.HasFlag(FolderAttributes.NonExistent))
            .DistinctBy(f => f.FullName).ToList();
        store.SaveFolders(a.Id, folders.Select(f => (FolderId(a.Id, f.FullName), Name(f))).ToList());
        var validity = store.FolderDeltas(a.Id).ToDictionary(x => x.Id, x => x.Delta);
        foreach (var f in folders) await SyncFolder(a, f, validity.GetValueOrDefault(FolderId(a.Id, f.FullName)), ct);
        return 0;
    }, ct);

    // ponytail: reads every message's flags each pass, a few bytes each; use CONDSTORE (CHANGEDSINCE) once a folder holds tens of thousands
    async Task SyncFolder(Account a, IMailFolder f, string? validity, CancellationToken ct)
    {
        var fid = FolderId(a.Id, f.FullName);
        await f.OpenAsync(FolderAccess.ReadOnly, ct); // EXAMINE: looking never marks mail read
        var known = store.States(fid);
        var page = new JsonArray();
        void Gone(IEnumerable<string> ids) { foreach (var id in ids) page.Add(new JsonObject { ["id"] = id, ["@removed"] = new JsonObject() }); }
        if (validity != null && validity != f.UidValidity.ToString())
        {
            Gone(known.Keys); // the server renumbered the folder: load it again
            known = [];
        }
        var now = f.Count == 0 ? [] : await f.FetchAsync(0, -1, MessageSummaryItems.UniqueId | MessageSummaryItems.Flags, ct);
        var server = now.ToDictionary(m => MsgId(a.Id, f.FullName, m.UniqueId));
        Gone(known.Keys.Where(id => !server.ContainsKey(id)));
        foreach (var (id, m) in server)
            if (known.TryGetValue(id, out var k) && (k.Read != Has(m, MessageFlags.Seen) || k.Flagged != Has(m, MessageFlags.Flagged))) page.Add(Flags(id, m));
        // New mail has higher uids than any stored; the first fill takes the newest only.
        // ponytail: older mail than the newest FirstFill per folder is not loaded; page further back when someone scrolls for it
        var lowest = known.Count == 0 ? 0 : known.Keys.Min(Uid);
        var fresh = server.Where(x => !known.ContainsKey(x.Key) && x.Value.UniqueId.Id > lowest).Select(x => x.Value.UniqueId).ToList();
        if (known.Count == 0) fresh = fresh.TakeLast(FirstFill).ToList();
        if (fresh.Count > 0)
            foreach (var m in await f.FetchAsync(fresh, MessageSummaryItems.UniqueId | MessageSummaryItems.Flags | MessageSummaryItems.Envelope
                | MessageSummaryItems.InternalDate | MessageSummaryItems.PreviewText, ct))
            {
                var from = m.Envelope?.From.Mailboxes.FirstOrDefault();
                var row = Flags(MsgId(a.Id, f.FullName, m.UniqueId), m);
                row["subject"] = m.Envelope?.Subject;
                row["bodyPreview"] = m.PreviewText ?? "";
                row["receivedDateTime"] = (m.InternalDate ?? m.Envelope?.Date ?? DateTimeOffset.UtcNow).UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ssZ");
                row["from"] = new JsonObject { ["emailAddress"] = new JsonObject { ["name"] = from?.Name ?? "", ["address"] = from?.Address ?? "" } };
                JsonArray People(InternetAddressList? l) => new((l?.Mailboxes ?? []).Select(b => (JsonNode)new JsonObject
                    { ["emailAddress"] = new JsonObject { ["name"] = b.Name ?? "", ["address"] = b.Address } }).ToArray());
                row["toRecipients"] = People(m.Envelope?.To);
                row["ccRecipients"] = People(m.Envelope?.Cc);
                page.Add(row);
            }
        if (page.Count > 0 && store.ApplyDelta(fid, JsonSerializer.SerializeToElement(new JsonObject { ["value"] = page })) > 0) Changed?.Invoke();
        store.SetDelta(fid, f.UidValidity.ToString());
    }

    static bool Has(IMessageSummary m, MessageFlags flag) => m.Flags?.HasFlag(flag) == true;

    // Read and flag state in the shape Store.ApplyDelta reads (Graph's), which every account's rows go through.
    static JsonObject Flags(string id, IMessageSummary m) => new()
    {
        ["id"] = id, ["isRead"] = Has(m, MessageFlags.Seen), ["flag"] = new JsonObject { ["flagStatus"] = Has(m, MessageFlags.Flagged) ? "flagged" : "notFlagged" },
    };

    // ponytail: the whole message comes down to show it, files included; fetch the text part alone if big files make opening slow
    public async Task<string> BodyAsync(string msgId) =>
        store.Body(msgId) ?? SaveBody(msgId, await With(store.AccountOf(msgId), c => Get(c, msgId)));

    // How to leave the list a message came from (Unsubscribe.Ways): its headers alone, when it is first opened, saved so they are asked once.
    public async Task<string> UnsubAsync(string msgId)
    {
        var h = await With(store.AccountOf(msgId), async c => await (await Open(c, msgId)).GetHeadersAsync(new UniqueId(Uid(msgId)))); // BODY.PEEK
        var ways = Unsubscribe.Ways(h["List-Unsubscribe"], h["List-Unsubscribe-Post"]);
        store.SetUnsub(msgId, ways);
        return ways;
    }

    // The text of new Inbox mail, fetched before it is opened so it shows at once: up to 10 a pass. As the whole message comes
    // down, mail over 2 MB (big files) waits to be opened; it is remembered here so its size is asked once.
    public async Task PrefetchAsync(Account a)
    {
        foreach (var id in store.Unfetched(a.Id).Where(id => !big.Contains(id)).Take(10))
        {
            var m = await With(a, async c =>
            {
                var f = await Open(c, id);
                var uid = new UniqueId(Uid(id));
                var size = (await f.FetchAsync([uid], MessageSummaryItems.Size)).SingleOrDefault()?.Size;
                return size < 2_000_000 ? await f.GetMessageAsync(uid) : null; // BODY.PEEK: it stays unread
            });
            if (m != null) SaveBody(id, m); else big.Add(id);
        }
    }

    string SaveBody(string msgId, MimeMessage m)
    {
        var html = m.HtmlBody ?? (m.TextBody is { } text ? "<pre style=\"white-space:pre-wrap\">" + WebUtility.HtmlEncode(text) + "</pre>" : "");
        store.SaveBody(msgId, html);
        store.SaveFiles(msgId, FileParts(m, html).Select(x => x.A));
        return html;
    }

    // Files are numbered by their place among the message's parts. A picture the HTML shows by cid: is part of the body, not a file.
    static IEnumerable<(Attachment A, MimePart P)> FileParts(MimeMessage m, string html) =>
        m.BodyParts.Select((p, i) => (P: p as MimePart, I: i))
            .Where(x => x.P is { FileName.Length: > 0 } p && !(p.ContentId is { } cid && html.Contains("cid:" + cid, StringComparison.OrdinalIgnoreCase)))
            .Select(x => (new Attachment(x.I.ToString(), x.P!.FileName!, x.P.ContentType.MimeType, Decode(x.P).LongLength), x.P!));

    static byte[] Decode(MimePart p)
    {
        using var s = new MemoryStream();
        p.Content?.DecodeTo(s);
        return s.ToArray();
    }

    public async Task<byte[]> FileAsync(string msgId, Attachment a)
    {
        var m = await With(store.AccountOf(msgId), c => Get(c, msgId));
        return m.BodyParts.ElementAtOrDefault(int.Parse(a.Id)) is MimePart p ? Decode(p) : throw new HttpRequestException("That file is no longer on the message.");
    }

    // The message being answered, forwarded or finished (a draft), and for a forward or a draft its files. A message already
    // shown has its text and file list on this PC: then its headers alone come down, and the files' contents follow (FileAsync),
    // so a big file does not hold up the window. Otherwise the whole message comes down, files and all.
    public async Task<Original> OriginalAsync(Msg m, bool withFiles)
    {
        var (html, list) = (store.Body(m.Id), store.Files(m.Id));
        var shown = html != null && list != null;
        var msg = shown
            ? Headers(await With(store.AccountOf(m.Id), async c => await (await Open(c, m.Id)).GetHeadersAsync(new UniqueId(Uid(m.Id))))) // BODY.PEEK
            : await With(store.AccountOf(m.Id), c => Get(c, m.Id));
        html ??= SaveBody(m.Id, msg);
        var files = !withFiles ? [] : shown ? list! : FileParts(msg, html).Select(x => x.A with { Data = Decode(x.P) }).ToList();
        return new(msg.From.ToString(), msg.ReplyTo.ToString(), msg.To.ToString(), msg.Cc.ToString(), msg.Subject ?? "", m.Received, html,
            msg.MessageId is { } id ? $"<{id}>" : null, string.Join(' ', msg.References.Select(r => $"<{r}>")), null, files,
            msg.Bcc.ToString(), msg.InReplyTo is { Length: > 0 } to ? $"<{to}>" : null);
    }

    // A message of headers alone, read as MimeKit reads a whole one.
    public static MimeMessage Headers(HeaderList h)
    {
        using var s = new MemoryStream();
        h.WriteTo(s);
        s.Position = 0;
        return MimeMessage.Load(s);
    }

    // A message as it goes out from here: Gmail adds Date and Message-ID itself; a mail server does not, and mail without them looks like spam.
    static MimeMessage Message(Draft d, Account a, Login login)
    {
        var msg = MimeMessage.Load(new MemoryStream(Encoding.UTF8.GetBytes(Compose.Mime(d, new System.Net.Mail.MailAddress(a.Email, login.Name)))));
        msg.Date = DateTimeOffset.Now;
        msg.MessageId ??= MimeUtils.GenerateMessageId(a.Email[(a.Email.IndexOf('@') + 1)..]);
        return msg;
    }

    // Saves a message in the server's Drafts, marked as a draft, for any mail program on the account to finish. Replacing one
    // opened from Drafts is the caller's: the old one goes to Deleted Items, as a sent one does.
    public async Task SaveDraftAsync(Draft d)
    {
        var a = store.Accounts().Single(x => x.Id == d.AccountId);
        var msg = Message(d, a, LoginOf(a));
        await With(a, async c =>
        {
            var drafts = await Special(c, FolderAttributes.Drafts) ?? throw new HttpRequestException("This mailbox has no Drafts folder.");
            await drafts.AppendAsync(msg, MessageFlags.Seen | MessageFlags.Draft);
            return 0;
        });
        kick.TrySetResult(); // sync now, so it shows in Drafts
    }

    // Sends by SMTP, then files a copy in Sent, read, as the server keeps none of what goes out (Sonar reads its Sent folder for replies).
    public async Task SendAsync(Draft d)
    {
        var a = store.Accounts().Single(x => x.Id == d.AccountId);
        var login = LoginOf(a);
        var msg = Message(d, a, login);
        await Guard(async () =>
        {
            using var smtp = new SmtpClient();
            var (host, port, tls) = Server(login.Smtp ?? login.Host.Split(':')[0], 587, SecureSocketOptions.StartTls);
            await smtp.ConnectAsync(host, port, tls);
            await smtp.AuthenticateAsync(Once(smtp.AuthenticationMechanisms, a.Email, login.Password));
            await smtp.SendAsync(msg); // MailKit leaves the Bcc header out of what goes out, and sends to Bcc as well
            await smtp.DisconnectAsync(true);
            return 0;
        });
        try
        {
            await With(a, async c =>
            {
                if (await Special(c, FolderAttributes.Sent) is { } sent) await sent.AppendAsync(msg, MessageFlags.Seen);
                return 0;
            });
        }
        catch (Exception e) when (e is HttpRequestException or SignInNeededException) { GmailSync.Log($"{a.Email}: sent, but no copy in Sent: {e.Message}"); }
        kick.TrySetResult();
    }

    // One change to one message: read state, flag, or a move to "deleteditems", "archive" (made if the server has none) or a folder id.
    public async Task ChangeAsync(Msg m, bool? read, bool? flag, string? to)
    {
        var a = store.AccountOf(m.Id);
        var page = await With(a, async c =>
        {
            var f = await c.GetFolderAsync(FolderName(m.FolderId));
            var uid = new UniqueId(Uid(m.Id));
            if (to == null)
            {
                await f.OpenAsync(FolderAccess.ReadWrite);
                var row = new JsonObject { ["id"] = m.Id };
                if (read != null)
                {
                    await f.StoreAsync(uid, new StoreFlagsRequest(read.Value ? StoreAction.Add : StoreAction.Remove, MessageFlags.Seen) { Silent = true });
                    row["isRead"] = read.Value;
                }
                if (flag != null)
                {
                    await f.StoreAsync(uid, new StoreFlagsRequest(flag.Value ? StoreAction.Add : StoreAction.Remove, MessageFlags.Flagged) { Silent = true });
                    row["flag"] = new JsonObject { ["flagStatus"] = flag.Value ? "flagged" : "notFlagged" };
                }
                return row;
            }
            var dest = to switch
            {
                "deleteditems" => await Special(c, FolderAttributes.Trash) ?? throw new HttpRequestException("This mailbox has no Deleted Items folder."),
                "archive" => await Special(c, FolderAttributes.Archive) ?? await ArchiveFolder(c),
                _ => await c.GetFolderAsync(FolderName(to)),
            };
            if (dest.FullName == f.FullName) return null; // already there
            await f.OpenAsync(FolderAccess.ReadWrite);
            await f.MoveToAsync(uid, dest);
            return new JsonObject { ["id"] = m.Id, ["@removed"] = new JsonObject() };
        });
        if (page != null) store.ApplyDelta(m.FolderId, JsonSerializer.SerializeToElement(new JsonObject { ["value"] = new JsonArray(page) }));
        if (to != null) kick.TrySetResult(); // sync now, so it shows in the folder it went to
    }

    static async Task<IMailFolder> ArchiveFolder(ImapClient c)
    {
        var root = c.GetFolder(c.PersonalNamespaces[0]);
        try { return await root.GetSubfolderAsync("Archive"); }
        catch (FolderNotFoundException) { return await root.CreateAsync("Archive", true) ?? throw new HttpRequestException("Could not make an Archive folder."); }
    }

    static async Task<IMailFolder?> Special(ImapClient c, FolderAttributes use) =>
        (await c.GetFoldersAsync(c.PersonalNamespaces[0])).FirstOrDefault(f => f.Attributes.HasFlag(use));

    static async Task<MimeMessage> Get(ImapClient c, string msgId) =>
        await (await Open(c, msgId)).GetMessageAsync(new UniqueId(Uid(msgId))); // BODY.PEEK: reading never marks it read

    // The folder a message is in, opened read-only (EXAMINE).
    static async Task<IMailFolder> Open(ImapClient c, string msgId)
    {
        var f = await c.GetFolderAsync(Uri.UnescapeDataString(msgId[(msgId.IndexOf('/') + 1)..msgId.LastIndexOf('/')]));
        await f.OpenAsync(FolderAccess.ReadOnly);
        return f;
    }

    static string Name(IMailFolder f) =>
        f.FullName.Equals("INBOX", StringComparison.OrdinalIgnoreCase) ? "Inbox" : Uses.FirstOrDefault(u => f.Attributes.HasFlag(u.Use)).Name ?? f.FullName;

    static string FolderId(long account, string folder) => $"i{account}:{Uri.EscapeDataString(folder)}";
    static string FolderName(string folderId) => Uri.UnescapeDataString(folderId[(folderId.IndexOf(':') + 1)..]);
    static string MsgId(long account, string folder, UniqueId uid) => $"i{account}/{Uri.EscapeDataString(folder)}/{uid.Id}";
    static uint Uid(string msgId) => uint.Parse(msgId[(msgId.LastIndexOf('/') + 1)..]);

    // host or host:port. Only a server on this PC goes without TLS, so a password never crosses a network in the clear.
    static (string Host, int Port, SecureSocketOptions Tls) Server(string s, int port, SecureSocketOptions tls)
    {
        var i = s.LastIndexOf(':');
        if (i > 0 && int.TryParse(s[(i + 1)..], out var p)) (s, port) = (s[..i], p);
        return (s, port, s is "localhost" or "127.0.0.1" ? SecureSocketOptions.None : tls);
    }

    static async Task Connect(ImapClient c, string email, Login login, CancellationToken ct)
    {
        var (host, port, tls) = Server(login.Host, 993, SecureSocketOptions.SslOnConnect);
        await c.ConnectAsync(host, port, tls, ct);
        await c.AuthenticateAsync(Once(c.AuthenticationMechanisms, email, login.Password), ct);
    }

    // One try per sign-in. Given just a name and password, MailKit tries each way the server offers (three on Dovecot),
    // and each wrong try counts towards a ban.
    static SaslMechanism Once(HashSet<string> offered, string email, string password) =>
        offered.Contains("PLAIN") || !offered.Contains("LOGIN") ? new SaslMechanismPlain(email, password) : new SaslMechanismLogin(email, password);

    // One connection per account and one command at a time on it (MailKit's rule), opened again after a drop.
    async Task<T> With<T>(Account a, Func<ImapClient, Task<T>> work, CancellationToken ct = default)
    {
        (ImapClient Client, SemaphoreSlim Lock) c;
        lock (open) if (!open.TryGetValue(a.Id, out c)) open[a.Id] = c = (new ImapClient(), new SemaphoreSlim(1));
        await c.Lock.WaitAsync(ct);
        try
        {
            return await Guard(async () =>
            {
                try
                {
                    if (!c.Client.IsAuthenticated)
                    {
                        lock (refused) if (refused.Contains(a.Id)) throw new SignInNeededException(Refused);
                        if (c.Client.IsConnected) await c.Client.DisconnectAsync(false, ct);
                        await Connect(c.Client, a.Email, LoginOf(a), ct);
                    }
                    return await work(c.Client);
                }
                catch (Exception e) when (e is IOException or SocketException or ImapProtocolException or MailKit.Security.AuthenticationException)
                {
                    if (e is MailKit.Security.AuthenticationException) lock (refused) refused.Add(a.Id);
                    try { await c.Client.DisconnectAsync(false, CancellationToken.None); } catch (Exception) { } // start clean next time
                    throw;
                }
            });
        }
        finally { c.Lock.Release(); }
    }

    // Server errors come out as the exceptions the window already reports: a wrong password as SignInNeededException, the rest as HttpRequestException.
    static async Task<T> Guard<T>(Func<Task<T>> work)
    {
        try { return await work(); }
        catch (MailKit.Security.AuthenticationException) { throw new SignInNeededException(Refused); }
        catch (Exception e) when (e is IOException or SocketException or ProtocolException or CommandException or MessageNotFoundException or FolderNotFoundException or ServiceNotConnectedException)
        {
            throw new HttpRequestException(e.Message, e);
        }
    }

    Dictionary<string, Login> Logins()
    {
        var b = logins.ReadData();
        return b.Length == 0 ? [] : JsonSerializer.Deserialize<Dictionary<string, Login>>(b)!;
    }

    Login LoginOf(Account a) => Logins().TryGetValue(a.Email, out var l) ? l
        : throw new SignInNeededException($"No password stored for {a.Email}. Choose Add account, then Other mail, and sign in.");
}
