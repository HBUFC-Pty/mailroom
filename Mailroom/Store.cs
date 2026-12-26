using System.Collections.ObjectModel;
using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace Mailroom;

public record Account(long Id, string Email, string HomeId, bool Collapsed = false);
public record Folder(string Id, long AccountId, string Name, int Unread, bool Hidden = false);
// Sender is the name shown; SenderEmail the From address ("" for mail stored before addresses were kept). To: the names it
// went to, "" when not known. Outgoing: it is in Sent Items or Drafts. ToCc: who it went to, To and Cc, as Store.Pairs writes
// them; only sync fills it, for Store.People, and the lists read it back as "".
public record Msg(string Id, string Sender, string Subject, string Preview, DateTimeOffset Received, bool IsRead, long AccountId = 0, bool IsFlagged = false, string FolderId = "",
    string SenderEmail = "", string To = "", bool Outgoing = false, string ToCc = "")
{
    // Who a row names: for sent mail and drafts who it went to, as Outlook does; for the rest who sent it.
    public string Who => Outgoing && To != "" ? "To: " + To : Sender;

    // What a screen reader says for a row in the list.
    public override string ToString() => $"{Who}, {Subject}, {(IsRead ? "read" : "unread")}{(IsFlagged ? ", flagged" : "")}";
}

public static class Rows
{
    // Makes the shown list match items with the fewest row changes (gone rows out, new rows in, changed rows replaced),
    // so a list keeps its scroll position and does not redraw when sync or an action changes it. key tells rows apart.
    // update, when given, changes a kept row in place instead: a replaced row is a new row on screen, which a busy list
    // draws empty for a moment, so everything below it jumps.
    // ponytail: rescans for each new row, so a big reorder costs rows squared; fine for new mail arriving on top
    public static void Sync<T>(ObservableCollection<T> shown, List<T> items, Func<T, string> key, Action<T, T>? update = null)
    {
        var ids = items.Select(key).ToHashSet();
        for (int i = shown.Count - 1; i >= 0; i--) if (!ids.Contains(key(shown[i]))) shown.RemoveAt(i);
        for (int i = 0; i < items.Count; i++)
        {
            int j = i;
            while (j < shown.Count && key(shown[j]) != key(items[i])) j++;
            if (j == shown.Count) { shown.Insert(i, items[i]); continue; }
            if (j != i) shown.Move(j, i);
            if (update != null) update(shown[i], items[i]);
            else if (!Equals(shown[i], items[i])) shown[i] = items[i];
        }
    }
}

// All mail lives here, on this PC. The UI only ever reads from this; sync only ever writes to it.
public sealed class Store
{
    readonly string cs;

