using System;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Threading;
using LuminThread.Interface;

namespace LuminThread;

public partial struct LuminTask
{
    // Short overloads let AOT linkers drop immediate cancellation and its registration state.
    public static LuminTask Delay(int millisecondsDelay) => Delay(millisecondsDelay, PlayerLoopTiming.Default);

    public static LuminTask Delay(int millisecondsDelay, PlayerLoopTiming loopTiming)
    {
        if (millisecondsDelay < System.Threading.Timeout.Infinite)
            throw new ArgumentOutOfRangeException(nameof(millisecondsDelay));
        if (millisecondsDelay == 0) return default;
        long start = Stopwatch.GetTimestamp();
        long duration = MillisecondsToStopwatchTicks(millisecondsDelay);
        var state = new LuminTaskState(RentTimerSlot(start, duration), default);
#if NET8_0_OR_GREATER
        loopTiming = PlayerLoopHelper.ResolveTiming(loopTiming);
        if (loopTiming == PlayerLoopTiming.DotNet && (millisecondsDelay >= 16 || millisecondsDelay == System.Threading.Timeout.Infinite))
            PlayerLoopHelper.ScheduleDeadline(state, duration == long.MaxValue ? long.MaxValue : start + duration);
        else
#endif
            PlayerLoopHelper.Schedule(loopTiming, state, DelayStep);
        return new LuminTask(state.Handle);
    }

    [DebuggerHidden]
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static LuminTask Delay(int millisecondsDelay, PlayerLoopTiming loopTiming = PlayerLoopTiming.Default, CancellationToken cancellationToken = default, bool cancelImmediately = false)
    {
        if (!cancellationToken.CanBeCanceled) return Delay(millisecondsDelay, loopTiming);
        if (millisecondsDelay < System.Threading.Timeout.Infinite)
            throw new ArgumentOutOfRangeException(nameof(millisecondsDelay));
        if (cancellationToken.IsCancellationRequested)
            return FromCanceled(cancellationToken);
        if (millisecondsDelay == 0)
            return CompletedTask();

        long start = Stopwatch.GetTimestamp();
        long duration = MillisecondsToStopwatchTicks(millisecondsDelay);
        var handle = RentTimerSlot(start, duration);

        if (cancelImmediately && cancellationToken.CanBeCanceled)
            AttachCancellation(handle, cancellationToken);

        PlayerLoopHelper.Schedule(loopTiming, new LuminTaskState(handle, cancellationToken), DelayStep);
        return new LuminTask(handle);
    }

    // These words are producer-owned until the task is scheduled. Its public result is void.
    private static ulong RentTimerSlot(long first, long second)
    {
        var handle = RentSlot();
        var page = SlotStore.Find(handle, out int index)!;
        page.GetSlot(index).Data = new Inline16 { First = first, Second = second };
        return handle;
    }

    public static LuminTask Delay(TimeSpan delay) => Delay(ToMilliseconds(delay));

    public static LuminTask Delay(TimeSpan delay, PlayerLoopTiming loopTiming) => Delay(ToMilliseconds(delay), loopTiming);

    [DebuggerHidden]
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static LuminTask Delay(TimeSpan delay, PlayerLoopTiming loopTiming = PlayerLoopTiming.Default, CancellationToken cancellationToken = default, bool cancelImmediately = false)
        => Delay(ToMilliseconds(delay), loopTiming, cancellationToken, cancelImmediately);

    private static int ToMilliseconds(TimeSpan delay)
    {
        if (delay == System.Threading.Timeout.InfiniteTimeSpan) return System.Threading.Timeout.Infinite;
        var totalMilliseconds = delay.TotalMilliseconds;
        if (totalMilliseconds < 0D || totalMilliseconds > int.MaxValue)
            throw new ArgumentOutOfRangeException(nameof(delay));
        return (int)totalMilliseconds;
    }

    // Start and duration share the inline fields of the slot.
    internal static bool DelayStep(in LuminTaskState state)
    {
        if (state.CancellationToken.IsCancellationRequested)
        {
            LuminTaskSource.TrySetCanceled(state.Handle, state.CancellationToken);
            return false;
        }

#if NET8_0_OR_GREATER
        return PollDelay(in state, out _);
    }

    internal static bool PollDelay(in LuminTaskState state, out long deadline)
    {
        deadline = long.MaxValue;
#endif
        var page = SlotStore.Find(state.Handle, out int index);
        if (page == null) return false;
        var slot = page.GetSlot(index);
        if (!LuminTaskSource.EnterAwaitedDelay(ref slot, state.Handle, out long control)) return false;
        if (Stopwatch.GetTimestamp() - slot.Data.First < slot.Data.Second)
        {
#if NET8_0_OR_GREATER
            if (slot.Data.Second != long.MaxValue) deadline = slot.Data.First + slot.Data.Second;
#endif
            Volatile.Write(ref slot.Control, control);
            return true;
        }
        LuminTaskSource.Publish(ref slot, state.Handle, control, LuminTaskStatus.Succeeded);
        return false;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static long MillisecondsToStopwatchTicks(int milliseconds)
        => milliseconds == System.Threading.Timeout.Infinite
            ? long.MaxValue
            : (long)(milliseconds * ((double)Stopwatch.Frequency / 1000D));
}
