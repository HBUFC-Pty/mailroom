using System.Text.RegularExpressions;

namespace Mailroom;

// How a mail is shown in the dark reading pane. Mail with a dark design of its own (an @media (prefers-color-scheme: dark)
// rule, as most big senders have) is shown in it ("own"); other mail is inverted ("inv"); on white, as sent ("").
// The mail's colour-scheme rules are settled here rather than by Windows' theme: left to Windows, a mail darkened itself and
// was then inverted too, so its dark parts came out light grey under white text.
public static class MailLook
{
    static readonly Regex Scheme = new(@"prefers-color-scheme\s*:\s*(dark|light)", RegexOptions.IgnoreCase);

    static bool Own(string html) => Scheme.Matches(html).Any(m => m.Groups[1].Value.Equals("dark", StringComparison.OrdinalIgnoreCase));

    public static string Class(string html, bool light) => light ? "" : Own(html) ? "own" : "inv";

    // The mail with each colour-scheme query made always true or never true (a width of at least 0, or at most 0),
    // for the look it is shown in. Too large a mail is not shown yet.
    // ponytail: rewrites the words wherever they are, text included; a mail that writes about prefers-color-scheme reads oddly
    public static string Fit(string html, bool light)
    {
        if (html.Length >= 1_900_000) return "<p>This message is too large to show yet.</p>";
        var dark = Class(html, light) == "own";
        return Scheme.Replace(html, m => m.Groups[1].Value.Equals("dark", StringComparison.OrdinalIgnoreCase) == dark ? "min-width:0px" : "max-width:0px");
    }
}