    public Store(string path)
    {
        cs = new SqliteConnectionStringBuilder { DataSource = path, Pooling = true }.ToString();
        Exec("""
            PRAGMA journal_mode=WAL;
            CREATE TABLE IF NOT EXISTS accounts(id INTEGER PRIMARY KEY, email TEXT NOT NULL, home_id TEXT NOT NULL UNIQUE);
            CREATE TABLE IF NOT EXISTS folders(id TEXT PRIMARY KEY, account_id INTEGER NOT NULL, name TEXT NOT NULL, delta TEXT);
            CREATE TABLE IF NOT EXISTS messages(n INTEGER PRIMARY KEY, id TEXT NOT NULL UNIQUE, folder_id TEXT NOT NULL,
                sender TEXT, subject TEXT, preview TEXT, received TEXT, is_read INTEGER NOT NULL DEFAULT 0, body TEXT);
            CREATE INDEX IF NOT EXISTS ix_msg_folder ON messages(folder_id, received DESC);
            CREATE VIRTUAL TABLE IF NOT EXISTS msg_fts USING fts5(sender, subject, preview, content='messages', content_rowid='n');
            CREATE TRIGGER IF NOT EXISTS msg_ai AFTER INSERT ON messages BEGIN
                INSERT INTO msg_fts(rowid, sender, subject, preview) VALUES (new.n, new.sender, new.subject, new.preview); END;
            CREATE TRIGGER IF NOT EXISTS msg_ad AFTER DELETE ON messages BEGIN
                INSERT INTO msg_fts(msg_fts, rowid, sender, subject, preview) VALUES ('delete', old.n, old.sender, old.subject, old.preview); END;
            CREATE TRIGGER IF NOT EXISTS msg_au AFTER UPDATE OF sender, subject, preview ON messages BEGIN
                INSERT INTO msg_fts(msg_fts, rowid, sender, subject, preview) VALUES ('delete', old.n, old.sender, old.subject, old.preview);
                INSERT INTO msg_fts(rowid, sender, subject, preview) VALUES (new.n, new.sender, new.subject, new.preview); END;
            CREATE TABLE IF NOT EXISTS trusted(address TEXT PRIMARY KEY COLLATE NOCASE);
            CREATE TABLE IF NOT EXISTS events(account_id INTEGER NOT NULL, id TEXT NOT NULL, calendar TEXT, title TEXT, start_at TEXT NOT NULL,
                end_at TEXT NOT NULL, all_day INTEGER NOT NULL, location TEXT, PRIMARY KEY(account_id, id));
            CREATE TABLE IF NOT EXISTS tasks(account_id INTEGER NOT NULL, id TEXT NOT NULL, title TEXT, due TEXT, notes TEXT, PRIMARY KEY(account_id, id));
            CREATE TABLE IF NOT EXISTS prefs(key TEXT PRIMARY KEY, value TEXT NOT NULL);
            """);
        AddColumn("folders", "hidden", "INTEGER NOT NULL DEFAULT 0");
        AddColumn("messages", "sender_email", "TEXT");
        AddColumn("messages", "files", "TEXT");
        // ponytail: added columns stand in for schema versions; user_version, below, counts the changes that add none
        AddColumn("accounts", "cursor", "TEXT");
        AddColumn("accounts", "collapsed", "INTEGER NOT NULL DEFAULT 0");
        AddColumn("messages", "unsub", "TEXT");
        if (AddColumn("messages", "recipients", "TEXT"))
            // Sent mail and drafts stored before recipients were kept: load those folders again, so they say who mail went to.
            // Only this PC's copy goes: sync never deletes on the server. A Gmail account goes back to filling ("fill:<history
            // id>"), where only these folders are not marked filled, and then carries on from the same history id.
            Exec("""
                DELETE FROM messages WHERE folder_id IN (SELECT id FROM folders WHERE name IN ('Sent Items', 'Drafts'));
                UPDATE folders SET delta = NULL WHERE name IN ('Sent Items', 'Drafts');
                UPDATE accounts SET cursor = 'fill:' || cursor WHERE cursor GLOB '[0-9]*';
                """);
        if (AddColumn("messages", "flagged", "INTEGER NOT NULL DEFAULT 0"))
            // Starred Gmail mail stored before this column: every copy of a message that has a Starred copy.
            Exec("UPDATE messages SET flagged = 1 WHERE substr(id, instr(id, '/') + 1) IN (SELECT substr(id, instr(id, '/') + 1) FROM messages WHERE folder_id GLOB 'g[0-9]*:STARRED')");
        if (AddColumn("messages", "to_cc", "TEXT"))
            // Sent mail stored before its addresses were kept: Sent Items loads again, as for recipients above, so the compose
            // window knows who mail goes to.
            Exec("""
                DELETE FROM messages WHERE folder_id IN (SELECT id FROM folders WHERE name = 'Sent Items');
                UPDATE folders SET delta = NULL WHERE name = 'Sent Items';
                UPDATE accounts SET cursor = 'fill:' || cursor WHERE cursor GLOB '[0-9]*';
                """);
        if (Query("PRAGMA user_version", r => r.GetInt64(0)).Single() == 0)
            // Gmail mail stored before GmailSync.Shown: a message in the bin or Spam is under its other labels too, such as a binned
            // draft in Drafts. Those copies go, from this PC only. They share its account and key: "g<account>:<label>/<key>".
            Exec("""
                DELETE FROM messages WHERE id NOT GLOB 'g[0-9]*:TRASH/*' AND id NOT GLOB 'g[0-9]*:SPAM/*'
                    AND substr(id, 1, instr(id, ':')) || substr(id, instr(id, '/')) IN (SELECT substr(id, 1, instr(id, ':')) || substr(id, instr(id, '/'))
                        FROM messages WHERE id GLOB 'g[0-9]*:TRASH/*' OR id GLOB 'g[0-9]*:SPAM/*');
                PRAGMA user_version = 1;
                """);
    }

    bool AddColumn(string table, string column, string type)
    {
        if (Query($"PRAGMA table_info({table})", r => r.GetString(1)).Contains(column)) return false;
        Exec($"ALTER TABLE {table} ADD COLUMN {column} {type}");
        return true;
    }

    public List<Account> Accounts() =>
        Query("SELECT id, email, home_id, collapsed FROM accounts ORDER BY id", r => new Account(r.GetInt64(0), r.GetString(1), r.GetString(2), r.GetInt64(3) != 0));

    // A collapsed account shows only its name in the folder pane. Only this PC knows.
    public void CollapseAccount(long accountId, bool collapse) => Exec("UPDATE accounts SET collapsed=$a WHERE id=$b", collapse ? 1 : 0, accountId);

    public void AddAccount(string email, string homeId) =>
        Exec("INSERT INTO accounts(email, home_id) VALUES($a, $b) ON CONFLICT(home_id) DO UPDATE SET email=$a", email, homeId);

    public Account AccountOf(string msgId) => Query("""
        SELECT a.id, a.email, a.home_id FROM messages m JOIN folders f ON f.id = m.folder_id JOIN accounts a ON a.id = f.account_id
        WHERE m.id = $a
        """, r => new Account(r.GetInt64(0), r.GetString(1), r.GetString(2)), msgId).Single();

    // Folder list from the server: add new ones, rename changed ones, drop deleted ones with their mail.
    public void SaveFolders(long accountId, IReadOnlyList<(string Id, string Name)> folders)
    {
        var keep = folders.Select(f => f.Id).ToHashSet();
        var gone = Query("SELECT id FROM folders WHERE account_id=$a", r => r.GetString(0), accountId).Where(id => !keep.Contains(id)).ToList();
        using var c = Open();
        using var tx = c.BeginTransaction();
        foreach (var (id, name) in folders)
            Cmd(c, tx, "INSERT INTO folders(id, account_id, name) VALUES($a, $b, $c) ON CONFLICT(id) DO UPDATE SET name=$c", id, accountId, name).ExecuteNonQuery();
        foreach (var id in gone)
        {
            Cmd(c, tx, "DELETE FROM messages WHERE folder_id=$a", id).ExecuteNonQuery();
            Cmd(c, tx, "DELETE FROM folders WHERE id=$a", id).ExecuteNonQuery();
        }
        tx.Commit();
    }

