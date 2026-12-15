using System;
using System.Threading;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using LuminThread.Interface;
using LuminThread.Utility;

namespace LuminThread;

/// <summary>Single-consumer pump used by both the Unity timings and the .NET timer.</summary>
public class ManagedPlayerLoop : IPlayLoopStrategy
{
    // Only the delegate and configuration live on an unused Unity timing.
    private Buffers? _buffers;
    private readonly bool _timerDriven;
    private bool _running, _closed;
    private StorageGate _gate;

    public ManagedPlayerLoop(bool timerDriven = false) => _timerDriven = timerDriven;

    /// <summary>Lets a host reclaim slot pages that stayed unused between maintenance calls.</summary>
    protected static void ReclaimIdleSlotPages() => SlotStore.ReclaimIdlePages();

    private class Buffers
    {
        internal Action?[]? Continuations;
        internal int Head, ContinuationCount;

        internal void ResizeContinuations(int size)
        {
            var items = size == 0 ? null : new Action?[size];
            if (ContinuationCount != 0)
            {
                int first = Math.Min(ContinuationCount, Continuations!.Length - Head);
                Array.Copy(Continuations, Head, items!, 0, first);
                if (first < ContinuationCount)
                    Array.Copy(Continuations, 0, items!, first, ContinuationCount - first);
            }
            Head = 0;
            Continuations = items;
        }

        internal Action TakeContinuation()
        {
            var items = Continuations!;
            int index = Head;
            var action = items[index]!;
            items[index] = null;
            Head = (index + 1) & (items.Length - 1);
            ContinuationCount--;
            return action;
        }

        internal (LuminTaskState State, MoveNext Step)[]? Active;
        // The prefix belongs to the current pass. New admissions append after it.
        // Count includes the tail and any holes until the pass finishes.
        internal int ActiveCount, Count;
        // One past the index owned by the pump. Zero when the pass is idle.
        internal int ActiveCursor;

        internal void ResizeActive(int size)
        {
            if (size == 0) { Active = null; return; }
            var items = new (LuminTaskState, MoveNext)[size];
            if (Count != 0) Array.Copy(Active!, items, Count);
            Active = items;
        }
    }

    private sealed class TimerBuffers : Buffers
    {
        internal Timer? Timer;
#if NET8_0_OR_GREATER
        // A distinct delegate identifies waits that need no intervening ticks.
        internal static readonly MoveNext DeadlineAction = PollDeadline;
        private static bool PollDeadline(in LuminTaskState state) => LuminTask.PollDelay(in state, out _);

        // Zero means periodic ticks. MaxValue is an infinite one-shot wait.
        internal long WakeAt;

        internal void Park(long deadline)
        {
            long remaining = deadline - Stopwatch.GetTimestamp();
            int due = deadline == long.MaxValue ? Timeout.Infinite :
                (int)Math.Min(int.MaxValue, Math.Ceiling(Math.Max(0, remaining) * (1000.0 / Stopwatch.Frequency)));
            Timer!.Change(due, Timeout.Infinite);
            WakeAt = deadline;
        }

        // External completion can retire a handle during a long (or infinite) sleep.
        // Trim may discard those entries without waiting for the timer to wake.
        internal void TrimParked()
        {
            int count = 0;
            for (int i = 0; i < ActiveCount; i++)
            {
                ulong handle = Active![i].State.Handle;
                var page = SlotStore.Find(handle, out int offset);
                if (page == null) continue;
                long control = Volatile.Read(ref page.GetControl(offset));
                if (!LuminTaskSource.Matches(control, handle) || (control & LuminTaskSource.StatusMask) != 0) continue;
                if (count != i) Active[count] = Active[i];
                count++;
            }
            if (count != ActiveCount) Array.Clear(Active!, count, ActiveCount - count);
            Count = ActiveCount = count;
        }
#endif
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int CapacityFor(int count)
    {
        if (count <= 8) return 8;
        int size = count - 1;
        size |= size >> 1;
        size |= size >> 2;
        size |= size >> 4;
        size |= size >> 8;
        size |= size >> 16;
        return checked(size + 1);
    }

