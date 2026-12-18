using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Net.WebSockets;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using Faber.WasmRuntime;

namespace Faber.Windows;

/// <summary>
/// Default Windows platform host implementing the standard <c>@faberlang/windows:*</c> routes
/// over <see cref="FaberWasmInstance"/> (Windows counterpart to <c>FaberAppleHost</c>).
/// </summary>
public class FaberWindowsHost : IDisposable
{
    private readonly string _appName;
    private readonly Action<Action> _dispatchToUi;
    private readonly Action<string> _log;
    private readonly FaberWindowsJsonCache _json = new();
    private readonly HttpClient _http = new();
    private readonly ConcurrentDictionary<string, CancellationTokenSource> _httpRequests = new();
    private readonly ConcurrentDictionary<string, ManagedWebSocket> _websockets = new();
    private readonly ConcurrentDictionary<string, Timer> _timers = new();
    private readonly ConcurrentDictionary<string, ManagedProcess> _processes = new();
    private readonly ConcurrentDictionary<string, FileSystemWatcher> _watchers = new();
    private readonly ConcurrentDictionary<string, (string Chord, string CallbackRoute)> _hotkeys = new();
    private readonly ConcurrentDictionary<string, bool> _windowVisibility = new();
    private readonly FaberWindowsJobObject _jobObject = new();
    private readonly Dictionary<string, string> _settings;
    private readonly string _settingsPath;

    public FaberWindowsVault Vault { get; }
    public FaberWindowsAudioIn AudioIn { get; } = new();
    public FaberGameSurface Game { get; } = new();

    public event Action<string>? UiInvalidated;
    public event Action? ActivateRequested;
    public event Action? QuitRequested;
    public event Action<string, string, string, string>? NotificationPosted;
    public event Action<string>? NotificationRemoved;
    public event Action<string, string>? TrayIconChanged;
    public event Action<string>? TrayMenuChanged;
    public event Action? TrayRemoved;
    public event Action<string, string, string>? WindowCommandRequested;
    public event Action<string, string, string>? HotkeyRegistered;
    public event Action<string>? HotkeyUnregistered;

