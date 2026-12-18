using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;

namespace Mailroom;

// A sign-in in the default browser that comes back to this PC (OAuth with PKCE): a one-shot listener on a loopback port
// takes the code the sign-in page hands back. Google's sign-in and the Sonar connector's both use it.
public static class Loopback
{
    // Opens the sign-in page that url(redirect, challenge, state) gives and waits up to 5 minutes for its code. who names the
    // sign-in in what the person reads ("Google", "Sonar"). register, if given, runs first with the redirect address (an app
    // that registers itself, as the Sonar connector asks, needs it).
    public static async Task<(string Code, string Redirect, string Verifier)> CodeAsync(string who, Func<string, string, string, string> url,
        CancellationToken ct, Func<string, Task>? register = null)
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        try
        {
            var redirect = $"http://127.0.0.1:{((IPEndPoint)listener.LocalEndpoint).Port}/";
            if (register != null) await register(redirect);
            var verifier = Base64Url(RandomNumberGenerator.GetBytes(32));
            var state = Base64Url(RandomNumberGenerator.GetBytes(16));
            var challenge = Base64Url(SHA256.HashData(Encoding.ASCII.GetBytes(verifier)));
            Process.Start(new ProcessStartInfo(url(redirect, challenge, state)) { UseShellExecute = true });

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
            if (!ok) throw new SignInNeededException($"{who} sign-in was cancelled or failed: " + (q["error"] ?? "no code"));
            return (q["code"]!, redirect, verifier);
        }
        finally { listener.Stop(); }
    }

    public static string Form(Dictionary<string, string> f) => string.Join('&', f.Select(kv => kv.Key + "=" + Uri.EscapeDataString(kv.Value)));

    public static string Base64Url(byte[] b) => Convert.ToBase64String(b).TrimEnd('=').Replace('+', '-').Replace('/', '_');
}
