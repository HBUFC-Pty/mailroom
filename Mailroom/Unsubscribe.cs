using System.Text;
using System.Text.RegularExpressions;

namespace Mailroom;

// Leaving a mailing list, the way its mail says to: the List-Unsubscribe header (RFC 2369) and List-Unsubscribe-Post (RFC 8058).
public static class Unsubscribe
{
    // The ways a message offers, best first, one a line: "POST <url>" (one click, done in the background), then a mailto:
    // (Mailroom sends it from the account the mail came to), then a web page (opens in the browser). "" when it offers none.
    // One click needs https and a host name: an IP address or a bare name would point the request into this PC's network.
    // ponytail: a host name can still resolve to a private address; check the address before posting if that is ever abused
    public static string Ways(string? header, string? post)
    {
        var links = Regex.Matches(header ?? "", "<([^>]+)>").Select(m => m.Groups[1].Value.Trim()).ToList();
        var web = links.Where(l => Uri.TryCreate(l, UriKind.Absolute, out var u) && u.Scheme is "https" or "http").ToList();
        var ways = new List<string>();
        if (post?.Trim().Equals("List-Unsubscribe=One-Click", StringComparison.OrdinalIgnoreCase) == true
            && web.FirstOrDefault(l => new Uri(l) is { Scheme: "https", HostNameType: UriHostNameType.Dns } u && u.Host.Contains('.')) is { } oneClick)
            ways.Add("POST " + oneClick);
        ways.AddRange(links.Where(l => l.StartsWith("mailto:", StringComparison.OrdinalIgnoreCase)).Take(1));
        ways.AddRange(web.Take(1));
        return string.Join("\n", ways);
    }

    // A mailto: link's address, subject and text (RFC 6068: a + is a plus, not a space).
    public static (string To, string Subject, string Body) Mailto(string link)
    {
        var rest = link["mailto:".Length..];
        var q = rest.IndexOf('?');
        string To(string s) => Uri.UnescapeDataString(s);
        var (subject, body) = ("", "");
        foreach (var pair in q < 0 ? [] : rest[(q + 1)..].Split('&'))
        {
            var i = pair.IndexOf('=');
            if (i < 0) continue;
            var value = Uri.UnescapeDataString(pair[(i + 1)..]);
            if (pair[..i].Equals("subject", StringComparison.OrdinalIgnoreCase)) subject = value;
            else if (pair[..i].Equals("body", StringComparison.OrdinalIgnoreCase)) body = value;
        }
        return (To(q < 0 ? rest : rest[..q]), subject, body);
    }

    // RFC 8058: a POST with just this body, nothing of ours with it (no cookies, no sign-in), and no following a redirect.
    // A User-Agent, as some senders sit behind Cloudflare, which turns away a request with none.
    public static async Task OneClickAsync(string url, HttpMessageHandler? handler = null)
    {
        using var client = new HttpClient(handler ?? new HttpClientHandler { UseCookies = false, AllowAutoRedirect = false, UseDefaultCredentials = false })
            { Timeout = TimeSpan.FromSeconds(30) };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("Mailroom/1.0");
        using var answer = await client.PostAsync(url, new StringContent("List-Unsubscribe=One-Click", Encoding.ASCII, "application/x-www-form-urlencoded"));
        if (!answer.IsSuccessStatusCode) throw new HttpRequestException($"{new Uri(url).Host} answered {(int)answer.StatusCode} {answer.ReasonPhrase}.");
    }
}
