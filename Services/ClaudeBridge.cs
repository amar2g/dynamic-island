using System;
using System.IO;
using System.IO.Pipes;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Threading;

namespace Notch.Services;

/// <summary>One Claude Code hook event, as passed from the hook process to the running island.</summary>
public sealed record ClaudeEvent(string Kind, string Session, string Project, string Message, string Transcript = "");

/// <summary>
/// Claude Code runs <c>Notch.exe --claude start|stop|notify</c> from its hooks. That short-lived process
/// reads the hook's JSON from stdin and hands a small event to the running island over a local named pipe,
/// then exits. It never blocks Claude: if the island isn't running, it just gives up after a moment.
/// </summary>
public static class ClaudeBridge
{
    public const string PipeName = "NotchForWindows.Claude";

    public static void SendFromHook(string kind)
    {
        string payload = ReadStdin();

        string session = "", cwd = "", message = "", transcript = "";
        try
        {
            JsonDocument doc;
            try { doc = JsonDocument.Parse(payload); }
            catch (JsonException)
            {
                // Tolerate unescaped Windows paths (e.g. "C:\Users\...") from hand-written or shell-mangled input.
                // Only used when the input isn't valid JSON, so every lone backslash is taken as a path character.
                doc = JsonDocument.Parse(System.Text.RegularExpressions.Regex.Replace(payload, @"\\(?![\\""])", @"\\"));
            }
            using var _ = doc;
            var root = doc.RootElement;
            if (root.TryGetProperty("session_id", out var s) && s.ValueKind == JsonValueKind.String) session = s.GetString() ?? "";
            if (root.TryGetProperty("cwd", out var c) && c.ValueKind == JsonValueKind.String) cwd = c.GetString() ?? "";
            if (root.TryGetProperty("message", out var m) && m.ValueKind == JsonValueKind.String) message = m.GetString() ?? "";
            if (root.TryGetProperty("transcript_path", out var tp) && tp.ValueKind == JsonValueKind.String) transcript = tp.GetString() ?? "";
        }
        catch { }

        string project = cwd.Length == 0 ? "" : Path.GetFileName(cwd.TrimEnd('\\', '/'));
        if (message.Length > 160) message = message[..160] + "…";
        var ev = new ClaudeEvent(kind, session, project, message, transcript);

        try
        {
            using var pipe = new NamedPipeClientStream(".", PipeName, PipeDirection.Out);
            pipe.Connect(400);
            pipe.Write(JsonSerializer.SerializeToUtf8Bytes(ev));
            pipe.Flush();
        }
        catch
        {
            // Island not running (or busy): nothing to do.
        }
    }

    [System.Runtime.InteropServices.DllImport("kernel32.dll")] static extern IntPtr GetStdHandle(int which);
    [System.Runtime.InteropServices.DllImport("kernel32.dll")] static extern int GetFileType(IntPtr handle);

    /// <summary>
    /// Reads the hook's JSON. This is a windowed app, where .NET's Console doesn't see piped input,
    /// so read the raw standard-input handle Windows gave us instead (with a timeout, never blocking Claude).
    /// </summary>
    static string ReadStdin()
    {
        try
        {
            IntPtr handle = GetStdHandle(-10); // STD_INPUT_HANDLE
            if (handle == IntPtr.Zero || handle == new IntPtr(-1)) return "";
            int type = GetFileType(handle);
            if (type != 1 && type != 3) return ""; // FILE_TYPE_DISK or FILE_TYPE_PIPE only

            var read = Task.Run(() =>
            {
                using var stream = new FileStream(new Microsoft.Win32.SafeHandles.SafeFileHandle(handle, ownsHandle: false), FileAccess.Read);
                using var reader = new StreamReader(stream, System.Text.Encoding.UTF8);
                return reader.ReadToEnd();
            });
            return read.Wait(1500) ? read.Result : "";
        }
        catch { return ""; }
    }
}

/// <summary>Runs in the island: receives hook events and raises them on the UI thread.</summary>
public sealed class ClaudeListener : IDisposable
{
    readonly Dispatcher _ui;
    readonly CancellationTokenSource _cts = new();

    public event Action<ClaudeEvent>? Received;

    public ClaudeListener(Dispatcher ui) => _ui = ui;

    public void Start() => Task.Run(LoopAsync);

    async Task LoopAsync()
    {
        while (!_cts.IsCancellationRequested)
        {
            try
            {
                using var server = new NamedPipeServerStream(ClaudeBridge.PipeName, PipeDirection.In, 1,
                    PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
                await server.WaitForConnectionAsync(_cts.Token);
                using var ms = new MemoryStream();
                var copy = server.CopyToAsync(ms, _cts.Token);
                if (await Task.WhenAny(copy, Task.Delay(2000, _cts.Token)) != copy) continue;
                if (ms.Length is 0 or > 8192) continue;

                var ev = JsonSerializer.Deserialize<ClaudeEvent>(ms.ToArray());
                if (ev != null) _ = _ui.InvokeAsync(() => Received?.Invoke(ev));
            }
            catch (OperationCanceledException) { break; }
            catch
            {
                try { await Task.Delay(250, _cts.Token); } catch { break; }
            }
        }
    }

    public void Dispose() => _cts.Cancel();
}
