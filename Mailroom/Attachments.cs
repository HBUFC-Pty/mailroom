using System.Text.Json;

namespace Mailroom;

// A file on a message. Id finds it again on the server (the Gmail part id). Data is filled for a file being sent, for the
// demo mailbox, and for a sent copy Mailroom made itself; mail from the server leaves it null until the file is opened.
public sealed record Attachment(string Id, string Name, string Type, long Size, byte[]? Data = null)
{
    public override string ToString() => $"{Name}, {Files.Size(Size)}"; // what a screen reader says
}

// No UI here, so check/ can test it.
public static class Files
{
    // What Gmail lets one message carry.
    public const long MaxSend = 25L * 1024 * 1024;

    public static string Size(long bytes) =>
        bytes < 1024 ? $"{bytes} bytes" : bytes < 1024 * 1024 ? $"{Math.Ceiling(bytes / 1024.0):0} KB" : $"{bytes / 1048576.0:0.#} MB";

    // Windows runs these instead of opening them, so Mailroom only saves them, as Outlook does.
    static readonly HashSet<string> RunTypes = new(StringComparer.OrdinalIgnoreCase)
    {
        ".exe", ".com", ".bat", ".cmd", ".scr", ".pif", ".cpl", ".msi", ".msp", ".msc", ".ps1", ".psm1", ".psd1", ".vb", ".vbs", ".vbe",
        ".js", ".jse", ".ws", ".wsf", ".wsh", ".wsc", ".hta", ".jar", ".lnk", ".url", ".scf", ".reg", ".inf", ".chm", ".dll", ".sys",
        ".application", ".appref-ms", ".appx", ".msix", ".appinstaller", ".gadget", ".iso", ".img", ".vhd", ".vhdx", ".settingcontent-ms",
    };

    // The type to send a file as, from its extension; mail programs mostly go by the name anyway.
    public static string TypeOf(string name) => Path.GetExtension(name).ToLowerInvariant() switch
    {
        ".pdf" => "application/pdf", ".txt" => "text/plain", ".csv" => "text/csv", ".htm" or ".html" => "text/html", ".png" => "image/png",
        ".jpg" or ".jpeg" => "image/jpeg", ".gif" => "image/gif", ".webp" => "image/webp", ".zip" => "application/zip",
        ".docx" => "application/vnd.openxmlformats-officedocument.wordprocessingml.document",
        ".xlsx" => "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet",
        ".pptx" => "application/vnd.openxmlformats-officedocument.presentationml.presentation",
        _ => "application/octet-stream",
    };

    // Marks a saved file as from the internet, as browsers do: Office opens it in Protected View and Windows warns before running it.
    public static void MarkFromInternet(string path)
    {
        try { File.WriteAllText(path + ":Zone.Identifier", "[ZoneTransfer]\r\nZoneId=3\r\n"); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or NotSupportedException) { } // a drive with no streams (FAT, some network shares)
    }

    public static bool Runs(string name) => RunTypes.Contains(Path.GetExtension(SafeName(name)));

    // A name that is safe to write on Windows: no folders, no reserved characters or device names, no trailing dots, not too long.
    public static string SafeName(string name)
    {
        var bad = Path.GetInvalidFileNameChars();
        var s = new string(name.Select(c => bad.Contains(c) ? '_' : c).ToArray()).Trim().TrimEnd('.', ' ');
        if (s == "" || s.Trim('.') == "") s = "attachment";
        var stem = Path.GetFileNameWithoutExtension(s);
        if (System.Text.RegularExpressions.Regex.IsMatch(stem, "^(CON|PRN|AUX|NUL|COM[0-9]|LPT[0-9])$", System.Text.RegularExpressions.RegexOptions.IgnoreCase)) s = "_" + s;
        var ext = Path.GetExtension(s);
        return s.Length <= 120 ? s : s[..(120 - ext.Length)] + ext;
    }

    // Gmail: every part with a file name, except a picture the text shows in place (its Content-ID is used as cid: in the HTML).
    public static List<Attachment> FromGmail(JsonElement part, string html)
    {
        var list = new List<Attachment>();
        void Walk(JsonElement p)
        {
            if (p.TryGetProperty("filename", out var f) && f.GetString() is { Length: > 0 } name)
            {
                var cid = Header(p, "Content-ID")?.Trim().Trim('<', '>');
                if (string.IsNullOrEmpty(cid) || !html.Contains("cid:" + cid, StringComparison.OrdinalIgnoreCase))
                    list.Add(new(p.GetProperty("partId").GetString() ?? "", name, p.GetProperty("mimeType").GetString() ?? "application/octet-stream",
                        p.TryGetProperty("body", out var b) && b.TryGetProperty("size", out var size) ? size.GetInt64() : 0));
            }
            if (p.TryGetProperty("parts", out var ps)) foreach (var x in ps.EnumerateArray()) Walk(x);
        }
        Walk(part);
        return list;
    }

    // The part with this id, for its data or its attachment id.
    public static JsonElement? GmailPart(JsonElement part, string partId)
    {
        if (part.TryGetProperty("partId", out var id) && id.GetString() == partId) return part;
        if (part.TryGetProperty("parts", out var ps))
            foreach (var x in ps.EnumerateArray()) if (GmailPart(x, partId) is { } hit) return hit;
        return null;
    }

    static string? Header(JsonElement p, string name) => p.TryGetProperty("headers", out var hs)
        ? hs.EnumerateArray().Where(h => h.GetProperty("name").GetString()!.Equals(name, StringComparison.OrdinalIgnoreCase)).Select(h => h.GetProperty("value").GetString()).FirstOrDefault()
        : null;
}
