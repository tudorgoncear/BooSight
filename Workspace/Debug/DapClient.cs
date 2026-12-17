using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Text.Json.Nodes;
using Boo.Ai;

namespace Boo.Workspace.Debug;

/// <summary>
/// Debug Adapter Protocol client (VS Code's): talks to netcoredbg (.NET) or debugpy (Python) over
/// stdin/stdout, with the same Content-Length headers as LSP. Requests with responses and events
/// (stopped, output, terminated…).
/// </summary>
public sealed class DapClient : IAsyncDisposable
{
    private readonly Process _proc;
    private readonly Stream _in;
    private readonly Stream _out;
    private readonly System.Net.Sockets.TcpClient? _tcp;
    private readonly SemaphoreSlim _writeLock = new(1, 1);
    private readonly ConcurrentDictionary<int, TaskCompletionSource<JsonObject>> _pending = new();
    private int _seq;

    /// <summary>An adapter event: name and body. Arrives on another thread.</summary>
    public event Action<string, JsonObject?>? Event;
    /// <summary>The adapter has closed.</summary>
    public event Action? Exited;

    private DapClient(Process proc, Stream input, Stream output, System.Net.Sockets.TcpClient? tcp = null)
    {
        _proc = proc;
        _in = input;
        _out = output;
        _tcp = tcp;
        _ = Task.Run(ReadLoopAsync);
        _ = Task.Run(async () => { try { while (await proc.StandardError.ReadLineAsync() is { } l) Event?.Invoke("stderr", new JsonObject { ["output"] = l + "\n" }); } catch { } });
        if (tcp is not null)
            _ = Task.Run(async () => { try { while (await proc.StandardOutput.ReadLineAsync() is { } l) Event?.Invoke("stderr", new JsonObject { ["output"] = l + "\n" }); } catch { } });
    }

    /// <summary>
    /// Adapters that only talk over a port (delve, Go's): started listening on a free one and connected to
    /// (retrying for a few seconds while it starts).
    /// </summary>
    public static async Task<DapClient> StartTcpAsync(string exe, Func<int, IEnumerable<string>> args, string cwd)
    {
        var probe = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
        probe.Start();
        int port = ((System.Net.IPEndPoint)probe.LocalEndpoint).Port;
        probe.Stop();
        var psi = new ProcessStartInfo(exe)
        {
            WorkingDirectory = cwd, UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
        };
        foreach (var a in args(port)) psi.ArgumentList.Add(a);
        psi.Environment["PATH"] = ProcessRunner.FreshPath();
        var proc = Process.Start(psi) ?? throw new InvalidOperationException(Loc.F("Couldn't start {0}.", exe));
        for (int i = 0; i < 60; i++)
        {
            if (proc.HasExited) throw new InvalidOperationException(Loc.F("{0} closed while starting.", Path.GetFileName(exe)));
            var tcp = new System.Net.Sockets.TcpClient();
            try
            {
                await tcp.ConnectAsync(System.Net.IPAddress.Loopback, port);
                var stream = tcp.GetStream();
                return new DapClient(proc, stream, stream, tcp);
            }
            catch (System.Net.Sockets.SocketException) { tcp.Dispose(); await Task.Delay(250); }
        }
        try { proc.Kill(entireProcessTree: true); } catch { }
        throw new TimeoutException(Loc.F("{0} didn't open its port.", Path.GetFileName(exe)));
    }

    public static DapClient Start(string exe, IEnumerable<string> args, string cwd)
    {
        var psi = new ProcessStartInfo(exe)
        {
            WorkingDirectory = cwd, UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
        };
        foreach (var a in args) psi.ArgumentList.Add(a);
        psi.Environment["PATH"] = ProcessRunner.FreshPath();
        var proc = Process.Start(psi) ?? throw new InvalidOperationException(Loc.F("Couldn't start {0}.", exe));
        return new DapClient(proc, proc.StandardInput.BaseStream, proc.StandardOutput.BaseStream);
    }

    public bool IsAlive => !_proc.HasExited;

