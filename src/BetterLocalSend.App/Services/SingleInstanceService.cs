using System.IO;
using System.IO.Pipes;
using System.Text;
using System.Text.Json;

namespace BetterLocalSend.App.Services;

/// <summary>
/// Enforces a single running desktop instance via a named <see cref="Mutex"/> and forwards
/// Windows Explorer context-menu arguments (<c>--send &lt;paths&gt;</c>) over a named pipe.
/// </summary>
public sealed class SingleInstanceService : IDisposable
{
    public const string MutexName = @"Local\LocalDrop_SingleInstance_Mutex";
    public const string PipeName = "LocalDrop_IPC";

    private Mutex? _mutex;
    private CancellationTokenSource? _pipeCts;
    private Task? _pipeServerTask;
    private bool _ownsMutex;
    private int _disposed;

    public bool TryAcquireOrForwardArgs(string[] args)
    {
        bool createdNew;
        try
        {
            _mutex = new Mutex(initiallyOwned: true, MutexName, out createdNew);
            _ownsMutex = createdNew;
        }
        catch (AbandonedMutexException)
        {
            createdNew = true;
            _ownsMutex = true;
        }

        if (createdNew)
        {
            return true;
        }

        string[] paths = ParseArgsToPaths(args);
        TryForwardArgsToPrimaryInstance(paths);
        return false;
    }

    public static string[] ParseArgsToPaths(string[]? args)
    {
        if (args is null || args.Length == 0)
        {
            return [];
        }

        var paths = new List<string>(args.Length);
        foreach (string raw in args)
        {
            if (string.IsNullOrWhiteSpace(raw))
            {
                continue;
            }

            if (string.Equals(raw, "--send", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(raw, "-s", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            string trimmed = raw.Trim().Trim('"');
            if (string.IsNullOrWhiteSpace(trimmed))
            {
                continue;
            }

            try
            {
                string fullPath = Path.GetFullPath(trimmed);
                if (File.Exists(fullPath) || Directory.Exists(fullPath))
                {
                    paths.Add(fullPath);
                }
            }
            catch
            {
                // Ignore malformed command-line paths.
            }
        }

        return [.. paths.Distinct(StringComparer.OrdinalIgnoreCase)];
    }

    public void StartPipeServer(Action<string[]> onMessageReceived)
    {
        ArgumentNullException.ThrowIfNull(onMessageReceived);

        if (_pipeServerTask is not null)
        {
            return;
        }

        _pipeCts = new CancellationTokenSource();
        CancellationToken ct = _pipeCts.Token;

        _pipeServerTask = Task.Run(async () =>
        {
            while (!ct.IsCancellationRequested)
            {
                try
                {
                    await using var server = new NamedPipeServerStream(
                        PipeName,
                        PipeDirection.In,
                        NamedPipeServerStream.MaxAllowedServerInstances,
                        PipeTransmissionMode.Byte,
                        PipeOptions.Asynchronous);

                    await server.WaitForConnectionAsync(ct).ConfigureAwait(false);

                    using var reader = new StreamReader(server, Encoding.UTF8, detectEncodingFromByteOrderMarks: true, leaveOpen: true);
                    string payload = await reader.ReadToEndAsync(ct).ConfigureAwait(false);

                    string[] paths = DecodePaths(payload);
                    onMessageReceived(paths);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
                catch
                {
                    if (!ct.IsCancellationRequested)
                    {
                        try
                        {
                            await Task.Delay(150, ct).ConfigureAwait(false);
                        }
                        catch (OperationCanceledException)
                        {
                            break;
                        }
                    }
                }
            }
        }, CancellationToken.None);
    }

    private static void TryForwardArgsToPrimaryInstance(string[] paths)
    {
        try
        {
            using var client = new NamedPipeClientStream(".", PipeName, PipeDirection.Out, PipeOptions.Asynchronous);
            client.Connect(timeout: 3000);

            string json = JsonSerializer.Serialize(paths);
            byte[] bytes = Encoding.UTF8.GetBytes(json);
            client.Write(bytes, 0, bytes.Length);
            client.Flush();
        }
        catch
        {
            // Primary instance may be closing or busy; fail silently before exit.
        }
    }

    private static string[] DecodePaths(string payload)
    {
        if (string.IsNullOrWhiteSpace(payload))
        {
            return [];
        }

        try
        {
            string[]? deserialized = JsonSerializer.Deserialize<string[]>(payload);
            return ParseArgsToPaths(deserialized);
        }
        catch (JsonException)
        {
            string[] lines = payload.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries);
            return ParseArgsToPaths(lines);
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        try
        {
            _pipeCts?.Cancel();
        }
        catch
        {
            // Ignore cancellation errors.
        }

        _pipeCts?.Dispose();

        if (_mutex is not null)
        {
            try
            {
                if (_ownsMutex)
                {
                    _mutex.ReleaseMutex();
                }
            }
            catch
            {
                // Ignore mutex release errors on shutdown.
            }
            finally
            {
                _mutex.Dispose();
            }
        }
    }
}
