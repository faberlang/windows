using System.Globalization;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Text;
using Wasmtime;

namespace Faber.WasmRuntime;

/// <summary>
/// Options configuring a <see cref="FaberWasmInstance"/>.
/// </summary>
public sealed class FaberWasmOptions
{
    /// <summary>Receives <c>print</c>, <c>console.write_line</c>, and diagnostic output lines.</summary>
    public Action<string>? OnDiagnostic { get; init; }

    /// <summary>Initial host route handlers keyed by canonical or authored route name.</summary>
    public IDictionary<string, Func<object?, Func<string, string, string?>, object?>>? Routes { get; init; }
}

/// <summary>
/// Native .NET Wasmtime host implementing the complete <c>faber_rt_v1</c> and <c>faber_aggregate</c>
/// ABI emitted by <c>faber-emit-wasm</c>.
/// </summary>
public sealed class FaberWasmInstance : IDisposable
{
    private readonly Engine _engine;
    private readonly Module _module;
    private readonly Store _store;
    private readonly Instance _instance;
    private readonly Memory? _memory;
    private readonly Dictionary<string, Func<object?, Func<string, string, string?>, object?>> _routes = new(StringComparer.Ordinal);
    private readonly Action<string> _onDiagnostic;

    private string _tokenTrue = "true";
    private string _tokenFalse = "false";
    private string _tokenNone = "none";
    private string _tokenTuple = "tuple";

    private int _errActive;
    private long _errPayload;
    private int _catchDepth;

    public FaberTextStore Texts { get; }
    public FaberHandleTable Handles { get; }

    private FaberWasmInstance(Func<Engine, Module> moduleFactory, FaberWasmOptions? options)
    {
        _onDiagnostic = options?.OnDiagnostic ?? (_ => { });
        if (options?.Routes is not null)
        {
            foreach (var kv in options.Routes)
            {
                _routes[kv.Key] = kv.Value;
            }
        }

        _engine = new Engine();
        _module = moduleFactory(_engine);
        _store = new Store(_engine);

        Texts = new FaberTextStore(() => _memory);
        Handles = new FaberHandleTable();

        var linker = new Linker(_engine);
        BindImports(linker, _module);

        _instance = linker.Instantiate(_store, _module);
        _memory = _instance.GetMemory("memory");
    }

    public static FaberWasmInstance Load(byte[] wasmBytes, FaberWasmOptions? options = null)
        => new(engine => Module.FromBytes(engine, "faber-app", wasmBytes), options);

    public static FaberWasmInstance LoadText(string watSource, FaberWasmOptions? options = null)
        => new(engine => Module.FromText(engine, "faber-app", watSource), options);

    public static FaberWasmInstance LoadFile(string wasmPath, FaberWasmOptions? options = null)
        => Load(File.ReadAllBytes(wasmPath), options);

    /// <summary>Register or replace a host route handler (e.g. <c>@faberlang/windows:os/env</c>).</summary>
    public void RegisterRoute(string route, Func<object?, Func<string, string, string?>, object?> handler)
    {
        _routes[route] = handler;
    }

    /// <summary>Register a simple host route handler that does not need the answer callback.</summary>
    public void RegisterRoute(string route, Func<object?, object?> handler)
    {
        _routes[route] = (opener, _) => handler(opener);
    }

    /// <summary>Invoke the module's <c>incipit</c> or <c>main</c> entry point if exported.</summary>
    public void RunMain()
    {
        var entry = _instance.GetAction("incipit") ?? _instance.GetAction("main");
        entry?.Invoke();
    }

    /// <summary>
    /// Deliver a bidirectional host event into a Faber <c>@ answer '&lt;route&gt;'</c> handler.
    /// </summary>
    public string? Answer(string route, string payload = "")
    {
        var fn = _instance.GetFunction<int, int, int>("__faber_answer")
            ?? throw new InvalidOperationException($"Wasm module exports no __faber_answer handler for route: {route}");
        var routeH = Texts.Intern(route);
        var payloadH = Texts.Intern(payload);
        var resultH = fn(routeH, payloadH);
        return resultH < 0 ? null : Texts.Read(resultH);
    }

    /// <summary>Call a zero-argument exported void function.</summary>
    public void CallVoid(string exportName)
    {
        var fn = _instance.GetAction(exportName)
            ?? throw new MissingMethodException($"Wasm module does not export void function '{exportName}'.");
        fn();
    }

    /// <summary>Call an exported <c>() -&gt; Handle</c> constructor (e.g. <c>arena_create</c>).</summary>
    public int CallHandle(string exportName)
    {
        var fn = _instance.GetFunction<int>(exportName)
            ?? throw new MissingMethodException($"Wasm module does not export () -> i32 function '{exportName}'.");
        return fn();
    }

    /// <summary>Call an exported <c>(string, float, float) -&gt; Handle</c> constructor (e.g. <c>diskwatch_create</c>).</summary>
    public int CallHandleCreate(string exportName, string textArg, double a, double b)
    {
        var fn = _instance.GetFunction<int, double, double, int>(exportName)
            ?? throw new MissingMethodException($"Wasm module does not export (text, f64, f64) -> i32 function '{exportName}'.");
        return fn(Texts.Intern(textArg), a, b);
    }

    /// <summary>Call an exported <c>(Handle) -&gt; string</c> getter or command.</summary>
    public string CallHandleText(string exportName, int handle)
    {
        var fn = _instance.GetFunction<int, int>(exportName)
            ?? throw new MissingMethodException($"Wasm module does not export (i32) -> text function '{exportName}'.");
        return Texts.Read(fn(handle));
    }

    /// <summary>Call an exported <c>(Handle) -&gt; bool</c> getter.</summary>
    public bool CallHandleBool(string exportName, int handle)
    {
        var fn = _instance.GetFunction<int, int>(exportName)
            ?? throw new MissingMethodException($"Wasm module does not export (i32) -> bool function '{exportName}'.");
        return fn(handle) != 0;
    }