    static readonly string FolderOrder =
        "CASE name WHEN 'Inbox' THEN 0 WHEN 'Drafts' THEN 1 WHEN 'Sent Items' THEN 2 WHEN 'Archive' THEN 3 WHEN 'Deleted Items' THEN 4 ELSE 5 END, name";

    public List<Folder> Folders(long accountId) => Query($"""
        SELECT f.id, f.account_id, f.name, (SELECT count(*) FROM messages m WHERE m.folder_id = f.id AND m.is_read = 0), f.hidden
        FROM folders f WHERE f.account_id = $a ORDER BY {FolderOrder}
        """, r => new Folder(r.GetString(0), r.GetInt64(1), r.GetString(2), r.GetInt32(3), r.GetInt64(4) != 0), accountId);

    // Hidden folders sit in the [hidden] group of the folder pane. Only this PC knows: the server's folders do not change.
    public void HideFolder(string folderId, bool hide) => Exec("UPDATE folders SET hidden=$a WHERE id=$b", hide ? 1 : 0, folderId);

    // Senders whose pictures load without asking, by From address. Kept on this PC, for every account.
    public bool IsTrusted(string address) => address != "" && Query("SELECT 1 FROM trusted WHERE address=$a", r => 1, address).Count > 0;

    public void Trust(string address, bool trust) =>
        Exec(trust ? "INSERT OR IGNORE INTO trusted(address) VALUES($a)" : "DELETE FROM trusted WHERE address=$a", address);

    // Choices kept between starts, such as the message list's order.
    public string? Pref(string key) => Query("SELECT value FROM prefs WHERE key=$a", r => r.GetString(0), key).SingleOrDefault();

    public void SetPref(string key, string value) => Exec("INSERT OR REPLACE INTO prefs(key, value) VALUES($a, $b)", key, value);

    // Every copy of message $b in its account (Gmail keeps one row per label).
    const string Copies = """
        substr(id, instr(id, '/') + 1) = substr($b, instr($b, '/') + 1)
            AND folder_id IN (SELECT id FROM folders WHERE account_id = (SELECT f.account_id FROM messages m JOIN folders f ON f.id = m.folder_id WHERE m.id = $b))
        """;

    // The From address of a message stored before addresses were kept.
    public void SetSenderEmail(string msgId, string address) => Exec($"UPDATE messages SET sender_email=$a WHERE {Copies}", address, msgId);

    // The files on a message: null while Mailroom has not looked, empty when there are none.
    public List<Attachment>? Files(string msgId) =>
        Query("SELECT files FROM messages WHERE id=$a", r => r.IsDBNull(0) ? null : JsonSerializer.Deserialize<List<Attachment>>(r.GetString(0)), msgId).SingleOrDefault();

    public void SaveFiles(string msgId, IEnumerable<Attachment> files) => Exec($"UPDATE messages SET files=$a WHERE {Copies}", JsonSerializer.Serialize(files), msgId);

    // Each message in a folder with its read and flag state, to compare with the server's.
    public Dictionary<string, (bool Read, bool Flagged)> States(string folderId) =>
        Query("SELECT id, is_read, flagged FROM messages WHERE folder_id=$a", r => (Id: r.GetString(0), S: (r.GetInt64(1) != 0, r.GetInt64(2) != 0)), folderId)
            .ToDictionary(x => x.Id, x => x.S);

    public List<(string Id, string? Delta)> FolderDeltas(long accountId) =>
        Query("SELECT id, delta FROM folders WHERE account_id=$a", r => (r.GetString(0), r.IsDBNull(1) ? null : r.GetString(1)), accountId);

    public void ResetDelta(string folderId) => SetDelta(folderId, null);

    public void SetDelta(string folderId, string? delta) => Exec("UPDATE folders SET delta=$a WHERE id=$b", delta, folderId);

    const string MsgCols = "m.id, m.sender, m.subject, m.preview, m.received, m.is_read, f.account_id, m.flagged, m.folder_id, m.sender_email, m.recipients, f.name IN ('Sent Items', 'Drafts') FROM messages m JOIN folders f ON f.id = m.folder_id";

    // ponytail: first 2000 rows, add incremental loading when a folder view needs more
    public List<Msg> Messages(string folderId) =>
        Query($"SELECT {MsgCols} WHERE m.folder_id=$a ORDER BY m.received DESC LIMIT 2000", ToMsg, folderId);

    // All inboxes: every account's Inbox together, newest first.
    public List<Msg> Inbox() =>
        Query($"SELECT {MsgCols} WHERE f.name = 'Inbox' ORDER BY m.received DESC LIMIT 2000", ToMsg);