    public void AddAction(LuminTaskState state, MoveNext moveNext)
    {
        if (moveNext == null) throw new ArgumentNullException(nameof(moveNext));
        _gate.Enter();
        try
        {
            var buffers = Start();
            int index = buffers.Count;
            if (index >= (buffers.Active?.Length ?? 0))
                buffers.ResizeActive(CapacityFor(index + 1));
            buffers.Active![index] = (state, moveNext);
            buffers.Count = index + 1;
            if (!_timerDriven && !_running && index == buffers.ActiveCount)
                buffers.ActiveCount = index + 1;
        }
        finally { _gate.Exit(); }
    }

#if NET8_0_OR_GREATER
    internal void AddDeadline(LuminTaskState state, long deadline)
    {
        if (!_timerDriven) AddAction(state, LuminTask.DelayStep);
        else if (!TryParkDeadline(state, deadline)) AddAction(state, TimerBuffers.DeadlineAction);
    }

    private bool TryParkDeadline(LuminTaskState state, long deadline)
    {
        _gate.Enter();
        try
        {
            if (_closed) throw new ObjectDisposedException(nameof(ManagedPlayerLoop));
            var driver = (TimerBuffers)(_buffers ??= new TimerBuffers());
            if (_running || driver.Count != driver.ActiveCount || driver.ContinuationCount != 0 ||
                (driver.Count != 0 && driver.WakeAt == 0)) return false;

            if (driver.Count >= (driver.Active?.Length ?? 0))
            {
                // Repeated external completions of distant waits must not grow the queue.
                driver.TrimParked();
                if (driver.Count >= (driver.Active?.Length ?? 0)) driver.ResizeActive(CapacityFor(driver.Count + 1));
            }
            if (driver.Count == 0 || deadline < driver.WakeAt)
            {
                EnsureTimer(driver);
                driver.Park(deadline);
            }
            driver.Active![driver.ActiveCount++] = (state, TimerBuffers.DeadlineAction);
            driver.Count = driver.ActiveCount;
            return true;
        }
        finally { _gate.Exit(); }
    }
#endif

    public void AddContinuation(Action action)
    {
        if (action == null) throw new ArgumentNullException(nameof(action));
        _gate.Enter();
        try
        {
            var buffers = Start();
            int count = buffers.ContinuationCount;
            if (count >= (buffers.Continuations?.Length ?? 0))
                buffers.ResizeContinuations(CapacityFor(count + 1));
            var items = buffers.Continuations!;
            items[(buffers.Head + count) & (items.Length - 1)] = action;
            buffers.ContinuationCount = count + 1;
        }
        finally { _gate.Exit(); }
    }

    private Buffers Start()
    {
        if (_closed) throw new ObjectDisposedException(nameof(ManagedPlayerLoop));
        var buffers = _buffers ??= _timerDriven ? new TimerBuffers() : new Buffers();
        if (_timerDriven && !_running)
        {
            var driver = (TimerBuffers)buffers;
#if NET8_0_OR_GREATER
            if (driver.WakeAt != 0)
            {
                driver.Timer!.Change(0, 1);
                driver.WakeAt = 0;
                return buffers;
            }
#endif
            if (buffers.Count != 0 || buffers.ContinuationCount != 0) return buffers;
            EnsureTimer(driver).Change(0, 1);
        }
        return buffers;
    }

    private Timer EnsureTimer(TimerBuffers driver) =>
        driver.Timer ??= new Timer(Tick, this, Timeout.Infinite, Timeout.Infinite);

    private static void Tick(object? state) => ((ManagedPlayerLoop)state!).RunCore();

