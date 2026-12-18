using System.Text.Json;

namespace Faber.Windows;

/// <summary>
/// High-speed LRU-cached dot-path JSON inspector for <c>windows:json/*</c> routes
/// (mirrors <c>faberlang/apple</c>'s cached JSON lookup optimization).
/// </summary>
public sealed class FaberWindowsJsonCache
{
    private const int MaxEntries = 16;
    private readonly object _lock = new();
    private readonly List<(string Key, JsonDocument Doc)> _entries = new(MaxEntries + 1);

    private JsonElement? Resolve(string json, string dotPath)
    {
        if (string.IsNullOrEmpty(json)) return null;
        var doc = GetOrParse(json);
        if (doc is null) return null;

        var current = doc.RootElement;
        if (string.IsNullOrEmpty(dotPath)) return current;

        foreach (var segment in dotPath.Split('.'))
        {
            if (string.IsNullOrEmpty(segment)) return null;
            if (current.ValueKind == JsonValueKind.Array)
            {
                if (!int.TryParse(segment, out var idx) || idx < 0 || idx >= current.GetArrayLength())
                {
                    return null;
                }
                current = current[idx];
            }
            else if (current.ValueKind == JsonValueKind.Object)
            {
                if (!current.TryGetProperty(segment, out var next))
                {
                    return null;
                }
                current = next;
            }
            else
            {
                return null;
            }
        }
        return current;
    }

    private JsonDocument? GetOrParse(string json)
    {
        lock (_lock)
        {
            for (var i = 0; i < _entries.Count; i++)
            {
                if (ReferenceEquals(_entries[i].Key, json) || string.Equals(_entries[i].Key, json, StringComparison.Ordinal))
                {
                    var hit = _entries[i];
                    if (i != 0)
                    {
                        _entries.RemoveAt(i);
                        _entries.Insert(0, hit);
                    }
                    return hit.Doc;
                }
            }
        }

        JsonDocument parsed;
        try
        {
            parsed = JsonDocument.Parse(json);
        }
        catch (JsonException)
        {
            return null;
        }

        lock (_lock)
        {
            _entries.Insert(0, (json, parsed));
            while (_entries.Count > MaxEntries)
            {
                var evicted = _entries[^1];
                _entries.RemoveAt(_entries.Count - 1);
                evicted.Doc.Dispose();
            }
        }
        return parsed;
    }

    public bool Has(string json, string dotPath)
    {
        var el = Resolve(json, dotPath);
        return el.HasValue && el.Value.ValueKind != JsonValueKind.Null && el.Value.ValueKind != JsonValueKind.Undefined;
    }

    public string Get(string json, string dotPath)
    {
        var el = Resolve(json, dotPath);
        if (!el.HasValue || el.Value.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined)
        {
            return string.Empty;
        }
        return el.Value.ValueKind == JsonValueKind.String
            ? el.Value.GetString() ?? string.Empty
            : el.Value.GetRawText();
    }

    public long Length(string json, string dotPath)
    {
        var el = Resolve(json, dotPath);
        if (!el.HasValue) return 0;
        return el.Value.ValueKind switch
        {
            JsonValueKind.Array => el.Value.GetArrayLength(),
            JsonValueKind.Object => el.Value.EnumerateObject().Count(),
            JsonValueKind.String => el.Value.GetString()?.Length ?? 0,
            _ => 0,
        };
    }

    public string Raw(string json, string dotPath)
    {
        var el = Resolve(json, dotPath);
        return el.HasValue ? el.Value.GetRawText() : string.Empty;
    }

    public static string Quote(string text) => JsonSerializer.Serialize(text);
}
