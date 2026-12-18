using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Identity.Client;
using Microsoft.Identity.Client.Extensions.Msal;

namespace Mailroom;

// Microsoft 365 mail: folder list plus a Graph delta query per folder, written into the Store.
public sealed class GraphSync
{
    // Public client id of the Mailroom app registration in our Entra tenant (not a secret), see README.
    public static readonly string ClientId = "d551f7d1-26dd-4c52-94ff-12f6f7ebb93c";

    static readonly string[] Scopes = ["Mail.ReadWrite"];
    const string Select = "subject,from,toRecipients,ccRecipients,receivedDateTime,bodyPreview,isRead,flag";

    readonly Store store;
    readonly IPublicClientApplication msal;
    readonly HttpClient http = new() { BaseAddress = new("https://graph.microsoft.com/v1.0/") };
    TaskCompletionSource kick = new();

    public event Action? Changed;
    public event Action<string>? Status;

    GraphSync(Store store, IPublicClientApplication msal) { this.store = store; this.msal = msal; }

    public static async Task<GraphSync> CreateAsync(Store store)
    {
        var msal = PublicClientApplicationBuilder.Create(ClientId)
            .WithAuthority(AzureCloudInstance.AzurePublic, AadAuthorityAudience.AzureAdMultipleOrgs)
            .WithRedirectUri("http://localhost") // sign-in runs in the default browser, MSAL listens on a loopback port
            .Build();
        // Token cache on disk, encrypted with DPAPI for this Windows user.
        var cache = await MsalCacheHelper.CreateAsync(new StorageCreationPropertiesBuilder("msal.cache", Paths.Data).Build());
        cache.RegisterCache(msal.UserTokenCache);
        return new GraphSync(store, msal);
    }

    public async Task AddAccountAsync()
    {
        var r = await msal.AcquireTokenInteractive(Scopes).WithPrompt(Prompt.SelectAccount).WithUseEmbeddedWebView(false).ExecuteAsync();
        store.AddAccount(r.Account.Username, r.Account.HomeAccountId.Identifier);
        kick.TrySetResult();
    }

    public void SyncNow() => kick.TrySetResult(); // a pass now, or straight after the one under way