    public List<Msg> Search(string text)
    {
        // Each word becomes a quoted prefix term, so user input can never be read as FTS syntax.
        var q = string.Join(' ', text.Split(' ', StringSplitOptions.RemoveEmptyEntries).Select(t => "\"" + t.Replace("\"", "\"\"") + "\"*"));
        return q == "" ? [] : Query($"""
            SELECT {MsgCols}
            WHERE m.n IN (SELECT rowid FROM msg_fts WHERE msg_fts MATCH $a) ORDER BY m.received DESC LIMIT 500
            """, ToMsg, q);
    }

    public Msg? Message(string msgId) => Query($"SELECT {MsgCols} WHERE m.id=$a", ToMsg, msgId).SingleOrDefault();

    // Who mail goes to from here, To and Cc of everything in Sent Items: most messages first, then the most recent, each
    // with the newest name they were sent under. The accounts' own addresses are left out. For the compose window's suggestions.
    // ponytail: reads all of Sent Items when a compose window opens, milliseconds for thousands; keep counts in a table if that ever shows
    public List<Person> People()
    {
        var mine = Accounts().Select(a => a.Email).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var seen = new OrderedDictionary<string, Person>(StringComparer.OrdinalIgnoreCase);
        foreach (var json in Query("SELECT m.to_cc FROM messages m JOIN folders f ON f.id = m.folder_id WHERE f.name = 'Sent Items' AND m.to_cc IS NOT NULL ORDER BY m.received DESC", r => r.GetString(0)))
            foreach (var p in (JsonSerializer.Deserialize<string[][]>(json) ?? []).DistinctBy(p => p[1], StringComparer.OrdinalIgnoreCase).Where(p => !mine.Contains(p[1])))
                seen[p[1]] = seen.TryGetValue(p[1], out var had) ? had with { Sent = had.Sent + 1, Name = had.Name != "" ? had.Name : p[0] } : new(p[0], p[1], 1);
        return [.. seen.Values.OrderByDescending(p => p.Sent)];
    }

    // Who a stored message went to, To and Cc together, as an address box takes them: the demo's drafts open with it.
    public string SentTo(string msgId) => string.Join("; ", Query("SELECT to_cc FROM messages WHERE id=$a AND to_cc IS NOT NULL", r => r.GetString(0), msgId)
        .SelectMany(j => JsonSerializer.Deserialize<string[][]>(j) ?? []).Select(p => p[0] == "" ? p[1] : $"{p[0]} <{p[1]}>"));

    public string? Body(string msgId) => Query("SELECT body FROM messages WHERE id=$a", r => r.IsDBNull(0) ? null : r.GetString(0), msgId).SingleOrDefault();

    public void SaveBody(string msgId, string html) => Exec("UPDATE messages SET body=$a WHERE id=$b", html, msgId);

    // How to leave the list a message came from (Unsubscribe.Ways), "done" once left, null until its headers are read.
    // Mail in Junk or Spam offers none: unsubscribing from spam tells the spammer the address is read.
    public string? Unsub(string msgId) => Query("""
        SELECT CASE WHEN f.name IN ('Junk Email', 'Spam') THEN '' ELSE m.unsub END FROM messages m LEFT JOIN folders f ON f.id = m.folder_id WHERE m.id=$a
        """, r => r.IsDBNull(0) ? null : r.GetString(0), msgId).SingleOrDefault();

    public void SetUnsub(string msgId, string ways) => Exec("UPDATE messages SET unsub=$a WHERE id=$b", ways, msgId);

    // An account's newest Inbox mail whose text is not on this PC yet, newest first, for sync to fetch before it is opened.
    // ponytail: the newest 50 only; older mail is fetched when opened, as before
    public List<string> Unfetched(long accountId) => Query("""
        SELECT id FROM (SELECT m.id, m.body IS NULL AS missing FROM messages m JOIN folders f ON f.id = m.folder_id
            WHERE f.account_id=$a AND f.name='Inbox' ORDER BY m.received DESC LIMIT 50) WHERE missing
        """, r => r.GetString(0), accountId);

    // Applies one page of a Graph mailFolders/{id}/messages/delta response. Returns how many rows changed.
    public int ApplyDelta(string folderId, JsonElement page)
    {
        using var c = Open();
        using var tx = c.BeginTransaction();
        int n = 0;
        foreach (var m in page.GetProperty("value").EnumerateArray())
        {
            var id = m.GetProperty("id").GetString()!;
            if (m.TryGetProperty("@removed", out _))
                // Only from this folder: a move shows up as removed here and added in the other folder, in either order.
                n += Cmd(c, tx, "DELETE FROM messages WHERE id=$a AND folder_id=$b", id, folderId).ExecuteNonQuery();
            else
                n += Cmd(c, tx, """
                    INSERT INTO messages(id, folder_id, sender, subject, preview, received, is_read, flagged, sender_email, recipients, to_cc) VALUES($a, $b, $c, $d, $e, $f, coalesce($g, 0), coalesce($h, 0), $i, $j, $k)
                    ON CONFLICT(id) DO UPDATE SET folder_id=$b, sender=coalesce($c, sender), subject=coalesce($d, subject),
                        preview=coalesce($e, preview), received=coalesce($f, received), is_read=coalesce($g, is_read), flagged=coalesce($h, flagged),
                        sender_email=coalesce($i, sender_email), recipients=coalesce($j, recipients), to_cc=coalesce($k, to_cc)
                    """, id, folderId, Sender(m), Str(m, "subject"), Str(m, "bodyPreview"), Str(m, "receivedDateTime"),
                    m.TryGetProperty("isRead", out var r) ? (r.GetBoolean() ? 1 : 0) : null,
                    m.TryGetProperty("flag", out var fl) && fl.ValueKind == JsonValueKind.Object && Str(fl, "flagStatus") is { } fs ? (fs == "flagged" ? 1 : 0) : null,
                    m.TryGetProperty("from", out var fr) && fr.ValueKind == JsonValueKind.Object && fr.TryGetProperty("emailAddress", out var fa) ? Str(fa, "address") : null,
                    m.TryGetProperty("toRecipients", out var to) && to.ValueKind == JsonValueKind.Array
                        ? string.Join(", ", to.EnumerateArray().Select(x => x.TryGetProperty("emailAddress", out var xa) ? Name(xa) : null).Where(x => !string.IsNullOrEmpty(x)))
                        : null, ToCc(m)).ExecuteNonQuery();
        }
        if (page.TryGetProperty("@odata.deltaLink", out var link))
            Cmd(c, tx, "UPDATE folders SET delta=$a WHERE id=$b", link.GetString(), folderId).ExecuteNonQuery();
        tx.Commit();
        return n;
    }

