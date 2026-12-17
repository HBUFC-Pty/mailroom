using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using System.Net.Mail;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Identity.Client.Extensions.Msal;

namespace Mailroom;

public sealed class SignInNeededException(string m) : Exception(m);

// Gmail: labels become folders, the Gmail history list carries changes after a first fill.
public sealed class GmailSync
{
    // Desktop OAuth client of the Mailroom Google Cloud project, kept outside the repo (see README).
    static readonly string ClientFile = Path.Combine(Paths.Data, "google-client.json");
    // Mail: read, label, star, trash and send; it cannot delete mail for good. Calendar and Tasks: read and change.
    public const string CalendarScope = "https://www.googleapis.com/auth/calendar";
    const string Scope = "https://www.googleapis.com/auth/gmail.modify " + CalendarScope + " https://www.googleapis.com/auth/tasks";
    const int FirstFill = 300; // newest messages per label on the first sync
    // System labels shown as folders, with Outlook names so they sort like Outlook; user labels keep their own names.
    static readonly Dictionary<string, string> SystemNames = new()
    {
        ["INBOX"] = "Inbox", ["DRAFT"] = "Drafts", ["SENT"] = "Sent Items", ["TRASH"] = "Deleted Items", ["SPAM"] = "Spam", ["STARRED"] = "Starred",
    };

    readonly Store store;
    readonly string clientId, clientSecret;
    readonly Storage tokens = Storage.Create(new StorageCreationPropertiesBuilder("google.tokens", Paths.Data).Build()); // DPAPI, this Windows user
    readonly Dictionary<string, (string Token, DateTime Until, string Scope)> access = [];
    readonly HttpClient http = new() { BaseAddress = new("https://gmail.googleapis.com/gmail/v1/users/me/") };
    TaskCompletionSource kick = new();
    readonly Dictionary<long, DateTime> calendarDue = []; // when each account's calendar is read next

    public event Action? Changed;
    public event Action<string>? Status;
    // Accounts whose calendar is not showing, and what to do about it.
    public readonly System.Collections.Concurrent.ConcurrentDictionary<string, string> CalendarTrouble = new();

    GmailSync(Store store, string id, string secret) { this.store = store; clientId = id; clientSecret = secret; }

    // Null until google-client.json is in the data folder.
    public static GmailSync? TryCreate(Store store)
    {
        if (!File.Exists(ClientFile)) return null;
        using var d = JsonDocument.Parse(File.ReadAllText(ClientFile));
        var c = d.RootElement.GetProperty("installed");
        return new GmailSync(store, c.GetProperty("client_id").GetString()!, c.GetProperty("client_secret").GetString()!);
    }

    public static bool Owns(Account a) => a.HomeId.StartsWith("google:");

    // Sign-in in the default browser; Google hands the code back to a one-shot listener on a loopback port (PKCE).
    public async Task AddAccountAsync(CancellationToken ct)
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        try
        {
            var redirect = $"http://127.0.0.1:{((IPEndPoint)listener.LocalEndpoint).Port}/";
            var verifier = Base64Url(RandomNumberGenerator.GetBytes(32));
            var state = Base64Url(RandomNumberGenerator.GetBytes(16));
            var challenge = Base64Url(SHA256.HashData(Encoding.ASCII.GetBytes(verifier)));
            Process.Start(new ProcessStartInfo("https://accounts.google.com/o/oauth2/v2/auth?" + Form(new()
            {
                ["client_id"] = clientId, ["redirect_uri"] = redirect, ["response_type"] = "code", ["scope"] = Scope,
                ["code_challenge"] = challenge, ["code_challenge_method"] = "S256", ["access_type"] = "offline", ["prompt"] = "consent", ["state"] = state,
                ["include_granted_scopes"] = "true",
            })) { UseShellExecute = true });

            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromMinutes(5));
            using var client = await listener.AcceptTcpClientAsync(timeout.Token);
            var stream = client.GetStream();
            var line = new StreamReader(stream).ReadLine() ?? ""; // GET /?state=..&code=.. HTTP/1.1
            var q = System.Web.HttpUtility.ParseQueryString(new Uri(new Uri(redirect), line.Split(' ')[1]).Query);
            var ok = q["state"] == state && q["code"] != null;
            var page = ok ? "Signed in. You can close this tab and go back to Mailroom." : "Sign-in did not finish. Go back to Mailroom and try again.";
            var bytes = Encoding.UTF8.GetBytes($"HTTP/1.1 200 OK\r\nContent-Type: text/plain; charset=utf-8\r\nConnection: close\r\n\r\n{page}");
            await stream.WriteAsync(bytes, ct);
            if (!ok) throw new SignInNeededException("Google sign-in was cancelled or failed: " + (q["error"] ?? "no code"));

