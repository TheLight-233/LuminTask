using System.Diagnostics;
using System.Threading;
using System.Runtime.CompilerServices;
using LuminThread.Interface;

namespace LuminThread.TaskSource.Promise;

// Start and duration share the slot's 16-byte managed inline field.
internal static class DelayPromise
{
    internal static readonly MoveNext MoveNextAction = MoveNext;
#if NET8_0_OR_GREATER
    // A distinct delegate lets the timer pump recognize waits that need no intervening ticks.
    internal static readonly MoveNext DeadlineAction = PollDeadline;
    private static bool PollDeadline(in LuminTaskState state) => Poll(in state, out _);
#endif

    private static bool MoveNext(in LuminTaskState state)
    {
        if (state.CancellationToken.IsCancellationRequested)
        {
            LuminTaskSource.TrySetCanceled(state.Handle, state.CancellationToken);
            return false;
        }

#if NET8_0_OR_GREATER
        return Poll(in state, out _);
    }

    internal static bool Poll(in LuminTaskState state, out long deadline)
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
    internal static long MillisecondsToStopwatchTicks(int milliseconds)
        => milliseconds == System.Threading.Timeout.Infinite
            ? long.MaxValue
            : (long)(milliseconds * ((double)Stopwatch.Frequency / 1000D));
}