    // One message as Graph returns it after a change or a move, written into the folder it is in now.
    public void ApplyOne(string folderId, string messageJson)
    {
        using var d = JsonDocument.Parse($"{{\"value\":[{messageJson}]}}");
        ApplyDelta(folderId, d.RootElement);
    }

    // Gmail: one message can carry several labels, so it gets one row per label folder, id "<folder id>/<key>".
    // Each item replaces every copy of that key in the account; M == null means the message is gone. A cached body carries over.
    // ponytail: copies show twice in search; a message-to-folder link table removes that if it bothers anyone
    public int SaveCopies(long accountId, IEnumerable<(string Key, IEnumerable<string> FolderIds, Msg? M)> items)
    {
        using var c = Open();
        using var tx = c.BeginTransaction();
        var folders = new HashSet<string>();
        using (var r = Cmd(c, tx, "SELECT id FROM folders WHERE account_id=$a", accountId).ExecuteReader())
            while (r.Read()) folders.Add(r.GetString(0));
        int n = 0;
        foreach (var (key, folderIds, m) in items)
        {
            const string Mine = "folder_id IN (SELECT id FROM folders WHERE account_id=$a) AND id LIKE '%/' || $b";
            var body = Cmd(c, tx, $"SELECT body FROM messages WHERE {Mine} AND body IS NOT NULL LIMIT 1", accountId, key).ExecuteScalar();
            var from = m?.SenderEmail is { Length: > 0 } e ? e : Cmd(c, tx, $"SELECT sender_email FROM messages WHERE {Mine} AND sender_email != '' LIMIT 1", accountId, key).ExecuteScalar();
            var files = Cmd(c, tx, $"SELECT files FROM messages WHERE {Mine} AND files IS NOT NULL LIMIT 1", accountId, key).ExecuteScalar();
            var to = m?.To is { Length: > 0 } t ? t : Cmd(c, tx, $"SELECT recipients FROM messages WHERE {Mine} AND recipients != '' LIMIT 1", accountId, key).ExecuteScalar();
            n += Cmd(c, tx, $"DELETE FROM messages WHERE {Mine}", accountId, key).ExecuteNonQuery();
            if (m == null) continue;
            foreach (var f in folderIds.Where(folders.Contains))
                n += Cmd(c, tx, "INSERT INTO messages(id, folder_id, sender, subject, preview, received, is_read, body, flagged, sender_email, files, recipients, to_cc) VALUES($a, $b, $c, $d, $e, $f, $g, $h, $i, $j, $k, $l, $m)",
                    f + "/" + key, f, m.Sender, m.Subject, m.Preview, m.Received.UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ssZ"), m.IsRead ? 1 : 0, body, m.IsFlagged ? 1 : 0, from, files, to,
                    m.ToCc == "" ? null : m.ToCc).ExecuteNonQuery();
        }
        tx.Commit();
        return n;
    }

    // An account's calendar and tasks as the server has them now, in place of what was stored. Says whether anything changed.
    public bool SaveCalendar(long accountId, List<CalEvent> events, List<TaskItem> tasks)
    {
        events = events.DistinctBy(e => e.Id).OrderBy(e => e.Id, StringComparer.Ordinal).ToList();
        tasks = tasks.DistinctBy(t => t.Id).OrderBy(t => t.Id, StringComparer.Ordinal).ToList();
        if (Query($"SELECT {EventCols} FROM events WHERE account_id=$a", ToEvent, accountId).OrderBy(e => e.Id, StringComparer.Ordinal).SequenceEqual(events)
            && Query("SELECT id, account_id, title, due, notes, 0 FROM tasks WHERE account_id=$a", ToTask, accountId).OrderBy(t => t.Id, StringComparer.Ordinal).SequenceEqual(tasks)) return false;
        using var c = Open();
        using var tx = c.BeginTransaction();
        Cmd(c, tx, "DELETE FROM events WHERE account_id=$a", accountId).ExecuteNonQuery();
        Cmd(c, tx, "DELETE FROM tasks WHERE account_id=$a", accountId).ExecuteNonQuery();
        foreach (var e in events)
            Cmd(c, tx, "INSERT INTO events(account_id, id, calendar, title, start_at, end_at, all_day, location) VALUES($a, $b, $c, $d, $e, $f, $g, $h)",
                accountId, e.Id, e.Calendar, e.Title, At(e.Start, e.AllDay), At(e.End, e.AllDay), e.AllDay ? 1 : 0, e.Location).ExecuteNonQuery();
        foreach (var t in tasks)
            Cmd(c, tx, "INSERT INTO tasks(account_id, id, title, due, notes) VALUES($a, $b, $c, $d, $e)", accountId, t.Id, t.Title, t.Due is { } d ? At(d, true) : null, t.Detail).ExecuteNonQuery();
        tx.Commit();
        return true;
    }

