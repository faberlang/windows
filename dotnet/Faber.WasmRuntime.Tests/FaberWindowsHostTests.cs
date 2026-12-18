using System.Diagnostics;
using System.Text;
using System.Text.Json;
using Faber.WasmRuntime;
using Faber.Windows;
using Xunit;

namespace Faber.WasmRuntime.Tests;

public sealed class FaberWindowsHostTests
{
    [Fact]
    public void JsonCacheResolvesNestedObjectsAndArrays()
    {
        var cache = new FaberWindowsJsonCache();
        const string payload = """{"player":{"name":"Aria","pos":[12.5, 42.0]},"alive":true}""";

        Assert.True(cache.Has(payload, "player.name"));
        Assert.Equal("Aria", cache.Get(payload, "player.name"));
        Assert.Equal(2, cache.Length(payload, "player.pos"));
        Assert.Equal("42.0", cache.Get(payload, "player.pos.1"));
        Assert.False(cache.Has(payload, "player.missing"));
    }

    [Fact]
    public void GameSurfaceTracksInputAndPackedDrawCommands()
    {
        var surface = new FaberGameSurface();
        surface.SetKey("W", 0x57, true);
        surface.SetMouse(320, 240, 2, -1, 1, 0);

        var dt = surface.BeginFrame(fixedDeltaSecs: 1.0 / 60.0);
        Assert.InRange(dt, 0.016, 0.017);
        Assert.True(surface.IsKeyDown("W"));
        Assert.Equal(320, surface.MouseState()[0]);

        double[]? observed = null;
        surface.FrameSubmitted += mem => observed = mem.ToArray();
        surface.SubmitDrawCommands([FaberGameSurface.CmdClear, 0.05, 0.07, 0.12, 1.0]);

        Assert.NotNull(observed);
        Assert.Equal(5, observed!.Length);
        Assert.Equal(FaberGameSurface.CmdClear, observed[0]);
    }

    [Fact]
    public void WasmtimeExecutesFaberRtMathAndListFloatRoutes()
    {
        const string wat = """
        (module
          (import "faber_rt_v1" "__faber_rt_v1_f64_math_u1" (func $math_u1 (param f64 i32) (result f64)))
          (import "faber_rt_v1" "__faber_rt_v1_f64_math_b2" (func $math_b2 (param f64 f64 i32) (result f64)))
          (import "faber_rt_v1" "__faber_rt_v1_text_from_mem" (func $text_from_mem (param i32 i32) (result i32)))
          (import "faber_rt_v1" "__faber_rt_v1_array_new" (func $array_new (param i32) (result i32)))
          (import "faber_rt_v1" "__faber_rt_v1_array_push_f64" (func $array_push_f64 (param i32 f64) (result i32)))
          (import "faber_rt_v1" "__faber_rt_v1_array_get_f64" (func $array_get_f64 (param i32 i64) (result f64)))
          (import "faber_rt_v1" "__faber_rt_v1_route_call_void" (func $route_void (param i32 i32 i64)))
          (import "faber_rt_v1" "__faber_rt_v1_route_call_list_f64" (func $route_list_f64 (param i32 i32 i64) (result i32)))
          (memory (export "memory") 1)
          (data (i32.const 0) "@faberlang/windows:game/draw_commands")
          (data (i32.const 64) "@faberlang/windows:game/viewport")
          (func (export "test_hypot") (param $x f64) (param $y f64) (result f64)
            (call $math_b2 (local.get $x) (local.get $y) (i32.const 2))
          )
          (func (export "test_sin") (param $x f64) (result f64)
            (call $math_u1 (local.get $x) (i32.const 0))
          )
          (func (export "submit_clear_and_read_width") (result f64)
            (local $route i32)
            (local $list i32)
            (local $vp i32)
            (local.set $route (call $text_from_mem (i32.const 0) (i32.const 37)))
            (local.set $list (call $array_new (i32.const 2)))
            (drop (call $array_push_f64 (local.get $list) (f64.const 1.0)))
            (drop (call $array_push_f64 (local.get $list) (f64.const 0.25)))
            (drop (call $array_push_f64 (local.get $list) (f64.const 0.5)))
            (drop (call $array_push_f64 (local.get $list) (f64.const 0.75)))
            (drop (call $array_push_f64 (local.get $list) (f64.const 1.0)))
            (call $route_void (local.get $route) (i32.const 9) (i64.extend_i32_u (local.get $list)))
            (local.set $vp
              (call $route_list_f64
                (call $text_from_mem (i32.const 64) (i32.const 32))
                (i32.const 0)
                (i64.const 0)))
            (call $array_get_f64 (local.get $vp) (i64.const 0))
          )
        )
        """;

        using var host = new FaberWindowsHost("FaberWasmTest");
        using var wasm = FaberWasmInstance.LoadText(wat);
        host.Install(wasm);

        Assert.Equal(5.0, wasm.CallF64("test_hypot", 3.0, 4.0), 6);
        Assert.Equal(1.0, wasm.CallF64("test_sin", Math.PI / 2.0), 6);

        var width = wasm.CallF64("submit_clear_and_read_width");
        Assert.Equal(1280.0, width, 6);
        Assert.Equal(5, host.Game.LatestDrawCommands.Length);
        Assert.Equal(FaberGameSurface.CmdClear, host.Game.LatestDrawCommands[0]);
        Assert.Equal(0.25, host.Game.LatestDrawCommands[1], 6);
    }

