using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Threading;
using LuminThread.Interface;
using LuminThread.TaskSource;
using LuminThread.TaskSource.Promise;
using LuminThread.Utility;

namespace LuminThread;

public partial struct LuminTask
{
    // Keep the no-token overloads independent of callback registration for IL2CPP stripping.
    public static LuminTask WaitUntil(Func<bool> condition) =>
        WaitUntil(condition, PlayerLoopTiming.Default);

    public static LuminTask WaitUntil(Func<bool> condition, PlayerLoopTiming timing)
    {
        var handle = RentSlot();
        PlayerLoopHelper.Schedule(timing, new LuminTaskState(handle, default, condition), WaitUntilPromise.Until);
        return new LuminTask(handle);
    }

    public static LuminTask WaitUntil<T>(T state, Func<T, bool> predicate) =>
        WaitUntil(state, predicate, PlayerLoopTiming.Default);

    public static LuminTask WaitUntil<T>(T state, Func<T, bool> predicate, PlayerLoopTiming timing)
    {
        var handle = LuminTaskResultBridge.RentState(in state);
        PlayerLoopHelper.Schedule(timing, new LuminTaskState(handle, default, predicate), WaitUntilPromise<T>.Until);
        return new LuminTask(handle);
    }

    public static LuminTask WaitWhile(Func<bool> predicate) =>
        WaitWhile(predicate, PlayerLoopTiming.Default);

    public static LuminTask WaitWhile(Func<bool> predicate, PlayerLoopTiming timing)
    {
        var handle = RentSlot();
        PlayerLoopHelper.Schedule(timing, new LuminTaskState(handle, default, predicate), WaitUntilPromise.While);
        return new LuminTask(handle);
    }

    public static LuminTask WaitWhile<T>(T state, Func<T, bool> predicate) =>
        WaitWhile(state, predicate, PlayerLoopTiming.Default);

    public static LuminTask WaitWhile<T>(T state, Func<T, bool> predicate, PlayerLoopTiming timing)
    {
        var handle = LuminTaskResultBridge.RentState(in state);
        PlayerLoopHelper.Schedule(timing, new LuminTaskState(handle, default, predicate), WaitUntilPromise<T>.While);
        return new LuminTask(handle);
    }

    [DebuggerHidden]
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static LuminTask WaitUntil(Func<bool> condition, PlayerLoopTiming timing = PlayerLoopTiming.Default,
        CancellationToken cancellationToken = default, bool cancelImmediately = false)
        => QueuePredicate(RentSlot(), condition, WaitUntilPromise.Until, timing, cancellationToken, cancelImmediately);

    [DebuggerHidden]
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static LuminTask WaitUntil<T>(T state, Func<T, bool> predicate,
        PlayerLoopTiming timing = PlayerLoopTiming.Default,
        CancellationToken cancellationToken = default(CancellationToken), bool cancelImmediately = false)
        => QueuePredicate(LuminTaskResultBridge.RentState(in state), predicate, WaitUntilPromise<T>.Until, timing, cancellationToken, cancelImmediately);

    [DebuggerHidden]
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static LuminTask WaitWhile(Func<bool> predicate, PlayerLoopTiming timing = PlayerLoopTiming.Default,
        CancellationToken cancellationToken = default(CancellationToken), bool cancelImmediately = false)
        => QueuePredicate(RentSlot(), predicate, WaitUntilPromise.While, timing, cancellationToken, cancelImmediately);

    [DebuggerHidden]
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static LuminTask WaitWhile<T>(T state, Func<T, bool> predicate,
        PlayerLoopTiming timing = PlayerLoopTiming.Default,
        CancellationToken cancellationToken = default(CancellationToken), bool cancelImmediately = false)
        => QueuePredicate(LuminTaskResultBridge.RentState(in state), predicate, WaitUntilPromise<T>.While, timing, cancellationToken, cancelImmediately);

    private static LuminTask QueuePredicate(ulong handle, object predicate, MoveNext poll,
        PlayerLoopTiming timing, CancellationToken token, bool cancelImmediately)
    {
        if (cancelImmediately && token.CanBeCanceled) AttachCancellation(handle, token);
        PlayerLoopHelper.Schedule(timing, new LuminTaskState(handle, token, predicate), poll);
        return new LuminTask(handle);
    }

    [DebuggerHidden]
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static LuminTask WaitUntilCanceled(CancellationToken cancellationToken,
        PlayerLoopTiming timing = PlayerLoopTiming.Default, bool completeImmediately = false)
    {
        if (cancellationToken.IsCancellationRequested) return CompletedTask();
        var handle = RentSlot();

        if (completeImmediately && cancellationToken.CanBeCanceled)
            AttachCancellation(handle, cancellationToken, CancellationCallbackState.CompleteCallback);

        PlayerLoopHelper.Schedule(timing, new LuminTaskState(handle, cancellationToken), WaitUntilCanceledPromise.MoveNextAction);

        return new LuminTask(handle);
    }

    [DebuggerHidden]
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static LuminTask<U> WaitUntilValueChanged<T, U>(
        T target,
        Func<T, U> monitorFunction,
        PlayerLoopTiming monitorTiming = PlayerLoopTiming.Default,
        IEqualityComparer<U>? equalityComparer = null,
        CancellationToken cancellationToken = default,
        bool cancelImmediately = false)
    {
        if (cancellationToken.IsCancellationRequested)
        {
            return LuminTask.FromCanceled<U>(cancellationToken);
        }

        equalityComparer ??= EqualityComparer<U>.Default;

        var original = monitorFunction(target);
        var handle = LuminTaskResultBridge.Rent<U>();
        var helper = StateTuple.Create((target, monitorFunction, equalityComparer, original));

        if (cancelImmediately && cancellationToken.CanBeCanceled)
            AttachCancellation(handle, cancellationToken);

        PlayerLoopHelper.Schedule(monitorTiming, new LuminTaskState(handle, cancellationToken, helper)
        { OnShutdown = static state => ((IPooledResult)state).ReturnToPool() }, WaitUntilValueChangedPromise<T, U>.MoveNextAction);

        return new LuminTask<U>(handle);
    }
}