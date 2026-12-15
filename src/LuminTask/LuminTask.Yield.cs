namespace LuminThread;

using System.Runtime.CompilerServices;
using System.Threading;

public partial struct LuminTask
{
    // Yield is a real task, not a bare continuation registration. Renting a slot makes each yield
    // slightly more expensive, but it deletes YieldAwaitable/.Awaiter - two types, and one more
    // awaiter dimension for every state machine that yields.
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static LuminTask Yield()
    {
        return Yield(PlayerLoopTiming.Default);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static LuminTask Yield(PlayerLoopTiming timing)
    {
        return QueueYield(timing, default);
    }

    private static LuminTask QueueYield(PlayerLoopTiming timing, CancellationToken token)
    {
        var handle = RentSlot();
        PlayerLoopHelper.Schedule(timing, new LuminTaskState(handle, token), YieldStep);
        return new LuminTask(handle);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static LuminTask Yield(CancellationToken cancellationToken, bool cancelImmediately = false)
    {
        return Yield(PlayerLoopTiming.Default, cancellationToken, cancelImmediately);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static LuminTask Yield(PlayerLoopTiming timing, CancellationToken cancellationToken, bool cancelImmediately = false)
    {
        if (cancellationToken.IsCancellationRequested) return FromCanceled(cancellationToken);
        if (!cancelImmediately || !cancellationToken.CanBeCanceled) return QueueYield(timing, cancellationToken);

        var handle = RentSlot();
        AttachCancellation(handle, cancellationToken);

        PlayerLoopHelper.Schedule(timing, new LuminTaskState(handle, cancellationToken), YieldStep);

        return new LuminTask(handle);
    }

    private static bool YieldStep(in LuminTaskState state)
    {
        if (state.CancellationToken.IsCancellationRequested)
        {
            LuminTaskSource.TrySetCanceled(state.Handle, state.CancellationToken);
            return false;
        }

        LuminTaskSource.TrySetResult(state.Handle);
        return false;
    }
}