    // ponytail: 15 s poll of every folder; phase 2 adds the IMAP IDLE doorbell so new mail lands in about 1 s
    public async Task RunAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            foreach (var a in store.Accounts().Where(a => !GmailSync.Owns(a) && !ImapSync.Owns(a)))
            {
                try
                {
                    await SyncAsync(a, ct);
                    Status?.Invoke($"{a.Email}: up to date at {DateTime.Now:HH:mm:ss}");
                }
                catch (MsalUiRequiredException) { Status?.Invoke($"{a.Email}: sign in again (Add account)"); }
                catch (HttpRequestException e) { Status?.Invoke($"{a.Email}: offline or busy ({(int?)e.StatusCode}), showing stored mail"); }
                catch (MsalServiceException e) { Status?.Invoke($"{a.Email}: sign-in error {e.ErrorCode}"); }
            }
            await Task.WhenAny(Task.Delay(TimeSpan.FromSeconds(15), ct), kick.Task);
            kick = new();
        }
    }

    async Task SyncAsync(Account a, CancellationToken ct)
    {
        var token = await TokenAsync(a);
        // ponytail: top-level folders only, add childFolders when someone needs subfolders
        using (var f = await CallAsync(token, "me/mailFolders?$top=100&$select=id,displayName", ct))
            store.SaveFolders(a.Id, f.RootElement.GetProperty("value").EnumerateArray()
                .Select(x => (x.GetProperty("id").GetString()!, x.GetProperty("displayName").GetString()!)).ToList());

        foreach (var (folderId, delta) in store.FolderDeltas(a.Id))
        {
            var url = delta ?? $"me/mailFolders/{Uri.EscapeDataString(folderId)}/messages/delta?$select={Select}";
            try
            {
                while (url != null)
                {
                    using var page = await CallAsync(token, url, ct);
                    if (store.ApplyDelta(folderId, page.RootElement) > 0) Changed?.Invoke(); // each page shows as it lands
                    url = page.RootElement.TryGetProperty("@odata.nextLink", out var next) ? next.GetString() : null;
                }
            }
            catch (HttpRequestException e) when (e.StatusCode == HttpStatusCode.Gone)
            {
                store.ResetDelta(folderId); // delta link expired: full resync of this folder next pass
            }
        }
    }

    public async Task<string> BodyAsync(string msgId)
    {
        var html = store.Body(msgId);
        if (html != null) return html;
        using var d = await CallAsync(await TokenAsync(store.AccountOf(msgId)), $"me/messages/{Uri.EscapeDataString(msgId)}?$select=body", default);
        html = d.RootElement.GetProperty("body").GetProperty("content").GetString() ?? "";
        store.SaveBody(msgId, html);
        return html;
    }

    // How to leave the list a message came from (Unsubscribe.Ways): one small call when it is first opened, saved so it is asked once.
    // Graph has internet headers only on mail that came in from outside, which is all a list sends.
    public async Task<string> UnsubAsync(string msgId)
    {
        using var d = await CallAsync(await TokenAsync(store.AccountOf(msgId)), $"me/messages/{Uri.EscapeDataString(msgId)}?$select=internetMessageHeaders", default);
        string? H(string name) => d.RootElement.TryGetProperty("internetMessageHeaders", out var hs) && hs.ValueKind == JsonValueKind.Array
            ? hs.EnumerateArray().Where(h => h.GetProperty("name").GetString()!.Equals(name, StringComparison.OrdinalIgnoreCase)).Select(h => h.GetProperty("value").GetString()).FirstOrDefault()
            : null;
        var ways = Unsubscribe.Ways(H("List-Unsubscribe"), H("List-Unsubscribe-Post"));
        store.SetUnsub(msgId, ways);
        return ways;
    }

    // One change to one message: read state, flag, or a move to "deleteditems", "archive" or a folder id.
    // Graph answers with the message as it is now, which goes straight into the store.
    public async Task ChangeAsync(Msg m, bool? read, bool? flag, string? to)
    {
        var token = await TokenAsync(store.AccountOf(m.Id));
        var url = $"me/messages/{Uri.EscapeDataString(m.Id)}";
        using var d = to != null
            ? await CallAsync(token, url + "/move", default, HttpMethod.Post, new { destinationId = to })
            : await CallAsync(token, url, default, HttpMethod.Patch, Patch(read, flag));
        store.ApplyOne(d.RootElement.GetProperty("parentFolderId").GetString()!, d.RootElement.GetRawText());
    }

    public static Dictionary<string, object> Patch(bool? read, bool? flag)
    {
        var p = new Dictionary<string, object>();
        if (read != null) p["isRead"] = read.Value;
        if (flag != null) p["flag"] = new { flagStatus = flag.Value ? "flagged" : "notFlagged" };
        return p;
    }

    async Task<string> TokenAsync(Account a) =>
        (await msal.AcquireTokenSilent(Scopes, await msal.GetAccountAsync(a.HomeId)).ExecuteAsync()).AccessToken;

    async Task<JsonDocument> CallAsync(string token, string url, CancellationToken ct, HttpMethod? method = null, object? body = null)
    {
        using var req = new HttpRequestMessage(method ?? HttpMethod.Get, url) { Content = body == null ? null : JsonContent.Create(body) };
        req.Headers.Authorization = new("Bearer", token);
        // Immutable ids so a message keeps its id when it moves folder.
        req.Headers.TryAddWithoutValidation("Prefer", "IdType=\"ImmutableId\", odata.maxpagesize=100, outlook.body-content-type=\"html\"");
        using var res = await http.SendAsync(req, ct);
        res.EnsureSuccessStatusCode();
        return await JsonDocument.ParseAsync(await res.Content.ReadAsStreamAsync(ct), cancellationToken: ct);
    }
}

static class Paths
{
    public static readonly string Data = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Mailroom");
}