    /// <summary>A request and its response (throws if the adapter answers with an error).</summary>
    public async Task<JsonObject?> RequestAsync(string command, JsonObject? arguments = null, int timeoutMs = 15000)
    {
        int seq = Interlocked.Increment(ref _seq);
        var tcs = new TaskCompletionSource<JsonObject>(TaskCreationOptions.RunContinuationsAsynchronously);
        _pending[seq] = tcs;
        var msg = new JsonObject { ["seq"] = seq, ["type"] = "request", ["command"] = command };
        if (arguments is not null) msg["arguments"] = arguments;
        using var cts = new CancellationTokenSource(timeoutMs);
        await using (cts.Token.Register(() => tcs.TrySetException(new TimeoutException(Loc.F("The debugger didn't answer \"{0}\".", command)))))
        {
            try
            {
                await SendAsync(msg).ConfigureAwait(false);
                var response = await tcs.Task.ConfigureAwait(false);
                if (response["success"]?.GetValue<bool>() == false)
                    throw new InvalidOperationException(response["message"]?.ToString() ?? response["body"]?["error"]?["format"]?.ToString() ?? command);
                return response["body"] as JsonObject;
            }
            finally { _pending.TryRemove(seq, out _); }
        }
    }

    private async Task SendAsync(JsonObject message)
    {
        var body = Encoding.UTF8.GetBytes(message.ToJsonString());
        var header = Encoding.ASCII.GetBytes($"Content-Length: {body.Length}\r\n\r\n");
        await _writeLock.WaitAsync().ConfigureAwait(false);
        try
        {
            await _in.WriteAsync(header).ConfigureAwait(false);
            await _in.WriteAsync(body).ConfigureAwait(false);
            await _in.FlushAsync().ConfigureAwait(false);
        }
        finally { _writeLock.Release(); }
    }

    private async Task ReadLoopAsync()
    {
        var stream = _out;
        try
        {
            while (true)
            {
                int length = -1;
                string? line;
                while ((line = await ReadHeaderLineAsync(stream)) is not null && line.Length > 0)
                    if (line.StartsWith("Content-Length:", StringComparison.OrdinalIgnoreCase)) length = int.Parse(line[15..].Trim());
                if (line is null || length < 0) break;
                var buffer = new byte[length];
                int read = 0;
                while (read < length)
                {
                    int n = await stream.ReadAsync(buffer.AsMemory(read, length - read));
                    if (n == 0) return;
                    read += n;
                }
                // netcoredbg may include console output in Windows' OEM code page.
                // Validating before parsing avoids a deferred exception on the WPF thread.
                JsonObject? obj;
                if (System.Text.Unicode.Utf8.IsValid(buffer))
                    obj = JsonNode.Parse(buffer) as JsonObject;
                else
                {
                    var cp = System.Globalization.CultureInfo.CurrentCulture.TextInfo.OEMCodePage;
                    var encoding = CodePagesEncodingProvider.Instance.GetEncoding(cp) ?? Encoding.UTF8;
                    obj = JsonNode.Parse(encoding.GetString(buffer)) as JsonObject;
                }
                if (obj == null) continue;
                switch (obj["type"]?.ToString())
                {
                    case "response" when obj["request_seq"]?.GetValue<int>() is { } rs && _pending.TryGetValue(rs, out var tcs):
                        tcs.TrySetResult(obj);
                        break;
                    case "event":
                        try { Event?.Invoke(obj["event"]?.ToString() ?? "", obj["body"] as JsonObject); } catch { }
                        break;
                    case "request":
                        // The adapter asks for something (runInTerminal…): answer no, and it launches the program itself.
                        await SendAsync(new JsonObject
                        {
                            ["seq"] = Interlocked.Increment(ref _seq), ["type"] = "response", ["request_seq"] = obj["seq"]?.DeepClone(),
                            ["command"] = obj["command"]?.DeepClone(), ["success"] = false, ["message"] = "no soportado",
                        });
                        break;
                }
            }
        }
        catch { }
        finally
        {
            foreach (var p in _pending.Values) p.TrySetException(new IOException(Loc.T("The debugger closed.")));
            Exited?.Invoke();
        }
    }

    private static async Task<string?> ReadHeaderLineAsync(Stream s)
    {
        var sb = new StringBuilder();
        var one = new byte[1];
        while (true)
        {
            int n = await s.ReadAsync(one);
            if (n == 0) return null;
            if (one[0] == '\n') return sb.ToString().TrimEnd('\r');
            sb.Append((char)one[0]);
        }
    }

    public async ValueTask DisposeAsync()
    {
        try
        {
            if (!_proc.HasExited)
            {
                try { await RequestAsync("disconnect", new JsonObject { ["terminateDebuggee"] = true }, 3000).ConfigureAwait(false); } catch { }
                using var timeout = new CancellationTokenSource(2000);
                try { await _proc.WaitForExitAsync(timeout.Token).ConfigureAwait(false); }
                catch (OperationCanceledException) { _proc.Kill(entireProcessTree: true); }
            }
        }
        catch { }
        _tcp?.Dispose();
        _proc.Dispose();
    }
}