    // Events that overlap the days from, up to to. All-day events keep their dates; timed ones are stored in UTC, so the
    // text comparison is a day wider on each side and the exact cut is made here.
    public List<CalEvent> Events(DateTime from, DateTime to) =>
        Query($"SELECT {EventCols} FROM events WHERE start_at < $a AND end_at > $b ORDER BY start_at", ToEvent, At(to.AddDays(1), true), At(from.AddDays(-1), true))
            .Where(e => e.Start < to && e.End > from).ToList();

    // Every task: Google's, then flagged mail, once per message (Gmail keeps a copy per label), none that is in the bin or spam.
    public List<TaskItem> Tasks() => Query("""
        SELECT id, account_id, title, due, notes, 0 FROM tasks
        UNION ALL
        SELECT min(m.id), f.account_id, m.subject, NULL, m.sender, 1 FROM messages m JOIN folders f ON f.id = m.folder_id WHERE m.flagged = 1
            GROUP BY f.account_id, substr(m.id, instr(m.id, '/') + 1) HAVING max(f.name IN ('Deleted Items', 'Junk Email', 'Spam')) = 0
        """, ToTask);

    const string EventCols = "id, account_id, calendar, title, start_at, end_at, all_day, location";

    static string At(DateTime t, bool day) => day ? t.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture)
        : t.ToUniversalTime().ToString("yyyy-MM-ddTHH:mm:ssZ", System.Globalization.CultureInfo.InvariantCulture);

    static DateTime FromAt(string s) => s.Length == 10
        ? DateTime.ParseExact(s, "yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture)
        : DateTime.Parse(s, System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.AdjustToUniversal).ToLocalTime();

    static CalEvent ToEvent(SqliteDataReader r) => new(r.GetString(0), r.GetInt64(1), r.IsDBNull(2) ? "" : r.GetString(2), r.IsDBNull(3) ? "" : r.GetString(3),
        FromAt(r.GetString(4)), FromAt(r.GetString(5)), r.GetInt64(6) != 0, r.IsDBNull(7) ? "" : r.GetString(7));

    static TaskItem ToTask(SqliteDataReader r) => new(r.GetString(0), r.GetInt64(1), r.IsDBNull(2) ? "(no subject)" : r.GetString(2),
        r.IsDBNull(3) ? null : FromAt(r.GetString(3)), r.IsDBNull(4) ? "" : r.GetString(4), r.GetInt64(5) != 0);

    // Per-account sync position (Gmail history id).
    public string? Cursor(long accountId) => Query("SELECT cursor FROM accounts WHERE id=$a", r => r.IsDBNull(0) ? null : r.GetString(0), accountId).Single();

    public void SetCursor(long accountId, string? cursor) => Exec("UPDATE accounts SET cursor=$a WHERE id=$b", cursor, accountId);

    // Sample mailbox for `Mailroom.exe --demo`, loaded through the same path real sync uses.
    public void SeedDemo()
    {
        if (Accounts().Count > 0) return;
        AddAccount("demo@example.com", "demo");
        // Graph's well-known folder names as ids, so Delete and Archive find their folders here the way they do on the server.
        SaveFolders(1, [("inbox", "Inbox"), ("drafts", "Drafts"), ("sentitems", "Sent Items"), ("archive", "Archive"), ("deleteditems", "Deleted Items")]);
        var now = DateTimeOffset.UtcNow;
        string M(int i, string from, string subject, string preview, double hoursAgo, bool read) => DemoMsg($"demo{i}", from, subject, preview, now.AddHours(-hoursAgo), read);
        var page = $$"""{"value":[{{string.Join(',',
            M(1, "Weekly planning", "Agenda for Monday", "Three items this week: the fixtures list, kit order and the new booking page.", 0.2, false),
            M(2, "Ticket desk", "Your booking is confirmed", "Thanks for booking. Your reference is DEMO-1042.", 1.5, false),
            M(3, "Kit supplier", "Quote for 40 training tops", "Please find the quote attached. Prices hold until the end of the month.", 5, true),
            M(4, "Groundskeeper", "Pitch 2 closed on Saturday", "We are resting pitch 2 this weekend. Pitch 1 and 3 are open as normal.", 26, true),
            M(5, "Newsletter", "This month in local football", "Results, fixtures and a look at the new under-12 league.", 50, true),
            M(6, "Accounts", "Invoice 2026-118 paid", "Payment received with thanks. A receipt is attached.", 75, true))}}],"@odata.deltaLink":"demo"}""";
        using var doc = JsonDocument.Parse(page);
        ApplyDelta("inbox", doc.RootElement);
        // Sent mail, for the compose window to suggest people from: Ana 3 messages, Ben 2, the rest 1 each, Femi longest ago.
        (string, string) P(string name) => (name, name.Split(' ')[0].ToLowerInvariant() + "@club.example");
        string S(int i, string subject, double hoursAgo, params string[] to) => DemoMsg($"sent-demo{i}", "demo@example.com", subject, "", now.AddHours(-hoursAgo), true, to.Select(P));
        using var sent = JsonDocument.Parse($$"""{"value":[{{string.Join(',',
            S(1, "Lift to the away game", 3, "Ana Smith", "Ben Jones"), S(2, "Team sheet for Sunday", 20, "Ana Smith"),
            S(3, "Training times", 30, "Ana Smith", "Ben Jones", "Cara Lee"), S(4, "Referee for Saturday", 50, "Dan Moss", "Eve Hart"),
            S(5, "Thanks for the photos", 70, "Femi Ade"))}}],"@odata.deltaLink":"demo"}""");
        ApplyDelta("sentitems", sent.RootElement);
        // A draft to open, finish and send, to someone new: sending it leaves who is suggested first as it was.
        ApplyOne("drafts", DemoMsg("draft-demo1", "demo@example.com", "Minibus for the away game", "Hi Gus, can you drive the minibus on Saturday?", now.AddHours(-2), true, [P("Gus Field")]));
        SaveBody("draft-demo1", "<p>Hi Gus,</p><p>Can you drive the minibus on Saturday?</p>");
        SaveFiles("draft-demo1", []);
        SaveBody("demo1", "<p>Hi all,</p><p>Three items for Monday:</p><ol><li>Fixtures list</li><li>Kit order</li><li>The new booking page</li></ol><p>See you at 9.</p><img src=\"https://example.com/tracker.png\" alt=\"Remote picture (blocked)\">");
        // A receipt with a dark design of its own, as big senders send: the dark reading pane shows it in that design (MailLook).
        SaveBody("demo2", "<style>.card{background:#f2f2f2;color:#111;padding:16px 24px}.big{font-size:28px;font-weight:700}"
            + "@media (prefers-color-scheme: dark){.card{background:#1f1f1f!important;color:#fff!important}}</style>"
            + "<div class=card><p class=big>Your booking is confirmed</p><p>Thanks for booking. Your reference is DEMO-1042.</p></div>");
        Attachment Pdf(string name, string text) { var b = DemoPdf(text); return new("2", name, "application/pdf", b.Length, b); }
        SaveFiles("demo3", [Pdf("Quote 40 training tops.pdf", "Quote: 40 training tops")]);
        SaveFiles("demo6", [Pdf("Receipt 2026-118.pdf", "Receipt for invoice 2026-118: paid")]);
        foreach (var id in new[] { "demo1", "demo2", "demo4", "demo5" }) SaveFiles(id, []);
        // Two lists to leave: the newsletter by email (which the demo files in Sent Items), the ticket desk in one click (pretended).
        foreach (var id in new[] { "demo1", "demo3", "demo4", "demo6" }) SetUnsub(id, "");
        SetUnsub("demo5", Unsubscribe.Ways("<mailto:unsubscribe@example.com?subject=Unsubscribe>, <https://example.com/leave>", null));
        SetUnsub("demo2", Unsubscribe.Ways("<https://example.com/unsubscribe/demo>", "List-Unsubscribe=One-Click"));
        // The demo calendar, around the day the sample mailbox is made: two events that overlap today, a meeting tomorrow, a
        // tournament all day, a task due in two days and one with no date.
        var today = DateTime.Today;
        SaveCalendar(1, [
            new("club/training", 1, "Club", "Training", today.AddHours(18), today.AddHours(19.5), false, "Pitch 1"),
            new("club/fitting", 1, "Club", "Kit fitting", today.AddHours(18.5), today.AddHours(19), false, "Clubhouse"),
            new("club/committee", 1, "Club", "Committee meeting", today.AddDays(1).AddHours(19), today.AddDays(1).AddHours(20), false, "Clubhouse"),
            new("club/tournament", 1, "Club", "Under-12 tournament", today.AddDays(3), today.AddDays(4), true),
        ], [new("tasks/minibus", 1, "Book the minibus", null, "For the away game"), new("tasks/kit", 1, "Send the kit order", today.AddDays(2))]);
    }

    // ponytail: a one-page PDF with no xref table, which PDF readers rebuild; enough for sample mail
    static byte[] DemoPdf(string text)
    {
        var content = $"BT /F1 24 Tf 72 760 Td ({text}) Tj ET";
        return System.Text.Encoding.ASCII.GetBytes($"""
            %PDF-1.4
            1 0 obj <</Type /Catalog /Pages 2 0 R>> endobj
            2 0 obj <</Type /Pages /Kids [3 0 R] /Count 1>> endobj
            3 0 obj <</Type /Page /Parent 2 0 R /MediaBox [0 0 595 842] /Contents 4 0 R /Resources <</Font <</F1 5 0 R>>>>>> endobj
            4 0 obj <</Length {content.Length}>> stream
            {content}
            endstream endobj
            5 0 obj <</Type /Font /Subtype /Type1 /BaseFont /Helvetica>> endobj
            trailer <</Root 1 0 R>>
            %%EOF
            """);
    }

    // One new unread sample message in the demo Inbox (Mailroom.exe --demo --demo-arrivals).
    public void DemoArrival() =>
        ApplyOne("inbox", DemoMsg($"new{DateTime.UtcNow.Ticks}", "Booking desk", "New booking request", "A booking request for Saturday has come in.", DateTimeOffset.UtcNow, false));

    // A message sent from the demo mailbox, in its Sent Items, or saved in its Drafts; the list shows who it goes to, as Outlook
    // does. ponytail: a draft keeps who it goes to as far as To parses, and not Cc or Bcc; the demo's drafts need no more
    public void DemoSent(Draft d, string folder = "sentitems")
    {
        var id = $"{folder}{DateTime.UtcNow.Ticks}";
        var preview = string.Join(' ', d.Text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        List<System.Net.Mail.MailAddress> to;
        try { to = Compose.Parse(d.To); } catch (FormatException) { to = []; }
        ApplyOne(folder, DemoMsg(id, "demo@example.com", d.Subject == "" ? "(no subject)" : d.Subject, preview[..Math.Min(preview.Length, 255)], DateTimeOffset.UtcNow, true,
            to.Select(a => (a.DisplayName, a.Address))));
        SaveBody(id, d.Html);
        SaveFiles(id, (d.Files ?? []).Select((f, i) => f with { Id = $"{i + 1}" }));
    }

    static string DemoMsg(string id, string from, string subject, string preview, DateTimeOffset received, bool read, IEnumerable<(string Name, string Address)>? to = null) =>
        JsonSerializer.Serialize(new Dictionary<string, object>
        {
            ["id"] = id, ["subject"] = subject, ["bodyPreview"] = preview, ["isRead"] = read,
            ["receivedDateTime"] = received.ToString("yyyy-MM-ddTHH:mm:ssZ"),
            ["from"] = new { emailAddress = new { name = from, address = "sender@example.com" } },
            ["toRecipients"] = (to ?? []).Select(a => new { emailAddress = new { name = a.Name, address = a.Address } }),
        });

    static string? Str(JsonElement e, string name) => e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    // Who a message went to as kept for People: [["Ana Smith","ana@club.example"],["","ben@club.example"]].
    public static string Pairs(IEnumerable<(string? Name, string? Address)> people) =>
        JsonSerializer.Serialize(people.Where(p => p.Address?.Contains('@') == true).Select(p => new[] { p.Name ?? "", p.Address! }));

    // To and Cc in Graph's shape as Pairs, or null when a change leaves both out.
    static string? ToCc(JsonElement m)
    {
        var people = new List<(string?, string?)>();
        var any = false;
        foreach (var field in new[] { "toRecipients", "ccRecipients" })
            if (m.TryGetProperty(field, out var list) && list.ValueKind == JsonValueKind.Array)
            {
                any = true;
                people.AddRange(list.EnumerateArray().Select(x => x.TryGetProperty("emailAddress", out var a) ? (Str(a, "name"), Str(a, "address")) : (null, null)));
            }
        return any ? Pairs(people) : null;
    }

    // An address in Graph's shape: its name, or the address when it has none.
    static string? Name(JsonElement a) => Str(a, "name") is { Length: > 0 } name ? name : Str(a, "address");

    static string? Sender(JsonElement m) =>
        m.TryGetProperty("from", out var f) && f.ValueKind == JsonValueKind.Object && f.TryGetProperty("emailAddress", out var a) ? Name(a) : null;

    static Msg ToMsg(SqliteDataReader r) => new(r.GetString(0), r.IsDBNull(1) ? "" : r.GetString(1), r.IsDBNull(2) ? "(no subject)" : r.GetString(2),
        r.IsDBNull(3) ? "" : r.GetString(3), r.IsDBNull(4) ? default : DateTimeOffset.Parse(r.GetString(4)), r.GetInt64(5) != 0, r.GetInt64(6),
        r.GetInt64(7) != 0, r.GetString(8), r.IsDBNull(9) ? "" : r.GetString(9), r.IsDBNull(10) ? "" : r.GetString(10), r.GetInt64(11) != 0);

    SqliteConnection Open() { var c = new SqliteConnection(cs); c.Open(); return c; }

    static SqliteCommand Cmd(SqliteConnection c, SqliteTransaction? tx, string sql, params object?[] args)
    {
        var cmd = c.CreateCommand();
        cmd.CommandText = sql;
        cmd.Transaction = tx;
        for (int i = 0; i < args.Length; i++) cmd.Parameters.AddWithValue("$" + (char)('a' + i), args[i] ?? DBNull.Value);
        return cmd;
    }

    int Exec(string sql, params object?[] args) { using var c = Open(); return Cmd(c, null, sql, args).ExecuteNonQuery(); }

    List<T> Query<T>(string sql, Func<SqliteDataReader, T> map, params object?[] args)
    {
        using var c = Open();
        using var r = Cmd(c, null, sql, args).ExecuteReader();
        var list = new List<T>();
        while (r.Read()) list.Add(map(r));
        return list;
    }
}