    [Fact]
    public void BouncingArenaWasmRunsEndToEndWhenPresent()
    {
        var wasmPath = Environment.GetEnvironmentVariable("FABER_TEST_ARENA_WASM");
        if (string.IsNullOrEmpty(wasmPath) || !File.Exists(wasmPath))
        {
            return;
        }

        using var host = new FaberWindowsHost("FaberTestArena");
        using var wasm = FaberWasmInstance.LoadFile(wasmPath);
        host.Install(wasm);

        wasm.RunMain();
        var world = wasm.CallHandle("arena_create");
        host.Game.SetKey("D", 0x44, true);
        var dt = host.Game.BeginFrame(fixedDeltaSecs: 1.0 / 60.0);
        wasm.CallWorldTick("arena_tick", world, dt);

        Assert.True(wasm.CallHandleF64("arena_player_x", world) > 640.0);
        Assert.True(host.Game.LatestDrawCommands.Length >= 5);
        Assert.Equal(FaberGameSurface.CmdClear, host.Game.LatestDrawCommands[0]);
    }

    [Fact]
    public void DpapiVaultEncryptsRoundTripsAndDeletesSecrets()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"faber-vault-test-{Guid.NewGuid():N}");
        try
        {
            var vault = new FaberWindowsVault(tempDir);
            const string secret = "super-secret-companion-token-42";

            Assert.False(vault.Exists("companion", "api_key"));
            Assert.True(vault.Set("companion", "api_key", secret));
            Assert.True(vault.Exists("companion", "api_key"));
            Assert.Equal(secret, vault.Get("companion", "api_key"));

            if (OperatingSystem.IsWindows())
            {
                var files = Directory.GetFiles(tempDir, "*.bin");
                Assert.Single(files);
                var rawText = Encoding.UTF8.GetString(File.ReadAllBytes(files[0]));
                Assert.DoesNotContain(secret, rawText, StringComparison.Ordinal);
            }

            Assert.True(vault.Delete("companion", "api_key"));
            Assert.False(vault.Exists("companion", "api_key"));
            Assert.Equal(string.Empty, vault.Get("companion", "api_key"));
        }
        finally
        {
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public void DesktopNativeFindsCurrentProcessAndReadsForegroundTitle()
    {
        using var current = Process.GetCurrentProcess();
        Assert.True(FaberWindowsDesktopNative.IsSystemProcessRunning(current.ProcessName));
        Assert.True(FaberWindowsDesktopNative.IsSystemProcessRunning(current.ProcessName + ".exe"));
        Assert.False(FaberWindowsDesktopNative.IsSystemProcessRunning("faber_definitely_not_a_real_process_xyz"));

        // Headless CI runners may have no foreground window, so simply assert no exception and non-null string.
        var title = FaberWindowsDesktopNative.GetActiveWindowTitle();
        Assert.NotNull(title);

        using var fgDoc = JsonDocument.Parse(FaberWindowsDesktopNative.GetForegroundWindowInfoJson());
        Assert.True(fgDoc.RootElement.TryGetProperty("found", out _));

        using var missingDoc = JsonDocument.Parse(
            FaberWindowsDesktopNative.GetProcessWindowBoundsJson("faber_definitely_not_a_real_process_xyz"));
        Assert.False(missingDoc.RootElement.GetProperty("found").GetBoolean());
    }

    [Fact]
    public void ReadTailTracksIncrementalLogAppendsViaWasmRoute()
    {
        var tempFile = Path.Combine(Path.GetTempPath(), $"faber-tail-test-{Guid.NewGuid():N}.log");
        try
        {
            File.WriteAllText(tempFile, "line1\n", new UTF8Encoding(false));

            const string wat = """
            (module
              (import "faber_rt_v1" "__faber_rt_v1_text_from_mem" (func $text_from_mem (param i32 i32) (result i32)))
              (import "faber_rt_v1" "__faber_rt_v1_array_new" (func $array_new (param i32) (result i32)))
              (import "faber_rt_v1" "__faber_rt_v1_array_push" (func $array_push (param i32 i64) (result i32)))
              (import "faber_rt_v1" "__faber_rt_v1_route_call_text" (func $route_text (param i32 i32 i64) (result i32)))
              (memory (export "memory") 1)
              (data (i32.const 0) "@faberlang/windows:fs/read_tail")
              (func (export "tail") (param $pathH i32) (param $offsetH i32) (result i32)
                (local $args i32)
                (local.set $args (call $array_new (i32.const 3)))
                (drop (call $array_push (local.get $args) (i64.extend_i32_u (local.get $pathH))))
                (drop (call $array_push (local.get $args) (i64.extend_i32_u (local.get $offsetH))))
                (call $route_text
                  (call $text_from_mem (i32.const 0) (i32.const 31))
                  (i32.const 5)
                  (i64.extend_i32_u (local.get $args)))
              )
            )
            """;

            using var host = new FaberWindowsHost("FaberTailTest");
            using var wasm = FaberWasmInstance.LoadText(wat);
            host.Install(wasm);

            var firstJson = wasm.CallTextPair("tail", tempFile, "0");
            using var firstDoc = JsonDocument.Parse(firstJson);
            Assert.Equal("line1\n", firstDoc.RootElement.GetProperty("text").GetString());
            var offset1 = firstDoc.RootElement.GetProperty("offset").GetInt64();
            Assert.Equal(6, offset1);

            File.AppendAllText(tempFile, "line2\n", new UTF8Encoding(false));
            var secondJson = wasm.CallTextPair("tail", tempFile, offset1.ToString());
            using var secondDoc = JsonDocument.Parse(secondJson);
            Assert.Equal("line2\n", secondDoc.RootElement.GetProperty("text").GetString());
            Assert.Equal(12, secondDoc.RootElement.GetProperty("offset").GetInt64());
        }
        finally
        {
            if (File.Exists(tempFile)) File.Delete(tempFile);
        }
    }

    [Fact]
    public void HotReloaderSwapsWasmInstanceWhenFileChanges()
    {
        static byte[] MakeConstModule(byte val) =>
        [
            0x00, 0x61, 0x73, 0x6d, 0x01, 0x00, 0x00, 0x00,
            0x01, 0x05, 0x01, 0x60, 0x00, 0x01, 0x7f,
            0x03, 0x02, 0x01, 0x00,
            0x07, 0x0b, 0x01, 0x07, 0x76, 0x65, 0x72, 0x73, 0x69, 0x6f, 0x6e, 0x00, 0x00,
            0x0a, 0x06, 0x01, 0x04, 0x00, 0x41, (byte)(val & 0x7f), 0x0b,
        ];

        var tempDir = Path.Combine(Path.GetTempPath(), $"faber-hotreload-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        var wasmPath = Path.Combine(tempDir, "app.wasm");
        try
        {
            File.WriteAllBytes(wasmPath, MakeConstModule(1));
            using var reloadedSignal = new ManualResetEventSlim(false);
            using var reloader = new FaberWasmHotReloader(
                wasmPath,
                bytes => FaberWasmInstance.Load(bytes),
                debounce: TimeSpan.FromMilliseconds(50));

            Assert.Equal(1, reloader.Current.CallI32("version"));
            reloader.Reloaded += _ => reloadedSignal.Set();

            File.WriteAllBytes(wasmPath, MakeConstModule(2));
            Assert.True(reloadedSignal.Wait(TimeSpan.FromSeconds(5)), "Expected hot-reload event within 5s");
            Assert.Equal(2, reloader.Current.CallI32("version"));
        }
        finally
        {
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public void DiskHelpersMeasureVolumeAndTopChildren()
    {
        var stats = FaberWindowsDisk.GetVolumeStats();
        Assert.True(stats.TotalBytes > 0);
        Assert.True(stats.AvailableBytes >= 0);

        var tempDir = Path.Combine(Path.GetTempPath(), $"faber-disk-test-{Guid.NewGuid():N}");
        try
        {
            var bigDir = Path.Combine(tempDir, "big");
            var smallDir = Path.Combine(tempDir, "small");
            Directory.CreateDirectory(bigDir);
            Directory.CreateDirectory(smallDir);
            File.WriteAllBytes(Path.Combine(bigDir, "a.bin"), new byte[4096]);
            File.WriteAllBytes(Path.Combine(smallDir, "b.bin"), new byte[256]);

            var (totalBytes, fileCount) = FaberWindowsDisk.MeasureDirectory(tempDir);
            Assert.Equal(4096 + 256, totalBytes);
            Assert.Equal(2, fileCount);

            var top = FaberWindowsDisk.ScanTopChildren(tempDir, 5);
            Assert.Equal(2, top.Count);
            Assert.Equal("big", top[0].Name);
            Assert.Equal(4096, top[0].Bytes);
            Assert.Equal("small", top[1].Name);
        }
        finally
        {
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public void HotkeyChordParserHandlesModifiersAndFunctionKeys()
    {
        Assert.True(FaberWindowsInput.TryParseChord("Ctrl+Shift+Space", out var mods, out var vk));
        Assert.Equal(FaberWindowsInput.ModNoRepeat | FaberWindowsInput.ModControl | FaberWindowsInput.ModShift, mods);
        Assert.Equal(0x20u, vk);

        Assert.True(FaberWindowsInput.TryParseChord("Alt+F9", out var mods2, out var vk2));
        Assert.Equal(FaberWindowsInput.ModNoRepeat | FaberWindowsInput.ModAlt, mods2);
        Assert.Equal(0x78u, vk2);

        Assert.False(FaberWindowsInput.TryParseChord("Ctrl+Shift", out _, out _));
        Assert.False(FaberWindowsInput.TryParseChord("", out _, out _));
    }
}
