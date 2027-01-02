using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Channels;

namespace Resurgence.Server;

/// <summary>A command line's picture command (<see cref="PictureCommand"/>) run by the server that holds the data folder, over its admin API (`POST /admin/commands`, loopback only as every admin route; docs/server.md#picture-commands-and-the-running-server).
/// The reply is one JSON line per write of the command (`o` output, `e` errors), then `x`, the exit code: what was done before a lost connection has been printed.</summary>
public static class CommandRelay
{
    public sealed record Request(string[] Words, string DataDir);

    /// <summary>The setting that lets a command reach the server (docs/deploy.md#admin-listener).</summary>
    public const string ListenerLine = """{"address": "127.0.0.1", "port": 8081, "admin": true}""";

    // ------------------------------------------------------------------ the server's side

    /// <summary>How long the reply of a command stays open once the server is stopping: the command gets to its next safe point and says what it did. The reply then ends, so that the stop, and the last sync before it, do not wait.</summary>
    static readonly TimeSpan StopGrace = TimeSpan.FromSeconds(3);

    static readonly ConcurrentDictionary<Task, string> Running = new();

    /// <summary>After the server has stopped: the commands still writing (a restore is never cut between its rows and its pictures) get this long before the process ends.</summary>
    public static async Task FinishAsync(TimeSpan limit)
    {
        await Task.WhenAny(Task.WhenAll(Running.Keys), Task.Delay(limit));
        foreach (var (task, words) in Running)
            if (!task.IsCompleted)
                Console.Error.WriteLine($"admin command {words}: not finished, cut by the stop of the server");
    }

    public static IResult Serve(Request request, PictureCommand.Context? context, CancellationToken stopping)
    {
        if (stopping.IsCancellationRequested)
            return TypedResults.Problem("the server is stopping", statusCode: 503, title: "Stopping");
        if (context is null)
            return TypedResults.Problem("player state is off", statusCode: 503, title: "No state");
        if (!string.Equals(Path.GetFullPath(request.DataDir), Path.GetFullPath(context.DataDir), StringComparison.Ordinal))
            return TypedResults.Problem($"this server's data folder is {context.DataDir}, the command's is {request.DataDir}", statusCode: 409, title: "Another data folder");
        if (PictureCommand.Parse(request.Words) is not { Writes: true } command)
            return TypedResults.Problem("not a command this server runs", statusCode: 400, title: "Bad request");
        var frames = Channel.CreateUnbounded<string>();
        var output = new Frames(frames.Writer, "o");
        var error = new Frames(frames.Writer, "e");
        // the command goes on when the caller goes away: a command that stopped half way would leave more to repair than one that ends
        var run = new OperatorCommand.Run(output, error, stopping);
        var task = Task.Run(async () =>
        {
            var code = 1;
            OperatorCommand.Current.Value = run;
            try
            {
                code = await command.RunAsync(context with { Out = output, Error = error });
                if (run.Stopped) code = 1;
            }
            catch (Exception e)
            {
                error.WriteLine($"{e.GetType().Name}: {e.Message}");
                Console.Error.WriteLine($"admin command {string.Join(' ', request.Words)}: {e}");
                ErrorReports.Capture(e, "admin command");
            }
            finally
            {
                if (stopping.IsCancellationRequested) Console.WriteLine($"admin command {string.Join(' ', request.Words)}: finished while the server was stopping, exit {code}");
                frames.Writer.TryWrite(new JsonObject { ["x"] = code }.ToJsonString());
                frames.Writer.Complete();
            }
        });
        Running[task] = string.Join(' ', request.Words);
        _ = task.ContinueWith(done => Running.TryRemove(done, out _), TaskScheduler.Default);
        return TypedResults.Stream(async body =>
        {
            async Task Send(string frame)
            {
                await body.WriteAsync(Encoding.UTF8.GetBytes(frame + "\n"));
                await body.FlushAsync();
            }
            await body.FlushAsync();  // the caller learns that the command was taken before its first line
            using var cut = new CancellationTokenSource();
            using var stop = stopping.Register(() => cut.CancelAfter(StopGrace));
            try
            {
                await foreach (var frame in frames.Reader.ReadAllAsync(cut.Token))
                    await Send(frame);
            }
            catch (OperationCanceledException) when (cut.IsCancellationRequested)
            {
                await Send(new JsonObject { ["e"] = "the server is stopping and the command has not finished: what it reported is above. A restore goes on writing its pictures while the server ends; check what was done after the restart, before running the command again.\n" }.ToJsonString());
                await Send(new JsonObject { ["x"] = 1 }.ToJsonString());
            }
        }, "application/x-ndjson");
    }

    sealed class Frames(ChannelWriter<string> to, string key) : TextWriter
    {
        public override Encoding Encoding => Encoding.UTF8;
        public override void Write(char value) => Write(value.ToString());
        public override void Write(char[] buffer, int index, int count) => Write(new string(buffer, index, count));
        public override void Write(string? value)
        {
            if (!string.IsNullOrEmpty(value)) to.TryWrite(new JsonObject { [key] = value }.ToJsonString());
        }
        public override void WriteLine(string? value) => Write(value + NewLine);
    }

    // ------------------------------------------------------------------ the command line's side

    /// <summary>A client of the admin API of a server on this host.</summary>
    static HttpClient AdminClient(Listener listener)
    {
        var address = listener.Address.AddressFamily == AddressFamily.InterNetworkV6 ? $"[{listener.Address}]" : listener.Address.ToString();
        var handler = new SocketsHttpHandler { UseProxy = false, ConnectTimeout = TimeSpan.FromSeconds(5) };
        handler.SslOptions.RemoteCertificateValidationCallback = (_, _, _, _) => true;  // loopback, this server's own certificate, whatever name it has
        var http = new HttpClient(handler) { BaseAddress = new Uri($"{(listener.Cert is null ? "http" : "https")}://{address}:{listener.Port}/admin/"), Timeout = Timeout.InfiniteTimeSpan };
        http.DefaultRequestHeaders.Host = "localhost";
        return http;
    }

