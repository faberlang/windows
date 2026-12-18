using Faber.WasmRuntime;

namespace Faber.Windows;

/// <summary>
/// Watches a compiled Faber WebAssembly module (e.g. <c>dist/app.wasm</c>) and atomically reloads
/// the <see cref="FaberWasmInstance"/> on file updates so Windows UI shells hot-reload in under a second.
/// </summary>
public sealed class FaberWasmHotReloader : IDisposable
{
    private readonly string _wasmPath;
    private readonly Func<byte[], FaberWasmInstance> _loader;
    private readonly Action<Action> _dispatchToUi;
    private readonly TimeSpan _debounce;
    private readonly FileSystemWatcher _watcher;
    private readonly object _gate = new();
    private Timer? _debounceTimer;
    private FaberWasmInstance _current;
    private bool _disposed;

    public FaberWasmInstance Current
    {
        get
        {
            lock (_gate)
            {
                return _current;
            }
        }
    }

    public event Action<FaberWasmInstance>? Reloaded;
    public event Action<Exception>? ReloadFailed;

    public FaberWasmHotReloader(
        string wasmPath,
        Func<byte[], FaberWasmInstance> loader,
        Action<Action>? dispatchToUi = null,
        TimeSpan? debounce = null)
    {
        _wasmPath = Path.GetFullPath(wasmPath);
        _loader = loader;
        _dispatchToUi = dispatchToUi ?? (action => action());
        _debounce = debounce ?? TimeSpan.FromMilliseconds(120);

        _current = _loader(ReadBytesWithRetry(_wasmPath));

        var dir = Path.GetDirectoryName(_wasmPath)
            ?? throw new ArgumentException($"Cannot determine directory for '{wasmPath}'.", nameof(wasmPath));
        var fileName = Path.GetFileName(_wasmPath);

        _watcher = new FileSystemWatcher(dir, fileName)
        {
            NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.Size | NotifyFilters.FileName | NotifyFilters.CreationTime,
            EnableRaisingEvents = true,
        };
        _watcher.Changed += OnFileEvent;
        _watcher.Created += OnFileEvent;
        _watcher.Renamed += OnFileEvent;
    }

    /// <summary>Trigger an immediate reload from disk (also used internally after debounce).</summary>
    public void ReloadNow()
    {
        byte[] bytes;
        try
        {
            bytes = ReadBytesWithRetry(_wasmPath);
        }
        catch (Exception ex)
        {
            _dispatchToUi(() => ReloadFailed?.Invoke(ex));
            return;
        }

        _dispatchToUi(() =>
        {
            try
            {
                var next = _loader(bytes);
                FaberWasmInstance previous;
                lock (_gate)
                {
                    if (_disposed)
                    {
                        next.Dispose();
                        return;
                    }
                    previous = _current;
                    _current = next;
                }
                previous.Dispose();
                Reloaded?.Invoke(next);
            }
            catch (Exception ex)
            {
                ReloadFailed?.Invoke(ex);
            }
        });
    }

    private void OnFileEvent(object sender, FileSystemEventArgs e)
    {
        lock (_gate)
        {
            if (_disposed) return;
            _debounceTimer?.Dispose();
            _debounceTimer = new Timer(_ => ReloadNow(), null, _debounce, Timeout.InfiniteTimeSpan);
        }
    }

    private static byte[] ReadBytesWithRetry(string path)
    {
        Exception? last = null;
        for (var attempt = 0; attempt < 10; attempt++)
        {
            try
            {
                using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                if (stream.Length == 0)
                {
                    Thread.Sleep(25);
                    continue;
                }
                using var ms = new MemoryStream((int)stream.Length);
                stream.CopyTo(ms);
                return ms.ToArray();
            }
            catch (IOException ex)
            {
                last = ex;
                Thread.Sleep(30);
            }
        }
        throw last ?? new IOException($"Failed to read non-empty Wasm binary from '{path}'.");
    }

    public void Dispose()
    {
        FaberWasmInstance toDispose;
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            _debounceTimer?.Dispose();
            _debounceTimer = null;
            toDispose = _current;
        }
        _watcher.EnableRaisingEvents = false;
        _watcher.Dispose();
        toDispose.Dispose();
    }
}