    public FaberWindowsHost(
        string appName = "FaberApp",
        Action<Action>? dispatchToUi = null,
        Action<string>? log = null)
    {
        _appName = appName;
        _dispatchToUi = dispatchToUi ?? (action => action());
        _log = log ?? Console.WriteLine;

        var localDir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            _appName);
        _settingsPath = Path.Combine(localDir, "settings.json");
        _settings = LoadSettings(_settingsPath);
        Vault = new FaberWindowsVault(Path.Combine(localDir, "vault"));
    }

    /// <summary>Register all standard <c>@faberlang/windows:*</c> route handlers on <paramref name="wasm"/>.</summary>
    public virtual void Install(FaberWasmInstance wasm)
    {
        // --- windows:os/* ---
        wasm.RegisterRoute("@faberlang/windows:os/home_dir", _ => Environment.GetFolderPath(Environment.SpecialFolder.UserProfile));
        wasm.RegisterRoute("@faberlang/windows:os/env", opener => Environment.GetEnvironmentVariable(opener?.ToString() ?? "") ?? "");
        wasm.RegisterRoute("@faberlang/windows:os/now_secs", _ => DateTimeOffset.UtcNow.ToUnixTimeSeconds());
        wasm.RegisterRoute("@faberlang/windows:os/now_ms", _ => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
        wasm.RegisterRoute("@faberlang/windows:os/monotonic_ns", _ => (long)(Stopwatch.GetTimestamp() * (1_000_000_000.0 / Stopwatch.Frequency)));
        wasm.RegisterRoute("@faberlang/windows:os/log", opener => { _log(opener?.ToString() ?? ""); return null; });
        wasm.RegisterRoute("@faberlang/windows:os/platform", _ => OperatingSystem.IsWindows() ? "windows" : RuntimeInformation.OSDescription);
        wasm.RegisterRoute("@faberlang/windows:os/arch", _ => RuntimeInformation.OSArchitecture.ToString().ToLowerInvariant());
        wasm.RegisterRoute("@faberlang/windows:power/source", _ => GetPowerSource());

        // --- windows:fs/* ---
        wasm.RegisterRoute("@faberlang/windows:fs/read_text", opener =>
        {
            var path = opener?.ToString() ?? "";
            return File.Exists(path) ? File.ReadAllText(path, Encoding.UTF8) : "";
        });
        wasm.RegisterRoute("@faberlang/windows:fs/write_text", opener =>
        {
            var args = UnpackStrings(opener);
            if (args.Length < 2) return false;
            var dir = Path.GetDirectoryName(args[0]);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            File.WriteAllText(args[0], args[1], new UTF8Encoding(false));
            return true;
        });
        wasm.RegisterRoute("@faberlang/windows:fs/exists", opener =>
        {
            var p = opener?.ToString() ?? "";
            return File.Exists(p) || Directory.Exists(p);
        });
        wasm.RegisterRoute("@faberlang/windows:fs/documents_dir", _ => Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments));
        wasm.RegisterRoute("@faberlang/windows:fs/local_app_data_dir", _ => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), _appName));
        wasm.RegisterRoute("@faberlang/windows:fs/roaming_app_data_dir", _ => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), _appName));
        wasm.RegisterRoute("@faberlang/windows:fs/caches_dir", _ => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), _appName, "Cache"));
        wasm.RegisterRoute("@faberlang/windows:fs/list_dir", opener =>
        {
            var p = opener?.ToString() ?? "";
            if (!Directory.Exists(p)) return "[]";
            return JsonSerializer.Serialize(Directory.GetFileSystemEntries(p).Select(Path.GetFileName));
        });
        wasm.RegisterRoute("@faberlang/windows:fs/is_dir", opener => Directory.Exists(opener?.ToString() ?? ""));
        wasm.RegisterRoute("@faberlang/windows:fs/mkdir_all", opener =>
        {
            var p = opener?.ToString() ?? "";
            if (string.IsNullOrEmpty(p)) return false;
            Directory.CreateDirectory(p);
            return true;
        });
        wasm.RegisterRoute("@faberlang/windows:fs/remove", opener =>
        {
            var p = opener?.ToString() ?? "";
            if (File.Exists(p)) { File.Delete(p); return true; }
            if (Directory.Exists(p)) { Directory.Delete(p, true); return true; }
            return false;
        });
        wasm.RegisterRoute("@faberlang/windows:fs/read_tail", opener =>
        {
            var args = UnpackStrings(opener);
            if (args.Length < 2) return "{\"offset\":0,\"text\":\"\"}";
            var offset = long.TryParse(args[1], CultureInfo.InvariantCulture, out var parsed) ? parsed : 0L;
            return ReadTailJson(args[0], offset);
        });
        wasm.RegisterRoute("@faberlang/windows:fs/watch_start", (opener, answer) => StartWatcher(UnpackStrings(opener), answer));
        wasm.RegisterRoute("@faberlang/windows:fs/watch_stop", opener => StopWatcher(opener?.ToString() ?? ""));

        // --- windows:vault/* (Windows DPAPI) ---
        wasm.RegisterRoute("@faberlang/windows:vault/get", opener =>
        {
            var args = UnpackStrings(opener);
            return args.Length >= 2 ? Vault.Get(args[0], args[1]) : "";
        });
        wasm.RegisterRoute("@faberlang/windows:vault/set", opener =>
        {
            var args = UnpackStrings(opener);
            return args.Length >= 3 && Vault.Set(args[0], args[1], args[2]);
        });
        wasm.RegisterRoute("@faberlang/windows:vault/delete", opener =>
        {
            var args = UnpackStrings(opener);
            return args.Length >= 2 && Vault.Delete(args[0], args[1]);
        });
        wasm.RegisterRoute("@faberlang/windows:vault/exists", opener =>
        {
            var args = UnpackStrings(opener);
            return args.Length >= 2 && Vault.Exists(args[0], args[1]);
        });

        // --- windows:clipboard/* (Win32 Unicode clipboard) ---
        wasm.RegisterRoute("@faberlang/windows:clipboard/get_text", _ => FaberWindowsClipboard.GetText());
        wasm.RegisterRoute("@faberlang/windows:clipboard/set_text", opener =>
        {
            FaberWindowsClipboard.SetText(opener?.ToString() ?? "");
            return null;
        });

        // --- windows:settings/* ---
        wasm.RegisterRoute("@faberlang/windows:settings/get_string", opener => GetSetting(opener?.ToString() ?? ""));
        wasm.RegisterRoute("@faberlang/windows:settings/set_string", opener =>
        {
            var args = UnpackStrings(opener);
            if (args.Length >= 2) SetSetting(args[0], args[1]);
            return null;
        });
        wasm.RegisterRoute("@faberlang/windows:settings/get_bool", opener => string.Equals(GetSetting(opener?.ToString() ?? ""), "true", StringComparison.OrdinalIgnoreCase));
        wasm.RegisterRoute("@faberlang/windows:settings/set_bool", opener =>
        {
            var args = UnpackStrings(opener);
            if (args.Length >= 2) SetSetting(args[0], args[1]);
            return null;
        });
        wasm.RegisterRoute("@faberlang/windows:settings/get_int", opener => long.TryParse(GetSetting(opener?.ToString() ?? ""), CultureInfo.InvariantCulture, out var v) ? v : 0L);
        wasm.RegisterRoute("@faberlang/windows:settings/set_int", opener =>
        {
            var args = UnpackStrings(opener);
            if (args.Length >= 2) SetSetting(args[0], args[1]);
            return null;
        });
        wasm.RegisterRoute("@faberlang/windows:settings/remove", opener => { RemoveSetting(opener?.ToString() ?? ""); return null; });

        // --- windows:url/open ---
        wasm.RegisterRoute("@faberlang/windows:url/open", opener =>
        {
            var url = opener?.ToString() ?? "";
            if (string.IsNullOrWhiteSpace(url)) return false;
            try
            {
                Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
                return true;
            }
            catch
            {
                return false;
            }
        });

        // --- windows:json/* ---
        wasm.RegisterRoute("@faberlang/windows:json/has", opener =>
        {
            var args = UnpackStrings(opener);
            return args.Length >= 2 && _json.Has(args[0], args[1]);
        });
        wasm.RegisterRoute("@faberlang/windows:json/get", opener =>
        {
            var args = UnpackStrings(opener);
            return args.Length >= 2 ? _json.Get(args[0], args[1]) : "";
        });
        wasm.RegisterRoute("@faberlang/windows:json/len", opener =>
        {
            var args = UnpackStrings(opener);
            return args.Length >= 2 ? _json.Length(args[0], args[1]) : 0L;
        });
        wasm.RegisterRoute("@faberlang/windows:json/raw", opener =>
        {
            var args = UnpackStrings(opener);
            return args.Length >= 2 ? _json.Raw(args[0], args[1]) : "";
        });
        wasm.RegisterRoute("@faberlang/windows:json/quote", opener => FaberWindowsJsonCache.Quote(opener?.ToString() ?? ""));

        // --- windows:http/* ---
        wasm.RegisterRoute("@faberlang/windows:http/request", (opener, answer) => StartHttpRequest(UnpackStrings(opener), answer));
        wasm.RegisterRoute("@faberlang/windows:http/cancel", opener =>
        {
            var id = opener?.ToString() ?? "";
            if (_httpRequests.TryRemove(id, out var cts))
            {
                cts.Cancel();
                cts.Dispose();
                return true;
            }
            return false;
        });

        // --- windows:ws/* ---
        wasm.RegisterRoute("@faberlang/windows:ws/connect", (opener, answer) => ConnectWebSocket(UnpackStrings(opener), answer));
        wasm.RegisterRoute("@faberlang/windows:ws/send", opener => SendWebSocket(UnpackStrings(opener)));
        wasm.RegisterRoute("@faberlang/windows:ws/close", opener => CloseWebSocket(opener?.ToString() ?? ""));
        wasm.RegisterRoute("@faberlang/windows:ws/state", opener =>
            _websockets.TryGetValue(opener?.ToString() ?? "", out var ws) ? ws.State : "closed");

        // --- windows:app/* ---
        wasm.RegisterRoute("@faberlang/windows:app/activate", _ => { ActivateRequested?.Invoke(); return null; });
        wasm.RegisterRoute("@faberlang/windows:app/notify_ui", opener =>
        {
            var topic = opener?.ToString() ?? "";
            UiInvalidated?.Invoke(topic);
            return null;
        });
        wasm.RegisterRoute("@faberlang/windows:app/quit", _ => { QuitRequested?.Invoke(); return null; });
        wasm.RegisterRoute("@faberlang/windows:app/launch_at_login_status", _ =>
            OperatingSystem.IsWindows()
                ? (FaberWindowsLaunchAtLogin.IsEnabled(_appName) ? "enabled" : "disabled")
                : "unsupported");
        wasm.RegisterRoute("@faberlang/windows:app/set_launch_at_login", opener =>
            opener is bool enabled && FaberWindowsLaunchAtLogin.SetEnabled(_appName, enabled));
        wasm.RegisterRoute("@faberlang/windows:app/start_timer", (opener, answer) =>
        {
            var args = UnpackStrings(opener);
            if (args.Length < 4) return null;
            var name = args[0];
            var ms = Math.Max(1, int.TryParse(args[1], out var parsed) ? parsed : 1000);
            var repeats = string.Equals(args[2], "true", StringComparison.OrdinalIgnoreCase);
            var cbRoute = args[3];
            StopTimer(name);
            var timer = new Timer(_ => _dispatchToUi(() => answer(cbRoute, name)), null, ms, repeats ? ms : Timeout.Infinite);
            _timers[name] = timer;
            return null;
        });
        wasm.RegisterRoute("@faberlang/windows:app/stop_timer", opener => { StopTimer(opener?.ToString() ?? ""); return null; });

        // --- windows:process/* (Job Object supervised) ---
        wasm.RegisterRoute("@faberlang/windows:process/spawn", (opener, answer) => SpawnManagedProcess(UnpackStrings(opener), answer));
        wasm.RegisterRoute("@faberlang/windows:process/write_stdin", opener =>
        {
            var args = UnpackStrings(opener);
            if (args.Length < 2 || !_processes.TryGetValue(args[0], out var mp)) return false;
            mp.Process.StandardInput.Write(args[1]);
            mp.Process.StandardInput.Flush();
            return true;
        });
        wasm.RegisterRoute("@faberlang/windows:process/close_stdin", opener =>
        {
            if (!_processes.TryGetValue(opener?.ToString() ?? "", out var mp)) return false;
            mp.Process.StandardInput.Close();
            return true;
        });
        wasm.RegisterRoute("@faberlang/windows:process/signal", opener =>
        {
            var args = UnpackStrings(opener);
            if (args.Length < 2 || !_processes.TryGetValue(args[0], out var mp)) return false;
            mp.Process.Kill(entireProcessTree: true);
            return true;
        });
        wasm.RegisterRoute("@faberlang/windows:process/is_running", opener =>
            _processes.TryGetValue(opener?.ToString() ?? "", out var mp) && !mp.Process.HasExited);
        wasm.RegisterRoute("@faberlang/windows:process/list", _ =>
            JsonSerializer.Serialize(_processes.Keys.OrderBy(k => k)));
        wasm.RegisterRoute("@faberlang/windows:process/find_by_name", opener =>
            FaberWindowsDesktopNative.IsSystemProcessRunning(opener?.ToString() ?? ""));
        wasm.RegisterRoute("@faberlang/windows:window/active_title", _ =>
            FaberWindowsDesktopNative.GetActiveWindowTitle());
        wasm.RegisterRoute("@faberlang/windows:window/foreground_info", _ =>
            FaberWindowsDesktopNative.GetForegroundWindowInfoJson());
        wasm.RegisterRoute("@faberlang/windows:window/process_bounds", opener =>
            FaberWindowsDesktopNative.GetProcessWindowBoundsJson(opener?.ToString() ?? ""));

        // --- windows:notify/*, tray/*, window/*, hotkey/* (UI-shell bound) ---
        wasm.RegisterRoute("@faberlang/windows:notify/post", opener =>
        {
            var args = UnpackStrings(opener);
            if (args.Length < 3) return false;
            var clickRoute = args.Length >= 4 ? args[3] : "";
            NotificationPosted?.Invoke(args[0], args[1], args[2], clickRoute);
            return true;
        });
        wasm.RegisterRoute("@faberlang/windows:notify/remove", opener =>
        {
            NotificationRemoved?.Invoke(opener?.ToString() ?? "");
            return null;
        });
        wasm.RegisterRoute("@faberlang/windows:tray/set_icon", opener =>
        {
            var args = UnpackStrings(opener);
            var title = args.Length >= 1 ? args[0] : "";
            var tooltip = args.Length >= 2 ? args[1] : "";
            TrayIconChanged?.Invoke(title, tooltip);
            return true;
        });
        wasm.RegisterRoute("@faberlang/windows:tray/set_menu", opener =>
        {
            var args = UnpackStrings(opener);
            var menuJson = args.Length >= 1 ? args[0] : "[]";
            TrayMenuChanged?.Invoke(menuJson);
            return true;
        });
        wasm.RegisterRoute("@faberlang/windows:tray/remove", _ =>
        {
            TrayRemoved?.Invoke();
            return null;
        });
        wasm.RegisterRoute("@faberlang/windows:window/open", opener =>
        {
            var args = UnpackStrings(opener);
            if (args.Length < 1) return false;
            _windowVisibility[args[0]] = true;
            WindowCommandRequested?.Invoke("open", args[0], JsonSerializer.Serialize(args));
            return true;
        });
        wasm.RegisterRoute("@faberlang/windows:window/set_content", opener =>
        {
            var args = UnpackStrings(opener);
            if (args.Length < 2) return false;
            WindowCommandRequested?.Invoke("set_content", args[0], args[1]);
            return true;
        });
        wasm.RegisterRoute("@faberlang/windows:window/set_title", opener =>
        {
            var args = UnpackStrings(opener);
            if (args.Length < 2) return false;
            WindowCommandRequested?.Invoke("set_title", args[0], args[1]);
            return true;
        });
        wasm.RegisterRoute("@faberlang/windows:window/show", opener =>
        {
            var id = opener?.ToString() ?? "";
            _windowVisibility[id] = true;
            WindowCommandRequested?.Invoke("show", id, "");
            return true;
        });
        wasm.RegisterRoute("@faberlang/windows:window/hide", opener =>
        {
            var id = opener?.ToString() ?? "";
            _windowVisibility[id] = false;
            WindowCommandRequested?.Invoke("hide", id, "");
            return true;
        });
        wasm.RegisterRoute("@faberlang/windows:window/close", opener =>
        {
            var id = opener?.ToString() ?? "";
            _windowVisibility[id] = false;
            WindowCommandRequested?.Invoke("close", id, "");
            return true;
        });
        wasm.RegisterRoute("@faberlang/windows:window/is_visible", opener =>
            _windowVisibility.TryGetValue(opener?.ToString() ?? "", out var vis) && vis);
        wasm.RegisterRoute("@faberlang/windows:hotkey/register", opener =>
        {
            var args = UnpackStrings(opener);
            if (args.Length < 3) return false;
            if (!FaberWindowsInput.TryParseChord(args[1], out _, out _)) return false;
            _hotkeys[args[0]] = (args[1], args[2]);
            HotkeyRegistered?.Invoke(args[0], args[1], args[2]);
            return true;
        });
        wasm.RegisterRoute("@faberlang/windows:hotkey/unregister", opener =>
        {
            var id = opener?.ToString() ?? "";
            if (!_hotkeys.TryRemove(id, out _)) return false;
            HotkeyUnregistered?.Invoke(id);
            return true;
        });
        wasm.RegisterRoute("@faberlang/windows:hotkey/unregister_all", _opener =>
        {
            foreach (var id in _hotkeys.Keys.ToArray())
            {
                if (_hotkeys.TryRemove(id, out _)) HotkeyUnregistered?.Invoke(id);
            }
            return null;
        });
        wasm.RegisterRoute("@faberlang/windows:hotkey/list", _ =>
            JsonSerializer.Serialize(_hotkeys.Select(kv => new { id = kv.Key, chord = kv.Value.Chord, route = kv.Value.CallbackRoute })));

        // --- windows:disk/* ---
        wasm.RegisterRoute("@faberlang/windows:disk/volume_stats", opener =>
            FaberWindowsDisk.GetVolumeStatsJson(opener?.ToString()));
        wasm.RegisterRoute("@faberlang/windows:disk/measure_dir", opener =>
        {
            var (bytes, files) = FaberWindowsDisk.MeasureDirectory(opener?.ToString() ?? "");
            return JsonSerializer.Serialize(new { bytes, files });
        });
        wasm.RegisterRoute("@faberlang/windows:disk/scan_top_children", opener =>
        {
            var args = UnpackStrings(opener);
            if (args.Length < 1) return "[]";
            var max = args.Length >= 2 && int.TryParse(args[1], CultureInfo.InvariantCulture, out var m) ? m : 20;
            return FaberWindowsDisk.ScanTopChildrenJson(args[0], max);
        });

        // --- windows:audio/* & windows:input/* ---
        wasm.RegisterRoute("@faberlang/windows:audio/record_start", _ => AudioIn.Start() ?? "");
        wasm.RegisterRoute("@faberlang/windows:audio/record_stop", _ => AudioIn.Stop().Select(static s => (long)s));
        wasm.RegisterRoute("@faberlang/windows:audio/record_cancel", _ => { AudioIn.Cancel(); return null; });
        wasm.RegisterRoute("@faberlang/windows:audio/level_rms", _ => AudioIn.LatestRms);
        wasm.RegisterRoute("@faberlang/windows:input/modifier_flags", _ => FaberWindowsInput.ModifierBitmask());
        wasm.RegisterRoute("@faberlang/windows:input/is_key_down", opener =>
            opener is long vk && FaberWindowsInput.IsVirtualKeyDown((int)vk));
        wasm.RegisterRoute("@faberlang/windows:input/send_ctrl_v", _ => FaberWindowsInput.SendCtrlV());

        // --- windows:game/* ---
        wasm.RegisterRoute("@faberlang/windows:game/window_create", opener =>
        {
            var args = UnpackStrings(opener);
            if (args.Length < 5) return false;
            Game.Title = args[0];
            if (double.TryParse(args[1], CultureInfo.InvariantCulture, out var w)) Game.ViewportWidth = w;
            if (double.TryParse(args[2], CultureInfo.InvariantCulture, out var h)) Game.ViewportHeight = h;
            Game.TickRoute = args[4];
            return true;
        });
        wasm.RegisterRoute("@faberlang/windows:game/set_title", opener => { Game.Title = opener?.ToString() ?? ""; return null; });
        wasm.RegisterRoute("@faberlang/windows:game/request_quit", _ => { Game.RequestQuit(); QuitRequested?.Invoke(); return null; });
        wasm.RegisterRoute("@faberlang/windows:game/delta_secs", _ => Game.DeltaSecs);
        wasm.RegisterRoute("@faberlang/windows:game/elapsed_secs", _ => Game.ElapsedSecs);
        wasm.RegisterRoute("@faberlang/windows:game/frame_index", _ => Game.FrameIndex);
        wasm.RegisterRoute("@faberlang/windows:game/fps", _ => Game.Fps);
        wasm.RegisterRoute("@faberlang/windows:game/viewport", _ => new[] { Game.ViewportWidth, Game.ViewportHeight, Game.DpiScale });
        wasm.RegisterRoute("@faberlang/windows:game/input_keys", _ => Game.PressedKeyCodes());
        wasm.RegisterRoute("@faberlang/windows:game/input_key_down", opener => Game.IsKeyDown(opener?.ToString() ?? ""));
        wasm.RegisterRoute("@faberlang/windows:game/input_mouse", _ => Game.MouseState());
        wasm.RegisterRoute("@faberlang/windows:game/input_gamepad", opener => Game.GamepadState(Convert.ToInt32(opener ?? 0, CultureInfo.InvariantCulture)));
        wasm.RegisterRoute("@faberlang/windows:game/draw_commands", opener =>
        {
            if (opener is double[] floats) Game.SubmitDrawCommands(floats);
            return null;
        });
        wasm.RegisterRoute("@faberlang/windows:game/draw_text", opener =>
        {
            var args = UnpackStrings(opener);
            if (args.Length >= 5)
            {
                double.TryParse(args[1], CultureInfo.InvariantCulture, out var x);
                double.TryParse(args[2], CultureInfo.InvariantCulture, out var y);
                double.TryParse(args[3], CultureInfo.InvariantCulture, out var size);
                Game.AddDrawText(args[0], x, y, size, args[4]);
            }
            return null;
        });
        wasm.RegisterRoute("@faberlang/windows:game/audio_play_tone", opener =>
        {
            if (opener is double[] vals && vals.Length >= 3)
            {
                Game.RequestTone(vals[0], vals[1], vals[2]);
            }
            return null;
        });
        wasm.RegisterRoute("@faberlang/windows:game/audio_play_pcm", opener =>
        {
            if (opener is double[] samples) Game.RequestPcm(samples);
            return null;
        });
        wasm.RegisterRoute("@faberlang/windows:game/audio_stop", _ => null);
    }

    private bool StartHttpRequest(string[] args, Func<string, string, string?> answer)
    {
        if (args.Length < 6) return false;
        var (id, method, url, headersJson, body, doneRoute) = (args[0], args[1], args[2], args[3], args[4], args[5]);
        var cts = new CancellationTokenSource();
        if (_httpRequests.TryRemove(id, out var existing)) { existing.Cancel(); existing.Dispose(); }
        _httpRequests[id] = cts;

        _ = Task.Run(async () =>
        {
            try
            {
                using var req = new HttpRequestMessage(new HttpMethod(method), url);
                if (!string.IsNullOrWhiteSpace(headersJson))
                {
                    var headers = JsonSerializer.Deserialize<Dictionary<string, string>>(headersJson);
                    if (headers is not null)
                    {
                        foreach (var kv in headers) req.Headers.TryAddWithoutValidation(kv.Key, kv.Value);
                    }
                }
                if (!string.IsNullOrEmpty(body) && method is not ("GET" or "HEAD"))
                {
                    req.Content = new StringContent(body, Encoding.UTF8, "application/json");
                }
                using var resp = await _http.SendAsync(req, cts.Token).ConfigureAwait(false);
                var respBody = await resp.Content.ReadAsStringAsync(cts.Token).ConfigureAwait(false);
                var payload = JsonSerializer.Serialize(new { id, ok = resp.IsSuccessStatusCode, status = (int)resp.StatusCode, body = respBody, error = "" });
                _dispatchToUi(() => answer(doneRoute, payload));
            }
            catch (Exception ex)
            {
                var payload = JsonSerializer.Serialize(new { id, ok = false, status = 0, body = "", error = ex.Message });
                _dispatchToUi(() => answer(doneRoute, payload));
            }
            finally
            {
                if (_httpRequests.TryRemove(id, out var finished)) finished.Dispose();
            }
        });
        return true;
    }

    private bool ConnectWebSocket(string[] args, Func<string, string, string?> answer)
    {
        if (args.Length < 4) return false;
        var (id, url, headersJson, eventRoute) = (args[0], args[1], args[2], args[3]);
        CloseWebSocket(id);

        var socket = new ClientWebSocket();
        if (!string.IsNullOrWhiteSpace(headersJson))
        {
            var headers = JsonSerializer.Deserialize<Dictionary<string, string>>(headersJson);
            if (headers is not null)
            {
                foreach (var kv in headers) socket.Options.SetRequestHeader(kv.Key, kv.Value);
            }
        }
        var cts = new CancellationTokenSource();
        var managed = new ManagedWebSocket(socket, cts);
        _websockets[id] = managed;

        _ = Task.Run(async () =>
        {
            try
            {
                await socket.ConnectAsync(new Uri(url), cts.Token).ConfigureAwait(false);
                managed.State = "open";
                _dispatchToUi(() => answer(eventRoute, JsonSerializer.Serialize(new { id, type = "open", data = "" })));

                var buf = new byte[16 * 1024];
                using var ms = new MemoryStream();
                while (socket.State == WebSocketState.Open && !cts.IsCancellationRequested)
                {
                    ms.SetLength(0);
                    WebSocketReceiveResult result;
                    do
                    {
                        result = await socket.ReceiveAsync(buf, cts.Token).ConfigureAwait(false);
                        if (result.MessageType == WebSocketMessageType.Close) break;
                        ms.Write(buf, 0, result.Count);
                    } while (!result.EndOfMessage);

                    if (result.MessageType == WebSocketMessageType.Close) break;
                    var text = Encoding.UTF8.GetString(ms.ToArray());
                    _dispatchToUi(() => answer(eventRoute, JsonSerializer.Serialize(new { id, type = "message", data = text })));
                }
            }
            catch (Exception ex)
            {
                _dispatchToUi(() => answer(eventRoute, JsonSerializer.Serialize(new { id, type = "error", data = ex.Message })));
            }
            finally
            {
                managed.State = "closed";
                _dispatchToUi(() => answer(eventRoute, JsonSerializer.Serialize(new { id, type = "close", data = "" })));
            }
        });
        return true;
    }

    private bool SendWebSocket(string[] args)
    {
        if (args.Length < 2 || !_websockets.TryGetValue(args[0], out var ws)) return false;
        if (ws.Socket.State != WebSocketState.Open) return false;
        var bytes = Encoding.UTF8.GetBytes(args[1]);
        _ = ws.Socket.SendAsync(bytes, WebSocketMessageType.Text, true, ws.Cts.Token);
        return true;
    }

    private bool CloseWebSocket(string id)
    {
        if (!_websockets.TryRemove(id, out var ws)) return false;
        ws.State = "closed";
        ws.Cts.Cancel();
        ws.Socket.Dispose();
        ws.Cts.Dispose();
        return true;
    }

    private bool SpawnManagedProcess(string[] args, Func<string, string, string?> answer)
    {
        if (args.Length < 6) return false;
        var (id, program, argsJson, cwd, envJson, eventRoute) = (args[0], args[1], args[2], args[3], args[4], args[5]);
        var psi = new ProcessStartInfo
        {
            FileName = program,
            WorkingDirectory = string.IsNullOrWhiteSpace(cwd) ? Environment.CurrentDirectory : cwd,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        if (!string.IsNullOrWhiteSpace(argsJson))
        {
            var argList = JsonSerializer.Deserialize<string[]>(argsJson);
            if (argList is not null)
            {
                foreach (var a in argList) psi.ArgumentList.Add(a);
            }
        }
        if (!string.IsNullOrWhiteSpace(envJson))
        {
            var envMap = JsonSerializer.Deserialize<Dictionary<string, string>>(envJson);
            if (envMap is not null)
            {
                foreach (var kv in envMap) psi.Environment[kv.Key] = kv.Value;
            }
        }
        var proc = Process.Start(psi);
        if (proc is null) return false;
        _jobObject.Assign(proc);
        var managed = new ManagedProcess(proc);
        _processes[id] = managed;

        _ = Task.Run(async () =>
        {
            while (await proc.StandardOutput.ReadLineAsync().ConfigureAwait(false) is { } line)
            {
                _dispatchToUi(() => answer(eventRoute, JsonSerializer.Serialize(new { id, stream = "stdout", line })));
            }
        });
        _ = Task.Run(async () =>
        {
            while (await proc.StandardError.ReadLineAsync().ConfigureAwait(false) is { } line)
            {
                _dispatchToUi(() => answer(eventRoute, JsonSerializer.Serialize(new { id, stream = "stderr", line })));
            }
        });
        _ = Task.Run(async () =>
        {
            await proc.WaitForExitAsync().ConfigureAwait(false);
            _processes.TryRemove(id, out _);
            _dispatchToUi(() => answer(eventRoute, JsonSerializer.Serialize(new { id, stream = "exit", code = proc.ExitCode })));
        });
        return true;
    }

    private void StopTimer(string name)
    {
        if (_timers.TryRemove(name, out var timer))
        {
            timer.Dispose();
        }
    }

    private static string[] UnpackStrings(object? opener) => opener switch
    {
        string[] arr => arr,
        string s => [s],
        null => [],
        _ => [opener.ToString() ?? ""],
    };

    private static Dictionary<string, string> LoadSettings(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                return JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllText(path)) ?? new();
            }
        }
        catch { }
        return new();
    }

    private string GetSetting(string key)
    {
        lock (_settings) return _settings.TryGetValue(key, out var v) ? v : "";
    }

    private void SetSetting(string key, string value)
    {
        lock (_settings)
        {
            _settings[key] = value;
            SaveSettings();
        }
    }

    private void RemoveSetting(string key)
    {
        lock (_settings)
        {
            if (_settings.Remove(key)) SaveSettings();
        }
    }

    private void SaveSettings()
    {
        var dir = Path.GetDirectoryName(_settingsPath);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        File.WriteAllText(_settingsPath, JsonSerializer.Serialize(_settings));
    }

    private static string GetPowerSource()
    {
        if (!OperatingSystem.IsWindows()) return "ac";
        if (!GetSystemPowerStatus(out var status)) return "unknown";
        return status.ACLineStatus switch
        {
            0 => "battery",
            1 => "ac",
            _ => "unknown",
        };
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SYSTEM_POWER_STATUS
    {
        public byte ACLineStatus;
        public byte BatteryFlag;
        public byte BatteryLifePercent;
        public byte SystemStatusFlag;
        public uint BatteryLifeTime;
        public uint BatteryFullLifeTime;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetSystemPowerStatus(out SYSTEM_POWER_STATUS lpSystemPowerStatus);

    private sealed class ManagedWebSocket(ClientWebSocket socket, CancellationTokenSource cts)
    {
        public ClientWebSocket Socket { get; } = socket;
        public CancellationTokenSource Cts { get; } = cts;
        public string State { get; set; } = "connecting";
    }

    private sealed class ManagedProcess(Process process)
    {
        public Process Process { get; } = process;
    }

    private static string ReadTailJson(string path, long byteOffset)
    {
        if (string.IsNullOrEmpty(path) || !File.Exists(path))
        {
            return JsonSerializer.Serialize(new { offset = 0L, text = "" });
        }
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            var start = byteOffset < 0 || byteOffset > stream.Length ? 0L : byteOffset;
            stream.Seek(start, SeekOrigin.Begin);
            using var reader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: true, leaveOpen: true);
            var text = reader.ReadToEnd();
            return JsonSerializer.Serialize(new { offset = stream.Position, text });
        }
        catch
        {
            return JsonSerializer.Serialize(new { offset = Math.Max(0L, byteOffset), text = "" });
        }
    }

    private bool StartWatcher(string[] args, Func<string, string, string?> answer)
    {
        if (args.Length < 4) return false;
        var id = args[0];
        var path = args[1];
        var filter = string.IsNullOrWhiteSpace(args[2]) ? "*" : args[2];
        var eventRoute = args[3];
        if (string.IsNullOrWhiteSpace(id) || string.IsNullOrWhiteSpace(path)) return false;

        string dir;
        if (Directory.Exists(path))
        {
            dir = path;
        }
        else if (File.Exists(path))
        {
            dir = Path.GetDirectoryName(path) ?? ".";
            if (filter == "*") filter = Path.GetFileName(path);
        }
        else
        {
            return false;
        }

        StopWatcher(id);
        var watcher = new FileSystemWatcher(dir, filter)
        {
            NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.Size | NotifyFilters.FileName | NotifyFilters.CreationTime,
            EnableRaisingEvents = true,
        };
        void Emit(string kind, string fullPath)
        {
            var payload = JsonSerializer.Serialize(new { id, kind, path = fullPath });
            _dispatchToUi(() => answer(eventRoute, payload));
        }
        watcher.Changed += (_, e) => Emit("changed", e.FullPath);
        watcher.Created += (_, e) => Emit("created", e.FullPath);
        watcher.Deleted += (_, e) => Emit("deleted", e.FullPath);
        watcher.Renamed += (_, e) => Emit("renamed", e.FullPath);
        _watchers[id] = watcher;
        return true;
    }

    private bool StopWatcher(string id)
    {
        if (!_watchers.TryRemove(id, out var watcher)) return false;
        watcher.EnableRaisingEvents = false;
        watcher.Dispose();
        return true;
    }

    public void Dispose()
    {
        foreach (var t in _timers.Values) t.Dispose();
        _timers.Clear();
        foreach (var id in _watchers.Keys.ToArray()) StopWatcher(id);
        foreach (var cts in _httpRequests.Values) { cts.Cancel(); cts.Dispose(); }
        _httpRequests.Clear();
        foreach (var id in _websockets.Keys.ToArray()) CloseWebSocket(id);
        foreach (var mp in _processes.Values)
        {
            try { if (!mp.Process.HasExited) mp.Process.Kill(entireProcessTree: true); } catch { }
            mp.Process.Dispose();
        }
        _processes.Clear();
        AudioIn.Dispose();
        _jobObject.Dispose();
        _http.Dispose();
        GC.SuppressFinalize(this);
    }
}