    /// <summary>Call an exported <c>(float) -&gt; void</c> function (ideal for 60/120Hz game ticks).</summary>
    public void CallTick(string exportName, double dt)
    {
        var fn = _instance.GetAction<double>(exportName)
            ?? throw new MissingMethodException($"Wasm module does not export (f64) -> void function '{exportName}'.");
        fn(dt);
    }

    /// <summary>Call an exported <c>(Handle, float) -&gt; void</c> simulation tick (e.g. <c>arena_tick</c>).</summary>
    public void CallWorldTick(string exportName, int worldHandle, double dt)
    {
        var fn = _instance.GetAction<int, double>(exportName)
            ?? throw new MissingMethodException($"Wasm module does not export (i32, f64) -> void function '{exportName}'.");
        fn(worldHandle, dt);
    }

    /// <summary>Call an exported <c>(Handle) -&gt; i64</c> getter (e.g. <c>arena_score</c>).</summary>
    public long CallHandleI64(string exportName, int handle)
    {
        var fn = _instance.GetFunction<int, long>(exportName)
            ?? throw new MissingMethodException($"Wasm module does not export (i32) -> i64 function '{exportName}'.");
        return fn(handle);
    }

    /// <summary>Call an exported <c>(Handle) -&gt; f64</c> getter (e.g. <c>arena_player_x</c>).</summary>
    public double CallHandleF64(string exportName, int handle)
    {
        var fn = _instance.GetFunction<int, double>(exportName)
            ?? throw new MissingMethodException($"Wasm module does not export (i32) -> f64 function '{exportName}'.");
        return fn(handle);
    }

    /// <summary>Call an exported <c>() -&gt; i32</c> function directly.</summary>
    public int CallI32(string exportName)
    {
        var fn = _instance.GetFunction<int>(exportName)
            ?? throw new MissingMethodException($"Wasm module does not export () -> i32 function '{exportName}'.");
        return fn();
    }

    /// <summary>Call an exported <c>() -&gt; float</c> function directly without allocation.</summary>
    public double CallF64(string exportName)
    {
        var fn = _instance.GetFunction<double>(exportName)
            ?? throw new MissingMethodException($"Wasm module does not export () -> f64 function '{exportName}'.");
        return fn();
    }

    /// <summary>Call an exported <c>(float) -&gt; float</c> function directly without allocation.</summary>
    public double CallF64(string exportName, double a)
    {
        var fn = _instance.GetFunction<double, double>(exportName)
            ?? throw new MissingMethodException($"Wasm module does not export (f64) -> f64 function '{exportName}'.");
        return fn(a);
    }

    /// <summary>Call an exported <c>(float, float) -&gt; float</c> function directly without allocation.</summary>
    public double CallF64(string exportName, double a, double b)
    {
        var fn = _instance.GetFunction<double, double, double>(exportName)
            ?? throw new MissingMethodException($"Wasm module does not export (f64, f64) -> f64 function '{exportName}'.");
        return fn(a, b);
    }

    /// <summary>Call an exported <c>() -&gt; string</c> function and decode its interned text handle.</summary>
    public string CallText(string exportName)
    {
        var fn = _instance.GetFunction<int>(exportName)
            ?? throw new MissingMethodException($"Wasm module does not export () -> text function '{exportName}'.");
        return Texts.Read(fn());
    }

    /// <summary>Call an exported <c>(string, string) -&gt; string</c> function with interned text handles.</summary>
    public string CallTextPair(string exportName, string first, string second)
    {
        var fn = _instance.GetFunction<int, int, int>(exportName)
            ?? throw new MissingMethodException($"Wasm module does not export (text, text) -> text function '{exportName}'.");
        return Texts.Read(fn(Texts.Intern(first), Texts.Intern(second)));
    }

    /// <summary>Zero-copy view over a slice of Wasm linear memory as <c>double</c>s (for game buffers).</summary>
    public ReadOnlySpan<double> ReadLinearMemoryDoubles(int byteOffset, int count)
    {
        if (_memory is null)
        {
            throw new InvalidOperationException("Wasm module does not export linear memory.");
        }
        var bytes = _memory.GetSpan(byteOffset, checked(count * sizeof(double)));
        return MemoryMarshal.Cast<byte, double>(bytes);
    }

    private bool RaiseHostError(string message)
    {
        if (_catchDepth > 0)
        {
            _errActive = 1;
            _errPayload = Texts.Intern(message);
            return true;
        }
        return false;
    }

    private static string FormatFloat(double v)
    {
        if (double.IsNaN(v)) return "NaN";
        if (double.IsPositiveInfinity(v)) return "inf";
        if (double.IsNegativeInfinity(v)) return "-inf";
        if (Math.Truncate(v) == v && Math.Abs(v) < 1e15)
        {
            return v.ToString("0.0", CultureInfo.InvariantCulture);
        }
        return v.ToString("G17", CultureInfo.InvariantCulture);
    }

    private static string FormatTemplate(string template, ReadOnlySpan<string> args)
    {
        var sb = new StringBuilder(template.Length + 16);
        var argIdx = 0;
        foreach (var ch in template)
        {
            if (ch == '§' && argIdx < args.Length)
            {
                sb.Append(args[argIdx++]);
            }
            else
            {
                sb.Append(ch);
            }
        }
        return sb.ToString();
    }

    private static BigInteger AsSignedN(int width, BigInteger value)
    {
        var mask = (BigInteger.One << width) - BigInteger.One;
        var truncated = value & mask;
        var signBit = BigInteger.One << (width - 1);
        return (truncated & signBit) != 0 ? truncated - (BigInteger.One << width) : truncated;
    }

    private long PackWide(BigInteger value, int width)
    {
        var v = AsSignedN(width, value);
        if (AsSignedN(63, v) == v)
        {
            return (long)v << 1;
        }
        var handle = Handles.Alloc(new FaberWideValue(v));
        return ((long)handle << 1) | 1L;
    }

    private BigInteger UnpackWide(long bits)
    {
        if ((bits & 1L) != 0)
        {
            var h = (int)(bits >> 1);
            return ((FaberWideValue)Handles.Get(h)).Value;
        }
        return new BigInteger(bits >> 1);
    }