            using var t = await TokenRequest(new()
            {
                ["code"] = q["code"]!, ["code_verifier"] = verifier, ["redirect_uri"] = redirect, ["grant_type"] = "authorization_code",
            });
            var refresh = t.RootElement.GetProperty("refresh_token").GetString()!;
            var at = t.RootElement.GetProperty("access_token").GetString()!;
            using var profile = await CallAsync(at, "profile", ct);
            var email = profile.RootElement.GetProperty("emailAddress").GetString()!;
            SaveRefresh(email, refresh);
            access[email] = (at, DateTime.UtcNow.AddSeconds(t.RootElement.GetProperty("expires_in").GetInt32() - 60), Granted(t.RootElement));
            store.AddAccount(email, "google:" + email);
            calendarDue.Clear(); // signed in again for the calendar: read it on this pass
            kick.TrySetResult();
        }
        finally { listener.Stop(); }
    }

    // ponytail: polls the history list every 5 s (a few quota units); Gmail push needs a Pub/Sub topic, add it if 5 s is not soon enough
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
                    await CalendarWhenDueAsync(a, ct);
                }
                catch (SignInNeededException e) { Log($"{a.Email}: {e.Message}"); Status?.Invoke($"{a.Email}: sign in again (Add account)"); }
                catch (HttpRequestException e) { Log($"{a.Email}: {e.Message}"); Status?.Invoke($"{a.Email}: offline or busy ({(int?)e.StatusCode}), showing stored mail"); }
                catch (Exception e) when (e is not OperationCanceledException) { Log($"{a.Email}: {e}"); Status?.Invoke($"{a.Email}: sync error, see sync.log"); }
            }
            await Task.WhenAny(Task.Delay(TimeSpan.FromSeconds(5), ct), kick.Task);
            kick = new();
        }
    }

    async Task SyncAsync(Account a, CancellationToken ct)
    {
        var token = await TokenAsync(a.Email);
        string F(string label) => $"g{a.Id}:{label}";

        using (var l = await CallAsync(token, "labels", ct))
            store.SaveFolders(a.Id, l.RootElement.GetProperty("labels").EnumerateArray()
                .Select(x => (Id: x.GetProperty("id").GetString()!, Type: x.GetProperty("type").GetString(), Name: x.GetProperty("name").GetString()!))
                .Where(x => x.Type == "user" || SystemNames.ContainsKey(x.Id))
                .Select(x => (F(x.Id), SystemNames.GetValueOrDefault(x.Id, x.Name))).ToList());

        var cursor = store.Cursor(a.Id);
        var ids = new HashSet<string>();
        string? next = null;
        if (cursor == null || cursor.StartsWith("fill:"))
        {
            // First fill: remember where history stands now ("fill:<id>"), then load the newest messages of each label.
            // Each label is marked "filled" when done, so a failed pass picks up where it stopped.
            if (cursor == null)
            {
                using var p = await CallAsync(token, "profile", ct);
                store.SetCursor(a.Id, cursor = "fill:" + p.RootElement.GetProperty("historyId").GetString());
            }
            next = cursor[5..];
            foreach (var (folderId, _) in store.FolderDeltas(a.Id).Where(f => f.Delta != "filled"))
            {
                var label = folderId[(folderId.IndexOf(':') + 1)..];
                var batch = new List<string>();
                for (string? page = null; batch.Count < FirstFill;)
                {
                    using var r = await CallAsync(token, $"messages?labelIds={Uri.EscapeDataString(label)}&maxResults=100" + (page == null ? "" : "&pageToken=" + page), ct);
                    if (r.RootElement.TryGetProperty("messages", out var ms)) batch.AddRange(ms.EnumerateArray().Select(m => m.GetProperty("id").GetString()!));
                    page = r.RootElement.TryGetProperty("nextPageToken", out var pt) ? pt.GetString() : null;
                    if (page == null) break;
                }
                batch.RemoveAll(id => !ids.Add(id));
                await FetchAndSave(a, token, batch, F, ct); // each label shows as it lands
                store.SetDelta(folderId, "filled");
            }
            // ponytail: older mail than the newest FirstFill per label is not loaded; page further back when someone scrolls for it
        }
        else
        {
            try
            {
                for (string? page = null; ;)
                {
                    using var h = await CallAsync(token, $"history?startHistoryId={cursor}&maxResults=500" + (page == null ? "" : "&pageToken=" + page), ct);
                    next = h.RootElement.GetProperty("historyId").GetString();
                    if (h.RootElement.TryGetProperty("history", out var hs))
                        foreach (var rec in hs.EnumerateArray())
                            if (rec.TryGetProperty("messages", out var ms)) foreach (var m in ms.EnumerateArray()) ids.Add(m.GetProperty("id").GetString()!);
                    page = h.RootElement.TryGetProperty("nextPageToken", out var pt) ? pt.GetString() : null;
                    if (page == null) break;
                }
            }
            catch (HttpRequestException e) when (e.StatusCode == HttpStatusCode.NotFound)
            {
                // History too old: fill again next pass.
                foreach (var (folderId, _) in store.FolderDeltas(a.Id)) store.ResetDelta(folderId);
                store.SetCursor(a.Id, null);
                return;
            }
            // Gmail's history was seen to leave out mail that lands straight in Spam (it came in, if at all, once read
            // elsewhere). So Spam is held up against Gmail's own list each pass, in two list calls (10 quota units).
            // ponytail: Spam only, where history was seen to fall short; Deleted Items the same way if it ever lags too
            ids.UnionWith(SpamToFetch(store.States(F("SPAM")), await ListIds(token, "labelIds=SPAM", ct), await ListIds(token, "labelIds=SPAM&labelIds=UNREAD", ct)));
            await FetchAndSave(a, token, ids.ToList(), F, ct);
        }
        store.SetCursor(a.Id, next);
    }

    // Every message id Gmail lists for a search, all pages.
    async Task<HashSet<string>> ListIds(string token, string query, CancellationToken ct)
    {
        var all = new HashSet<string>();
        for (string? page = null; ;)
        {
            using var r = await CallAsync(token, $"messages?{query}&maxResults=500" + (page == null ? "" : "&pageToken=" + page), ct);
            if (r.RootElement.TryGetProperty("messages", out var ms)) all.UnionWith(ms.EnumerateArray().Select(m => m.GetProperty("id").GetString()!));
            page = r.RootElement.TryGetProperty("nextPageToken", out var pt) ? pt.GetString() : null;
            if (page == null) return all;
        }
    }

    // Spam mail to fetch again, from what is stored (row id "folder/message id") and Gmail's Spam and unread-in-Spam lists:
    // new to Spam, read or unread elsewhere, or gone from it (moved out, or deleted after Gmail's 30 days).
    public static IEnumerable<string> SpamToFetch(Dictionary<string, (bool Read, bool Flagged)> stored, HashSet<string> spam, HashSet<string> unread)
    {
        var here = stored.ToDictionary(x => x.Key[(x.Key.IndexOf('/') + 1)..], x => x.Value.Read);
        return spam.Where(id => !here.TryGetValue(id, out var read) || read == unread.Contains(id)).Concat(here.Keys.Where(id => !spam.Contains(id)));
    }

    // Reads each message's labels and headers, 4 at a time to stay near Gmail's per-user quota (CallAsync backs off past it), and replaces its rows.
    async Task FetchAndSave(Account a, string token, List<string> ids, Func<string, string> folder, CancellationToken ct)
    {
        if (ids.Count == 0) return;
        var got = new (string, IEnumerable<string>, Msg?)[ids.Count];
        await Parallel.ForAsync(0, ids.Count, new ParallelOptions { MaxDegreeOfParallelism = 4, CancellationToken = ct }, async (i, ct) =>
        {
            try
            {
                using var d = await CallAsync(token, $"messages/{ids[i]}?format=metadata&metadataHeaders=From&metadataHeaders=Subject&metadataHeaders=To&metadataHeaders=Cc", ct);
                var m = d.RootElement;
                var labels = m.TryGetProperty("labelIds", out var ls) ? ls.EnumerateArray().Select(x => x.GetString()!).ToList() : [];
                string? H(string n) => Header(m, n);
                var from = H("From") ?? "";
                var sender = MailAddress.TryCreate(from, out var ad) ? (ad.DisplayName is { Length: > 0 } n ? n : ad.Address) : from;
                got[i] = (ids[i], labels.Select(folder).ToList(), new Msg(ids[i], sender, H("Subject") ?? "(no subject)",
                    WebUtility.HtmlDecode(m.TryGetProperty("snippet", out var s) ? s.GetString() ?? "" : ""),
                    DateTimeOffset.FromUnixTimeMilliseconds(long.Parse(m.GetProperty("internalDate").GetString()!)), !labels.Contains("UNREAD"),
                    IsFlagged: labels.Contains("STARRED"), SenderEmail: ad?.Address ?? "", To: Names(H("To")), ToCc: ToCc(H("To"), H("Cc"))));
            }
            catch (HttpRequestException e) when (e.StatusCode == HttpStatusCode.NotFound) { got[i] = (ids[i], [], null); } // deleted for good
        });
        if (store.SaveCopies(a.Id, got) > 0) Changed?.Invoke();
    }

    // The names in an address header such as To, or the address where one has no name.
    public static string Names(string? header) => MimeKit.InternetAddressList.TryParse(header ?? "", out var list)
        ? string.Join(", ", list.Mailboxes.Select(b => b.Name is { Length: > 0 } n ? n : b.Address)) : header ?? "";

    // The To and Cc headers as Store.Pairs keeps them.
    public static string ToCc(string? to, string? cc) => Store.Pairs(new[] { to, cc }.SelectMany(h =>
        MimeKit.InternetAddressList.TryParse(h ?? "", out var list) ? list.Mailboxes.Select(b => ((string?)b.Name, (string?)b.Address)) : []));

    // The text of new Inbox mail, fetched before it is opened so it shows at once: up to 10 a pass, one at a time.
    // ponytail: opening one that is being fetched here fetches it twice; share the download if that ever shows
    async Task PrefetchAsync(Account a)
    {
        foreach (var id in store.Unfetched(a.Id).Take(10))
            try { await BodyAsync(id); }
            catch (HttpRequestException e) when (e.StatusCode == HttpStatusCode.NotFound) { } // deleted meanwhile: the next sync drops it
    }

    public async Task<string> BodyAsync(string msgId)
    {
        var html = store.Body(msgId);
        if (html != null) return html;
        using var d = await CallAsync(await TokenAsync(store.AccountOf(msgId).Email), $"messages/{msgId[(msgId.LastIndexOf('/') + 1)..]}?format=full", default);
        return SaveBody(msgId, d.RootElement);
    }

    // A whole message from Gmail: its body, and the list of its files, both kept on this PC.
    string SaveBody(string msgId, JsonElement m)
    {
        var html = Part(m.GetProperty("payload"), "text/html")
            ?? (Part(m.GetProperty("payload"), "text/plain") is { } text ? "<pre style=\"white-space:pre-wrap\">" + WebUtility.HtmlEncode(text) + "</pre>" : "");
        store.SaveBody(msgId, html);
        store.SaveFiles(msgId, Files.FromGmail(m.GetProperty("payload"), html));
        return html;
    }

    // The files on mail whose body was stored before Mailroom kept file lists: one more full read, once.
    public async Task<List<Attachment>> FilesAsync(string msgId)
    {
        if (store.Files(msgId) is { } known) return known;
        using var d = await CallAsync(await TokenAsync(store.AccountOf(msgId).Email), $"messages/{Key(msgId)}?format=full", default);
        var list = Files.FromGmail(d.RootElement.GetProperty("payload"), store.Body(msgId) ?? SaveBody(msgId, d.RootElement));
        store.SaveFiles(msgId, list);
        return list;
    }

    // A file's contents. Small parts come inside the message; bigger ones by their attachment id, which Gmail hands out afresh
    // with each read, so the message is read first.
    public async Task<byte[]> FileAsync(string msgId, Attachment a)
    {
        var token = await TokenAsync(store.AccountOf(msgId).Email);
        using var d = await CallAsync(token, $"messages/{Key(msgId)}?format=full", default);
        return await FileAsync(token, Key(msgId), d.RootElement, a.Id);
    }

    async Task<byte[]> FileAsync(string token, string key, JsonElement message, string partId)
    {
        var body = (Files.GmailPart(message.GetProperty("payload"), partId) ?? throw new HttpRequestException("That file is no longer on the message.")).GetProperty("body");
        if (body.TryGetProperty("data", out var data)) return Convert.FromBase64String(Unpad(data.GetString()!));
        using var att = await CallAsync(token, $"messages/{key}/attachments/{body.GetProperty("attachmentId").GetString()}", default);
        return Convert.FromBase64String(Unpad(att.RootElement.GetProperty("data").GetString()!));
    }

    static string Key(string msgId) => msgId[(msgId.LastIndexOf('/') + 1)..];

    // How to leave the list a message came from (Unsubscribe.Ways): one small call when it is first opened, saved so it is asked once.
    public async Task<string> UnsubAsync(string msgId)
    {
        using var d = await CallAsync(await TokenAsync(store.AccountOf(msgId).Email), $"messages/{Key(msgId)}?format=metadata&metadataHeaders=List-Unsubscribe&metadataHeaders=List-Unsubscribe-Post", default);
        var ways = Unsubscribe.Ways(Header(d.RootElement, "List-Unsubscribe"), Header(d.RootElement, "List-Unsubscribe-Post"));
        store.SetUnsub(msgId, ways);
        return ways;
    }

    // The From address of mail stored before Mailroom kept addresses: one small call, saved so it is asked once.
    public async Task<string> SenderEmailAsync(Msg m)
    {
        using var d = await CallAsync(await TokenAsync(store.AccountOf(m.Id).Email), $"messages/{m.Id[(m.Id.LastIndexOf('/') + 1)..]}?format=metadata&metadataHeaders=From", default);
        var address = MailAddress.TryCreate(Header(d.RootElement, "From"), out var a) ? a.Address : "";
        if (address != "") store.SetSenderEmail(m.Id, address);
        return address;
    }

    // The message being answered, forwarded or finished (a draft): its headers, Gmail thread and body, and for a forward or a
    // draft the list of its files. Their contents come after (FileAsync), so a file does not hold up the window.
    public async Task<Original> OriginalAsync(Msg m, bool withFiles)
    {
        var token = await TokenAsync(store.AccountOf(m.Id).Email);
        using var d = await CallAsync(token, $"messages/{Key(m.Id)}?format=full", default);
        var r = d.RootElement;
        string H(string n) => Header(r, n) ?? "";
        var html = store.Body(m.Id) ?? SaveBody(m.Id, r);
        return new(H("From"), H("Reply-To"), H("To"), H("Cc"), H("Subject"), m.Received, html, H("Message-ID"), H("References"), r.GetProperty("threadId").GetString(),
            withFiles ? Files.FromGmail(r.GetProperty("payload"), html) : [], H("Bcc"), Header(r, "In-Reply-To"));
    }

    // Gmail gives a draft an id of its own, so it is found by its message; null when that message is no longer a draft (changed
    // or sent elsewhere since).
    // ponytail: reads the draft list 500 at a time until it finds it; ask with q=rfc822msgid: if someone keeps thousands
    async Task<string?> DraftIdAsync(string token, string key)
    {
        for (string? page = null; ;)
        {
            using var r = await CallAsync(token, "drafts?maxResults=500" + (page == null ? "" : "&pageToken=" + page), default);
            if (r.RootElement.TryGetProperty("drafts", out var ds)
                && ds.EnumerateArray().FirstOrDefault(x => x.GetProperty("message").GetProperty("id").GetString() == key) is { ValueKind: JsonValueKind.Object } d)
                return d.GetProperty("id").GetString();
            page = r.RootElement.TryGetProperty("nextPageToken", out var pt) ? pt.GetString() : null;
            if (page == null) return null;
        }
    }

    // A draft that was opened and sent leaves Drafts, deleted as Gmail deletes a draft it sends (the sent copy is in Sent).
    // One changed elsewhere since has a new message and stays, as it should; so does one already gone.
    public async Task DropDraftAsync(Msg m)
    {
        var a = store.AccountOf(m.Id);
        var token = await TokenAsync(a.Email);
        if (await DraftIdAsync(token, Key(m.Id)) is { } id)
        {
            using var _ = await CallAsync(token, $"drafts/{id}", default, HttpMethod.Delete);
            store.SaveCopies(a.Id, [(Key(m.Id), [], null)]);
        }
        else kick.TrySetResult(); // not a draft now: sync shows Drafts as Gmail has it
    }

    // Saves a message in Gmail's Drafts, through the upload address as a send goes, files and all. A draft opened from Drafts
    // (old) is updated in place, as Gmail's own Save does; if it has gone meanwhile, this is saved as a new one.
    public async Task SaveDraftAsync(Draft d, Msg? old)
    {
        var a = store.Accounts().Single(x => x.Id == d.AccountId);
        var token = await TokenAsync(a.Email);
        var mime = Compose.Mime(d, new MailAddress(a.Email, await NameAsync(token, a.Email)));
        var id = old == null ? null : await DraftIdAsync(token, Key(old.Id));
        await Forbidden(a.Email, "save drafts in", () => CallAsync(token, "https://gmail.googleapis.com/upload/gmail/v1/users/me/drafts" + (id == null ? "" : "/" + id) + "?uploadType=multipart",
            default, id == null ? HttpMethod.Post : HttpMethod.Put, Upload(mime, new { message = d.ThreadId == null ? (object)new { } : new { threadId = d.ThreadId } })));
        if (id != null) store.SaveCopies(a.Id, [(Key(old!.Id), [], null)]); // the old message is gone; the new one comes with the sync below
        kick.TrySetResult(); // sync now, so it shows in Drafts
    }

    // Sends through Gmail, which files it in Sent and, with the thread id, in the conversation it answers.
    public async Task SendAsync(Draft d)
    {
        var a = store.Accounts().Single(x => x.Id == d.AccountId);
        var token = await TokenAsync(a.Email);
        var mime = Compose.Mime(d, new MailAddress(a.Email, await NameAsync(token, a.Email)));
        await Forbidden(a.Email, "send from", () => CallAsync(token, "https://gmail.googleapis.com/upload/gmail/v1/users/me/messages/send?uploadType=multipart", default, HttpMethod.Post,
            Upload(mime, d.ThreadId == null ? (object)new { } : new { threadId = d.ThreadId })));
        kick.TrySetResult(); // sync now, so it shows in Sent Items
    }

    // The display name Gmail has for the address, for From; none and recipients see the bare address.
    async Task<string> NameAsync(string token, string email)
    {
        try
        {
            using var s = await CallAsync(token, "settings/sendAs", default);
            return s.RootElement.GetProperty("sendAs").EnumerateArray()
                .Where(x => x.GetProperty("sendAsEmail").GetString()!.Equals(email, StringComparison.OrdinalIgnoreCase))
                .Select(x => x.TryGetProperty("displayName", out var n) ? n.GetString() : null).FirstOrDefault() ?? "";
        }
        catch (HttpRequestException) { return ""; }
    }

    // A message for Gmail's upload address, made afresh for each try: it takes the message as it is, up to 35 MB, so 25 MB of
    // files fit once encoded, with the JSON (thread id, or the draft around it) beside it.
    static Func<HttpContent> Upload(string mime, object json) => () =>
    {
        var message = new ByteArrayContent(Encoding.UTF8.GetBytes(mime));
        message.Headers.ContentType = new("message/rfc822");
        return new MultipartContent("related") { JsonContent.Create(json), message };
    };

    // An account signed in before Mailroom could write mail is asked to sign in again.
    static async Task Forbidden(string email, string what, Func<Task<JsonDocument>> call)
    {
        try { using var _ = await call(); }
        catch (HttpRequestException e) when (e.StatusCode == HttpStatusCode.Forbidden && e.Message.Contains("insufficient", StringComparison.OrdinalIgnoreCase))
        {
            throw new SignInNeededException($"To {what} {email}, choose Add account, then Gmail, and sign in once more.");
        }
    }

    static string? Header(JsonElement m, string name) => m.TryGetProperty("payload", out var p) && p.TryGetProperty("headers", out var hs)
        ? hs.EnumerateArray().Where(x => x.GetProperty("name").GetString()!.Equals(name, StringComparison.OrdinalIgnoreCase))
            .Select(x => x.GetProperty("value").GetString()).FirstOrDefault() : null;

    // One change to one message: read state, Flag (Gmail's star), or a move: "deleteditems" (Trash), "archive" (out of the inbox)
    // or a label folder, which leaves the label it is shown under. Stores the labels Gmail answers with.
    public async Task ChangeAsync(Msg m, bool? read, bool? flag, string? to)
    {
        var a = store.AccountOf(m.Id);
        var key = m.Id[(m.Id.LastIndexOf('/') + 1)..];
        var from = m.FolderId[(m.FolderId.IndexOf(':') + 1)..];
        List<string> add = [], remove = [];
        if (read != null) (read.Value ? remove : add).Add("UNREAD");
        if (flag != null) (flag.Value ? add : remove).Add("STARRED");
        if (to == "archive") remove.Add("INBOX");
        else if (to is not (null or "deleteditems"))
        {
            add.Add(to[(to.IndexOf(':') + 1)..]);
            if (from is "INBOX" or "SPAM" or "TRASH" || from.StartsWith("Label_")) remove.Add(from); // Sent, Drafts and Starred stay
        }
        try
        {
            var token = await TokenAsync(a.Email);
            using var d = to == "deleteditems"
                ? await CallAsync(token, $"messages/{key}/trash", default, HttpMethod.Post)
                : await CallAsync(token, $"messages/{key}/modify", default, HttpMethod.Post, new { addLabelIds = add, removeLabelIds = remove });
            var labels = d.RootElement.GetProperty("labelIds").EnumerateArray().Select(x => x.GetString()!).ToList();
            store.SaveCopies(a.Id, [(key, labels.Select(l => $"g{a.Id}:{l}"), m with { IsRead = !labels.Contains("UNREAD"), IsFlagged = labels.Contains("STARRED") })]);
        }
        catch (HttpRequestException e) when (e.StatusCode == HttpStatusCode.Forbidden && e.Message.Contains("insufficient", StringComparison.OrdinalIgnoreCase))
        {
            // Signed in before Mailroom could change mail: the stored sign-in is read-only.
            throw new SignInNeededException($"To change mail in {a.Email}, choose Add account, then Gmail, and sign in once more.");
        }
    }

    // First part of this type, depth first. ponytail: assumes UTF-8 parts, which covers almost all mail; read the charset when one shows up garbled
    static string? Part(JsonElement p, string type)
    {
        if (p.GetProperty("mimeType").GetString() == type && p.TryGetProperty("body", out var b) && b.TryGetProperty("data", out var data))
            return Encoding.UTF8.GetString(Convert.FromBase64String(Unpad(data.GetString()!)));
        return p.TryGetProperty("parts", out var parts) ? parts.EnumerateArray().Select(x => Part(x, type)).FirstOrDefault(x => x != null) : null;
    }

    async Task<string> TokenAsync(string email)
    {
        if (access.TryGetValue(email, out var t) && t.Until > DateTime.UtcNow) return t.Token;
        if (!Refreshes().TryGetValue(email, out var refresh)) throw new SignInNeededException("No Google sign-in stored for " + email);
        using var d = await TokenRequest(new() { ["refresh_token"] = refresh, ["grant_type"] = "refresh_token" });
        var at = d.RootElement.GetProperty("access_token").GetString()!;
        access[email] = (at, DateTime.UtcNow.AddSeconds(d.RootElement.GetProperty("expires_in").GetInt32() - 60), Granted(d.RootElement));
        return at;
    }

    // What a sign-in allows, from Google's token answer: one signed in before the calendar, or with Calendar unticked, cannot read it.
    static string Granted(JsonElement token) => token.TryGetProperty("scope", out var s) ? s.GetString() ?? "" : "";

    // Every minute: the calendars ticked in Google Calendar, from six weeks back to half a year ahead, and every open task.
    // ponytail: downloads that window afresh each time and swaps it in whole; Google's sync tokens if that ever costs too much
    async Task CalendarAsync(Account a, CancellationToken ct)
    {
        var token = await TokenAsync(a.Email);
        if (access[a.Email].Scope is { Length: > 0 } granted && !granted.Split(' ').Contains(CalendarScope)) // none said: Google's answer decides
            throw new SignInNeededException("Sign in again to show this calendar: Add account, then Gmail, and leave Calendar and Tasks ticked.");
        const string api = "https://www.googleapis.com/calendar/v3/", tasksApi = "https://tasks.googleapis.com/tasks/v1/";
        string Utc(int days) => DateTime.UtcNow.Date.AddDays(days).ToString("yyyy-MM-ddTHH:mm:ssZ", System.Globalization.CultureInfo.InvariantCulture);
        // Every page of a list, its items one by one.
        async Task<List<JsonElement>> All(string url)
        {
            var all = new List<JsonElement>();
            for (string? page = null; ;)
            {
                using var r = await CallAsync(token, url + (page == null ? "" : "&pageToken=" + Uri.EscapeDataString(page)), ct);
                if (r.RootElement.TryGetProperty("items", out var items)) all.AddRange(items.EnumerateArray().Select(x => x.Clone()));
                page = r.RootElement.TryGetProperty("nextPageToken", out var p) ? p.GetString() : null;
                if (page == null) return all;
            }
        }
        var events = new List<CalEvent>();
        foreach (var c in await All(api + "users/me/calendarList?maxResults=250&fields=items(id,summary,summaryOverride,selected),nextPageToken"))
        {
            if (!c.TryGetProperty("selected", out var shown) || !shown.GetBoolean()) continue;
            var id = c.GetProperty("id").GetString()!;
            var name = (c.TryGetProperty("summaryOverride", out var o) ? o : c.TryGetProperty("summary", out var s) ? s : default) is { ValueKind: JsonValueKind.String } n ? n.GetString()! : id;
            events.AddRange((await All($"{api}calendars/{Uri.EscapeDataString(id)}/events?singleEvents=true&maxResults=2500&timeMin={Utc(-42)}&timeMax={Utc(183)}&fields=items(id,status,summary,location,start,end),nextPageToken"))
                .Select(e => Cal.FromGoogle(a.Id, id, name, e)).OfType<CalEvent>());
        }
        var tasks = new List<TaskItem>();
        foreach (var l in await All(tasksApi + "users/@me/lists?maxResults=100&fields=items(id),nextPageToken"))
        {
            var id = l.GetProperty("id").GetString()!;
            tasks.AddRange((await All($"{tasksApi}lists/{Uri.EscapeDataString(id)}/tasks?showCompleted=false&maxResults=100&fields=items(id,title,notes,due),nextPageToken"))
                .Select(t => Cal.FromGoogleTask(a.Id, id, t)));
        }
        if (store.SaveCalendar(a.Id, events, tasks)) Changed?.Invoke();
    }

    // The calendar, when it is due, in its own try: a calendar that cannot be read never holds up mail.
    async Task CalendarWhenDueAsync(Account a, CancellationToken ct)
    {
        if (DateTime.UtcNow < calendarDue.GetValueOrDefault(a.Id)) return;
        calendarDue[a.Id] = DateTime.UtcNow.AddMinutes(1);
        var was = CalendarTrouble.GetValueOrDefault(a.Email);
        try
        {
            await CalendarAsync(a, ct);
            CalendarTrouble.TryRemove(a.Email, out _);
        }
        catch (SignInNeededException e) { CalendarTrouble[a.Email] = e.Message; }
        catch (HttpRequestException e) when (e.StatusCode == HttpStatusCode.Forbidden)
        {
            Log($"{a.Email} calendar: {e.Message}");
            CalendarTrouble[a.Email] = e.Message.Contains("insufficient", StringComparison.OrdinalIgnoreCase)
                ? "Sign in again to show this calendar: Add account, then Gmail, and leave Calendar and Tasks ticked."
                : "Google says no to the calendar. If the Google Calendar API or Google Tasks API is off in Mailroom's Google Cloud project, turn it on (README: Signing in to Gmail).";
        }
        catch (Exception e) when (e is not OperationCanceledException) { Log($"{a.Email} calendar: {e.Message}"); } // offline or busy: the stored calendar shows, tried again in a minute
        if (CalendarTrouble.GetValueOrDefault(a.Email) != was) Changed?.Invoke(); // the calendar shows the trouble, or stops showing it
    }

    async Task<JsonDocument> TokenRequest(Dictionary<string, string> f)
    {
        f["client_id"] = clientId;
        f["client_secret"] = clientSecret; // Google requires it for desktop clients; it is not treated as secret for installed apps
        using var res = await http.PostAsync("https://oauth2.googleapis.com/token", new FormUrlEncodedContent(f));
        if (res.StatusCode == HttpStatusCode.BadRequest) throw new SignInNeededException(await res.Content.ReadAsStringAsync()); // invalid_grant: revoked or expired
        res.EnsureSuccessStatusCode();
        return await JsonDocument.ParseAsync(await res.Content.ReadAsStreamAsync());
    }

    Dictionary<string, string> Refreshes()
    {
        var b = tokens.ReadData();
        return b.Length == 0 ? [] : JsonSerializer.Deserialize<Dictionary<string, string>>(b)!;
    }

    void SaveRefresh(string email, string refresh)
    {
        var all = Refreshes();
        all[email] = refresh;
        tokens.WriteData(JsonSerializer.SerializeToUtf8Bytes(all));
    }

    // json: an object sent as JSON, or a Func<HttpContent> that makes the body afresh for each try.
    async Task<JsonDocument> CallAsync(string token, string url, CancellationToken ct, HttpMethod? method = null, object? json = null)
    {
        for (int attempt = 0; ; attempt++)
        {
            using var req = new HttpRequestMessage(method ?? HttpMethod.Get, url) { Content = json switch { null => null, Func<HttpContent> make => make(), _ => JsonContent.Create(json) } };
            req.Headers.Authorization = new("Bearer", token);
            using var res = await http.SendAsync(req, ct);
            if (res.StatusCode == HttpStatusCode.NoContent || res.IsSuccessStatusCode && res.Content.Headers.ContentLength == 0) return JsonDocument.Parse("{}"); // a delete answers with nothing
            if (res.IsSuccessStatusCode) return await JsonDocument.ParseAsync(await res.Content.ReadAsStreamAsync(ct), cancellationToken: ct);
            var body = await res.Content.ReadAsStringAsync(ct);
            // Over the per-user quota (counted per minute): Gmail answers 429, or 403 "Quota exceeded" / rateLimitExceeded.
            // Wait 2, 4, 8, 16, 32 s (about a minute in all) and try again.
            var limited = res.StatusCode == HttpStatusCode.TooManyRequests || body.Contains("ratelimitexceeded", StringComparison.OrdinalIgnoreCase)
                || body.Contains("quota exceeded", StringComparison.OrdinalIgnoreCase);
            if (!limited || attempt == 5)
                throw new HttpRequestException($"{(int)res.StatusCode} {url.Split('?')[0]}: {body[..Math.Min(body.Length, 300)]}", null, res.StatusCode);
            await Task.Delay(TimeSpan.FromSeconds(2 << attempt), ct);
        }
    }

    internal static void Log(string line) => File.AppendAllText(Path.Combine(Paths.Data, "sync.log"), $"{DateTime.Now:yyyy-MM-dd HH:mm:ss} {line}{Environment.NewLine}");

    static string Form(Dictionary<string, string> f) => string.Join('&', f.Select(kv => kv.Key + "=" + Uri.EscapeDataString(kv.Value)));
    static string Base64Url(byte[] b) => Convert.ToBase64String(b).TrimEnd('=').Replace('+', '-').Replace('/', '_');
    static string Unpad(string s) { s = s.Replace('-', '+').Replace('_', '/'); return s.PadRight(s.Length + (4 - s.Length % 4) % 4, '='); }
}
