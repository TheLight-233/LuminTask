using System;
using System.Runtime.CompilerServices;
using System.Threading;
using LuminThread.Utility;

namespace LuminThread.CompilerServices;

internal interface ILuminTaskAwaiter
{
    int HandleOffset { get; }
}

internal static class AwaiterLayout<TAwaiter>
{
    // A result containing GC references can change the offset of its packed handle.
    // Resolve the actual managed layout once per awaiter, including on shared-generic IL2CPP.
    internal static readonly int HandleOffset =
        default(TAwaiter) is ILuminTaskAwaiter task ? task.HandleOffset : -1;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static ulong ReadHandle(ref TAwaiter awaiter, int offset)
    {
        ref byte source = ref Unsafe.Add(ref Unsafe.As<TAwaiter, byte>(ref awaiter), offset);
        if (Unsafe.SizeOf<IntPtr>() == 8) return Unsafe.ReadUnaligned<ulong>(ref source);
        // A packed awaiter can place its handle on a four-byte boundary.
        // Preserve native byte order without a wide typed load on 32-bit IL2CPP.
        ulong handle = 0;
        Unsafe.CopyBlockUnaligned(ref Unsafe.As<ulong, byte>(ref handle), ref source, sizeof(ulong));
        return handle;
    }
}

internal abstract class StateMachineBox : SlotProducer, ILuminCacheNode
{
    private int _owners, _published;
    private Action? _moveNext;
    internal Action MoveNextAction => _moveNext ??= Resume;
    protected int CallbackCharge => _moveNext == null ? 0 : 8 * IntPtr.Size;
    internal abstract int IdleCharge { get; }
    public ILuminCacheNode? CacheNext { get; set; }

    // Every callback owns a lease. An awaiter that can use the delegate after
    // invoking it also needs the first registration frame to keep the runner alive.
    protected void Acquire(int initialOwners)
    {
        _published = 0;
        _owners = initialOwners;
    }

    internal void ReserveResume()
    {
        // Only a lease holder can reserve another callback. A sole owner can
        // update the count directly before it passes the delegate to the awaiter.
        if (Volatile.Read(ref _owners) == 1) Volatile.Write(ref _owners, 2);
        else Interlocked.Increment(ref _owners);
    }
    internal sealed override void Published() => Volatile.Write(ref _published, 1);

#if NET8_0_OR_GREATER
    protected bool IsPublished => Volatile.Read(ref _published) != 0;
    internal abstract void Resume();
#else
    internal void Resume()
    {
        try
        {
            if (Volatile.Read(ref _published) == 0) Advance();
        }
        finally { Exit(); }
    }
#endif

    internal void Exit()
    {
#if NET8_0_OR_GREATER
        if (ReleaseLease()) ClearAndReturn();
#else
        if (Volatile.Read(ref _owners) == 1) _owners = 0;
        else if (Interlocked.Decrement(ref _owners) != 0) return;
        if (Volatile.Read(ref _published) == 0) return;
        ClearAndReturn();
#endif
    }

    // Arbitrary awaiters can invoke inline and keep using the callback until registration returns.
    // Isolate that registration-frame lease from built-in and subsequent awaits.
    internal void RegisterWithLease<TAwaiter>(ref TAwaiter awaiter) where TAwaiter : ICriticalNotifyCompletion
    {
        try { awaiter.UnsafeOnCompleted(MoveNextAction); }
        finally { Exit(); }
    }

#if NET8_0_OR_GREATER
    protected bool ReleaseLease()
    {
        if (Volatile.Read(ref _owners) == 1) _owners = 0;
        else if (Interlocked.Decrement(ref _owners) != 0) return false;
        return Volatile.Read(ref _published) != 0;
    }
#else
    protected abstract void Advance();
#endif
    protected abstract void ClearAndReturn();
}

internal sealed class StateMachineBox<TStateMachine> : StateMachineBox where TStateMachine : IAsyncStateMachine
{
    private TStateMachine _machine = default!;
    // IL2CPP resolves generic reflection types through its metadata table. Resolve once
    // per state machine, while leaving all idle runner instances in the bounded cache.
    private static readonly nint PoolKey = typeof(StateMachineBox<TStateMachine>).TypeHandle.Value;
    private static readonly int BoxCharge = (Unsafe.SizeOf<TStateMachine>() + 8 * IntPtr.Size + 7) & ~7;
    internal override int IdleCharge => BoxCharge + CallbackCharge;
#if NETSTANDARD2_1
    // IL2CPP can walk the value type's fields to classify it.
    private static readonly bool ContainsReferences = RuntimeHelpers.IsReferenceOrContainsReferences<TStateMachine>();
#endif

    internal static StateMachineBox Bind(ulong handle, ref TStateMachine machine, int initialOwners)
    {
        // The producer retains its slot until it publishes a terminal result.
        var page = SlotStore.Find(handle, out int index)!;
        var slot = page.GetSlot(index);
        if (initialOwners == 0)
        {
            var active = (StateMachineBox)slot.ProducerState!;
            active.ReserveResume();
            return active;
        }
        var runner = (StateMachineBox<TStateMachine>?)LuminTaskIdleCache.Take(PoolKey) ?? new StateMachineBox<TStateMachine>();
        runner.Acquire(initialOwners);
        runner._machine = machine;
        slot.ProducerState = runner;
        return runner;
    }

#if NET8_0_OR_GREATER
    internal override void Resume()
    {
        try
        {
            if (!IsPublished) _machine.MoveNext();
        }
        catch
        {
            if (ReleaseLease()) ClearAndReturn();
            throw;
        }
        if (ReleaseLease()) ClearAndReturn();
    }
#else
    protected override void Advance() => _machine.MoveNext();
#endif
    protected override void ClearAndReturn()
    {
#if NETSTANDARD2_1
        if (ContainsReferences)
#else
        if (RuntimeHelpers.IsReferenceOrContainsReferences<TStateMachine>())
#endif
            _machine = default!;
        LuminTaskIdleCache.Return(this, IdleCharge, PoolKey);
    }
}
