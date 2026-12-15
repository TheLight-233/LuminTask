using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System;
using System.Threading;
using LuminThread.Interface;
using LuminThread.Utility;

namespace LuminThread;

public static class LuminTaskBag
{
    public static int Capacity => SlotStore.Capacity;
    public static int GetLiveCount() => SlotStore.Live;
    public static int GetAvailableCount() => SlotStore.Available;
    public static void PrintAllTasksStatus() =>
        Console.WriteLine($"Capacity: {Capacity}, live: {GetLiveCount()}, available: {GetAvailableCount()}");
}

internal struct Inline16
{
    internal long First, Second;

    // Only used for reference-free inline values after the result kind check.
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal T Read<T>()
    {
        ref byte source = ref Unsafe.As<Inline16, byte>(ref this);
        if (Unsafe.SizeOf<IntPtr>() == 8 || Unsafe.SizeOf<T>() <= 4)
            return Unsafe.ReadUnaligned<T>(ref source);
        T value = default!;
        Unsafe.CopyBlockUnaligned(ref Unsafe.As<T, byte>(ref value), ref source, (uint)Unsafe.SizeOf<T>());
        return value;
    }
}

internal abstract class SlotProducer
{
    internal abstract void Published();
}

internal abstract class SlotObserver
{
    internal abstract void Completed(ulong handle, int index);
}

[StructLayout(LayoutKind.Sequential, Pack = 4)]
internal struct SlotBody
{
    internal Inline16 Data;
    // The continuation is detached before the outcome becomes visible.
    internal object? StateOrResult;
    internal SlotProducer? ProducerState;
}

