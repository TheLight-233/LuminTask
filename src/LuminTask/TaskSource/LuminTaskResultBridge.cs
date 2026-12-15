using System;
using System.Runtime.CompilerServices;
using System.Threading;
using LuminThread.Interface;
using LuminThread.Utility;

namespace LuminThread.TaskSource;

internal static class LuminTaskResultBridge
{
    // IL2CPP may walk struct fields to classify T. Cache the immutable answer once per result type.
    private static class Layout<T>
    {
        internal static readonly long Kind = RuntimeHelpers.IsReferenceOrContainsReferences<T>()
            ? (typeof(T).IsValueType ? LuminTaskSource.Cell : LuminTaskSource.Reference)
            : InlineKind(Unsafe.SizeOf<T>());
    }

    private static long InlineKind(int size) =>
        size <= 16 ? (long)size << LuminTaskSource.KindShift : LuminTaskSource.Cell;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static ulong Rent<T>()
    {
        long kind = Layout<T>.Kind;
        if (kind != LuminTaskSource.Cell) return SlotStore.Rent(kind, null);
        return RentCell<T>(default!);
    }

    private static ulong RentCell<T>(in T value)
    {
        var cell = StatePool<T>.Create(in value);
        try { return SlotStore.Rent(LuminTaskSource.Cell, cell); }
        catch { cell.Dispose(); throw; }
    }

    // Timeout and external-cancellation wrappers take ownership of the input cell at completion.
    // No producer writes a fresh T into this slot.
    internal static ulong RentForwarded<T>() => SlotStore.Rent(Layout<T>.Kind, null);

    internal static bool TrySetResult<T>(ulong handle, in T value)
    {
        long kind = Layout<T>.Kind;
#if LUMINTASK_FUZZ_COVERAGE
        FuzzProbe.Hit(kind < LuminTaskSource.Reference ? RuntimeEdge.InlineResult :
            kind == LuminTaskSource.Reference ? RuntimeEdge.ReferenceResult : RuntimeEdge.CellResult);
#endif
        if (kind < LuminTaskSource.Reference)
#if NET8_0_OR_GREATER
            return TrySetInline(handle, in value);
#else
            return TrySetInline(handle, kind, ref Unsafe.As<T, byte>(ref Unsafe.AsRef(in value)));
#endif
        return TrySetManaged(handle, in value);
    }

#if NET8_0_OR_GREATER
    // The JIT lowers the result copy to constant-sized stores for a concrete T.
    private static bool TrySetInline<T>(ulong handle, in T value)
#else
    // Keep IL2CPP's fully shared generics out of the slot protocol for common game values.
    private static bool TrySetInline(ulong handle, long kind, ref byte value)
#endif
    {
#if NET8_0_OR_GREATER
        long kind = (long)Unsafe.SizeOf<T>() << LuminTaskSource.KindShift;
#endif
#if NET8_0_OR_GREATER
        var slot = LuminTaskSource.EnterPending(handle, out long control);
        if (slot.IsNull) return false;
#else
        var page = LuminTaskSource.EnterPending(handle, out int i, out long control);
        if (page == null) return false;
        var slot = page.GetSlot(i);
#endif
        long prepared = control & LuminTaskSource.KindMask;
        if (prepared != 0 && prepared != kind)
        {
            Volatile.Write(ref slot.Control, control);
#if NET8_0_OR_GREATER
            ThrowMismatchedWrite();
#else
            throw new InvalidOperationException("Result storage does not match T.");
#endif
        }
#if NET8_0_OR_GREATER
        Unsafe.CopyBlockUnaligned(ref Unsafe.As<Inline16, byte>(ref slot.Data),
            ref Unsafe.As<T, byte>(ref Unsafe.AsRef(in value)), (uint)Unsafe.SizeOf<T>());
#else
        Unsafe.CopyBlockUnaligned(ref Unsafe.As<Inline16, byte>(ref slot.Data), ref value,
            (uint)(kind >> LuminTaskSource.KindShift));
#endif
        LuminTaskSource.Publish(ref slot, handle, control | kind, LuminTaskStatus.Succeeded);
        return true;
    }

#if NET8_0_OR_GREATER
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void ThrowMismatchedWrite() =>
        throw new InvalidOperationException("Result storage does not match T.");
#endif