    public void RunCore()
    {
        var buffers = Volatile.Read(ref _buffers);
        if (buffers == null) return;
        bool started = false;
        long nextDeadline = long.MaxValue;
        try
        {
            int continuationCount, count = 0;
            (LuminTaskState State, MoveNext Step)[]? active = null;
            _gate.Enter();
            try
            {
                if (_running || _closed || !ReferenceEquals(buffers, _buffers)) return;
                if (buffers.Count == 0 && buffers.ContinuationCount == 0)
                {
                    if (_timerDriven) ((TimerBuffers)buffers).Timer?.Change(Timeout.Infinite, Timeout.Infinite);
                    return;
                }
                _running = started = true;
                continuationCount = _timerDriven ? 0 : buffers.ContinuationCount;
                if (continuationCount == 0) active = BeginActive(buffers, out count);
            }
            finally { _gate.Exit(); }
            if (continuationCount != 0)
            {
                RunContinuations(buffers, continuationCount);
                _gate.Enter();
                try
                {
                    if (_closed) return;
                    active = BeginActive(buffers, out count);
                }
                finally { _gate.Exit(); }
            }
            if (count != 0) nextDeadline = RunActive(buffers, active!, count);
            if (_timerDriven)
            {
                _gate.Enter();
                try
                {
                    continuationCount = _closed ? 0 : Math.Min(1000, buffers.ContinuationCount);
                }
                finally { _gate.Exit(); }
                RunContinuations(buffers, continuationCount);
            }
        }
        finally
        {
            if (started)
            {
                _gate.Enter();
                try
                {
                    _running = false;
                    if (_timerDriven && !_closed)
                    {
                        var driver = (TimerBuffers)buffers;
                        if (buffers.Count == 0 && buffers.ContinuationCount == 0)
                            driver.Timer?.Change(Timeout.Infinite, Timeout.Infinite);
#if NET8_0_OR_GREATER
                        else if (nextDeadline != 0 && buffers.Count == buffers.ActiveCount && buffers.ContinuationCount == 0)
                        {
                            driver.Park(nextDeadline);
                        }
                        else if (driver.WakeAt != 0)
                        {
                            driver.Timer!.Change(0, 1);
                            driver.WakeAt = 0;
                        }
#endif
                    }
                }
                finally { _gate.Exit(); }
            }
        }
    }

    // Called under the gate. Capturing the pass together with the empty continuation
    // check avoids reopening the gate before claiming the first work item.
    private (LuminTaskState State, MoveNext Step)[]? BeginActive(Buffers buffers, out int count)
    {
        count = buffers.Count;
        if (_timerDriven && count - buffers.ActiveCount > 1000)
            count = buffers.ActiveCount + 1000;
        buffers.ActiveCount = count;
        if (count != 0) buffers.ActiveCursor = 1;
        return buffers.Active;
    }

    private long RunActive(Buffers buffers, (LuminTaskState State, MoveNext Step)[] active, int count)
    {
        long nextDeadline = long.MaxValue;
        int index = 0, survivors = 0;
        int prefixEnd = count - 1;
        ref var work = ref active[0];

    Step:
        // Dispose leaves the borrowed entry available until this callback returns.
        bool keep = false;
        try
        {
#if NET8_0_OR_GREATER
            if (_timerDriven && ReferenceEquals(work.Step, TimerBuffers.DeadlineAction))
            {
                keep = LuminTask.PollDelay(in work.State, out long deadline);
                if (keep) nextDeadline = Math.Min(nextDeadline, deadline);
            }
            else
#endif
            {
                keep = work.Step(in work.State);
#if NET8_0_OR_GREATER
                if (keep) nextDeadline = 0;
#endif
            }
        }
        catch (Exception ex)
        {
            if (!LuminTaskSource.TrySetException(work.State.Handle, ex))
                LuminTaskScheduler.PublishUnobservedTaskException(ex);
        }

        if (keep && index < prefixEnd &&
            Interlocked.CompareExchange(ref buffers.ActiveCursor, index + 2, index + 1) == index + 1)
        {
            // The next index is inside this pass. Resize and trim only copy the leased array.
            survivors = ++index;
            work = ref Unsafe.Add(ref work, 1);
            goto Step;
        }
        // The rest of the pass uses the gate after its first completion or failed claim.
        prefixEnd = 0;

        LuminTaskState canceled;
        _gate.Enter();
        try
        {
            active = buffers.Active!;
            if (!_closed)
            {
                if (keep)
                {
                    if (survivors != index)
                    {
                        active[survivors] = work;
                        active[index] = default;
                    }
                    survivors++;
                }
                else
                {
                    active[index] = default;
                }

                if (++index == count)
                {
                    // The gate stabilizes the tail, including any work appended
                    // by callbacks. Array.Copy permits the two ranges to overlap.
                    int tail = buffers.Count - count;
                    if (tail != 0 && survivors != count)
                    {
                        if (tail == 1)
                        {
                            active[survivors] = active[count];
                            active[count] = default;
                        }
                        else
                        {
                            Array.Copy(active, count, active, survivors, tail);
                            int clear = Math.Max(count, survivors + tail);
                            Array.Clear(active, clear, buffers.Count - clear);
                        }
                    }
                    buffers.Count = survivors + tail;
                    buffers.ActiveCount = survivors;
                    buffers.ActiveCursor = 0;
                    return nextDeadline;
                }

                buffers.ActiveCursor = index + 1;
                work = ref active[index];
                goto Step;
            }

            canceled = work.State;
            active[index] = default;
        }
        finally { _gate.Exit(); }
        if (keep) Cancel(canceled);
        return nextDeadline;
    }

