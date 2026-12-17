using System.Net;
using System.Net.Mail;
using System.Text;

namespace Mailroom;

// A message to send. Html is the body as written; Text is the same as plain text, for mail programs that show no HTML.
public sealed record Draft(long AccountId, string To, string Cc, string Bcc, string Subject, string Html, string Text = "",
    string? InReplyTo = null, string? References = null, string? ThreadId = null, IReadOnlyList<Attachment>? Files = null);

// Someone mail was sent to, and how many messages went to them (Store.People): a suggestion under an address box.
public sealed record Person(string Name, string Address, int Sent)
{
    public string Shown => Name != "" ? Name : Address;
    public bool Named => Name != "";
    public override string ToString() => Name != "" ? $"{Name}, {Address}" : Address; // what a screen reader says for it
}

// The message being answered or forwarded, or a draft being finished, as its headers have it. Files, for a forward or a
// draft, may come without their data: the compose window opens at once and fetches it before Send or Save. Bcc and
// In-Reply-To only count for a draft: they are its own, to send as they are.
public sealed record Original(string From, string ReplyTo, string To, string Cc, string Subject, DateTimeOffset Sent, string Html,
    string? MessageId = null, string? References = null, string? ThreadId = null, IReadOnlyList<Attachment>? Files = null,
    string Bcc = "", string? InReplyTo = null);

// What goes into a new mail, a reply or a forward, and the message as it is sent. No UI here, so check/ can test it.
public static class Compose
{
    public enum Kind { New, Reply, ReplyAll, Forward, Draft }

    // Outlook style: RE: or FW: once, the original under a From/Sent/To/Subject block, you left out of Reply all,
    // and an answer to your own mail going to the people it went to. A draft opens as it was saved, still in the
    // conversation it answers (Gmail's thread goes with it only then: new mail starts its own).
    public static Draft Start(Kind kind, long accountId, string me, Original? o)
    {
        if (o == null || kind == Kind.New) return new(accountId, "", "", "", "", "<div><br></div>");
        if (kind == Kind.Draft)
            return new(accountId, o.To, o.Cc, o.Bcc, o.Subject, o.Html, InReplyTo: o.InReplyTo, References: o.References,
                ThreadId: string.IsNullOrWhiteSpace(o.InReplyTo) ? null : o.ThreadId, Files: o.Files);
        if (kind == Kind.Forward) return new(accountId, "", "", "", Prefix("FW: ", o.Subject, "fw:", "fwd:"), Quote(o), Files: o.Files);
        var target = o.ReplyTo != "" ? o.ReplyTo : o.From;
        if (IsOnly(target, me)) target = o.To;
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (kind == Kind.ReplyAll) seen.Add(me);
        var to = Join(kind == Kind.ReplyAll ? [target, o.To] : [target], seen);
        var cc = kind == Kind.ReplyAll ? Join([o.Cc], seen) : "";
        return new(accountId, to, cc, "", Prefix("RE: ", o.Subject, "re:"), Quote(o),
            InReplyTo: o.MessageId, References: $"{o.References} {o.MessageId}".Trim(), ThreadId: o.ThreadId);
    }

    // The page a message is sent as: what was written, in the compose window's font.
    public static string Page(string html) =>
        $"<html><head><meta charset=\"utf-8\"></head><body><div style=\"font-family:'Segoe UI',Arial,sans-serif;font-size:14px\">{html}</div></body></html>";

    // Why a message cannot be sent as it is, or null.
    public static string? Check(Draft d)
    {
        int count;
        try { count = Parse(d.To).Count + Parse(d.Cc).Count + Parse(d.Bcc).Count; }
        catch (FormatException) { return "Check the addresses: each one looks like name@example.com, with ; between them."; }
        if (count == 0) return "Add who it goes to.";
        var size = (d.Files ?? []).Sum(f => f.Size);
        return size > Files.MaxSend ? $"The files come to {Files.Size(size)}; Mailroom sends up to {Files.Size(Files.MaxSend)}." : null;
    }

