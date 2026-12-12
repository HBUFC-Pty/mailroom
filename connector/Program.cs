using System.IO.Pipes;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

// What Claude starts to reach Mailroom: it passes MCP messages, one a line, between Claude (stdin and stdout) and the pipe the
// running Mailroom app answers on. It never opens the mail itself and never starts Mailroom: an app started from inside the
// Claude desktop app gets a private copy of AppData, so a Mailroom started from here would not find your mail.
// --demo talks to Mailroom.exe --demo instead.
var name = args.Contains("--demo") ? "Mailroom-demo" : "Mailroom";
var utf8 = new UTF8Encoding(false);
var stdin = new StreamReader(Console.OpenStandardInput(), utf8);
var stdout = Console.OpenStandardOutput();
var gate = new SemaphoreSlim(1);
NamedPipeClientStream? pipe = null;
StreamWriter? toApp = null;

while (await stdin.ReadLineAsync() is { } line)
{
    if (line.Trim() == "") continue;
    var sent = false;
    // A second go if Mailroom was restarted since the last message: each message stands alone, so a new pipe carries on.
    for (var tries = 0; tries < 2 && !sent; tries++)
    {
        try
        {
            if (!await Connect()) break;
            await toApp!.WriteLineAsync(line);
            sent = true;
        }
        catch (IOException) { pipe?.Dispose(); pipe = null; }
    }
    if (sent) continue;
    // Mailroom is not running: answer, so Claude is not left waiting.
    try
    {
        if (JsonNode.Parse(line)?["id"] is { } id)
            await Out(new JsonObject
            {
                ["jsonrpc"] = "2.0", ["id"] = id.DeepClone(),
                ["error"] = new JsonObject { ["code"] = -32000, ["message"] = "Mailroom is not running on this PC. Start it, then try again." },
            }.ToJsonString());
    }
    catch (JsonException) { }
}

async Task<bool> Connect()
{
    if (pipe is { IsConnected: true }) return true;
    pipe?.Dispose();
    pipe = new NamedPipeClientStream(".", name, PipeDirection.InOut, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
    try { await pipe.ConnectAsync(3000); }
    catch (TimeoutException) { return false; }
    toApp = new StreamWriter(pipe, utf8) { AutoFlush = true, NewLine = "\n" };
    var fromApp = new StreamReader(pipe, utf8);
    _ = Task.Run(async () =>
    {
        try { while (await fromApp.ReadLineAsync() is { } reply) await Out(reply); }
        catch (Exception e) when (e is IOException or ObjectDisposedException) { } // Mailroom closed: the next message connects again
    });
    return true;
}

// One whole line at a time, so an answer and a "not running" never mix.
async Task Out(string json)
{
    await gate.WaitAsync();
    try { await stdout.WriteAsync(utf8.GetBytes(json + "\n")); await stdout.FlushAsync(); }
    finally { gate.Release(); }
}