    /// <summary>Prints what the running server answers at `GET /admin/<paramref name="route"/>`, for a command about what only that process holds. 1 when no server answers.</summary>
    public static async Task<int> ReadAsync(IReadOnlyList<Listener> listeners, string route, TextWriter output, TextWriter error)
    {
        if (listeners.FirstOrDefault(l => l.Admin) is not { } listener)
        {
            error.WriteLine($"this asks the running server through its admin API: settings.json has no admin listener. Add {ListenerLine} to \"listeners\" and restart the server (docs/deploy.md#admin-listener).");
            return 1;
        }
        using var http = AdminClient(listener);
        try
        {
            using var wait = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            using var reply = await http.GetAsync(route, wait.Token);
            var answer = await reply.Content.ReadAsStringAsync(wait.Token);
            if (!reply.IsSuccessStatusCode)
            {
                var why = reply.StatusCode == HttpStatusCode.NotFound ? "it is older than this command line and does not know the command" : answer;
                error.WriteLine($"the server at {http.BaseAddress} refused ({(int)reply.StatusCode}): {why}");
                return 1;
            }
            output.WriteLine(answer);
            return 0;
        }
        catch (Exception e) when (e is HttpRequestException or OperationCanceledException)
        {
            error.WriteLine($"no answer from a running server at {http.BaseAddress} (in a deployment: `docker compose exec server`): {e.Message}");
            return 1;
        }
    }

    /// <summary>The exit code. Every failure says whether anything may have been changed.</summary>
    public static async Task<int> SendAsync(IReadOnlyList<Listener> listeners, string dataDir, string[] words, TextWriter output, TextWriter error)
    {
        var running = $"a server is running on {dataDir} (it holds {ServerLock.Name}) and this command writes pictures or deletes an account, so it runs inside that server";
        if (listeners.FirstOrDefault(l => l.Admin) is not { } listener)
        {
            error.WriteLine($"{running}, through its admin API: settings.json has no admin listener. Nothing was changed. Add {ListenerLine} to \"listeners\", restart the server (docs/deploy.md#admin-listener) and run the command again, "
                            + "or stop the server first.");
            return 1;
        }
        using var http = AdminClient(listener);
        var root = http.BaseAddress;
        var unreachable = $"{running}, but it does not answer at {root}. It may be starting or hung, another admin command may be at work, or this is a one-off container (`docker compose run`), which cannot reach the server: use `docker compose exec server`.";
        try
        {
            using var wait = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            using var status = await http.GetAsync("status", wait.Token);
            status.EnsureSuccessStatusCode();
        }
        catch (Exception e) when (e is HttpRequestException or OperationCanceledException)
        {
            error.WriteLine($"{unreachable} Nothing was changed. ({e.Message})");
            return 1;
        }
        var lost = "The command may have run in part, or still be running in the server: what it reported is above; check the result before running it again.";
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, "commands") { Content = JsonContent.Create(new Request(words, Path.GetFullPath(dataDir))) };
            using var headers = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            using var reply = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, headers.Token);
            if (reply.StatusCode != HttpStatusCode.OK)
            {
                var why = reply.StatusCode == HttpStatusCode.NotFound ? "it is older than this command line and does not take commands" : await reply.Content.ReadAsStringAsync();
                error.WriteLine($"{running}, but it refused: {why}. Nothing was changed.");
                return 1;
            }
            using var lines = new StreamReader(await reply.Content.ReadAsStreamAsync());
            while (await lines.ReadLineAsync() is { } line)
            {
                var frame = JsonNode.Parse(line)!.AsObject();
                if (frame["o"] is { } o) output.Write((string)o!);
                else if (frame["e"] is { } e) error.Write((string)e!);
                else return (int)frame["x"]!;
            }
            error.WriteLine($"the server's reply ended early. {lost}");
        }
        catch (Exception e) when (e is HttpRequestException or IOException or OperationCanceledException or JsonException)
        {
            error.WriteLine($"the connection to the server failed ({e.Message}). {lost}");
        }
        return 1;
    }
}

/// <summary>The command of the command line that this code runs for inside the server (<see cref="CommandRelay"/>); none elsewhere, the command's own process included.</summary>
public static class OperatorCommand
{
    public sealed class Run(TextWriter output, TextWriter error, CancellationToken stop)
    {
        public TextWriter Out => output;
        public TextWriter Error => error;
        public CancellationToken Stop => stop;

        /// <summary>The command left work undone because the server is stopping.</summary>
        public bool Stopped { get; set; }
    }

    internal static readonly AsyncLocal<Run?> Current = new();

    /// <summary>Cancelled when the server is stopping.</summary>
    public static CancellationToken Stop => Current.Value?.Stop ?? default;

    /// <summary>Asked between the units of a command's work: true ends it there, with exit code 1.</summary>
    public static bool StopHere()
    {
        if (Current.Value is not { Stop.IsCancellationRequested: true } run) return false;
        run.Stopped = true;
        return true;
    }

    /// <summary>A line for the operator: on the console, and in the reply to the command it concerns.</summary>
    public static void Tell(string line)
    {
        Console.WriteLine(line);
        Current.Value?.Out.WriteLine(line);
    }

    public static void TellError(string line)
    {
        Console.Error.WriteLine(line);
        Current.Value?.Error.WriteLine(line);
    }
}