    // "a@x.example; Name <b@x.example>, c@x.example": ; or , between addresses. Throws FormatException on one that is not an address.
    public static List<MailAddress> Parse(string field)
    {
        var s = field.Replace(';', ',').Trim().Trim(',');
        var c = new MailAddressCollection();
        if (s != "") c.Add(s);
        return [.. c];
    }

    // Who to suggest for the address being typed in a box (what follows its last ; or ,), from people ranked as Store.People
    // ranks them: with nothing typed yet the 5 that mail goes to most, else up to 8 whose address, name or a word of the name
    // starts with what was typed. Anyone already in the box is left out, and so is an address typed in full: nothing is left
    // to fill in, and an open list would take the click meant for the box below.
    public static List<Person> Suggest(IReadOnlyList<Person> people, string field)
    {
        var cut = field.LastIndexOfAny([';', ',']);
        var typed = field[(cut + 1)..].Trim();
        var already = field[..Math.Max(cut, 0)].Split([';', ',']).Select(s => MailAddress.TryCreate(s.Trim(), out var a) ? a.Address : "").Append(typed).ToHashSet(StringComparer.OrdinalIgnoreCase);
        return [.. people.Where(p => !already.Contains(p.Address) && (typed == "" || Starts(p, typed))).Take(typed == "" ? 5 : 8)];
    }

    static bool Starts(Person p, string typed) =>
        p.Address.StartsWith(typed, StringComparison.OrdinalIgnoreCase) || p.Name.StartsWith(typed, StringComparison.OrdinalIgnoreCase)
        || p.Name.Split([' ', '-', '.', ',', '(', ')', '"', '\'']).Any(w => w.StartsWith(typed, StringComparison.OrdinalIgnoreCase));

    // The box with the address being typed swapped for the person picked, and ; after it for the next one.
    public static string Pick(string field, Person p)
    {
        var cut = field.LastIndexOfAny([';', ',']);
        return field[..(cut + 1)] + (cut >= 0 ? " " : "") + (MailAddress.TryCreate(p.Address, p.Name, out var a) ? Show(a) : p.Address) + "; ";
    }

    // The whole message for Gmail's send call (RFC 5322): Bcc stays in, Gmail delivers to it and takes it out of what others get.
    // With files, the text and HTML go first inside multipart/mixed, then each file. A draft may hold an address still being
    // typed: an address box that does not parse goes in as typed, so it comes back that way (a send checks them first).
    public static string Mime(Draft d, MailAddress from)
    {
        var b = "mailroom-" + Guid.NewGuid().ToString("N");
        var mix = b + "-mixed";
        var files = d.Files ?? [];
        var m = new StringBuilder();
        void H(string name, string? value) { if (!string.IsNullOrWhiteSpace(value)) m.Append(name).Append(": ").Append(value).Append("\r\n"); }
        string Base64(byte[] data) => Convert.ToBase64String(data, Base64FormattingOptions.InsertLineBreaks);
        H("From", Address(from));
        H("To", Addresses(d.To));
        H("Cc", Addresses(d.Cc));
        H("Bcc", Addresses(d.Bcc));
        H("Subject", Words(d.Subject));
        H("In-Reply-To", OneLine(d.InReplyTo));
        H("References", OneLine(d.References));
        H("MIME-Version", "1.0");
        if (files.Count > 0)
        {
            H("Content-Type", $"multipart/mixed; boundary=\"{mix}\"");
            m.Append($"\r\n--{mix}\r\nContent-Type: multipart/alternative; boundary=\"{b}\"\r\n");
        }
        else H("Content-Type", $"multipart/alternative; boundary=\"{b}\"");
        foreach (var (type, body) in new[] { ("text/plain", d.Text), ("text/html", d.Html) })
            m.Append($"\r\n--{b}\r\nContent-Type: {type}; charset=utf-8\r\nContent-Transfer-Encoding: base64\r\n\r\n").Append(Base64(Encoding.UTF8.GetBytes(body)));
        m.Append($"\r\n--{b}--\r\n");
        if (files.Count == 0) return m.ToString();
        foreach (var f in files)
            m.Append($"\r\n--{mix}\r\nContent-Type: {OneLine(f.Type)}; {Param("name", f.Name)}\r\nContent-Disposition: attachment; {Param("filename", f.Name)}\r\n")
                .Append("Content-Transfer-Encoding: base64\r\n\r\n").Append(Base64(f.Data ?? []));
        return m.Append($"\r\n--{mix}--\r\n").ToString();
    }

