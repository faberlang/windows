# Cross-Platform Desktop Architecture (macOS + Windows)

Faber compiles statically: every module imported from a binary's entry point is checked and lowered together. To share a single application core across both **macOS (`@faberlang/apple`)** and **Windows (`@faberlang/windows`)** without platform-specific contracts leaking across targets, organize the project as **one shared pure-Faber library plus two thin platform entry points**.

## Recommended Repository Layout

```text
my-app/
├── core/                      # Shared pure-Faber library (no apple:* or windows:* imports)
│   ├── faber.toml             # [build] kind = "lib"
│   └── src/
│       ├── state.fab          # Domain types, reducers, persistence schema
│       ├── logic.fab          # Hysteresis, VAD, formatting, business rules
│       └── protocol.fab       # Pure state-snapshot JSON / command parsing
├── macos/                     # macOS binary / SwiftUI shell adapter
│   ├── faber.toml             # depends on core + @faberlang/apple
│   ├── src/main.fab           # Thin adapter mapping apple:* routes -> core
│   └── host/                  # SwiftUI / AppKit shell
└── windows/                   # Windows Wasm core + WPF / WinUI 3 shell adapter
    ├── faber.toml             # depends on core + @faberlang/windows
    ├── src/main.fab           # Thin adapter mapping windows:* routes -> core
    └── host/                  # .NET 8 WPF / WinUI 3 shell embedding Faber.WasmRuntime
```

## Why This Works Cleanly

1. **Zero dead platform code:** Compiling `windows/src/main.fab` for `--target wasm` only loads `core` and `@faberlang/windows`; `@faberlang/apple` is never in the dependency graph. Compiling `macos/src/main.fab` on macOS only loads `core` and `@faberlang/apple`.
2. **Cross-OS compilation of the Windows core:** Because `@faberlang/windows` contracts are pure `answer '...' (...) external` declarations, `windows/src/main.fab` type-checks and emits `dist/app.wasm` identically on **macOS, Linux, and Windows** in under a second.
3. **Pure-Faber core tests run everywhere:** Unit tests on `core/` run via `faber test` with zero platform host or UI dependencies.
4. **Identical architectural seam:** Both `faberlang/apple` and `faberlang/windows` project UI state from Faber into a reactive native store (`FaberObservableStore` in C# / `@Observable` in Swift) and route UI events back into Faber, keeping platform shells thin and interchangeable.

## Example Split (`Diskwatch` / `Dictate`)

| Layer | Lives In | Responsibilities |
| --- | --- | --- |
| Domain & Math | `core/src/*.fab` | Ring buffers, linear-regression fill-rate math, hysteresis alert latches, 30 ms VAD frames, filler cleanup, JSON state snapshots |
| Windows Adapter | `windows/src/main.fab` | Calls `windows:disk`, `windows:audio`, `windows:settings`, `windows:vault`, `windows:clipboard`, `windows:desktop`, `windows:app` and forwards payloads to `core` |
| Windows Shell | `windows/host/*.cs` | WPF / WinUI 3 tray icon, floating non-activating / click-through overlay (`FaberWindowsDesktopNative.ConfigureOverlayWindow`), global hotkeys, and `FaberWasmHotReloader` |
| macOS Adapter | `macos/src/main.fab` | Calls `apple:*` routes and forwards payloads to the exact same `core` |
| macOS Shell | `macos/host/*.swift` | SwiftUI menu bar / AppKit window shell |
