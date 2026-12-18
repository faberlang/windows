# Windows for Faber (`faberlang/windows`)

Native **.NET 8+ / Wasmtime** runtime (`Faber.WasmRuntime`), Windows desktop & gaming platform host (`Faber.Windows`), typed Faber route contracts (`windows:*`), and zero-boilerplate build CLI (`faber-windows`) for building native Windows applications and games with a **pure-Faber WebAssembly 1.0 core** and a thin **WinUI 3 / WPF / Direct3D / Win2D** front end.

## Why WebAssembly + Wasmtime on Windows?

- **Sub-second Faber rebuilds, zero C/Rust toolchain needed:** `faber-windows build` compiles your pure-Faber core directly to `dist/app.wasm` via `faber-emit-wasm` in under a second — no MSVC/Clang/Cargo compile wait when iterating on app or game logic.
- **Native speed & direct host integration:** `Faber.WasmRuntime` embeds **Wasmtime (.NET)** in-process with zero JavaScript engine overhead. Exported Faber functions like `tick(float dt)` execute directly at native Cranelift speed, and `windows:game/draw_commands` transfers packed `list<float>` command buffers with zero per-frame JSON serialization.
- **Mirrors `faberlang/apple`:** Domain state, JSON parsing, networking, physics, and simulation live in pure `.fab` modules; the C# WinUI 3 / Win2D / Direct3D shell renders state projected from `FaberObservableStore` or `FaberGameSurface` and forwards user/input events back into Faber.

## Architecture at a Glance

```
WinUI 3 / Win2D / Direct3D / WPF Native Shell (C# / .NET 8+)
   ▲  FaberObservableStore (INotifyPropertyChanged) & FaberGameSurface (60/120Hz)
Pure Faber Core (`src/*.fab` -> `faber emit -t wasm` -> `dist/app.wasm`)
   ▲  Faber.WasmRuntime (Wasmtime `faber_rt_v1` + `faber_aggregate` + `f64_math`)
Faber.Windows Host (`FaberWindowsHost` — Win32 Job Objects, HttpClient, WS, JSON, Game Input/Draw)
```

## What's Inside

- **`src/*.fab` (`@faberlang/windows` route contracts):**
  - `windows:os` — `home_dir`, `env`, `now_secs`, `now_ms`, `monotonic_ns`, `log`, `platform`, `arch`, `power_source`
  - `windows:fs` — `read_text`, `write_text`, `exists`, `documents_dir`, `local_app_data_dir`, `roaming_app_data_dir`, `caches_dir`, `list_dir`, `is_dir`, `mkdir_all`, `remove`
  - `windows:settings` — per-user settings (`get_string`, `set_string`, `get_bool`, `set_bool`, `get_int`, `set_int`, `remove`)
  - `windows:vault` — secret storage (`get`, `set`, `delete`, `exists`)
  - `windows:clipboard` — clipboard text & system `open_url`
  - `windows:json` — LRU-cached `System.Text.Json` dot-path inspection (`has`, `get`, `len`, `raw`, `quote`)
  - `windows:net` — async `HttpClient` (`request`, `cancel`) and `ClientWebSocket` (`ws_connect`, `ws_send`, `ws_ping`, `ws_close`, `ws_state`)
  - `windows:app` — app lifecycle, named timers, Launch at Login, and `notify_ui` UI invalidation
  - `windows:desktop` — Win32 **Job Object** managed child processes (`JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE`), Toast notifications, system tray, WebView2 windows, and global hotkeys
  - `windows:game` — 60/120Hz frame clock, keyboard/mouse/XInput gamepad polling, packed `list<float>` draw command buffers (`CMD_CLEAR`, `CMD_FILL_RECT`, `CMD_FILL_CIRCLE`, `CMD_STROKE_LINE`, `CMD_DRAW_SPRITE`, `CMD_STROKE_RECT`), HUD text, and tone/PCM audio hooks
- **`dotnet/Faber.WasmRuntime/`**: Cross-platform `.NET 8` Wasmtime runtime implementing 100% of `faber_rt_v1` + `faber_aggregate` + host transcendental math + `list<float>` routes.
- **`dotnet/Faber.Windows/`**: `FaberWindowsHost`, `FaberWindowsJobObject`, `FaberWindowsJsonCache`, `FaberGameSurface`, and `FaberObservableStore`.
- **`bin/faber-windows` & `bin/faber-windows.ps1`**: Sub-second `.fab → dist/app.wasm` build and live `--watch` tool.
- **`examples/bouncing-arena/`**: Pure-Faber 60fps 2D arena physics game (`src/main.fab`) + C# Wasmtime host (`host/Program.cs`).

## Quick Start

1. **Compile a Faber core to WebAssembly 1.0:**

   ```powershell
   # Windows PowerShell
   .\bin\faber-windows.ps1 build -Entry examples\bouncing-arena\src\main.fab -Out examples\bouncing-arena\dist

   # macOS / Linux
   ./bin/faber-windows build --entry examples/bouncing-arena/src/main.fab --out examples/bouncing-arena/dist
   ```

2. **Host `dist/app.wasm` in C# / WinUI 3 / Win2D:**

   ```csharp
   using Faber.WasmRuntime;
   using Faber.Windows;

   using var host = new FaberWindowsHost("MyApp");
   using var wasm = FaberWasmInstance.LoadFile("dist/app.wasm");
   host.Install(wasm);

   wasm.RunMain();
   var dt = host.Game.BeginFrame();
   wasm.CallTick("tick", dt);
   // Render host.Game.LatestDrawCommands onto WinUI 3 / Win2D / Direct3D!
   ```

3. **Run verification:**

   ```bash
   ./scripta/check
   ```

## License

Dual-licensed under MIT ([LICENSE-MIT](LICENSE-MIT)) and Apache-2.0 ([LICENSE-APACHE](LICENSE-APACHE)).
