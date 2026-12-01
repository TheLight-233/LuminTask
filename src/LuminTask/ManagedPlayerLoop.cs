using System;
using System.Threading;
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
    private int _accepted;
    private StorageGate _gate;

    public ManagedPlayerLoop(bool timerDriven = false) => _timerDriven = timerDriven;

    /// <summary>Lets a host reclaim slot pages that stayed unused between maintenance calls.</summary>
    protected static void ReclaimIdleSlotPages() => SlotStore.ReclaimIdlePages();

    private class Buffers
    {
        internal Ring<(LuminTaskState State, MoveNext Step)> Incoming;
        internal Ring<Action> Continuations;
        internal (LuminTaskState State, MoveNext Step)[]? Active;
        internal int ActiveCount;
        // One past the index owned by the pump. Zero when the pass is idle.
        internal int ActiveCursor;

        internal void ResizeActive(int size)
        {
            if (size == 0) { Active = null; return; }
            var items = new (LuminTaskState, MoveNext)[size];
            if (ActiveCount != 0) Array.Copy(Active!, items, ActiveCount);
            Active = items;
        }
    }

    private sealed class TimerBuffers : Buffers
    {
        internal Timer? Timer;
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

    private struct Ring<T>
    {
        private T[]? _items;
        private int _head;
        internal int Count;
        internal long Bytes => (long)(_items?.Length ?? 0) * Unsafe.SizeOf<T>();

        internal void Trim()
        {
            int count = Count;
            if (count == 0) { this = default; return; }
            int size = CapacityFor(count);
            if (_items != null && size < _items.Length) Resize(size);
        }

        private void Resize(int size)
        {
            var items = new T[size];
            if (Count != 0)
            {
                int first = Math.Min(Count, _items!.Length - _head);
                Array.Copy(_items, _head, items, 0, first);
                Array.Copy(_items, 0, items, first, Count - first);
            }
            _head = 0;
            _items = items;
        }

        internal void Put(T item)
        {
            int count = Count;
            var items = _items;
            if (count >= (items?.Length ?? 0))
            {
                Resize(CapacityFor(count + 1));
                items = _items;
            }
            items![(_head + count) & (items.Length - 1)] = item;
            Count = count + 1;
        }

        internal T Take()
        {
            var items = _items!;
            int index = _head;
            ref var head = ref items[index];
            T item = head;
            head = default!;
            _head = (index + 1) & (items.Length - 1);
            Count--;
            return item;
        }

        internal void TransferTo(T[] target, int offset, int count)
        {
            var items = _items!;
            int first = Math.Min(count, items.Length - _head);
            Array.Copy(items, _head, target, offset, first);
            Array.Clear(items, _head, first);
            int wrapped = count - first;
            if (wrapped != 0)
            {
                Array.Copy(items, 0, target, offset + first, wrapped);
                Array.Clear(items, 0, wrapped);
            }
            _head = (_head + count) & (items.Length - 1);
            Count -= count;
        }
    }

    public void AddAction(LuminTaskState state, MoveNext moveNext)
    {
        if (moveNext == null) throw new ArgumentNullException(nameof(moveNext));
        _gate.Enter();
        try
        {
            var buffers = Start();
            if (_accepted >= (buffers.Active?.Length ?? 0))
                buffers.ResizeActive(CapacityFor(_accepted + 1));
            // An idle manual pump can admit work straight into its next pass. While
            // stepping, new work must still follow all survivors of the current pass.
            if (!_timerDriven && !_running && buffers.Incoming.Count == 0)
                buffers.Active![buffers.ActiveCount++] = (state, moveNext);
            else
                buffers.Incoming.Put((state, moveNext));
            _accepted++;
        }
        finally { _gate.Exit(); }
    }

    public void AddContinuation(Action action)
    {
        if (action == null) throw new ArgumentNullException(nameof(action));
        _gate.Enter();
        try
        {
            var buffers = Start();
            buffers.Continuations.Put(action);
        }
        finally { _gate.Exit(); }
    }

    private Buffers Start()
    {
        if (_closed) throw new ObjectDisposedException(nameof(ManagedPlayerLoop));
        var buffers = _buffers ??= _timerDriven ? new TimerBuffers() : new Buffers();
        if (_timerDriven && !_running && _accepted == 0 && buffers.Continuations.Count == 0)
        {
            var driver = (TimerBuffers)buffers;
            driver.Timer ??= new Timer(static s => ((ManagedPlayerLoop)s!).RunCore(), this, Timeout.Infinite, Timeout.Infinite);
            driver.Timer.Change(0, 1);
        }
        return buffers;
    }

    public void RunCore()
    {
        var buffers = Volatile.Read(ref _buffers);
        if (buffers == null) return;
        bool started = false;
        try
        {
            int continuationCount, count = 0;
            (LuminTaskState State, MoveNext Step)[]? active = null;
            _gate.Enter();
            try
            {
                if (_running || _closed || !ReferenceEquals(buffers, _buffers)) return;
                if (_accepted == 0 && buffers.Continuations.Count == 0)
                {
                    if (_timerDriven) ((TimerBuffers)buffers).Timer?.Change(Timeout.Infinite, Timeout.Infinite);
                    return;
                }
                _running = started = true;
                continuationCount = _timerDriven ? 0 : buffers.Continuations.Count;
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
            if (count != 0) RunActive(buffers, active!, count);
            if (_timerDriven)
            {
                _gate.Enter();
                try
                {
                    continuationCount = _closed ? 0 : Math.Min(1000, buffers.Continuations.Count);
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
                    if (_timerDriven && !_closed && _accepted == 0 && buffers.Continuations.Count == 0)
                        ((TimerBuffers)buffers).Timer?.Change(Timeout.Infinite, Timeout.Infinite);
                }
                finally { _gate.Exit(); }
            }
        }
    }

    // Called under the gate. Capturing the pass together with the empty continuation
    // check avoids reopening the gate before claiming the first work item.
    private (LuminTaskState State, MoveNext Step)[]? BeginActive(Buffers buffers, out int count)
    {
        int incoming = buffers.Incoming.Count;
        if (_timerDriven && incoming > 1000) incoming = 1000;
        var active = buffers.Active;
        if (incoming >= 8)
        {
            buffers.Incoming.TransferTo(active!, buffers.ActiveCount, incoming);
            buffers.ActiveCount += incoming;
        }
        else
        {
            for (int i = 0; i < incoming; i++) active![buffers.ActiveCount++] = buffers.Incoming.Take();
        }
        count = buffers.ActiveCount;
        if (count != 0) buffers.ActiveCursor = 1;
        return active;
    }

    private void RunActive(Buffers buffers, (LuminTaskState State, MoveNext Step)[] active, int count)
    {
        int index = 0, survivors = 0;
        int prefixEnd = count - 1;
        ref var work = ref active[0];

    Step:
        // Dispose leaves the borrowed entry available until this callback returns.
        bool keep = false;
        try { keep = work.Step(in work.State); }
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
                    _accepted--;
                }

                if (++index == count)
                {
                    buffers.ActiveCount = survivors;
                    buffers.ActiveCursor = 0;
                    return;
                }

                buffers.ActiveCursor = index + 1;
                work = ref active[index];
                goto Step;
            }

            canceled = work.State;
            active[index] = default;
            _accepted--;
        }
        finally { _gate.Exit(); }
        if (keep) Cancel(canceled);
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
                action = buffers.Continuations.Take();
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
                return _buffers == null ? 0 : _buffers.Incoming.Bytes + _buffers.Continuations.Bytes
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
            if (!_running && _accepted == 0 && _buffers.Continuations.Count == 0)
            {
                if (_buffers is TimerBuffers driver) driver.Timer?.Dispose();
                _buffers = null;
                return;
            }
            _buffers.Incoming.Trim();
            int needed = Math.Max(_accepted, _buffers.ActiveCount);
            int size = needed == 0 ? 0 : CapacityFor(needed);
            if (size < (_buffers.Active?.Length ?? 0)) _buffers.ResizeActive(size);
            _buffers.Continuations.Trim();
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
            _accepted = cursor > 0 ? 1 : 0;
        }
        finally { _gate.Exit(); }
        if (buffers == null) return;

        // Dispose owns the queues after close, apart from the current entry which
        // the pump may still be reading. Drain everything else in logical order.
        while (buffers.Incoming.Count != 0) Cancel(buffers.Incoming.Take().State);
        if (buffers.Active is { } active)
        {
            DrainActive(active, cursor, buffers.ActiveCount);
            if (cursor != 0) DrainActive(active, 0, cursor - 1);
        }
        while (buffers.Continuations.Count != 0) Invoke(buffers.Continuations.Take());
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
