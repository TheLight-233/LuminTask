using System;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using LuminThread.CompilerServices;

namespace LuminThread.Utility;

/// <summary>Intrusive link used only while an object is owned by the shared idle cache.</summary>
public interface ILuminCacheNode
{
    ILuminCacheNode? CacheNext { get; set; }
}

/// <summary>Shared by the core and separately compiled Unity integrations.</summary>
public static class LuminTaskIdleCache
{
    private const int RecentlyUsed = int.MinValue;
    private const int ChargeMask = int.MaxValue;

    private struct Bucket
    {
        internal nint Key;
        internal ILuminCacheNode? Head;
        internal int Charge;
    }

    private static StorageGate _gate;
    private static Bucket[]? _buckets;
    private static int _bucketCount, _indexBytes, _evictionCursor;
    private static ILuminCacheNode? _first;
    private static nint _firstKey;
    private static int _firstCharge;
    private static int _limit = 64 * 1024;
    private static int _bytes;

    public static int MaxIdleObjectBytes
    {
        get
        {
            _gate.Enter();
            try { return _limit; }
            finally { _gate.Exit(); }
        }
        set
        {
            if (value < 0) throw new ArgumentOutOfRangeException(nameof(value));
            _gate.Enter();
            try
            {
                _limit = value;
                if (_bytes + _indexBytes > value) TrimLocked();
            }
            finally { _gate.Exit(); }
        }
    }

    /// <summary>Charged idle objects and their shared type index.</summary>
    public static int RetainedBytes
    {
        get
        {
            _gate.Enter();
            try { return _bytes + _indexBytes; }
            finally { _gate.Exit(); }
        }
    }

    internal static void Snapshot(out int objectBytes, out int indexBytes)
    {
        _gate.Enter();
        try { objectBytes = _bytes; indexBytes = _indexBytes; }
        finally { _gate.Exit(); }
    }

    public static ILuminCacheNode? Take(Type type)
    {
        // Only the runtime type returned by GetType() can own a cached node.
        if (type == null || type.GetType() != typeof(object).GetType()) return null;
        var node = Take(type.TypeHandle.Value);
        GC.KeepAlive(type);
        return node;
    }

    internal static ILuminCacheNode? Take(nint key)
    {
        _gate.Enter();
        try
        {
            var first = _first;
            if (first != null && _firstKey == key)
            {
                _first = null;
                _firstKey = 0;
                _bytes -= _firstCharge;
                return first;
            }
            return TakeFromBucket(key);
        }
        finally { _gate.Exit(); }
    }

    private static ILuminCacheNode? TakeFromBucket(nint key)
    {
        var table = _buckets;
        if (table == null) return null;
        int i = Find(table, key);
        ref var bucket = ref table[i];
        if (bucket.Key == 0) return null;
        var node = bucket.Head!;
        var next = node.CacheNext;
        _bytes -= ChargeOf(bucket.Charge, node);
        if (next == null) RemoveEmpty(table, i);
        else
        {
            bucket.Head = next;
            bucket.Charge |= RecentlyUsed;
            node.CacheNext = null;
        }
        return node;
    }

    public static void Return(ILuminCacheNode node, int charge)
    {
        if (charge <= 0) throw new ArgumentOutOfRangeException(nameof(charge));
        Return(node, charge, node.GetType().TypeHandle.Value);
    }

    internal static void Return(ILuminCacheNode node, int charge, nint key)
    {
        _gate.Enter();
        try
        {
            if (charge > _limit - _bytes - _indexBytes && !TryMakeRoom(charge)) return;
            if (_first == null)
            {
                _first = node;
                _firstKey = key;
                _firstCharge = charge;
            }
            else if (!TryIndex(node, key, charge, _limit - _bytes - charge)) return;
            _bytes += charge;
        }
        finally { _gate.Exit(); }
    }

    // Occupied keys are kept valid by their nodes. Clear every key when the last
    // node leaves so the runtime may reuse the numeric address after an unload.
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int Hash(nint key)
    {
        nuint bits = (nuint)key >> 3;
        return (int)(bits ^ (bits >> 9));
    }

