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
}
