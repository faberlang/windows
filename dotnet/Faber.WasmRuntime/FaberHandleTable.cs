using System.Numerics;

namespace Faber.WasmRuntime;

public abstract record FaberHandleValue;

public sealed record FaberOptionValue(int ElemKind, bool Present, long Value) : FaberHandleValue;

public sealed record FaberArrayValue(int ElemKind, List<long> Items) : FaberHandleValue;

public sealed record FaberFloatArrayValue(List<double> Items) : FaberHandleValue;

public sealed record FaberMapValue(int KeyKind, int ValKind, Dictionary<long, long> Entries) : FaberHandleValue;

public sealed record FaberSetValue(int ElemKind, HashSet<long> Items) : FaberHandleValue;

public sealed record FaberStructValue(int GenusId, object?[] Fields) : FaberHandleValue;

public sealed record FaberWideValue(BigInteger Value) : FaberHandleValue;

public sealed record FaberInfValue(BigInteger Value) : FaberHandleValue;

/// <summary>
/// Opaque handle arena for Faber aggregate, collection, option, and arbitrary-precision values.
/// Handle 0 is reserved for none/null.
/// </summary>
public sealed class FaberHandleTable
{
    private readonly List<FaberHandleValue?> _items = [null];

    public int Alloc(FaberHandleValue value)
    {
        var id = _items.Count;
        _items.Add(value);
        return id;
    }

    public FaberHandleValue Get(int id)
    {
        if (id <= 0 || id >= _items.Count || _items[id] is null)
        {
            throw new InvalidOperationException($"Invalid Faber host handle: {id}");
        }
        return _items[id]!;
    }

    public FaberHandleValue? TryGet(int id)
    {
        if (id <= 0 || id >= _items.Count)
        {
            return null;
        }
        return _items[id];
    }

    public bool AggregateEquals(int aHandle, int bHandle)
    {
        if (aHandle == bHandle) return true;
        var a = TryGet(aHandle);
        var b = TryGet(bHandle);
        if (a is null && b is FaberOptionValue bo) return !bo.Present;
        if (b is null && a is FaberOptionValue ao) return !ao.Present;

        if (a is FaberOptionValue optA && b is FaberOptionValue optB)
        {
            if (!optA.Present && !optB.Present) return true;
            if (optA.Present != optB.Present) return false;
            if (optA.Value == optB.Value) return true;
            if (optA.ElemKind == 3 && optB.ElemKind == 3)
            {
                return AggregateEquals((int)optA.Value, (int)optB.Value);
            }
            return false;
        }

        if (a is not FaberStructValue sa || b is not FaberStructValue sb) return false;
        if (sa.GenusId != sb.GenusId || sa.Fields.Length != sb.Fields.Length) return false;
        for (var i = 0; i < sa.Fields.Length; i++)
        {
            if (Equals(sa.Fields[i], sb.Fields[i])) continue;
            if (sa.Fields[i] is int fa && sb.Fields[i] is int fb && AggregateEquals(fa, fb)) continue;
            if (sa.Fields[i] is long la && sb.Fields[i] is long lb && AggregateEquals((int)la, (int)lb)) continue;
            return false;
        }
        return true;
    }
}
