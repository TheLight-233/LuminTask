using System;
using System.Runtime.CompilerServices;
using System.Threading;
using LuminThread.Utility;

namespace LuminThread.CompilerServices;

#if !NETSTANDARD2_1
internal interface ILuminTaskAwaiter { }

internal static class AwaiterLease<TAwaiter>
{
    // The built-in awaiters stop using the delegate as soon as it is registered.
    internal static readonly int InitialOwners =
        typeof(ILuminTaskAwaiter).IsAssignableFrom(typeof(TAwaiter)) ? 1 : 2;
}
#endif

internal abstract class StateMachineBox : SlotProducer, ILuminCacheNode
{
    private int _owners, _published;
    internal readonly Action MoveNextAction;
    public ILuminCacheNode? CacheNext { get; set; }

    protected StateMachineBox()
    {
        MoveNextAction = Resume;
    }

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
    protected abstract void Resume();
#else
    private void Resume()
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
    private static readonly int Charge = (Unsafe.SizeOf<TStateMachine>() + 16 * IntPtr.Size + 7) & ~7;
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
    protected override void Resume()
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
        LuminTaskIdleCache.Return(this, Charge, PoolKey);
    }
}