    private static int Find(Bucket[] table, nint key)
    {
        int mask = table.Length - 1;
        int i = Hash(key) & mask;
#if NET8_0_OR_GREATER
        ref var first = ref MemoryMarshal.GetArrayDataReference(table);
        while (true)
        {
            nint found = Unsafe.Add(ref first, (nint)(uint)i).Key;
            if (found == 0 || found == key) return i;
            i = (i + 1) & mask;
        }
#else
        while (table[i].Key != 0 && table[i].Key != key)
            i = (i + 1) & mask;
        return i;
#endif
    }

    // Grow only when the retained replacement array fits the same budget as its objects.
    // With at least one empty bucket, lookup terminates even when all keys collide.
    private static bool TryIndex(ILuminCacheNode node, nint key, int charge, int availableBytes)
    {
        var table = _buckets;
        int i = table == null ? 0 : Find(table, key);
        if (table == null || (table[i].Key == 0 && _bucketCount >= table.Length - table.Length / 4))
        {
            int length = table == null ? 4 : table.Length * 2;
            long cost = 4L * IntPtr.Size + (long)length * Unsafe.SizeOf<Bucket>();
            if (cost > availableBytes) return false;
            var grown = new Bucket[length];
            if (table != null)
            {
                foreach (var old in table)
                    if (old.Key != 0) grown[Find(grown, old.Key)] = old;
            }
            _buckets = table = grown;
            _indexBytes = (int)cost;
            i = Find(table, key);
        }
        ref var bucket = ref table[i];
        if (bucket.Key == 0)
        {
            bucket.Key = key;
            bucket.Charge = charge;
            _bucketCount++;
        }
        else if ((bucket.Charge & ChargeMask) != charge)
        {
            // A single state machine can take either a direct or a delegate-based await.
            // Only a mixed bucket needs to read individual runner charges on removal.
            if (node is not StateMachineBox)
                throw new InvalidOperationException("Cache charges must be constant per concrete type.");
            bucket.Charge &= RecentlyUsed;
        }
        node.CacheNext = bucket.Head;
        bucket.Head = node;
        return true;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int ChargeOf(int bucketCharge, ILuminCacheNode node)
    {
        int charge = bucketCharge & ChargeMask;
        return charge != 0 ? charge : ((StateMachineBox)node).IdleCharge;
    }

    // Give a recently rented chain a second pass before evicting a cached node.
    // Bound the eviction work done by one return.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static bool TryMakeRoom(int charge)
    {
        var table = _buckets;
        if (table == null || charge > _limit - _indexBytes) return false;
        int mask = table.Length - 1;
        for (int remaining = Math.Min(16, table.Length); remaining != 0; remaining--)
        {
            int index = _evictionCursor;
            _evictionCursor = (index + 1) & mask;
            ref var bucket = ref table[index];
            var node = bucket.Head;
            if (node == null) continue;
            int previous = bucket.Charge;
            if ((previous & RecentlyUsed) != 0)
            {
                bucket.Charge = previous & ChargeMask;
                continue;
            }

            var next = node.CacheNext;
            node.CacheNext = null;
            if (next == null) RemoveEmpty(table, index);
            else bucket.Head = next;
            _bytes -= ChargeOf(previous, node);
            if (charge <= _limit - _bytes - _indexBytes) return true;
        }
        return false;
    }

    private static void RemoveEmpty(Bucket[] table, int hole)
    {
        // Move a key only if its linear probe crossed the vacated bucket.
        int mask = table.Length - 1;
        for (int i = (hole + 1) & mask; table[i].Key != 0; i = (i + 1) & mask)
        {
            int home = Hash(table[i].Key) & mask;
            if (((hole - home) & mask) >= ((i - home) & mask)) continue;
            ref var source = ref table[i];
            ref var target = ref table[hole];
            target.Key = source.Key;
            target.Head = source.Head;
            target.Charge = source.Charge;
            hole = i;
        }
        table[hole] = default;
        _bucketCount--;
    }

    internal static void Trim()
    {
        _gate.Enter();
        try { TrimLocked(); }
        finally { _gate.Exit(); }
    }

    private static void TrimLocked()
    {
        _first = null;
        _firstKey = 0;
        if (_buckets != null)
        {
            foreach (var bucket in _buckets)
            {
                var node = bucket.Head;
                while (node != null)
                {
                    var next = node.CacheNext;
                    node.CacheNext = null;
                    node = next;
                }
            }
            _buckets = null;
        }
        _bucketCount = _indexBytes = _evictionCursor = 0;
        _bytes = 0;
    }
}
