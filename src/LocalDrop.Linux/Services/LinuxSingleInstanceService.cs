using System.IO.Pipes;
using System.Text;
using System.Text.Json;

namespace LocalDrop.Linux.Services;

/// <summary>
/// Ensures a single running instance and forwards CLI/file-manager arguments
/// over a local IPC pipe to the active instance.
/// </summary>
public sealed class LinuxSingleInstanceService : IDisposable
{
    public const string MutexName = "LocalDrop_Linux_SingleInstance_Mutex";
    public const string PipeName = "LocalDrop_Linux_IPC";

    private Mutex? _mutex;
    private bool _ownsMutex;
    private CancellationTokenSource? _cts;
    private Task? _listenTask;
    private bool _disposed;

    public bool TryAcquireOrForwardArgs(string[] args)
    {
        _mutex = new Mutex(initiallyOwned: true, MutexName, out bool createdNew);
        _ownsMutex = createdNew;
        if (createdNew)
        {
            return true;
        }

        try
        {
            using var client = new NamedPipeClientStream(".", PipeName, PipeDirection.Out);
            client.Connect(timeout: 1500);
            string payload = JsonSerializer.Serialize(ParseArgsToPaths(args));
            byte[] bytes = Encoding.UTF8.GetBytes(payload);
            client.Write(bytes, 0, bytes.Length);
            client.Flush();
        }
        catch
        {
            // Existing instance busy or closing.
        }

        return false;
    }

    public void StartPipeServer(Action<string[]> onPathsReceived)
    {
        if (!_ownsMutex || _disposed)
        {
            return;
        }

        _cts = new CancellationTokenSource();
        CancellationToken ct = _cts.Token;
        _listenTask = Task.Run(async () =>
        {
            while (!ct.IsCancellationRequested)
            {
                try
                {
                    await using var server = new NamedPipeServerStream(
                        PipeName,
                        PipeDirection.In,
                        maxNumberOfServerInstances: 4,
                        PipeTransmissionMode.Byte,
                        PipeOptions.Asynchronous);

                    await server.WaitForConnectionAsync(ct).ConfigureAwait(false);
                    using var ms = new MemoryStream();
                    await server.CopyToAsync(ms, ct).ConfigureAwait(false);
                    string json = Encoding.UTF8.GetString(ms.ToArray());
                    string[]? paths = JsonSerializer.Deserialize<string[]>(json);
                    if (paths is not null)
                    {
                        onPathsReceived(paths);
                    }
                }
                catch (OperationCanceledException)
                {
                    break;
                }
                catch
                {
                    await Task.Delay(200, ct).ConfigureAwait(false);
                }
            }
        }, ct);
    }

    public static string[] ParseArgsToPaths(string[] args)
    {
        if (args is null || args.Length == 0)
        {
            return [];
        }

        var result = new List<string>();
        foreach (string raw in args)
        {
            if (string.IsNullOrWhiteSpace(raw))
            {
                continue;
            }

            string candidate = raw.Trim().Trim('"');
            if (File.Exists(candidate) || Directory.Exists(candidate))
            {
                result.Add(Path.GetFullPath(candidate));
            }
        }

        return [.. result];
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _cts?.Cancel();
        try
        {
            _listenTask?.Wait(TimeSpan.FromMilliseconds(300));
        }
        catch
        {
            // Ignore shutdown timeout.
        }

        _cts?.Dispose();
        if (_ownsMutex)
        {
            try
            {
                _mutex?.ReleaseMutex();
            }
            catch
            {
                // Ignore.
            }
        }

        _mutex?.Dispose();
    }
}
