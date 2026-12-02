using System;
using System.Diagnostics;
using System.Threading;
using LuminThread;
using static LuminTaskBenchmarks.BusinessWorkload;

namespace LuminTaskBenchmarks
{
    // Width and business inputs match Order/32. Only the leaf performs business work.
    public sealed class OrderDepth : IDisposable
    {
        private const int Width = 32;
        private readonly ulong[] _inventory = new ulong[Width], _payment = new ulong[Width];
        private readonly LuminTask<int>[] _jobs = new LuminTask<int>[Width];
        private readonly AutoResetEvent _start = new AutoResetEvent(false), _done = new AutoResetEvent(false);
        private readonly Thread _worker;
        private bool _stop;
        private long _again, _unwind, _workerBytes;

        public OrderDepth()
        {
            _worker = new Thread(Worker) { IsBackground = true };
            _worker.Start();
        }

        private static async LuminTask<int> Leaf(LuminTask<int> first, LuminTask<int> second)
        {
            int subtotal = Prepare(await first);
            return subtotal + Confirm(await second);
        }

        private static async LuminTask<int> Relay(int depth, LuminTask<int> first, LuminTask<int> second)
            => await (depth == 2 ? Leaf(first, second) : Relay(depth - 1, first, second));

        public string Measure(int depth, bool crossThread, int batches)
        {
            long bind = 0, again = 0, unwind = 0, total = 0, allocated = 0;
            int gc = GC.CollectionCount(0);
#if ENABLE_IL2CPP
            // Unity IL2CPP has no per-thread allocation counter. The caller disables GC
            // for the window so used-heap growth can be reported separately.
            long heap = GC.GetTotalMemory(false);
#else
            long bytes = GC.GetAllocatedBytesForCurrentThread();
#endif
            for (int batch = 0; batch < batches; batch++)
            {
                long begin = Stopwatch.GetTimestamp();
                for (int i = 0; i < Width; i++)
                {
                    LuminTaskSource.Rent<int>(out _inventory[i]);
                    LuminTaskSource.Rent<int>(out _payment[i]);
                }
                long start = Stopwatch.GetTimestamp();
                for (int i = 0; i < Width; i++)
                {
                    var first = LuminTaskSource.ToTask<int>(_inventory[i]);
                    var second = LuminTaskSource.ToTask<int>(_payment[i]);
                    _jobs[i] = depth == 0 ? LuminBusiness.Order(first, second) :
                        depth == 1 ? Leaf(first, second) : Relay(depth, first, second);
                }
                bind += Stopwatch.GetTimestamp() - start;
                if (crossThread)
                {
                    _start.Set();
                    _done.WaitOne();
                    allocated += _workerBytes;
                }
                else Publish();
                again += _again;
                unwind += _unwind;
                int checksum = 0;
                for (int i = 0; i < Width; i++) checksum += _jobs[i].GetResult();
                total += Stopwatch.GetTimestamp() - begin;
                if (checksum != Width * (Prepare(OrderInventory) + Confirm(OrderPayment)))
                    throw new InvalidOperationException("Wrong order result.");
            }
#if ENABLE_IL2CPP
            allocated = GC.GetTotalMemory(false) - heap;
#else
            allocated += GC.GetAllocatedBytesForCurrentThread() - bytes;
#endif
            double n = batches * (double)Width;
            double ns = 1e9 / Stopwatch.Frequency / n;
            var s = LuminTaskSource.GetStorageStatistics();
            if (s.ActiveSlots != 0) throw new InvalidOperationException("Undrained order.");
            int collections = GC.CollectionCount(0) - gc;
            long owned = s.IdleIndexBytes + s.IdleObjectBytes + s.SlotArrayBytes + s.DirectoryArrayBytes + s.SchedulerArrayBytes;
            return FormattableString.Invariant($"{depth},{crossThread},{bind * ns:F2},{again * ns:F2},{unwind * ns:F2},{total * ns:F2},{allocated / n:F3},{collections},{owned}");
        }

        private void Publish()
        {
            long start = Stopwatch.GetTimestamp();
            for (int i = 0; i < Width; i++) LuminTaskSource.SetResult(_inventory[i], OrderInventory);
            long split = Stopwatch.GetTimestamp();
            for (int i = 0; i < Width; i++) LuminTaskSource.SetResult(_payment[i], OrderPayment);
            _unwind = Stopwatch.GetTimestamp() - split;
            _again = split - start;
        }

        private void Worker()
        {
            while (true)
            {
                _start.WaitOne();
                if (_stop) return;
#if !ENABLE_IL2CPP
                long bytes = GC.GetAllocatedBytesForCurrentThread();
#endif
                Publish();
#if !ENABLE_IL2CPP
                _workerBytes = GC.GetAllocatedBytesForCurrentThread() - bytes;
#endif
                _done.Set();
            }
        }

        public void Dispose()
        {
            _stop = true;
            _start.Set();
            _worker.Join();
            _start.Dispose();
            _done.Dispose();
        }
    }
}
