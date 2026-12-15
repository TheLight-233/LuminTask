using System;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Threading;
using LuminThread.TaskSource;
using LuminThread.Utility;

namespace LuminThread;

public partial struct LuminTask
{
    internal static ulong RentSlot() => SlotStore.Rent(0, null);

    [DebuggerHidden]
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static LuminTask CompletedTask() => new ();

    [DebuggerHidden]
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static LuminTask CanceledTask() => FromCanceled(CancellationToken.None);

    [DebuggerHidden]
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static LuminTask FromResult() => new();

    [DebuggerHidden]
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static LuminTask<T> FromResult<T>(T value) => new (value);

    [DebuggerHidden]
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static LuminTask FromException(Exception ex)
    {
        if (ex is OperationCanceledException oce)
        {
            return FromCanceled(oce.CancellationToken);
        }

        var handle = RentSlot();
        LuminTaskSource.TrySetException(handle, ex);

        return new LuminTask(handle);
    }

    [DebuggerHidden]
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static LuminTask<T> FromException<T>(Exception ex)
    {
        if (ex is OperationCanceledException oce)
        {
            return FromCanceled<T>(oce.CancellationToken);
        }

        var handle = RentSlot();
        LuminTaskSource.TrySetException(handle, ex);

        return new LuminTask<T>(handle);
    }

    [DebuggerHidden]
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static LuminTask FromCanceled(CancellationToken cancellationToken = default)
    {
        var handle = RentSlot();
        LuminTaskSource.TrySetCanceled(handle, cancellationToken);

        return new LuminTask(handle);
    }

    [DebuggerHidden]
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static LuminTask<T> FromCanceled<T>(CancellationToken cancellationToken = default)
    {
        var handle = RentSlot();
        LuminTaskSource.TrySetCanceled(handle, cancellationToken);

        return new LuminTask<T>(handle);
    }

    private static void AttachCancellation(LuminTaskHandle handle, CancellationToken cancellationToken)
        => AttachCancellation(handle, cancellationToken, CancellationCallbackState.Callback);

    private static void AttachCancellation(LuminTaskHandle handle, CancellationToken cancellationToken, Action<object> callback)
    {
        CancellationCallbackState? binding = null;
        try
        {
            binding = CancellationCallbackState.Rent(handle, cancellationToken);
            binding.Registration = cancellationToken.RegisterWithoutCaptureExecutionContext(callback, binding);
        }
        catch
        {
            binding?.Published();
            LuminTaskSource.AbandonUnpublished(handle);
            throw;
        }
        // The callback may already have published synchronously. AttachRegistration
        // transfers the box to the producer slot or releases it if the slot is terminal.
        LuminTaskSource.AttachRegistration(handle, binding);
    }

    [DebuggerHidden]
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static LuminTask Never(CancellationToken cancellationToken)
    {
        var handle = RentSlot();

        if (cancellationToken.IsCancellationRequested)
        {
            LuminTaskSource.TrySetCanceled(handle, cancellationToken);
        }
        else if (cancellationToken.CanBeCanceled)
        {
            AttachCancellation(handle, cancellationToken);
        }

        return new LuminTask(handle);
    }

    [DebuggerHidden]
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static LuminTask<T> Never<T>(CancellationToken cancellationToken)
    {
        var handle = RentSlot();

        if (cancellationToken.IsCancellationRequested)
        {
            LuminTaskSource.TrySetCanceled(handle, cancellationToken);
        }
        else if (cancellationToken.CanBeCanceled)
        {
            AttachCancellation(handle, cancellationToken);
        }

        return new LuminTask<T>(handle);
    }

    [DebuggerHidden]
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static LuminTask Create(Func<LuminTask> factory)
    {
        return factory();
    }

    [DebuggerHidden]
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static LuminTask Create(Func<CancellationToken, LuminTask> factory, CancellationToken cancellationToken)
    {
        return factory(cancellationToken);
    }

    [DebuggerHidden]
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static LuminTask Create<T>(T state, Func<T, LuminTask> factory)
    {
        return factory(state);
    }

    [DebuggerHidden]
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static LuminTask<T> Create<T>(Func<LuminTask<T>> factory)
    {
        return factory();
    }
}

public partial struct LuminTask<T>
{
    [DebuggerHidden]
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static LuminTask<T> FromResult(T result) => new(result);
}

// Registration owns the state until it is detached. Both callbacks copy their
// arguments before publication, which may reentrantly return and reuse this box.
internal sealed class CancellationCallbackState : SlotProducer, ILuminCacheNode
{
    private static readonly nint PoolKey = typeof(CancellationCallbackState).TypeHandle.Value;
    public ILuminCacheNode? CacheNext { get; set; }

    internal static readonly Action<object> Callback = static state =>
    {
        var box = (CancellationCallbackState)state;
        LuminTaskSource.TrySetCanceled(box._handle, box._token);
    };

    internal static readonly Action<object> CompleteCallback = static state =>
    {
        var box = (CancellationCallbackState)state;
        LuminTaskSource.TrySetResult(box._handle);
    };

    internal CancellationTokenRegistration Registration;
    private LuminTaskHandle _handle;
    private CancellationToken _token;

    internal override void Published()
    {
        Registration.Release();
        _handle = 0;
        _token = default;
        LuminTaskIdleCache.Return(this, 64, PoolKey);
    }

    internal static CancellationCallbackState Rent(ulong handle, CancellationToken token)
    {
        var box = (CancellationCallbackState?)LuminTaskIdleCache.Take(PoolKey)
            ?? new CancellationCallbackState();
        box._handle = handle;
        box._token = token;
        return box;
    }
}

internal static class CompletedTasks
{
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static LuminTask<AsyncUnit> AsyncUnit() => LuminTask<AsyncUnit>.FromResult(Utility.AsyncUnit.Default);
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static LuminTask<bool> True() => LuminTask<bool>.FromResult(true);
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static LuminTask<bool> False() => LuminTask<bool>.FromResult(false);
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static LuminTask<int> Zero() => LuminTask<int>.FromResult(0);
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static LuminTask<int> MinusOne() => LuminTask<int>.FromResult(-1);
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static LuminTask<int> One() => LuminTask<int>.FromResult(1);
}