    private object? DecodeRouteOpener(int kind, long bits)
    {
        return kind switch
        {
            0 => null,
            1 => bits,
            2 => BitConverter.Int64BitsToDouble(bits),
            3 => bits != 0,
            4 => Texts.Read((int)bits),
            5 => ((FaberArrayValue)Handles.Get((int)bits)).Items.Select(x => Texts.Read((int)x)).ToArray(),
            6 => ((FaberArrayValue)Handles.Get((int)bits)).Items.ToArray(),
            7 or 8 => Handles.Get((int)bits),
            9 => Handles.Get((int)bits) switch
            {
                FaberFloatArrayValue fa => fa.Items.ToArray(),
                FaberArrayValue ia => ia.Items.Select(BitConverter.Int64BitsToDouble).ToArray(),
                _ => Array.Empty<double>(),
            },
            _ => null,
        };
    }

    private object? DispatchHostRoute(int routeH, int openerKind, long openerBits)
    {
        var route = Texts.Read(routeH);
        var opener = DecodeRouteOpener(openerKind, openerBits);
        if (route == "runtime:echo")
        {
            return opener;
        }
        if (_routes.TryGetValue(route, out var handler))
        {
            return handler(opener, Answer);
        }
        // Also allow matching short alias (e.g. `windows:os/env` when canonical is `@faberlang/windows:os/env`)
        var colon = route.IndexOf(':');
        if (route.StartsWith("@", StringComparison.Ordinal) && colon > 0)
        {
            var slash = route.IndexOf('/', 0, colon);
            if (slash > 0)
            {
                var shortName = route[(slash + 1)..];
                if (_routes.TryGetValue(shortName, out var shortHandler))
                {
                    return shortHandler(opener, Answer);
                }
            }
        }
        throw new InvalidOperationException($"Host route not implemented: {route}");
    }

    private void BindImports(Linker linker, Module module)
    {
        BindRtV1(linker);

        // Dynamically bind faber_aggregate imports based on exact Wasm function signatures in the module.
        foreach (var import in module.Imports)
        {
            if (import is not FunctionImport fnImport) continue;
            if (import.ModuleName != "faber_aggregate") continue;

            var name = import.Name;
            var paramKinds = fnImport.Parameters;
            var resultKinds = fnImport.Results;
            var paramCount = paramKinds.Count;
            var hasResult = resultKinds.Count > 0;

            linker.DefineFunction("faber_aggregate", name, (Caller _, ReadOnlySpan<ValueBox> args, Span<ValueBox> results) =>
            {
                if (name == "genus_id")
                {
                    var st = (FaberStructValue)Handles.Get(args[0].AsInt32());
                    results[0] = st.GenusId;
                    return;
                }
                if (name.StartsWith("struct_", StringComparison.Ordinal))
                {
                    var genusId = args[0].AsInt32();
                    var fields = new object?[paramCount - 1];
                    for (var i = 1; i < paramCount; i++)
                    {
                        fields[i - 1] = UnboxValue(args[i], paramKinds[i]);
                    }
                    results[0] = Handles.Alloc(new FaberStructValue(genusId, fields));
                    return;
                }
                if (name.StartsWith("field_i32_to_", StringComparison.Ordinal))
                {
                    var st = (FaberStructValue)Handles.Get(args[0].AsInt32());
                    var slot = args[1].AsInt32();
                    results[0] = BoxValue(st.Fields[slot], resultKinds[0]);
                    return;
                }
                if (name.StartsWith("set_field_i32_", StringComparison.Ordinal))
                {
                    var st = (FaberStructValue)Handles.Get(args[0].AsInt32());
                    var slot = args[1].AsInt32();
                    st.Fields[slot] = UnboxValue(args[2], paramKinds[2]);
                    return;
                }
                if (hasResult)
                {
                    results[0] = 0;
                }
            }, paramKinds, resultKinds);
        }
    }

    private static object? UnboxValue(ValueBox box, ValueKind kind) => kind switch
    {
        ValueKind.Int32 => box.AsInt32(),
        ValueKind.Int64 => box.AsInt64(),
        ValueKind.Float32 => box.AsSingle(),
        ValueKind.Float64 => box.AsDouble(),
        _ => null,
    };

    private static ValueBox BoxValue(object? val, ValueKind kind) => kind switch
    {
        ValueKind.Int32 => val is null ? 0 : Convert.ToInt32(val, CultureInfo.InvariantCulture),
        ValueKind.Int64 => val is null ? 0L : Convert.ToInt64(val, CultureInfo.InvariantCulture),
        ValueKind.Float32 => val is null ? 0f : Convert.ToSingle(val, CultureInfo.InvariantCulture),
        ValueKind.Float64 => val is null ? 0d : Convert.ToDouble(val, CultureInfo.InvariantCulture),
        _ => 0,
    };

