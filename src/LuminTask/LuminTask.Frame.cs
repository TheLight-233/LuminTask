using System;
using System.Runtime.CompilerServices;
using System.Threading;
using LuminThread.Interface;
using LuminThread.TaskSource;
using LuminThread.Utility;

namespace LuminThread;

public partial struct LuminTask
{
    /// <summary>Yields to the selected player-loop timing for the requested number of frames.</summary>
    public static LuminTask DelayFrame(int frameCount, PlayerLoopTiming timing = PlayerLoopTiming.Default, CancellationToken cancellationToken = default)
    {
        if (frameCount < 0) throw new ArgumentOutOfRangeException(nameof(frameCount));
        if (cancellationToken.IsCancellationRequested) return FromCanceled(cancellationToken);
        if (frameCount == 0) return CompletedTask();

        if (frameCount == 1) return QueueYield(timing, cancellationToken);
        var handle = RentTimerSlot(frameCount, 0);

        PlayerLoopHelper.Schedule(timing, new LuminTaskState(handle, cancellationToken), DelayFrameStep);

        return new LuminTask(handle);
    }

    private static bool DelayFrameStep(in LuminTaskState state)
    {
        if (state.CancellationToken.IsCancellationRequested)
        {
            LuminTaskSource.TrySetCanceled(state.Handle, state.CancellationToken);
            return false;
        }

        var page = SlotStore.Find(state.Handle, out int i);
        if (page == null) return false;
        var slot = page.GetSlot(i);
        if (!LuminTaskSource.EnterAwaitedDelay(ref slot, state.Handle, out long control)) return false;
        if (--slot.Data.First > 0)
        {
            Volatile.Write(ref slot.Control, control);
            return true;
        }
        LuminTaskSource.Publish(ref slot, state.Handle, control, LuminTaskStatus.Succeeded);
        return false;
    }
}