    private void RunContinuations(Buffers buffers, int count)
    {
        for (int i = 0; i < count; i++)
        {
            Action action;
            _gate.Enter();
            try
            {
                if (_closed) return;
                action = buffers.TakeContinuation();
            }
            finally { _gate.Exit(); }
            Invoke(action);
        }
    }

    private static void Invoke(Action action)
    {
        try { action(); }
        catch (Exception ex) { LuminTaskScheduler.PublishUnobservedTaskException(ex); }
    }

    internal long BufferBytes
    {
        get
        {
            _gate.Enter();
            try
            {
                return _buffers == null ? 0 : (long)(_buffers.Continuations?.Length ?? 0) * IntPtr.Size
                    + (long)(_buffers.Active?.Length ?? 0) * Unsafe.SizeOf<(LuminTaskState, MoveNext)>();
            }
            finally { _gate.Exit(); }
        }
    }

    internal void TrimBuffers()
    {
        _gate.Enter();
        try
        {
            if (_buffers == null) return;
#if NET8_0_OR_GREATER
            if (!_running && _buffers is TimerBuffers { WakeAt: not 0 } parked && parked.Count == parked.ActiveCount)
            {
                parked.TrimParked();
            }
#endif
            if (!_running && _buffers.Count == 0 && _buffers.ContinuationCount == 0)
            {
                if (_buffers is TimerBuffers driver) driver.Timer?.Dispose();
                _buffers = null;
                return;
            }
            int needed = _buffers.Count;
            int size = needed == 0 ? 0 : CapacityFor(needed);
            if (size < (_buffers.Active?.Length ?? 0)) _buffers.ResizeActive(size);
            int queued = _buffers.ContinuationCount;
            int capacity = queued == 0 ? 0 : CapacityFor(queued);
            if (capacity < (_buffers.Continuations?.Length ?? 0)) _buffers.ResizeContinuations(capacity);
        }
        finally { _gate.Exit(); }
    }

    private static void Cancel(LuminTaskState state)
    {
        try
        {
            try { state.OnShutdown?.Invoke(state.State!); }
            finally { LuminTaskSource.TrySetCanceled(state.Handle, state.CancellationToken); }
        }
        catch (Exception ex) { LuminTaskScheduler.PublishUnobservedTaskException(ex); }
    }

    public void Dispose()
    {
        Buffers? buffers;
        int cursor;
        _gate.Enter();
        try
        {
            if (_closed) return;
            buffers = _buffers;
            cursor = buffers == null ? 0 : Math.Max(0, Interlocked.Exchange(ref buffers.ActiveCursor, -1));
            _closed = true;
            if (buffers is TimerBuffers driver) driver.Timer?.Dispose();
            _buffers = null;
        }
        finally { _gate.Exit(); }
        if (buffers == null) return;

        // Dispose owns the queues after close, apart from the current entry which
        // the pump may still be reading. Drain everything else in logical order.
        if (buffers.Active is { } active)
        {
            DrainActive(active, buffers.ActiveCount, buffers.Count);
            DrainActive(active, cursor, buffers.ActiveCount);
            if (cursor != 0) DrainActive(active, 0, cursor - 1);
        }
        while (buffers.ContinuationCount != 0) Invoke(buffers.TakeContinuation());
    }

    private static void DrainActive((LuminTaskState State, MoveNext Step)[] active, int start, int end)
    {
        for (int i = start; i < end; i++)
        {
            if (active[i].Step == null) continue;
            LuminTaskState state = active[i].State;
            active[i] = default;
            Cancel(state);
        }
    }
}