    private void BindRtV1(Linker linker)
    {
        const string M = "faber_rt_v1";

        // --- Diagnostics, printing, assertions, traps ---
        linker.Define(M, "__faber_rt_v1_set_display_tokens", Function.FromCallback(_store, (int t, int f, int n, int tup) =>
        {
            _tokenTrue = Texts.Read(t);
            _tokenFalse = Texts.Read(f);
            _tokenNone = Texts.Read(n);
            _tokenTuple = Texts.Read(tup);
        }));
        linker.Define(M, "__faber_rt_v1_diagnostic_nota_i1", Function.FromCallback(_store, (int v) => _onDiagnostic(v != 0 ? _tokenTrue : _tokenFalse)));
        linker.Define(M, "__faber_rt_v1_diagnostic_nota_i64", Function.FromCallback(_store, (long v) => _onDiagnostic(v.ToString(CultureInfo.InvariantCulture))));
        linker.Define(M, "__faber_rt_v1_diagnostic_nota_f64", Function.FromCallback(_store, (double v) => _onDiagnostic(FormatFloat(v))));
        linker.Define(M, "__faber_rt_v1_diagnostic_nota_ptr", Function.FromCallback(_store, (int h) => _onDiagnostic(Texts.Read(h))));
        linker.Define(M, "__faber_rt_v1_print_i64", Function.FromCallback(_store, (long v) => _onDiagnostic(v.ToString(CultureInfo.InvariantCulture))));
        linker.Define(M, "__faber_rt_v1_print_f64", Function.FromCallback(_store, (double v) => _onDiagnostic(FormatFloat(v))));
        linker.Define(M, "__faber_rt_v1_print_bool", Function.FromCallback(_store, (int v) => _onDiagnostic(v != 0 ? _tokenTrue : _tokenFalse)));
        linker.Define(M, "__faber_rt_v1_print_text", Function.FromCallback(_store, (int h) => _onDiagnostic(Texts.Read(h))));
        linker.Define(M, "__faber_rt_v1_assert", Function.FromCallback(_store, (int cond) =>
        {
            if (cond == 0) throw new InvalidOperationException("Faber assertion failed.");
        }));
        linker.Define(M, "__faber_rt_v1_assert_message", Function.FromCallback(_store, (int cond, int msgH) =>
        {
            if (cond == 0) throw new InvalidOperationException($"Faber assertion failed: {Texts.Read(msgH)}");
        }));
        linker.Define(M, "__faber_rt_v1_trap", Function.FromCallback(_store, (int msgH, int kind) =>
        {
            throw new InvalidOperationException($"Faber trap({kind}): {Texts.Read(msgH)}");
        }));
        linker.Define(M, "__faber_rt_v1_err_enter", Function.FromCallback(_store, () => _catchDepth++));
        linker.Define(M, "__faber_rt_v1_err_leave", Function.FromCallback(_store, () => { if (_catchDepth > 0) _catchDepth--; }));
        linker.Define(M, "__faber_rt_v1_err_throw", Function.FromCallback(_store, (long payload) =>
        {
            if (_catchDepth > 0) { _errActive = 1; _errPayload = payload; return; }
            throw new InvalidOperationException($"Uncaught Faber error: {payload}");
        }));
        linker.Define(M, "__faber_rt_v1_err_is_set", Function.FromCallback(_store, () => _errActive));
        linker.Define(M, "__faber_rt_v1_err_take", Function.FromCallback(_store, () =>
        {
            var p = _errPayload;
            _errActive = 0;
            _errPayload = 0;
            return p;
        }));
        linker.Define(M, "__faber_rt_v1_aggregate_eq", Function.FromCallback(_store, (int a, int b) => Handles.AggregateEquals(a, b) ? 1 : 0));

        // --- Text operations ---
        linker.Define(M, "__faber_rt_v1_text_from_mem", Function.FromCallback(_store, (int ptr, int len) => Texts.InternFromMemory(ptr, len)));
        linker.Define(M, "__faber_rt_v1_text_from_i64", Function.FromCallback(_store, (long v) => Texts.Intern(v.ToString(CultureInfo.InvariantCulture))));
        linker.Define(M, "__faber_rt_v1_text_from_f64", Function.FromCallback(_store, (double v) => Texts.Intern(FormatFloat(v))));
        linker.Define(M, "__faber_rt_v1_text_from_bool", Function.FromCallback(_store, (int v) => Texts.Intern(v != 0 ? _tokenTrue : _tokenFalse)));
        linker.Define(M, "__faber_rt_v1_text_concat", Function.FromCallback(_store, (int a, int b) => Texts.Intern(Texts.Read(a) + Texts.Read(b))));
        linker.Define(M, "__faber_rt_v1_text_eq", Function.FromCallback(_store, (int a, int b) => Texts.Read(a) == Texts.Read(b) ? 1 : 0));
        linker.Define(M, "__faber_rt_v1_text_cmp", Function.FromCallback(_store, (int a, int b) => Math.Sign(string.CompareOrdinal(Texts.Read(a), Texts.Read(b)))));
        linker.Define(M, "__faber_rt_v1_word_text", Function.FromCallback(_store, (long v, int width) =>
            width == 8 ? Texts.Intern($"0x{(v & 0xFF):x2}") : Texts.Intern(unchecked((ulong)v).ToString(CultureInfo.InvariantCulture))));
        linker.Define(M, "__faber_rt_v1_checked_unsigned", Function.FromCallback(_store, (long v, int width) =>
        {
            var uv = unchecked((ulong)v);
            var ok = width >= 64 || uv < (1UL << width);
            if (ok) return v;
            if (RaiseHostError("integer out of range")) return 0L;
            throw new OverflowException("integer out of range");
        }));
        linker.Define(M, "__faber_rt_v1_text_bytes", Function.FromCallback(_store, (int h) =>
        {
            var bytes = Encoding.UTF8.GetBytes(Texts.Read(h));
            var list = new List<long>(bytes.Length);
            foreach (var b in bytes) list.Add(b);
            return Handles.Alloc(new FaberArrayValue(1, list));
        }));
        linker.Define(M, "__faber_rt_v1_bytes_text", Function.FromCallback(_store, (int h) =>
        {
            var arr = (FaberArrayValue)Handles.Get(h);
            var bytes = new byte[arr.Items.Count];
            for (var i = 0; i < arr.Items.Count; i++) bytes[i] = (byte)arr.Items[i];
            try
            {
                var strictUtf8 = new UTF8Encoding(false, true);
                return Texts.Intern(strictUtf8.GetString(bytes));
            }
            catch (DecoderFallbackException)
            {
                if (RaiseHostError("invalid UTF-8")) return 0;
                throw;
            }
        }));
        linker.Define(M, "__faber_rt_v1_text_length", Function.FromCallback(_store, (int h) => (long)Texts.Read(h).EnumerateRunes().Count()));
        linker.Define(M, "__faber_rt_v1_text_is_empty", Function.FromCallback(_store, (int h) => Texts.Read(h).Length == 0 ? 1 : 0));
        linker.Define(M, "__faber_rt_v1_text_uppercase", Function.FromCallback(_store, (int h) => Texts.Intern(Texts.Read(h).ToUpperInvariant())));
        linker.Define(M, "__faber_rt_v1_text_lowercase", Function.FromCallback(_store, (int h) => Texts.Intern(Texts.Read(h).ToLowerInvariant())));
        linker.Define(M, "__faber_rt_v1_text_trim", Function.FromCallback(_store, (int h) => Texts.Intern(Texts.Read(h).Trim())));
        linker.Define(M, "__faber_rt_v1_text_contains", Function.FromCallback(_store, (int h, int needle) => Texts.Read(h).Contains(Texts.Read(needle), StringComparison.Ordinal) ? 1 : 0));
        linker.Define(M, "__faber_rt_v1_text_starts_with", Function.FromCallback(_store, (int h, int pfx) => Texts.Read(h).StartsWith(Texts.Read(pfx), StringComparison.Ordinal) ? 1 : 0));
        linker.Define(M, "__faber_rt_v1_text_ends_with", Function.FromCallback(_store, (int h, int sfx) => Texts.Read(h).EndsWith(Texts.Read(sfx), StringComparison.Ordinal) ? 1 : 0));
        linker.Define(M, "__faber_rt_v1_text_replace", Function.FromCallback(_store, (int h, int fromH, int toH) =>
            Texts.Intern(Texts.Read(h).Replace(Texts.Read(fromH), Texts.Read(toH), StringComparison.Ordinal))));
        linker.Define(M, "__faber_rt_v1_text_slice", Function.FromCallback(_store, (int h, long start, long end) =>
        {
            var runes = Texts.Read(h).EnumerateRunes().ToArray();
            if (start < 0 || end < start || end > runes.Length)
            {
                if (RaiseHostError("string slice out of bounds")) return 0;
                throw new ArgumentOutOfRangeException(nameof(start), $"string slice out of bounds: {start}..{end}");
            }
            var sb = new StringBuilder();
            for (var i = (int)start; i < (int)end; i++) sb.Append(runes[i].ToString());
            return Texts.Intern(sb.ToString());
        }));
        linker.Define(M, "__faber_rt_v1_text_split", Function.FromCallback(_store, (int h, int sepH) =>
        {
            var parts = Texts.Read(h).Split(Texts.Read(sepH), StringSplitOptions.None);
            var items = new List<long>(parts.Length);
            foreach (var p in parts) items.Add(Texts.Intern(p));
            return Handles.Alloc(new FaberArrayValue(3, items));
        }));
        linker.Define(M, "__faber_rt_v1_text_parse_integer", Function.FromCallback(_store, (int h) =>
        {
            var s = Texts.Read(h).Trim();
            if (long.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed)) return parsed;
            if (RaiseHostError($"invalid integer: {s}")) return 0L;
            throw new FormatException($"invalid integer: {s}");
        }));
        linker.Define(M, "__faber_rt_v1_text_parse_float", Function.FromCallback(_store, (int h) =>
        {
            var s = Texts.Read(h);
            var lower = s.ToLowerInvariant();
            if (lower is "inf" or "+inf" or "infinity" or "+infinity") return double.PositiveInfinity;
            if (lower is "-inf" or "-infinity") return double.NegativeInfinity;
            if (lower is "nan" or "+nan" or "-nan") return double.NaN;
            if (double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed)) return parsed;
            if (RaiseHostError($"invalid float: {s}")) return 0.0;
            throw new FormatException($"invalid float: {s}");
        }));

        // --- Formatting ---
        linker.Define(M, "__faber_rt_v1_format_i64", Function.FromCallback(_store, (int tpl, long a) => Texts.Intern(FormatTemplate(Texts.Read(tpl), [a.ToString(CultureInfo.InvariantCulture)]))));
        linker.Define(M, "__faber_rt_v1_format_i64_i64", Function.FromCallback(_store, (int tpl, long a, long b) => Texts.Intern(FormatTemplate(Texts.Read(tpl), [a.ToString(CultureInfo.InvariantCulture), b.ToString(CultureInfo.InvariantCulture)]))));
        linker.Define(M, "__faber_rt_v1_format_f64", Function.FromCallback(_store, (int tpl, double a) => Texts.Intern(FormatTemplate(Texts.Read(tpl), [FormatFloat(a)]))));
        linker.Define(M, "__faber_rt_v1_format_text", Function.FromCallback(_store, (int tpl, int a) => Texts.Intern(FormatTemplate(Texts.Read(tpl), [Texts.Read(a)]))));
        linker.Define(M, "__faber_rt_v1_format_1_ptr_to_ptr", Function.FromCallback(_store, (int tpl, int a) => Texts.Intern(FormatTemplate(Texts.Read(tpl), [Texts.Read(a)]))));
        linker.Define(M, "__faber_rt_v1_format_text_text", Function.FromCallback(_store, (int tpl, int a, int b) => Texts.Intern(FormatTemplate(Texts.Read(tpl), [Texts.Read(a), Texts.Read(b)]))));
        linker.Define(M, "__faber_rt_v1_format_text_text_text", Function.FromCallback(_store, (int tpl, int a, int b, int c) => Texts.Intern(FormatTemplate(Texts.Read(tpl), [Texts.Read(a), Texts.Read(b), Texts.Read(c)]))));

        // --- Options ---
        linker.Define(M, "__faber_rt_v1_option_none", Function.FromCallback(_store, (int elemKind) => Handles.Alloc(new FaberOptionValue(elemKind, false, 0))));
        linker.Define(M, "__faber_rt_v1_option_some", Function.FromCallback(_store, (long val, int elemKind) => Handles.Alloc(new FaberOptionValue(elemKind, true, val))));
        linker.Define(M, "__faber_rt_v1_option_is_present", Function.FromCallback(_store, (int h) => h != 0 && ((FaberOptionValue)Handles.Get(h)).Present ? 1 : 0));
        linker.Define(M, "__faber_rt_v1_option_get", Function.FromCallback(_store, (int h) =>
        {
            var opt = (FaberOptionValue)Handles.Get(h);
            if (!opt.Present) throw new InvalidOperationException("Faber unwrap of none option.");
            return opt.Value;
        }));
        linker.Define(M, "__faber_rt_v1_option_get_or", Function.FromCallback(_store, (int h, long fallback) =>
        {
            var opt = (FaberOptionValue)Handles.Get(h);
            return opt.Present ? opt.Value : fallback;
        }));

        // --- Lists / Arrays ---
        linker.Define(M, "__faber_rt_v1_array_new", Function.FromCallback(_store, (int elemKind) =>
            elemKind == 2
                ? Handles.Alloc(new FaberFloatArrayValue([]))
                : Handles.Alloc(new FaberArrayValue(elemKind, []))));
        linker.Define(M, "__faber_rt_v1_array_push", Function.FromCallback(_store, (int h, long val) =>
        {
            ((FaberArrayValue)Handles.Get(h)).Items.Add(val);
            return h;
        }));
        linker.Define(M, "__faber_rt_v1_array_push_f64", Function.FromCallback(_store, (int h, double val) =>
        {
            switch (Handles.Get(h))
            {
                case FaberFloatArrayValue fa: fa.Items.Add(val); break;
                case FaberArrayValue ia: ia.Items.Add(BitConverter.DoubleToInt64Bits(val)); break;
            }
            return h;
        }));
        linker.Define(M, "__faber_rt_v1_array_length", Function.FromCallback(_store, (int h) => Handles.Get(h) switch
        {
            FaberFloatArrayValue fa => (long)fa.Items.Count,
            FaberArrayValue ia => (long)ia.Items.Count,
            _ => 0L,
        }));
        linker.Define(M, "__faber_rt_v1_array_is_empty", Function.FromCallback(_store, (int h) => Handles.Get(h) switch
        {
            FaberFloatArrayValue fa => fa.Items.Count == 0 ? 1 : 0,
            FaberArrayValue ia => ia.Items.Count == 0 ? 1 : 0,
            _ => 1,
        }));
        linker.Define(M, "__faber_rt_v1_array_get", Function.FromCallback(_store, (int h, long idx) => ((FaberArrayValue)Handles.Get(h)).Items[(int)idx]));
        linker.Define(M, "__faber_rt_v1_array_get_f64", Function.FromCallback(_store, (int h, long idx) => Handles.Get(h) switch
        {
            FaberFloatArrayValue fa => fa.Items[(int)idx],
            FaberArrayValue ia => BitConverter.Int64BitsToDouble(ia.Items[(int)idx]),
            _ => 0.0,
        }));
        linker.Define(M, "__faber_rt_v1_array_set", Function.FromCallback(_store, (int h, long idx, long val) => ((FaberArrayValue)Handles.Get(h)).Items[(int)idx] = val));
        linker.Define(M, "__faber_rt_v1_array_set_f64", Function.FromCallback(_store, (int h, long idx, double val) =>
        {
            switch (Handles.Get(h))
            {
                case FaberFloatArrayValue fa: fa.Items[(int)idx] = val; break;
                case FaberArrayValue ia: ia.Items[(int)idx] = BitConverter.DoubleToInt64Bits(val); break;
            }
        }));
        linker.Define(M, "__faber_rt_v1_array_contains", Function.FromCallback(_store, (int h, long val) => ((FaberArrayValue)Handles.Get(h)).Items.Contains(val) ? 1 : 0));
        linker.Define(M, "__faber_rt_v1_array_reverse", Function.FromCallback(_store, (int h) =>
        {
            switch (Handles.Get(h))
            {
                case FaberFloatArrayValue fa: fa.Items.Reverse(); break;
                case FaberArrayValue ia: ia.Items.Reverse(); break;
            }
            return h;
        }));
        linker.Define(M, "__faber_rt_v1_array_sort", Function.FromCallback(_store, (int h) =>
        {
            switch (Handles.Get(h))
            {
                case FaberFloatArrayValue fa: fa.Items.Sort(); break;
                case FaberArrayValue ia: ia.Items.Sort(); break;
            }
            return h;
        }));
        linker.Define(M, "__faber_rt_v1_array_sum_i64", Function.FromCallback(_store, (int h) => ((FaberArrayValue)Handles.Get(h)).Items.Sum()));
        linker.Define(M, "__faber_rt_v1_array_first", Function.FromCallback(_store, (int h) => ((FaberArrayValue)Handles.Get(h)).Items[0]));
        linker.Define(M, "__faber_rt_v1_array_first_f64", Function.FromCallback(_store, (int h) => Handles.Get(h) switch
        {
            FaberFloatArrayValue fa => fa.Items[0],
            FaberArrayValue ia => BitConverter.Int64BitsToDouble(ia.Items[0]),
            _ => 0.0,
        }));
        linker.Define(M, "__faber_rt_v1_array_last", Function.FromCallback(_store, (int h) => ((FaberArrayValue)Handles.Get(h)).Items[^1]));
        linker.Define(M, "__faber_rt_v1_array_last_f64", Function.FromCallback(_store, (int h) => Handles.Get(h) switch
        {
            FaberFloatArrayValue fa => fa.Items[^1],
            FaberArrayValue ia => BitConverter.Int64BitsToDouble(ia.Items[^1]),
            _ => 0.0,
        }));
        linker.Define(M, "__faber_rt_v1_array_lookup", Function.FromCallback(_store, (int h, long idx) =>
        {
            var arr = (FaberArrayValue)Handles.Get(h);
            var present = idx >= 0 && idx < arr.Items.Count;
            return Handles.Alloc(new FaberOptionValue(arr.ElemKind, present, present ? arr.Items[(int)idx] : 0L));
        }));
        linker.Define(M, "__faber_rt_v1_array_extend", Function.FromCallback(_store, (int h, int other) =>
        {
            switch (Handles.Get(h), Handles.Get(other))
            {
                case (FaberFloatArrayValue dst, FaberFloatArrayValue src): dst.Items.AddRange(src.Items); break;
                case (FaberArrayValue dst, FaberArrayValue src): dst.Items.AddRange(src.Items); break;
            }
        }));
        linker.Define(M, "__faber_rt_v1_array_slice", Function.FromCallback(_store, (int h, long start, long end) =>
        {
            var s = (int)start;
            var e = (int)end;
            if (Handles.Get(h) is FaberFloatArrayValue fa)
            {
                if (s < 0 || e < s || e > fa.Items.Count)
                {
                    if (RaiseHostError("list slice out of bounds")) return Handles.Alloc(new FaberFloatArrayValue([]));
                    throw new ArgumentOutOfRangeException(nameof(start));
                }
                return Handles.Alloc(new FaberFloatArrayValue(fa.Items.GetRange(s, e - s)));
            }
            var arr = (FaberArrayValue)Handles.Get(h);
            if (s < 0 || e < s || e > arr.Items.Count)
            {
                if (RaiseHostError("list slice out of bounds")) return Handles.Alloc(new FaberArrayValue(arr.ElemKind, []));
                throw new ArgumentOutOfRangeException(nameof(start));
            }
            return Handles.Alloc(new FaberArrayValue(arr.ElemKind, arr.Items.GetRange(s, e - s)));
        }));

        // --- Maps & Sets ---
        linker.Define(M, "__faber_rt_v1_map_new", Function.FromCallback(_store, (int k, int v) => Handles.Alloc(new FaberMapValue(k, v, []))));
        linker.Define(M, "__faber_rt_v1_map_set", Function.FromCallback(_store, (int h, long k, long v) => { ((FaberMapValue)Handles.Get(h)).Entries[k] = v; return h; }));
        linker.Define(M, "__faber_rt_v1_map_put", Function.FromCallback(_store, (int h, long k, long v) => { ((FaberMapValue)Handles.Get(h)).Entries[k] = v; return h; }));
        linker.Define(M, "__faber_rt_v1_map_get", Function.FromCallback(_store, (int h, long k) =>
        {
            var map = ((FaberMapValue)Handles.Get(h)).Entries;
            if (map.TryGetValue(k, out var val)) return val;
            if (RaiseHostError("map key not found")) return 0L;
            throw new KeyNotFoundException("map key not found");
        }));
        linker.Define(M, "__faber_rt_v1_map_keys", Function.FromCallback(_store, (int h) =>
        {
            var m = (FaberMapValue)Handles.Get(h);
            return Handles.Alloc(new FaberArrayValue(m.KeyKind, [.. m.Entries.Keys]));
        }));
        linker.Define(M, "__faber_rt_v1_map_values", Function.FromCallback(_store, (int h) =>
        {
            var m = (FaberMapValue)Handles.Get(h);
            return Handles.Alloc(new FaberArrayValue(m.ValKind, [.. m.Entries.Values]));
        }));
        linker.Define(M, "__faber_rt_v1_map_contains", Function.FromCallback(_store, (int h, long k) => ((FaberMapValue)Handles.Get(h)).Entries.ContainsKey(k) ? 1 : 0));
        linker.Define(M, "__faber_rt_v1_map_length", Function.FromCallback(_store, (int h) => (long)((FaberMapValue)Handles.Get(h)).Entries.Count));
        linker.Define(M, "__faber_rt_v1_map_is_empty", Function.FromCallback(_store, (int h) => ((FaberMapValue)Handles.Get(h)).Entries.Count == 0 ? 1 : 0));
        linker.Define(M, "__faber_rt_v1_map_delete", Function.FromCallback(_store, (int h, long k) => ((FaberMapValue)Handles.Get(h)).Entries.Remove(k) ? 1 : 0));

        linker.Define(M, "__faber_rt_v1_set_new", Function.FromCallback(_store, (int elemKind) => Handles.Alloc(new FaberSetValue(elemKind, []))));
        linker.Define(M, "__faber_rt_v1_set_from_array", Function.FromCallback(_store, (int arrH) =>
        {
            var arr = (FaberArrayValue)Handles.Get(arrH);
            return Handles.Alloc(new FaberSetValue(arr.ElemKind, [.. arr.Items]));
        }));
        linker.Define(M, "__faber_rt_v1_set_add", Function.FromCallback(_store, (int h, long val) => { ((FaberSetValue)Handles.Get(h)).Items.Add(val); return h; }));
        linker.Define(M, "__faber_rt_v1_set_contains", Function.FromCallback(_store, (int h, long val) => ((FaberSetValue)Handles.Get(h)).Items.Contains(val) ? 1 : 0));
        linker.Define(M, "__faber_rt_v1_set_length", Function.FromCallback(_store, (int h) => (long)((FaberSetValue)Handles.Get(h)).Items.Count));
        linker.Define(M, "__faber_rt_v1_set_is_empty", Function.FromCallback(_store, (int h) => ((FaberSetValue)Handles.Get(h)).Items.Count == 0 ? 1 : 0));
        linker.Define(M, "__faber_rt_v1_set_is_subset", Function.FromCallback(_store, (int aH, int bH) => ((FaberSetValue)Handles.Get(aH)).Items.IsSubsetOf(((FaberSetValue)Handles.Get(bH)).Items) ? 1 : 0));
        linker.Define(M, "__faber_rt_v1_set_is_superset", Function.FromCallback(_store, (int aH, int bH) => ((FaberSetValue)Handles.Get(aH)).Items.IsSupersetOf(((FaberSetValue)Handles.Get(bH)).Items) ? 1 : 0));

        // --- Wide & arbitrary-precision integers (inf) ---
        linker.Define(M, "__faber_rt_v1_wide_parse", Function.FromCallback(_store, (int h, int width) => PackWide(BigInteger.Parse(Texts.Read(h), CultureInfo.InvariantCulture), width)));
        linker.Define(M, "__faber_rt_v1_wide_int", Function.FromCallback(_store, (long v) => PackWide(new BigInteger(v), 64)));
        linker.Define(M, "__faber_rt_v1_wide_text", Function.FromCallback(_store, (long bits) => Texts.Intern(UnpackWide(bits).ToString(CultureInfo.InvariantCulture))));
        linker.Define(M, "__faber_rt_v1_wide_narrow", Function.FromCallback(_store, (long bits, int width) =>
        {
            var v = UnpackWide(bits);
            if (AsSignedN(width, v) != v)
            {
                if (RaiseHostError("integer out of range")) return 0L;
                throw new OverflowException("integer out of range");
            }
            return width > 64 ? bits : (long)v;
        }));
        linker.Define(M, "__faber_rt_v1_wide_op", Function.FromCallback(_store, (long lhs, long rhs, int op, int width) =>
        {
            var a = UnpackWide(lhs);
            var b = UnpackWide(rhs);
            return op switch
            {
                0x50 => a < b ? -1L : a > b ? 1L : 0L,
                0x7c => PackWide(a + b, width),
                0x7d => PackWide(a - b, width),
                0x7e => PackWide(a * b, width),
                0x7f or 0x81 => WideFloorDivMod(a, b, op == 0x7f, width),
                0x83 => PackWide(a & b, width),
                0x84 => PackWide(a | b, width),
                0x85 => PackWide(a ^ b, width),
                0x86 => PackWide(b >= width ? BigInteger.Zero : a << (int)b, width),
                0x87 => PackWide(a >> (int)b, width),
                _ => throw new InvalidOperationException($"Unknown wide integer op: {op}"),
            };
        }));
        linker.Define(M, "__faber_rt_v1_inf_int", Function.FromCallback(_store, (long v) => Handles.Alloc(new FaberInfValue(new BigInteger(v)))));
        linker.Define(M, "__faber_rt_v1_inf_neg", Function.FromCallback(_store, (int h) => Handles.Alloc(new FaberInfValue(-((FaberInfValue)Handles.Get(h)).Value))));
        linker.Define(M, "__faber_rt_v1_inf_compare", Function.FromCallback(_store, (int a, int b) => ((FaberInfValue)Handles.Get(a)).Value.CompareTo(((FaberInfValue)Handles.Get(b)).Value)));
        linker.Define(M, "__faber_rt_v1_inf_text", Function.FromCallback(_store, (int h) => Texts.Intern(((FaberInfValue)Handles.Get(h)).Value.ToString(CultureInfo.InvariantCulture))));

        // --- Host transcendental float math ---
        linker.Define(M, "__faber_rt_v1_f64_math_u1", Function.FromCallback(_store, (double x, int op) => op switch
        {
            0 => Math.Sin(x),
            1 => Math.Cos(x),
            2 => Math.Tan(x),
            3 => Math.Asin(x),
            4 => Math.Acos(x),
            5 => Math.Atan(x),
            6 => Math.Exp(x),
            7 => Math.Pow(2.0, x),
            8 => Math.Log(x),
            9 => Math.Log2(x),
            10 => Math.Log10(x),
            11 => Math.Cbrt(x),
            12 => Math.Sinh(x),
            13 => Math.Cosh(x),
            14 => Math.Tanh(x),
            15 => Math.Asinh(x),
            16 => Math.Acosh(x),
            17 => Math.Atanh(x),
            18 => Math.Exp(x) - 1.0,
            19 => Math.Log(1.0 + x),
            _ => throw new InvalidOperationException($"Unknown f64 unary math op: {op}"),
        }));
        linker.Define(M, "__faber_rt_v1_f64_math_b2", Function.FromCallback(_store, (double a, double b, int op) => op switch
        {
            0 => Math.Atan2(a, b),
            1 => Math.Pow(a, b),
            2 => Math.Sqrt(a * a + b * b),
            _ => throw new InvalidOperationException($"Unknown f64 binary math op: {op}"),
        }));

        // --- Call / Answer host routes ---
        linker.Define(M, "__faber_rt_v1_route_call_void", Function.FromCallback(_store, (int r, int k, long b) => { DispatchHostRoute(r, k, b); }));
        linker.Define(M, "__faber_rt_v1_route_call_i64", Function.FromCallback(_store, (int r, int k, long b) => Convert.ToInt64(DispatchHostRoute(r, k, b) ?? 0L, CultureInfo.InvariantCulture)));
        linker.Define(M, "__faber_rt_v1_route_call_f64", Function.FromCallback(_store, (int r, int k, long b) => Convert.ToDouble(DispatchHostRoute(r, k, b) ?? 0.0, CultureInfo.InvariantCulture)));
        linker.Define(M, "__faber_rt_v1_route_call_bool", Function.FromCallback(_store, (int r, int k, long b) => Convert.ToBoolean(DispatchHostRoute(r, k, b) ?? false, CultureInfo.InvariantCulture) ? 1 : 0));
        linker.Define(M, "__faber_rt_v1_route_call_text", Function.FromCallback(_store, (int r, int k, long b) => Texts.Intern(DispatchHostRoute(r, k, b)?.ToString() ?? string.Empty)));
        linker.Define(M, "__faber_rt_v1_route_call_list_i64", Function.FromCallback(_store, (int r, int k, long b) =>
        {
            var items = DispatchHostRoute(r, k, b) is IEnumerable<long> seq ? seq.ToList() : new List<long>();
            return Handles.Alloc(new FaberArrayValue(1, items));
        }));
        linker.Define(M, "__faber_rt_v1_route_call_list_f64", Function.FromCallback(_store, (int r, int k, long b) =>
        {
            var items = DispatchHostRoute(r, k, b) switch
            {
                IEnumerable<double> dseq => dseq.ToList(),
                IEnumerable<float> fseq => fseq.Select(static x => (double)x).ToList(),
                _ => new List<double>(),
            };
            return Handles.Alloc(new FaberFloatArrayValue(items));
        }));
        linker.Define(M, "__faber_rt_v1_route_call_list_text", Function.FromCallback(_store, (int r, int k, long b) =>
        {
            var items = new List<long>();
            if (DispatchHostRoute(r, k, b) is IEnumerable<string> seq)
            {
                foreach (var s in seq) items.Add(Texts.Intern(s));
            }
            return Handles.Alloc(new FaberArrayValue(3, items));
        }));
    }

    private long WideFloorDivMod(BigInteger a, BigInteger b, bool isDiv, int width)
    {
        var r = a % b;
        var adjust = r != 0 && (r < 0) != (b < 0);
        var q = a / b - (adjust ? BigInteger.One : BigInteger.Zero);
        return PackWide(isDiv ? q : a - q * b, width);
    }

    public void Dispose()
    {
        _store.Dispose();
        _module.Dispose();
        _engine.Dispose();
    }
}
