using System.Text;
using Wasmtime;

namespace Faber.WasmRuntime;

/// <summary>
/// Interned UTF-8 string table shared between a Faber WebAssembly module and its .NET host.
/// Handle 0 always represents the empty string <c>""</c>.
/// </summary>
public sealed class FaberTextStore
{
    private readonly Func<Memory?> _getMemory;
    private readonly List<string> _strings = [""];
    private readonly Dictionary<string, int> _byValue = new(StringComparer.Ordinal) { [""] = 0 };
    private readonly Dictionary<(uint Ptr, uint Len), int> _memHandleCache = new();

    public FaberTextStore(Func<Memory?> getMemory)
    {
        _getMemory = getMemory;
    }

    public int Intern(string? value)
    {
        var s = value ?? string.Empty;
        if (_byValue.TryGetValue(s, out var existing))
        {
            return existing;
        }
        var id = _strings.Count;
        _strings.Add(s);
        _byValue[s] = id;
        return id;
    }

    public string Read(int handle)
    {
        if (handle >= 0 && handle < _strings.Count)
        {
            return _strings[handle];
        }
        return string.Empty;
    }

    public int InternFromMemory(int ptr, int len)
    {
        var p = unchecked((uint)ptr);
        var l = unchecked((uint)len);
        if (l == 0)
        {
            return 0;
        }
        var key = (p, l);
        if (_memHandleCache.TryGetValue(key, out var cached))
        {
            return cached;
        }
        var memory = _getMemory() ?? throw new InvalidOperationException("Wasm module does not export linear memory.");
        var span = memory.GetSpan((int)p, (int)l);
        var decoded = Encoding.UTF8.GetString(span);
        var id = Intern(decoded);
        _memHandleCache[key] = id;
        return id;
    }
}
