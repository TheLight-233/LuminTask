using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Threading;
using LuminThread.Interface;
using LuminThread.TaskSource;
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
        PlayerLoopHelper.Schedule(timing, new LuminTaskState(handle, default, condition), UntilStep);
        return new LuminTask(handle);
    }

    public static LuminTask WaitUntil<T>(T state, Func<T, bool> predicate) =>
        WaitUntil(state, predicate, PlayerLoopTiming.Default);

    public static LuminTask WaitUntil<T>(T state, Func<T, bool> predicate, PlayerLoopTiming timing)
    {
        var handle = LuminTaskResultBridge.RentState(in state);
        PlayerLoopHelper.Schedule(timing, new LuminTaskState(handle, default, predicate), UntilStep<T>);
        return new LuminTask(handle);
    }

    public static LuminTask WaitWhile(Func<bool> predicate) =>
        WaitWhile(predicate, PlayerLoopTiming.Default);

    public static LuminTask WaitWhile(Func<bool> predicate, PlayerLoopTiming timing)
    {
        var handle = RentSlot();
        PlayerLoopHelper.Schedule(timing, new LuminTaskState(handle, default, predicate), WhileStep);
        return new LuminTask(handle);
    }

    public static LuminTask WaitWhile<T>(T state, Func<T, bool> predicate) =>
        WaitWhile(state, predicate, PlayerLoopTiming.Default);

    public static LuminTask WaitWhile<T>(T state, Func<T, bool> predicate, PlayerLoopTiming timing)
    {
        var handle = LuminTaskResultBridge.RentState(in state);
        PlayerLoopHelper.Schedule(timing, new LuminTaskState(handle, default, predicate), WhileStep<T>);
        return new LuminTask(handle);
    }

    [DebuggerHidden]
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static LuminTask WaitUntil(Func<bool> condition, PlayerLoopTiming timing = PlayerLoopTiming.Default,
        CancellationToken cancellationToken = default, bool cancelImmediately = false)
        => QueuePredicate(RentSlot(), condition, UntilStep, timing, cancellationToken, cancelImmediately);

    [DebuggerHidden]
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static LuminTask WaitUntil<T>(T state, Func<T, bool> predicate,
        PlayerLoopTiming timing = PlayerLoopTiming.Default,
        CancellationToken cancellationToken = default(CancellationToken), bool cancelImmediately = false)
        => QueuePredicate(LuminTaskResultBridge.RentState(in state), predicate, UntilStep<T>, timing, cancellationToken, cancelImmediately);

    [DebuggerHidden]
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static LuminTask WaitWhile(Func<bool> predicate, PlayerLoopTiming timing = PlayerLoopTiming.Default,
        CancellationToken cancellationToken = default(CancellationToken), bool cancelImmediately = false)
        => QueuePredicate(RentSlot(), predicate, WhileStep, timing, cancellationToken, cancelImmediately);

    [DebuggerHidden]
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static LuminTask WaitWhile<T>(T state, Func<T, bool> predicate,
        PlayerLoopTiming timing = PlayerLoopTiming.Default,
        CancellationToken cancellationToken = default(CancellationToken), bool cancelImmediately = false)
        => QueuePredicate(LuminTaskResultBridge.RentState(in state), predicate, WhileStep<T>, timing, cancellationToken, cancelImmediately);

    private static bool UntilStep(in LuminTaskState state) => PollCondition(in state, false);
    private static bool WhileStep(in LuminTaskState state) => PollCondition(in state, true);

    private static bool PollCondition(in LuminTaskState state, bool waitWhile)
    {
        var predicate = (Func<bool>)state.State!;

        if (state.CancellationToken.IsCancellationRequested)
        {
            LuminTaskSource.TrySetCanceled(state.Handle, state.CancellationToken);
            return false;
        }

        try
        {
            if (predicate() == waitWhile)
                return true;
        }
        catch (Exception ex)
        {
            LuminTaskSource.TrySetException(state.Handle, ex);
            return false;
        }

        LuminTaskSource.TrySetResult(state.Handle);
        return false;
    }

    // Keep managed predicate arguments in the pending result column across frames.
    private static bool UntilStep<TState>(in LuminTaskState state) => PollCondition<TState>(in state, false);
    private static bool WhileStep<TState>(in LuminTaskState state) => PollCondition<TState>(in state, true);

    private static bool PollCondition<TState>(in LuminTaskState state, bool waitWhile)
    {
        var predicate = (Func<TState, bool>)state.State!;

        if (state.CancellationToken.IsCancellationRequested)
        {
            LuminTaskSource.TrySetCanceled(state.Handle, state.CancellationToken);
            return false;
        }

        if (!LuminTaskResultBridge.TryReadState(state.Handle, out TState current)) return false;

        try
        {
            if (predicate(current) == waitWhile)
                return true;
        }
        catch (Exception ex)
        {
            LuminTaskSource.TrySetException(state.Handle, ex);
            return false;
        }

        LuminTaskSource.TrySetResult(state.Handle);
        return false;
    }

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

        PlayerLoopHelper.Schedule(timing, new LuminTaskState(handle, cancellationToken), CancellationStep);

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
        { OnShutdown = static state => ((IPooledResult)state).ReturnToPool() }, ValueChangedStep<T, U>);

        return new LuminTask<U>(handle);
    }

    private static bool CancellationStep(in LuminTaskState state)
    {
        if (state.CancellationToken.IsCancellationRequested)
        {
            LuminTaskSource.TrySetResult(state.Handle);
            return false;
        }

        return true;
    }

    private static bool ValueChangedStep<TTarget, TValue>(in LuminTaskState state)
    {
        var helper = (StateTuple<(TTarget Target, Func<TTarget, TValue> Monitor,
            IEqualityComparer<TValue> Comparer, TValue Original)>)state.State!;
        if (state.CancellationToken.IsCancellationRequested)
        {
            helper.Dispose();
            LuminTaskSource.TrySetCanceled(state.Handle, state.CancellationToken);
            return false;
        }

        TValue next;
        try
        {
            ref var options = ref helper.Item;
            next = options.Monitor(options.Target);
            if (options.Comparer.Equals(options.Original, next)) return true;
        }
        catch (Exception ex)
        {
            helper.Dispose();
            LuminTaskSource.TrySetException(state.Handle, ex);
            return false;
        }
        helper.Dispose();
        LuminTaskResultBridge.TrySetResult(state.Handle, in next);
        return false;
    }
}
