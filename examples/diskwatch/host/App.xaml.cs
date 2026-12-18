using System.Drawing;
using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Threading;
using Faber.WasmRuntime;
using Faber.Windows;
using Forms = System.Windows.Forms;

namespace DiskwatchWindows;

public partial class App : System.Windows.Application
{
    private FaberWindowsHost? _host;
    private FaberWasmHotReloader? _reloader;
    private int _coreHandle;
    private Forms.NotifyIcon? _tray;
    private HudWindow? _hud;
    private DispatcherTimer? _pollTimer;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        var wasmPath = e.Args.Length > 0 && !e.Args[0].StartsWith("--", StringComparison.Ordinal)
            ? e.Args[0]
            : Path.Combine(AppContext.BaseDirectory, "app.wasm");

        if (!File.Exists(wasmPath))
        {
            System.Windows.MessageBox.Show(
                $"Missing {wasmPath}.\nBuild first with: faber-windows.ps1 build -Entry examples\\diskwatch\\src\\main.fab -Out examples\\diskwatch\\dist",
                "Diskwatch");
            Shutdown(1);
            return;
        }

        _host = new FaberWindowsHost(
            appName: "Diskwatch",
            dispatchToUi: action => Dispatcher.BeginInvoke(action));

        _hud = new HudWindow();
        _tray = new Forms.NotifyIcon
        {
            Icon = SystemIcons.Information,
            Text = "Diskwatch (Faber)",
            Visible = true,
            ContextMenuStrip = BuildTrayMenu(),
        };
        _tray.DoubleClick += (_, _) => ToggleHud();

        _host.NotificationPosted += (_, title, body, _) =>
            Dispatcher.BeginInvoke(() => _tray.ShowBalloonTip(4000, title, body, Forms.ToolTipIcon.Warning));

        _reloader = new FaberWasmHotReloader(
            wasmPath,
            LoadAndInitCore,
            dispatchToUi: action => Dispatcher.BeginInvoke(action));

        _reloader.Reloaded += _ => RefreshSample();

        RefreshSample();
        _pollTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(15) };
        _pollTimer.Tick += (_, _) => RefreshSample();
        _pollTimer.Start();
    }

    private FaberWasmInstance LoadAndInitCore(byte[] bytes)
    {
        var wasm = FaberWasmInstance.Load(bytes);
        _host!.Install(wasm);
        wasm.RunMain();
        var root = Path.GetPathRoot(Environment.SystemDirectory) ?? "C:\\";
        _coreHandle = wasm.CallHandleCreate("diskwatch_create", root, 20.0, 25.0);
        return wasm;
    }

    private void RefreshSample()
    {
        if (_reloader is null || _coreHandle == 0) return;
        var wasm = _reloader.Current;
        var summary = CallHandleText(wasm, "diskwatch_sample", _coreHandle);
        var usedPct = wasm.CallHandleF64("diskwatch_used_pct", _coreHandle);
        var alert = wasm.CallHandleBool("diskwatch_alert_active", _coreHandle);
        var dirsJson = CallHandleText(wasm, "diskwatch_scan_home", _coreHandle);

        var rows = new List<string>();
        try
        {
            using var doc = JsonDocument.Parse(dirsJson);
            if (doc.RootElement.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in doc.RootElement.EnumerateArray())
                {
                    var name = item.GetProperty("name").GetString() ?? "";
                    var bytes = item.GetProperty("bytes").GetInt64();
                    rows.Add($"{name,-24} {bytes / 1073741824.0,6:F2} GB");
                }
            }
        }
        catch { }

        if (_tray is not null) _tray.Text = summary.Length > 63 ? summary[..63] : summary;
        _hud?.UpdateView(summary, usedPct, alert, rows);
    }

    private static string CallHandleText(FaberWasmInstance wasm, string exportName, int handle)
        => wasm.CallHandleText(exportName, handle);

    private Forms.ContextMenuStrip BuildTrayMenu()
    {
        var menu = new Forms.ContextMenuStrip();
        menu.Items.Add("Show / Hide HUD", null, (_, _) => ToggleHud());
        menu.Items.Add("Refresh Now", null, (_, _) => RefreshSample());
        var loginItem = new Forms.ToolStripMenuItem("Launch at Login")
        {
            Checked = FaberWindowsLaunchAtLogin.IsEnabled("Diskwatch"),
            CheckOnClick = true,
        };
        loginItem.Click += (_, _) => FaberWindowsLaunchAtLogin.SetEnabled("Diskwatch", loginItem.Checked);
        menu.Items.Add(loginItem);
        menu.Items.Add(new Forms.ToolStripSeparator());
        menu.Items.Add("Quit", null, (_, _) => Shutdown());
        return menu;
    }

    private void ToggleHud()
    {
        if (_hud is null) return;
        if (_hud.IsVisible) _hud.Hide(); else _hud.Show();
    }

    protected override void OnExit(ExitEventArgs e)
    {
        _pollTimer?.Stop();
        _tray?.Dispose();
        _reloader?.Dispose();
        _host?.Dispose();
        base.OnExit(e);
    }
}
