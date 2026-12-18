using Faber.WasmRuntime;
using Faber.Windows;

// Reference C# host demonstrating sub-millisecond Wasmtime game-loop execution.
// In a WinUI 3 + Win2D (CanvasAnimatedControl) or Silk.NET/Direct3D app, call `wasm.CallTick("tick", dt)`
// inside your render callback and draw `host.Game.LatestDrawCommands` directly onto the GPU surface.

var wasmPath = args.Length > 0 ? args[0] : Path.Combine("..", "dist", "app.wasm");
if (!File.Exists(wasmPath))
{
    Console.Error.WriteLine($"Missing {wasmPath}. Build it first with: faber-windows build");
    return 1;
}

using var host = new FaberWindowsHost("BouncingArena");
using var wasm = FaberWasmInstance.LoadFile(wasmPath, new FaberWasmOptions
{
    OnDiagnostic = Console.WriteLine,
});
host.Install(wasm);

host.Game.ToneRequested += (freq, dur, gain) =>
    Console.WriteLine($"[audio] tone {freq:F1} Hz for {dur:F2}s (gain={gain:F2})");

wasm.RunMain();
var world = wasm.CallHandle("arena_create");

// Simulate 10 frames moving right ("D" held)
host.Game.SetKey("D", 0x44, true);
for (var frame = 0; frame < 10; frame++)
{
    var dt = host.Game.BeginFrame(fixedDeltaSecs: 1.0 / 60.0);
    wasm.CallWorldTick("arena_tick", world, dt);
}

var cmds = host.Game.LatestDrawCommands;
Console.WriteLine($"Title: {host.Game.Title}");
Console.WriteLine($"Frames: {host.Game.FrameIndex}, PlayerX: {wasm.CallHandleF64("arena_player_x", world):F1}, Score: {wasm.CallHandleI64("arena_score", world)}, Draw floats: {cmds.Length}");
foreach (var text in host.Game.LatestTextCommands)
{
    Console.WriteLine($"HUD: {text.Text} @ ({text.X}, {text.Y})");
}
return 0;
