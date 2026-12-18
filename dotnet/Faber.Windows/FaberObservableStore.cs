using System.ComponentModel;
using System.Runtime.CompilerServices;
using Faber.WasmRuntime;

namespace Faber.Windows;

/// <summary>
/// Thin UI-bound observable store base class mirroring <c>faberlang/apple</c>'s SwiftUI store pattern.
///
/// Subclass this in your WinUI 3 / WPF / Avalonia app, supply a UI-thread dispatcher
/// (e.g. <c>DispatcherQueue.TryEnqueue</c>), and project your Faber snapshot on <see cref="OnUiInvalidated"/>.
/// </summary>
public abstract class FaberObservableStore : INotifyPropertyChanged, IDisposable
{
    private readonly Action<Action> _dispatchToUi;

    public FaberWasmInstance Wasm { get; }
    public FaberWindowsHost Host { get; }

    public event PropertyChangedEventHandler? PropertyChanged;

    protected FaberObservableStore(
        byte[] wasmBytes,
        string appName,
        Action<Action>? dispatchToUi = null,
        Action<string>? onDiagnostic = null)
    {
        _dispatchToUi = dispatchToUi ?? (action => action());
        Host = new FaberWindowsHost(appName, _dispatchToUi, onDiagnostic);
        Wasm = FaberWasmInstance.Load(wasmBytes, new FaberWasmOptions
        {
            OnDiagnostic = onDiagnostic,
        });
        Host.Install(Wasm);
        Host.UiInvalidated += topic => _dispatchToUi(() => OnUiInvalidated(topic));
    }

    /// <summary>Called on the UI thread whenever Faber invokes <c>windows:app/notify_ui</c>.</summary>
    protected abstract void OnUiInvalidated(string topic);

    protected void RaisePropertyChanged([CallerMemberName] string? propertyName = null)
        => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));

    public virtual void Dispose()
    {
        Host.Dispose();
        Wasm.Dispose();
        GC.SuppressFinalize(this);
    }
}