internal readonly struct Slot
{
    private readonly SlotStore.Page? _page;
    private readonly int _offset;

    internal Slot(SlotStore.Page page, int offset) { _page = page; _offset = offset; }
    internal bool IsNull => _page == null;

    internal ref long Control
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get => ref _page!.GetControl(_offset);
    }

    internal ref Inline16 Data
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get => ref Body.Data;
    }

    internal ref object? ContinuationState
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get => ref Body.StateOrResult;
    }

    internal ref SlotProducer? ProducerState
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get => ref Body.ProducerState;
    }

    internal ref SlotBody Body
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get => ref _page!.GetBody(_offset);
    }

    internal void SetContinuation(Action<object> value)
    {
        var column = _page!.Continuations ?? _page.EnsureContinuations();
        column[_offset] = value;
    }

    internal object? PendingValue
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get => _page!.PendingValues?[_offset];
    }

    internal object? TakePendingValue()
    {
        var values = _page!.PendingValues;
        if (values == null) return null;
        var value = values[_offset];
        if (value != null) values[_offset] = null;
        return value;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal Action<object>? TakeContinuation()
    {
        var column = _page!.Continuations;
        if (column == null) return null;
        ref var cell = ref column[_offset];
        var callback = Unsafe.As<Action<object>>(cell);
        if (callback != null) cell = null;
        return callback;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal object? TakePayload()
    {
        ref var cell = ref Body.StateOrResult;
        var payload = cell;
        if (payload != null) cell = null;
        return payload;
    }
}

internal static class SlotStore
{
    private const int PageShift = 5;
    internal const int PageSize = 1 << PageShift;
    private const int MaxSlots = short.MaxValue;
    private const int MaxPages = (MaxSlots + PageSize - 1) / PageSize;
    private const long LastGeneration = (1L << 48) - 1;

    [StructLayout(LayoutKind.Sequential, Size = PageSize * sizeof(long))]
    private struct ControlColumn
    {
        internal long First;
    }

    internal sealed class Page
    {
        private ControlColumn _control;
        private readonly SlotBody[] _bodies;
        internal object?[]? Continuations, PendingValues;
        internal int Count => _bodies.Length;
        // Low bits identify the first slot in this page. The high bits are the
        // last generation issued. A detached page leaves that watermark in its entry.
        internal ulong BaseHandle;
        internal int Used;
        internal uint FreeMask;
        internal Page? Next;

        // Find rejects invalid raw indices, including the missing last slot in the final page.
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal ref long GetControl(int offset) => ref Unsafe.Add(ref _control.First, (nint)(uint)offset);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal ref SlotBody GetBody(int offset)
        {
#if NET8_0_OR_GREATER
            return ref Unsafe.Add(ref MemoryMarshal.GetArrayDataReference(_bodies), (nint)(uint)offset);
#else
            return ref _bodies[offset];
#endif
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal Slot GetSlot(int offset) => new(this, offset);

        internal object?[] EnsureContinuations() => Continuations ?? AllocateColumn(ref Continuations, Count);

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static object?[] AllocateColumn(ref object?[]? column, int length)
        {
            var current = Volatile.Read(ref column);
            if (current != null) return current;
            var created = new object?[length];
            return Interlocked.CompareExchange(ref column, created, null) ?? created;
        }

        internal long ArrayBytes => PageSize * sizeof(long) + (long)_bodies.Length * Unsafe.SizeOf<SlotBody>() +
            (long)IntPtr.Size * ((Volatile.Read(ref Continuations)?.Length ?? 0) + (PendingValues?.Length ?? 0));

        internal Page(int number, long generation)
        {
            if (Unsafe.SizeOf<ControlColumn>() != PageSize * sizeof(long))
                throw new PlatformNotSupportedException("Unexpected slot control layout.");
            BaseHandle = ((ulong)generation << 16) | (uint)(number * PageSize + 1);
            _bodies = new SlotBody[Math.Min(PageSize, MaxSlots - number * PageSize)];
            FreeMask = uint.MaxValue >> (PageSize - Count);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int TakeFreeOffset(Page page)
    {
        uint mask = page.FreeMask;
        uint rest = mask - 1;
        page.FreeMask = mask & rest;
#if NET8_0_OR_GREATER
        return System.Numerics.BitOperations.TrailingZeroCount(mask);
#else
        // For a nonempty mask this produces one set bit per trailing zero.
        uint count = (mask ^ rest) >> 1;
        count -= (count >> 1) & 0x55555555u;
        count = (count & 0x33333333u) + ((count >> 2) & 0x33333333u);
        count = (count + (count >> 4)) & 0x0F0F0F0Fu;
        return (int)((count * 0x01010101u) >> 24);
#endif
    }

    // Observed generation while attached, generation watermark after detachment.
    private struct Entry
    {
        internal Page? Page;
        internal long Generation;
    }

    private static StorageGate _gate;
    private static Entry[] _directory = Array.Empty<Entry>();
    private static long _discardedGeneration;
    private static Page? _available;
    private static int _capacity, _live, _unavailable, _peakLive;
    internal static int Capacity => Volatile.Read(ref _capacity);
    internal static int DirectoryEntrySize => Unsafe.SizeOf<Entry>();
    internal static int Live => Volatile.Read(ref _live);
    internal static int Available
    {
        get
        {
            _gate.Enter();
            try { return _capacity - _live - _unavailable; }
            finally { _gate.Exit(); }
        }
    }

    internal static void Snapshot(out int live, out int capacity, out int peak, out int directoryLength, out long arrayBytes)
    {
        _gate.Enter();
        try
        {
            live = _live;
            capacity = _capacity;
            peak = _peakLive;
            directoryLength = _directory.Length;
            arrayBytes = 0;
            foreach (var entry in _directory)
                if (entry.Page is { } page) arrayBytes += page.ArrayBytes;
        }
        finally { _gate.Exit(); }
    }

    internal static int CopyActiveSlots(Span<LuminTaskSlotSnapshot> destination, out int activeSlots)
    {
        _gate.Enter();
        try
        {
            activeSlots = _live;
            int limit = Math.Min(destination.Length, activeSlots);
            int written = 0;
            foreach (var entry in _directory)
            {
                if (written == limit) break;
                var page = entry.Page;
                if (page == null || page.Used == 0) continue;

                uint firstSlot = (ushort)page.BaseHandle;
                for (int offset = 0; offset < page.Count && written < limit; offset++)
                {
                    // The allocator gate stabilizes identity. Publication can still change state.
                    long control = Volatile.Read(ref page.GetControl(offset));
                    if ((control & LuminTaskSource.Active) == 0) continue;
                    ulong handle = ((ulong)control & ~65535UL) | (firstSlot + (uint)offset);
                    destination[written++] = new LuminTaskSlotSnapshot(handle,
                        (LuminTaskStatus)(control & LuminTaskSource.StatusMask),
                        (control & LuminTaskSource.Registered) != 0);
                }
            }
            return written;
        }
        finally { _gate.Exit(); }
    }

#if NET8_0_OR_GREATER
    // Most callers pass a constant null payload. Let the JIT drop both optional-column checks.
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
#endif
    internal static ulong Rent(long flags, object? payload)
    {
        _gate.Enter();
        // Allocate optional storage before claiming an offset. The warmed path
        // has no exception handler and never invokes the idle cache under this gate.
        var page = _available;
        if (page == null || (payload != null && page.PendingValues == null)) page = PreparePageOrUnlock(payload);
        int offset = TakeFreeOffset(page);
        ulong first = page.BaseHandle += 1UL << 16;
        int used = ++page.Used;
        if (++_live > _peakLive) _peakLive = _live;
        if (used == page.Count || first >= (ulong)LastGeneration << 16) RemoveFullPage(page);
        if (payload != null) page.PendingValues![offset] = payload;
        Volatile.Write(ref page.GetControl(offset), ((long)first & ~65535L) | LuminTaskSource.Active | flags);
        _gate.Exit();
        ulong handle = first + (uint)offset;
        LuminTaskLeakTracker.OnRent(handle);
        return handle;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void RemoveFullPage(Page page)
    {
        _available = page.Next;
        page.Next = null;
        if (page.BaseHandle >= (ulong)LastGeneration << 16) _unavailable += page.Count - page.Used;
    }

    // Only pre-rented cells and managed predicate arguments need storage in
    // addition to the pending continuation. Allocate before claiming the offset.
    private static Page PreparePageOrUnlock(object? payload)
    {
        try
        {
            var page = _available ?? AddPage();
            if (payload != null) page.PendingValues ??= new object?[page.Count];
            return page;
        }
        catch
        {
            _gate.Exit();
            throw;
        }
    }

    private static Page AddPage()
    {
        int number = 0;
        while (number < _directory.Length && (_directory[number].Page != null ||
               _directory[number].Generation == LastGeneration)) number++;
        if (number == MaxPages) LuminTaskExceptionHelper.ThrowTaskItemExhausted();
        if (number == _directory.Length)
        {
            var larger = new Entry[Math.Min(MaxPages, Math.Max(1, number * 2))];
            Array.Copy(_directory, larger, number);
            for (int i = number; i < larger.Length; i++) larger[i].Generation = _discardedGeneration;
            Volatile.Write(ref _directory, larger);
        }
        var page = new Page(number, _directory[number].Generation);
        Volatile.Write(ref _directory[number].Page, page);
        _capacity += page.Count;
        return _available = page;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static Page? Find(ulong handle, out int offset)
    {
#if NET8_0_OR_GREATER
        // Slot IDs occupy the positive short range. Invalid IDs become
        // negative here and fail the same unsigned directory check as zero.
        int index = unchecked((short)handle) - 1;
#else
        int index = (ushort)handle - 1;
#endif
        offset = index & (PageSize - 1);
        var directory = Volatile.Read(ref _directory);
        int number = index >> PageShift;
#if NET8_0_OR_GREATER
        if ((uint)number >= (uint)directory.Length) return null;
#else
        if ((uint)number >= (uint)directory.Length || index >= MaxSlots) return null;
#endif
        return Volatile.Read(ref directory[number].Page);
    }

#if NET8_0_OR_GREATER
    // The result bridge calls this only for reference-free values that fit inline.
    internal static bool TryTakeInline<T>(ulong handle, out T value)
    {
        const long mask = ~65535L | LuminTaskSource.Active | LuminTaskSource.KindMask | LuminTaskSource.StatusMask;
        long expected = ((long)handle & ~65535L) | LuminTaskSource.Active
            | ((long)Unsafe.SizeOf<T>() << LuminTaskSource.KindShift) | (long)LuminTaskStatus.Succeeded;
        _gate.Enter();
        var page = Find(handle, out int offset);
        if (page != null)
        {
            var slot = page.GetSlot(offset);
            if ((Volatile.Read(ref slot.Control) & mask) == expected)
            {
                value = slot.Data.Read<T>();
                ReturnSlot(page, offset, ref slot);
                _gate.Exit();
                LuminTaskLeakTracker.OnReturn(handle);
                return true;
            }
        }
        _gate.Exit();
        value = default!;
        return false;
    }

    // Terminal consumers already need the allocator gate to return the slot. Take
    // the immutable outcome and invalidate its identity during the same acquisition.
    internal static long Take(ulong handle, out Inline16 data, out object? payload)
    {
        object? result;
        long control;
        _gate.Enter();
        control = TakeLocked(handle, out data, out result);
        _gate.Exit();
        if (result == null) payload = null;
        else payload = result;
#if DEBUG
        if ((control & LuminTaskSource.StatusMask) != 0) LuminTaskLeakTracker.OnReturn(handle);
#endif
        return control;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static long TakeLocked(ulong handle, out Inline16 data, out object? payload)
    {
        long control = 0;
        var page = Find(handle, out int offset);
        if (page != null)
        {
            var slot = page.GetSlot(offset);
            control = Volatile.Read(ref slot.Control);
            if (!LuminTaskSource.Matches(control, handle)) control = 0;
            else if ((control & LuminTaskSource.StatusMask) != 0)
            {
                data = slot.Data;
                payload = slot.TakePayload();
                ReturnSlot(page, offset, ref slot);
                return control;
            }
        }
        data = default;
        payload = null;
        return control;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void ReturnSlot(Page page, int offset, ref Slot slot)
    {
        Volatile.Write(ref slot.Control, 0);
        if (page.BaseHandle >= (ulong)LastGeneration << 16) _unavailable++;
        else if (page.Used == page.Count)
        {
            page.Next = _available;
            _available = page;
        }
        page.FreeMask |= 1u << offset;
        page.Used--;
        _live--;
    }
#else
    // Terminal consumers already need the allocator gate to return the slot. Take
    // the immutable outcome and invalidate its identity during the same acquisition.
    internal static long Take(ulong handle, out Inline16 data, out object? payload)
    {
        long control = 0;
        Inline16 result = default;
        object? outcome = null;
        _gate.Enter();
        // The directory and free links cannot change while this gate is held.
        // A signed slot ID rejects zero, the missing last slot and higher IDs
        // through the same unsigned bounds check.
        var directory = _directory;
        int index = unchecked((short)handle) - 1;
        int number = index >> PageShift;
        if ((uint)number < (uint)directory.Length)
        {
            var page = directory[number].Page;
            if (page != null)
            {
                int offset = index & (PageSize - 1);
                var slot = page.GetSlot(offset);
                control = Volatile.Read(ref slot.Control);
                if (!LuminTaskSource.Matches(control, handle)) control = 0;
                else if ((control & LuminTaskSource.StatusMask) != 0)
                {
                    result = slot.Data;
                    outcome = slot.TakePayload();
                    Volatile.Write(ref slot.Control, 0);
                    if (page.BaseHandle >= (ulong)LastGeneration << 16) _unavailable++;
                    else if (page.Used == page.Count)
                    {
                        page.Next = _available;
                        _available = page;
                    }
                    page.FreeMask |= 1u << offset;
                    page.Used--;
                    _live--;
                }
            }
        }
        _gate.Exit();
        // Publish to the caller only after leaving the allocator gate.
        data = result;
        payload = outcome;
        if ((control & LuminTaskSource.StatusMask) != 0) LuminTaskLeakTracker.OnReturn(handle);
        return control;
    }
#endif

    // Host maintenance leaves one page of free capacity and only unlinks pages
    // whose rent generation stayed unchanged since an earlier empty observation.
    internal static void ReclaimIdlePages()
    {
        const int minimumFree = PageSize * 2 - 1; // The final page has one fewer slot.
        if (Capacity - Live < minimumFree || !_gate.TryEnter()) return;
        try
        {
            int free = _capacity - _live - _unavailable;
            var previous = _available;
            if (free < minimumFree || previous == null) return;

            // Keep the current rental head. The rest of the chain stays in order.
            for (var page = previous.Next; page != null;)
            {
                var next = page.Next;
                int number = ((ushort)page.BaseHandle - 1) >> PageShift;
                ref var entry = ref _directory[number];
                long generation = (long)(page.BaseHandle >> 16);
                int size = page.Count;
                if (page.Used == 0 && entry.Generation == generation && free - size >= PageSize)
                {
                    previous.Next = next;
                    page.Next = null;
                    // The observation is also the detached page's generation watermark.
                    Volatile.Write(ref entry.Page, null);
                    _capacity -= size;
                    free -= size;
                }
                else
                {
                    // For attached pages this field records the last empty observation.
                    entry.Generation = page.Used == 0 ? generation : -1;
                    previous = page;
                }
                page = next;
            }
        }
        finally { _gate.Exit(); }
    }

    internal static void Trim()
    {
        _gate.Enter();
        try
        {
            _available = null;
            int keep = 0;
            for (int i = _directory.Length - 1; i >= 0; i--)
            {
                ref var entry = ref _directory[i];
                var page = entry.Page;
                if (page != null)
                {
                    page.Next = null;
                    if (page.Used == 0)
                    {
#if LUMINTASK_FUZZ_COVERAGE
                        FuzzProbe.Hit(RuntimeEdge.TrimEmptyPage);
#endif
                        entry.Generation = (long)(page.BaseHandle >> 16);
                        Volatile.Write(ref entry.Page, null);
                        _capacity -= page.Count;
                        if (entry.Generation == LastGeneration) _unavailable -= page.Count;
                    }
                    else if (page.Used < page.Count && (page.BaseHandle >> 16) != LastGeneration)
                    {
                        page.Next = _available;
                        _available = page;
                    }
                }
                // Exhausted page numbers stay retired. Recreated directory entries start
                // above every generation previously issued from the discarded suffix.
                if (keep != 0) continue;
                if (entry.Page != null || entry.Generation == LastGeneration) keep = i + 1;
                else _discardedGeneration = Math.Max(_discardedGeneration, entry.Generation);
            }
            if (keep < _directory.Length)
            {
                var compact = keep == 0 ? Array.Empty<Entry>() : new Entry[keep];
                Array.Copy(_directory, compact, keep);
                Volatile.Write(ref _directory, compact);
            }
        }
        finally { _gate.Exit(); }
    }
}

[Preserve]
public struct LuminTaskState
{
    // Everything a loop-driven source carries in the player-loop queue: one handle, the token to
    // check each frame, and the predicate/helper object. Per-frame scratch does NOT live here - it
    // lives in the slot's inline fields.
    public LuminTaskHandle Handle;
    public CancellationToken CancellationToken;
    public object? State;
    internal Action<object>? OnShutdown;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public LuminTaskState(LuminTaskHandle handle, CancellationToken cancellationToken)
    {
        Handle = handle;
        CancellationToken = cancellationToken;
        State = null;
        OnShutdown = null;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public LuminTaskState(LuminTaskHandle handle, CancellationToken cancellationToken, object? state)
    {
        Handle = handle;
        CancellationToken = cancellationToken;
        State = state;
        OnShutdown = null;
    }

    /// <summary>Releases adapter-owned state when queued work is discarded during loop shutdown.</summary>
    public LuminTaskState(LuminTaskHandle handle, CancellationToken cancellationToken, object state, Action<object> onShutdown)
        : this(handle, cancellationToken, state) => OnShutdown = onShutdown;

}
