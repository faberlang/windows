using System.Drawing;
using System.IO;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Threading;
using Faber.WasmRuntime;
using Faber.Windows;
using Forms = System.Windows.Forms;

namespace DictateWindows;

public partial class App : System.Windows.Application
{
    private const int HotkeyIdToggle = 9001;
    private const int WmHotkey = 0x0312;

    private FaberWindowsHost? _host;
    private FaberWasmHotReloader? _reloader;
    private int _coreHandle;
    private Forms.NotifyIcon? _tray;
    private PillWindow? _pill;
    private HwndSource? _hotkeySink;
    private DispatcherTimer? _meterTimer;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        var wasmPath = e.Args.Length > 0 && !e.Args[0].StartsWith("--", StringComparison.Ordinal)
            ? e.Args[0]
            : Path.Combine(AppContext.BaseDirectory, "app.wasm");

        if (!File.Exists(wasmPath))
        {
            System.Windows.MessageBox.Show(
                $"Missing {wasmPath}.\nBuild first with: faber-windows.ps1 build -Entry examples\\dictate\\src\\main.fab -Out examples\\dictate\\dist",
                "Dictate");
            Shutdown(1);
            return;
        }

        _host = new FaberWindowsHost(
            appName: "Dictate",
            dispatchToUi: action => Dispatcher.BeginInvoke(action));

        _pill = new PillWindow();
        _tray = new Forms.NotifyIcon
        {
            Icon = SystemIcons.Application,
            Text = "Dictate (Ctrl+Shift+Space)",
            Visible = true,
            ContextMenuStrip = BuildTrayMenu(),
        };

        _reloader = new FaberWasmHotReloader(
            wasmPath,
            LoadAndInitCore,
            dispatchToUi: action => Dispatcher.BeginInvoke(action));

        RegisterToggleHotkey();

        _meterTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(33) };
        _meterTimer.Tick += (_, _) => TickMeter();
        _meterTimer.Start();
    }

    private FaberWasmInstance LoadAndInitCore(byte[] bytes)
    {
        var wasm = FaberWasmInstance.Load(bytes);
        _host!.Install(wasm);
        wasm.RunMain();
        _coreHandle = wasm.CallHandle("dictate_create");
        return wasm;
    }

    private void RegisterToggleHotkey()
    {
        var parameters = new HwndSourceParameters("FaberDictateHotkeySink") { Width = 0, Height = 0 };
        _hotkeySink = new HwndSource(parameters);
        _hotkeySink.AddHook(WndProc);
        if (FaberWindowsInput.TryParseChord("Ctrl+Shift+Space", out var mods, out var vk))
        {
            FaberWindowsInput.RegisterGlobalHotKey(_hotkeySink.Handle, HotkeyIdToggle, mods, vk);
        }
    }

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == WmHotkey && wParam.ToInt32() == HotkeyIdToggle)
        {
            ToggleRecording();
            handled = true;
        }
        return IntPtr.Zero;
    }

    private void ToggleRecording()
    {
        if (_reloader is null || _coreHandle == 0) return;
        var wasm = _reloader.Current;
        var status = wasm.CallHandleText("dictate_toggle", _coreHandle);
        var recording = wasm.CallHandleBool("dictate_is_recording", _coreHandle);
        if (_tray is not null) _tray.Text = status.Length > 63 ? status[..63] : status;
        if (recording)
        {
            _pill?.UpdateMeter(0.0, status);
            _pill?.Show();
        }
        else
        {
            _pill?.Hide();
        }
    }

    private void TickMeter()
    {
        if (_reloader is null || _coreHandle == 0 || _pill is null || !_pill.IsVisible) return;
        var wasm = _reloader.Current;
        var rms = wasm.CallHandleF64("dictate_poll_level", _coreHandle);
        var status = wasm.CallHandleText("dictate_status", _coreHandle);
        _pill.UpdateMeter(rms, status);
    }

    private Forms.ContextMenuStrip BuildTrayMenu()
    {
        var menu = new Forms.ContextMenuStrip();
        menu.Items.Add("Toggle Dictation (Ctrl+Shift+Space)", null, (_, _) => ToggleRecording());
        var loginItem = new Forms.ToolStripMenuItem("Launch at Login")
        {
            Checked = FaberWindowsLaunchAtLogin.IsEnabled("Dictate"),
            CheckOnClick = true,
        };
        loginItem.Click += (_, _) => FaberWindowsLaunchAtLogin.SetEnabled("Dictate", loginItem.Checked);
        menu.Items.Add(loginItem);
        menu.Items.Add(new Forms.ToolStripSeparator());
        menu.Items.Add("Quit", null, (_, _) => Shutdown());
        return menu;
    }

    protected override void OnExit(ExitEventArgs e)
    {
        _meterTimer?.Stop();
        if (_hotkeySink is not null)
        {
            FaberWindowsInput.UnregisterGlobalHotKey(_hotkeySink.Handle, HotkeyIdToggle);
            _hotkeySink.Dispose();
        }
        _tray?.Dispose();
        _reloader?.Dispose();
        _host?.Dispose();
        base.OnExit(e);
    }
}