    // name="Plan.pdf", or for other languages name*=utf-8''%C3%9C... (RFC 2231), which mail programs read back whole.
    static string Param(string key, string value)
    {
        value = OneLine(value)!;
        return Ascii(value) ? $"{key}=\"{value.Replace("\\", "\\\\").Replace("\"", "\\\"")}\"" : $"{key}*=utf-8''{Uri.EscapeDataString(value)}";
    }

    static string Prefix(string prefix, string subject, params string[] already) =>
        already.Any(p => subject.TrimStart().StartsWith(p, StringComparison.OrdinalIgnoreCase)) ? subject : prefix + subject;

    static bool IsOnly(string field, string me)
    {
        try { return Parse(field) is { Count: > 0 } l && l.All(a => a.Address.Equals(me, StringComparison.OrdinalIgnoreCase)); }
        catch (FormatException) { return false; }
    }

    // Addresses for a To or Cc box, each once. A header that does not parse is kept as it came, for you to fix.
    static string Join(string[] fields, HashSet<string> seen)
    {
        var parts = new List<string>();
        foreach (var f in fields.Where(f => !string.IsNullOrWhiteSpace(f)))
        {
            try { parts.AddRange(Parse(f).Where(a => seen.Add(a.Address)).Select(Show)); }
            catch (FormatException) { parts.Add(f.Trim()); }
        }
        return string.Join("; ", parts);
    }

    static string Show(MailAddress a) => a.DisplayName == "" ? a.Address : a.DisplayName.IndexOfAny([',', ';', '"', '<', '>']) >= 0 ? a.ToString() : $"{a.DisplayName} <{a.Address}>";

    static string Quote(Original o) =>
        "<div><br></div><div><br></div><hr style=\"border:0;border-top:1px solid #b5c4df\"><div style=\"font-size:13px\">"
        + $"<b>From:</b> {E(o.From)}<br><b>Sent:</b> {E(o.Sent.ToLocalTime().ToString("dddd, d MMMM yyyy HH:mm"))}<br><b>To:</b> {E(o.To)}<br>"
        + (o.Cc != "" ? $"<b>Cc:</b> {E(o.Cc)}<br>" : "") + $"<b>Subject:</b> {E(o.Subject)}</div><br>"
        // ponytail: the compose page is loaded as one string (2 MB cap); stream it through a virtual host if huge mail needs answering
        + (o.Html.Length < 1_500_000 ? o.Html : "<p>The original message is too large to include.</p>");

    static string E(string s) => WebUtility.HtmlEncode(s);

    static string Addresses(string field)
    {
        try { return string.Join(",\r\n ", Parse(field).Select(Address)); }
        catch (FormatException) { return Words(field.Trim()); }
    }

    static string Address(MailAddress a) => a.DisplayName == "" ? a.Address
        : (Ascii(a.DisplayName) ? "\"" + a.DisplayName.Replace("\\", "\\\\").Replace("\"", "\\\"") + "\"" : Words(a.DisplayName)) + " <" + a.Address + ">";

    static bool Ascii(string s) => s.All(c => c is >= ' ' and <= '~');

    static string? OneLine(string? s) => s?.Replace('\r', ' ').Replace('\n', ' ');

    // RFC 2047 encoded words of at most 11 characters (75 bytes encoded), so any language fits a header line.
    static string Words(string s)
    {
        s = OneLine(s)!;
        if (Ascii(s)) return s;
        var words = new List<string>();
        for (int i = 0; i < s.Length;)
        {
            int n = Math.Min(11, s.Length - i);
            if (n == 11 && char.IsHighSurrogate(s[i + n - 1])) n--; // never split an emoji or other pair
            words.Add("=?UTF-8?B?" + Convert.ToBase64String(Encoding.UTF8.GetBytes(s.Substring(i, n))) + "?=");
            i += n;
        }
        return string.Join("\r\n ", words);
    }
}
