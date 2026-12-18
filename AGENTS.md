# AGENTS.md — `faberlang/windows`

Instructions for agents working in `faberlang/windows`.

## Architecture Boundaries

- **Pure Faber core, thin C# Windows shell:** Business logic, state machines, API parsing, game physics, and frame-command generation live in pure `.fab` modules compiled to WebAssembly 1.0 via `faber emit -t wasm`.
- **Single ABI contract:** `dotnet/Faber.WasmRuntime/FaberWasmInstance.cs` must stay in exact parity with `faber/emitters/wasm/runtime/core.mjs` (`faber_rt_v1` + `faber_aggregate` + `f64_math_u1`/`b2` + `route_call_*`).
- **Route parity with `faberlang/apple`:** Keep `@faberlang/windows:*` route signatures and payload shapes aligned with `@faberlang/apple:*` wherever concepts overlap (`os`, `fs`, `settings`, `vault`, `clipboard`, `url`, `json`, `http`, `ws`, `app`, `notify`, `process`) so cross-platform Faber apps only swap a thin platform adapter.
- **Zero-orphan process teardown:** Managed child processes must always be assigned to `FaberWindowsJobObject` (`JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE`).
- **Game hot-path discipline:** Per-frame game state (`windows:game/draw_commands`, `input_mouse`, `input_gamepad`, `viewport`) must use packed `list<float>` buffers and direct exported `tick(float dt)` calls — never JSON strings in the 60/120Hz loop.

## Verification

```bash
./scripta/check
```

When `.NET 8 SDK` is available (locally or on GitHub Actions `windows-latest`), also run:

```bash
dotnet test dotnet/Faber.Windows.sln
```
