using System;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Threading;
using LuminThread.TaskSource;
using LuminThread.TaskSource.Promise;
using LuminThread.Utility;

namespace LuminThread;

public partial struct LuminTask
{
    [DebuggerHidden]
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static LuminTask Delay(int millisecondsDelay, PlayerLoopTiming loopTiming = PlayerLoopTiming.Default, CancellationToken cancellationToken = default, bool cancelImmediately = false)
    {
        loopTiming = PlayerLoopHelper.ResolveTiming(loopTiming);
        if (millisecondsDelay < System.Threading.Timeout.Infinite)
            throw new ArgumentOutOfRangeException(nameof(millisecondsDelay));
        if (cancellationToken.IsCancellationRequested)
            return FromCanceled(cancellationToken);
        if (millisecondsDelay == 0)
            return CompletedTask();

        long start = Stopwatch.GetTimestamp();
        long duration = DelayPromise.MillisecondsToStopwatchTicks(millisecondsDelay);
        var handle = RentTimerSlot(start, duration);

        if (cancelImmediately && cancellationToken.CanBeCanceled)
            AttachCancellation(handle, cancellationToken);

        var state = new LuminTaskState(handle, cancellationToken);
#if NET8_0_OR_GREATER
        if (loopTiming == PlayerLoopTiming.DotNet && !cancellationToken.CanBeCanceled &&
            (millisecondsDelay >= 16 || millisecondsDelay == Timeout.Infinite))
            PlayerLoopHelper.ScheduleDeadline(state, duration == long.MaxValue ? long.MaxValue : start + duration);
        else
#endif
            PlayerLoopHelper.Schedule(loopTiming, state, DelayPromise.MoveNextAction);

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

    [DebuggerHidden]
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static LuminTask Delay(TimeSpan delay, PlayerLoopTiming loopTiming = PlayerLoopTiming.Default, CancellationToken cancellationToken = default, bool cancelImmediately = false)
    {
        if (delay == System.Threading.Timeout.InfiniteTimeSpan)
            return Delay(System.Threading.Timeout.Infinite, loopTiming, cancellationToken, cancelImmediately);
        var totalMilliseconds = delay.TotalMilliseconds;
        if (totalMilliseconds < 0D || totalMilliseconds > int.MaxValue)
            throw new ArgumentOutOfRangeException(nameof(delay));
        return Delay((int)totalMilliseconds, loopTiming, cancellationToken, cancelImmediately);
    }

}