    private static bool TrySetManaged<T>(ulong handle, in T value)
    {
#if NET8_0_OR_GREATER
        var slot = LuminTaskSource.EnterPending(handle, out long control);
        if (slot.IsNull) return false;
#else
        var page = LuminTaskSource.EnterPending(handle, out int i, out long control);
        if (page == null) return false;
        var slot = page.GetSlot(i);
#endif
        long kind = Layout<T>.Kind;
        long prepared = control & LuminTaskSource.KindMask;
        object? outcome;
        try
        {
            if (prepared != kind && (prepared != 0 || kind == LuminTaskSource.Cell))
                throw new InvalidOperationException("Result storage does not match T. Rent the source with Rent<T>.");
            if (kind == LuminTaskSource.Cell)
            {
                // Validate the exact type before detaching the cell. A rejected
                // write must leave the source intact for its actual producer.
                var cell = (StateTuple<T>?)slot.PendingValue
                    ?? throw new InvalidOperationException("The source has no result cell.");
                cell.Item = value;
                outcome = cell;
            }
            else outcome = value;
            slot.TakePendingValue();
        }
        catch { Volatile.Write(ref slot.Control, control); throw; }
        LuminTaskSource.Publish(ref slot, handle, control | kind, LuminTaskStatus.Succeeded, outcome);
        return true;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static T Read<T>(long control, ref Inline16 data, object? payload, bool consume)
    {
        long kind = Layout<T>.Kind;
        if ((control & LuminTaskSource.KindMask) != kind)
            ThrowMismatchedRead(control, payload, consume);
        if (kind < LuminTaskSource.Reference)
            return Unsafe.ReadUnaligned<T>(ref Unsafe.As<Inline16, byte>(ref data));
        if (kind == LuminTaskSource.Reference) return (T)payload!;
        return ReadCell<T>(payload, consume);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void ThrowMismatchedRead(long control, object? payload, bool consume)
    {
        if (consume && (control & LuminTaskSource.KindMask) == LuminTaskSource.Cell)
            ((IPooledResult?)payload)?.ReturnToPool();
        throw new InvalidOperationException("Result storage does not match the requested type.");
    }

    private static T ReadCell<T>(object? payload, bool consume)
    {
        try { return ((StateTuple<T>)payload!).Item; }
        finally { if (consume) ((IPooledResult?)payload)?.ReturnToPool(); }
    }

    internal static T Get<T>(ulong handle)
    {
#if NET8_0_OR_GREATER
        if (!RuntimeHelpers.IsReferenceOrContainsReferences<T>() && Unsafe.SizeOf<T>() <= 16 &&
            SlotStore.TryTakeInline(handle, out T value)) return value;
        return GetFallback<T>(handle);
    }

    private static T GetFallback<T>(ulong handle)
    {
#endif
        long control = LuminTaskSource.TakeResult(handle, out var data, out var payload);
        return Read<T>(control, ref data, payload, true);
    }

    internal static ulong RentState<T>(in T value)
    {
        long kind = Layout<T>.Kind;
        if (kind == LuminTaskSource.Reference) return SlotStore.Rent(kind, value);
        if (kind == LuminTaskSource.Cell) return RentCell(in value);
        ulong handle = SlotStore.Rent(kind, null);
        var page = SlotStore.Find(handle, out int i)!;
        Unsafe.CopyBlockUnaligned(ref Unsafe.As<Inline16, byte>(ref page.GetBody(i).Data),
            ref Unsafe.As<T, byte>(ref Unsafe.AsRef(in value)), (uint)(kind >> LuminTaskSource.KindShift));
        return handle;
    }

    internal static bool TryReadState<T>(ulong handle, out T value)
    {
#if NET8_0_OR_GREATER
        var slot = LuminTaskSource.EnterPending(handle, out long control);
        if (slot.IsNull) { value = default!; return false; }
#else
        var page = LuminTaskSource.EnterPending(handle, out int i, out long control);
        if (page == null) { value = default!; return false; }
        var slot = page.GetSlot(i);
#endif
        try { value = Read<T>(control, ref slot.Data, slot.PendingValue, false); return true; }
        finally { Volatile.Write(ref slot.Control, control); }
    }
}
