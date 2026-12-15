using System.Runtime.CompilerServices;
using System.Reflection;
using System.Runtime.Loader;
using LuminThread;
using LuminThread.AsyncEx;
using LuminThread.Interface;
using LuminThread.Utility;

namespace LuminTaskUnitTest;

internal static class RuntimeV2Tests
{
    internal static async Task RunAll(TestRunner runner)
    {
        await runner.Run("inline registration retains the executing runner", InlineRegistration);
        await runner.Run("overlapping callbacks retain the outer registration frame", OverlappingCallbacks);
        await runner.Run("a callback delivered after failed registration cannot resume a recycled machine", FailedRegistration);
        await runner.Run("two consumers and two producers each have exactly one winner", ConcurrentOwnership);
        await runner.Run("late registration cannot alter a reused slot", LateRegistrationAndReuse);
        await runner.Run("slot snapshots show leased generations and their consumer status", SlotSnapshots);
        await runner.Run("trim and cache pressure preserve reference-containing values", ManagedResults);
        await runner.Run("the shared cache budgets its index and preserves typed chains", CacheIndex);
        await runner.Run("mixed awaits charge each idle runner for its own callback", MixedRunnerCharges);
        await runner.Run("the shared cache makes room for reused objects under pressure", CacheUnderPressure);
        await runner.Run("trimming idle runners releases a collectible assembly context", CollectibleRunners);
        await runner.Run("scheduler trimming releases empty rings and preserves in-flight work", TrimScheduler);
        await runner.Run("continuations wrap, grow and trim in FIFO order across passes", ContinuationOrder);
        await runner.Run("player loop defers reentrant work and keeps surviving waits first", FrameOrdering);
        await runner.Run("reentrant admissions share the frame array without creating a second queue", FrameTail);
        await runner.Run("player loop preserves active order across reentrant trim and growth", FrameTrimAndGrowth);
        await runner.Run("reentrant player loop disposal drains queued work before the current item", FrameDispose);
        await runner.Run("frame and predicate waits observe the selected tick and token", GameplayWaits);
        await runner.Run("omitted timings resolve through DefaultTiming", DefaultTimingResolution);
        await runner.Run("realtime delay polling preserves registration and slot generations", RealtimeDelayControl);
        await runner.Run("parked .NET delays wake for earlier work and drain on replacement", DeadlineWake);
        await runner.Run("concurrent player loop shutdown preserves the running callback state", ConcurrentFrameDispose);
        await runner.Run("surviving frame work preserves cursor ownership across resize and shutdown", ConcurrentSurvivorFrameDispose);
        await runner.Run("a late WhenAny loser and idle runner release the winner", WinnerCanBeCollected);
        await runner.Run("scheduler rejection releases its unpublished source", RejectedAdmission);
        await runner.Run("shutdown drains an accepted continuation's input", Shutdown);
        await runner.Run("ConfigureAwait captures and restores the execution context", CaptureContext);
        await runner.Run("WhenEach delivers queued, waiting and faulted results", WhenEachDelivery);
        await runner.Run("WhenEach disposal drains children and wakes pending MoveNext", EarlyDispose);
        await runner.Run("suppressed cancellation and forgotten results release the right outcome", CancellationConsumption);
        await runner.Run("WhenEach snapshots inline inputs and isolates reused sessions", EnumerationOwnership);
        await runner.Run("a reentrant WhenEach consumer can close and start another enumeration", ReentrantEnumeration);
        await runner.Run("forwarding preserves cells, references, faults and cancellation tokens", ForwardedOutcomes);
        await runner.Run("disposed lazy copies release values and honor admitted waiters", LazyLifetime);
        await runner.Run("wide WhenAny retains the winning position", WideAny);
#if !DEBUG
        await runner.Run("canceling warm tasks without observing exceptions allocates zero", CancellationAllocation);
        await runner.Run("cross-thread suspension reuses its runner", CrossThreadAllocation);
#endif
    }

    private sealed class Node<T> : ILuminCacheNode
    {
        public ILuminCacheNode? CacheNext { get; set; }
    }

    private static async LuminTask<int> CollectibleEcho(LuminTask<int> input) => await input;

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static WeakReference RunCollectibleOrder(bool suspend, bool takeRunner = false)
    {
        var context = new AssemblyLoadContext(null, isCollectible: true);
        var assembly = context.LoadFromAssemblyPath(typeof(RuntimeV2Tests).Assembly.Location);
        var method = assembly.GetType(typeof(RuntimeV2Tests).FullName!)!
            .GetMethod(nameof(CollectibleEcho), BindingFlags.Static | BindingFlags.NonPublic)!;
        ulong handle = 0;
        var input = suspend ? LuminTaskSource.Create<int>(out handle) : LuminTask.FromResult(17);
        var echo = method.CreateDelegate<Func<LuminTask<int>, LuminTask<int>>>();
        var output = echo(input);
        if (suspend) Assert.True(LuminTaskSource.SetResult(handle, 17));
        Assert.Equal(17, output.GetResult());
        if (takeRunner)
        {
            var machine = method.GetCustomAttribute<AsyncStateMachineAttribute>()!.StateMachineType;
            var box = typeof(LuminTask).Assembly.GetType("LuminThread.CompilerServices.StateMachineBox`1", true)!;
            Assert.True(LuminTaskIdleCache.Take(box.MakeGenericType(machine)) != null);
        }
        var weak = new WeakReference(context, trackResurrection: true);
        context.Unload();
        return weak;
    }

    private static void CollectibleRunners()
    {
        LuminTaskSource.Trim();
        var synchronous = RunCollectibleOrder(false);
        var suspended = RunCollectibleOrder(true);
        var second = RunCollectibleOrder(true);
        var drained = RunCollectibleOrder(true, takeRunner: true);
        CollectUntilUnloaded(synchronous);
        Assert.False(synchronous.IsAlive);
        CollectUntilUnloaded(drained);
        Assert.False(drained.IsAlive);
        Assert.True(suspended.IsAlive);
        Assert.True(second.IsAlive);
        LuminTaskSource.Trim();
        CollectUntilUnloaded(suspended);
        CollectUntilUnloaded(second);
        Assert.False(suspended.IsAlive);
        Assert.False(second.IsAlive);
    }

    private static void CollectUntilUnloaded(WeakReference context)
    {
        for (int i = 0; i < 10 && context.IsAlive; i++)
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();
        }
    }

    private static void TrimScheduler()
    {
        using var pump = new ManagedPlayerLoop();
        PlayerLoopHelper.SetStrategy(PlayerLoopTiming.PreUpdate, pump);
        LuminTaskSource.Trim();
        long baseline = LuminTaskSource.GetStorageStatistics().SchedulerArrayBytes;
        int ticks = 0;
        pump.AddAction(default, (in LuminTaskState _) =>
        {
            LuminTaskSource.Trim();
            return ++ticks == 1;
        });
        pump.RunCore();
        pump.RunCore();
        Assert.Equal(2, ticks);
        pump.AddContinuation(() => ticks++);
        pump.RunCore();
        LuminTaskSource.Trim();
        Assert.Equal(baseline, LuminTaskSource.GetStorageStatistics().SchedulerArrayBytes);
        pump.AddContinuation(() => ticks++);
        pump.RunCore();
        Assert.Equal(4, ticks);
    }

    private static void ContinuationOrder()
    {
        using var pump = new ManagedPlayerLoop();
        PlayerLoopHelper.SetStrategy(PlayerLoopTiming.PreUpdate, pump);
        var seen = new List<int>();
        void Add(int id) => pump.AddContinuation(() =>
        {
            seen.Add(id);
            if (id == 2)
            {
                for (int i = 8; i < 32; i++) Add(i);
                LuminTaskSource.Trim();
            }
            if (id == 31) { Add(32); Add(33); }
        });
        for (int i = 0; i < 8; i++) Add(i);
        pump.RunCore();
        Assert.True(seen.SequenceEqual(Enumerable.Range(0, 8)));
        pump.RunCore();
        LuminTaskSource.Trim();
        Assert.True(seen.SequenceEqual(Enumerable.Range(0, 32)));
        pump.Dispose();
        Assert.True(seen.SequenceEqual(Enumerable.Range(0, 34)));
    }

    private static void FrameOrdering()
    {
        using var pump = new ManagedPlayerLoop();
        var seen = new List<int>();
        int polls = 0;
        pump.AddAction(default, (in LuminTaskState _) =>
        {
            seen.Add(++polls);
            if (polls != 1) return false;
            pump.AddAction(default, (in LuminTaskState _) => { seen.Add(3); return false; });
            pump.RunCore();
            return true;
        });
        pump.RunCore();
        Assert.Equal("1", string.Join(",", seen));
        pump.AddAction(default, (in LuminTaskState _) => { seen.Add(4); return false; });
        pump.RunCore();
        Assert.Equal("1,2,3,4", string.Join(",", seen));
    }

    private static void FrameTail()
    {
        using var pump = new ManagedPlayerLoop();
        PlayerLoopHelper.SetStrategy(PlayerLoopTiming.PreUpdate, pump);
        var seen = new List<int>();
        bool Visit(in LuminTaskState state)
        {
            seen.Add((int)state.State!);
            return false;
        }

        int tick = 0;
        pump.AddAction(default, (in LuminTaskState _) =>
        {
            if (++tick != 1) { seen.Add(1); return false; }
            for (int i = 2; i <= 7; i++) pump.AddAction(new LuminTaskState(default, default, i), Visit);
            return true;
        });
        pump.AddAction(default, static (in LuminTaskState _) => false);
        long bytes = LuminTaskSource.GetStorageStatistics().SchedulerArrayBytes;
        pump.RunCore();
        Assert.Equal(0, seen.Count);
        Assert.Equal(bytes, LuminTaskSource.GetStorageStatistics().SchedulerArrayBytes);
        pump.AddAction(new LuminTaskState(default, default, 8), Visit);
        pump.RunCore();
        pump.RunCore();
        Assert.True(seen.SequenceEqual(Enumerable.Range(1, 8)));
    }

    private static void FrameTrimAndGrowth()
    {
        using var pump = new ManagedPlayerLoop();
        PlayerLoopHelper.SetStrategy(PlayerLoopTiming.PreUpdate, pump);
        var seen = new List<int>();
        bool Record(in LuminTaskState state)
        {
            seen.Add((int)state.State!);
            return false;
        }

        for (int i = 0; i < 12; i++) pump.AddAction(new LuminTaskState(default, default, i), Record);
        int firstPolls = 0, secondPolls = 0;
        pump.AddAction(default, (in LuminTaskState _) =>
        {
            seen.Add(12);
            if (++firstPolls != 1) return false;
            LuminTaskSource.Trim();
            for (int i = 14; i < 40; i++) pump.AddAction(new LuminTaskState(default, default, i), Record);
            return true;
        });
        pump.AddAction(default, (in LuminTaskState _) => { seen.Add(13); return ++secondPolls == 1; });

        pump.RunCore();
        Assert.True(seen.SequenceEqual(Enumerable.Range(0, 14)));
        seen.Clear();
        pump.RunCore();
        Assert.True(seen.SequenceEqual(Enumerable.Range(12, 28)));
    }

    private static void FrameDispose()
    {
        using var pump = new ManagedPlayerLoop();
        var stopped = new List<int>();
        LuminTaskState Work(int id) => new(default, default, id, value => stopped.Add((int)value));
        bool ranDiscardedWork = false;
        bool Discarded(in LuminTaskState _)
        {
            ranDiscardedWork = true;
            return false;
        }

        pump.AddAction(Work(1), static (in LuminTaskState _) => true);
        pump.AddAction(Work(2), (in LuminTaskState work) =>
        {
            pump.AddAction(Work(4), Discarded);
            pump.AddContinuation(() => stopped.Add(5));
            pump.Dispose();
            stopped.Add((int)work.State! + 4);
            return true;
        });
        pump.AddAction(Work(3), Discarded);
        pump.RunCore();
        pump.RunCore();
        Assert.False(ranDiscardedWork);
        Assert.Equal("4,3,1,5,6,2", string.Join(",", stopped));
        try { pump.AddAction(default, Discarded); Assert.Fail("closed pump accepted work"); }
        catch (ObjectDisposedException) { }
    }

    private static async LuminTask ConcurrentFrameDispose()
    {
        using var pump = new ManagedPlayerLoop();
        using var entered = new ManualResetEventSlim();
        using var resume = new ManualResetEventSlim();
        var state = new object();
        object? observed = null;
        int canceled = 0;
        bool steppedQueued = false;
        pump.AddAction(new LuminTaskState(default, default, state, _ => Interlocked.Increment(ref canceled)),
            (in LuminTaskState work) =>
            {
                entered.Set();
                resume.Wait();
                observed = work.State;
                return true;
            });
        pump.AddAction(new LuminTaskState(default, default, state, _ => Interlocked.Increment(ref canceled)),
            (in LuminTaskState _) => { steppedQueued = true; return false; });
        var running = Task.Run(pump.RunCore);
        try
        {
            Assert.True(entered.Wait(TimeSpan.FromSeconds(5)));
            pump.Dispose();
            Assert.Equal(1, Volatile.Read(ref canceled));
        }
        finally
        {
            resume.Set();
            await running;
        }
        Assert.True(ReferenceEquals(state, observed));
        Assert.False(steppedQueued);
        Assert.Equal(2, canceled);
    }

    private static async LuminTask ConcurrentSurvivorFrameDispose()
    {
        using var pump = new ManagedPlayerLoop();
        using var entered = new ManualResetEventSlim();
        using var resume = new ManualResetEventSlim();
        var stopped = new List<int>();
        bool prime = true, steppedUnowned = false;
        int observed = 0;
        LuminTaskState Work(int id) => new(default, default, id, value => stopped.Add((int)value));

        bool Wait(in LuminTaskState _)
        {
            steppedUnowned |= !prime;
            return true;
        }

        pump.AddAction(Work(1), (in LuminTaskState _) =>
        {
            if (!prime) pump.AddAction(Work(9), Wait);
            return true;
        });
        pump.AddAction(Work(2), (in LuminTaskState work) =>
        {
            if (prime) return true;
            entered.Set();
            resume.Wait();
            observed = (int)work.State!;
            return true;
        });
        for (int id = 3; id <= 8; id++) pump.AddAction(Work(id), Wait);
        pump.RunCore();
        prime = false;

        var running = Task.Run(pump.RunCore);
        try
        {
            Assert.True(entered.Wait(TimeSpan.FromSeconds(5)));
            pump.Dispose();
            Assert.Equal("9,3,4,5,6,7,8,1", string.Join(",", stopped));
        }
        finally
        {
            resume.Set();
            await running;
        }

        Assert.Equal(2, observed);
        Assert.False(steppedUnowned);
        Assert.Equal("9,3,4,5,6,7,8,1,2", string.Join(",", stopped));
    }

    private static void GameplayWaits()
    {
        using var pump = new ManagedPlayerLoop();
        const PlayerLoopTiming timing = PlayerLoopTiming.LastPreUpdate;
        PlayerLoopHelper.SetStrategy(timing, pump);
        var frame = LuminTask.DelayFrame(3, timing);
        var yield = LuminTask.Yield(timing);
        var one = LuminTask.DelayFrame(1, timing);
        var ready = new StrongBox<bool>();
        var until = LuminTask.WaitUntil(ready, static value => value.Value, timing);
        var still = LuminTask.WaitWhile(ready, static value => !value.Value, timing);
        using var cancel = new CancellationTokenSource();
        var delay = LuminTask.Delay(Timeout.Infinite, timing, cancel.Token, cancelImmediately: true);
        pump.RunCore();
        yield.GetResult();
        one.GetResult();
        Assert.False(frame.IsCompleted || until.IsCompleted || still.IsCompleted || delay.IsCompleted);
        ready.Value = true;
        pump.RunCore();
        until.GetResult();
        still.GetResult();
        Assert.False(frame.IsCompleted);
        cancel.Cancel();
        Assert.True(delay.SuppressCancellationThrow().GetResult());
        LuminTask.WaitUntilCanceled(cancel.Token, timing).GetResult();
        pump.RunCore();
        frame.GetResult();
    }

    private static void DefaultTimingResolution()
    {
        const PlayerLoopTiming timing = PlayerLoopTiming.LastUpdate;
        using var pump = new ManagedPlayerLoop();
        PlayerLoopHelper.SetStrategy(timing, pump);
        var previous = PlayerLoopHelper.DefaultTiming;
        PlayerLoopHelper.DefaultTiming = timing;
        try
        {
            var yielded = LuminTask.Yield();
            var frame = LuminTask.DelayFrame(1);
            var ready = new StrongBox<bool>();
            var until = LuminTask.WaitUntil(ready, static value => value.Value);
            int posted = 0;
            LuminTask.Post(() => posted++);
            pump.RunCore();
            yielded.GetResult();
            frame.GetResult();
            Assert.Equal(1, posted);
            Assert.False(until.IsCompleted);
            ready.Value = true;
            pump.RunCore();
            until.GetResult();

            var continued = LuminTask.FromResult(1).ContinueWith(static value => value + 1);
            pump.RunCore();
            Assert.Equal(2, continued.GetResult());
        }
        finally
        {
            PlayerLoopHelper.DefaultTiming = previous;
        }
    }

    private static void DeadlineWake()
    {
        const PlayerLoopTiming timing = PlayerLoopTiming.DotNet;
        var pump = new ManagedPlayerLoop(timerDriven: true);
        PlayerLoopHelper.SetStrategy(timing, pump);
        try
        {
            var distant = LuminTask.Delay(int.MaxValue);
            var infinite = LuminTask.Delay(Timeout.Infinite);
            pump.RunCore();
            // Retiring distant handles before their deadlines must not accumulate scheduler entries.
            long parkedBytes = LuminTaskSource.GetStorageStatistics().SchedulerArrayBytes;
            for (int i = 0; i < 128; i++)
            {
                var retired = LuminTask.Delay(Timeout.Infinite);
                retired.SetResult();
                retired.GetResult();
            }
            Assert.Equal(parkedBytes, LuminTaskSource.GetStorageStatistics().SchedulerArrayBytes);
            var clock = System.Diagnostics.Stopwatch.StartNew();
            var earlier = LuminTask.Delay(32).AsValueTask().AsTask();
            earlier.WaitAsync(TimeSpan.FromSeconds(5)).GetAwaiter().GetResult();
            Assert.True(clock.ElapsedMilliseconds >= 32);
            using var fired = new ManualResetEventSlim();
            pump.AddContinuation(fired.Set);
            Assert.True(fired.Wait(5000));
            using var cancel = new CancellationTokenSource();
            var canceled = LuminTask.Delay(60000, cancellationToken: cancel.Token).AsValueTask().AsTask();
            cancel.Cancel();
            try { canceled.WaitAsync(TimeSpan.FromSeconds(5)).GetAwaiter().GetResult(); Assert.Fail("expected cancellation"); }
            catch (OperationCanceledException ex) { Assert.Equal(cancel.Token, ex.CancellationToken); }

            distant.SetResult();
            distant.GetResult();
            var reused = LuminTaskSource.Create(out var handle);
            LuminTaskSource.Trim();
            pump.Dispose();
            Assert.True(infinite.SuppressCancellationThrow().GetResult());
            Assert.False(reused.IsCompleted);
            LuminTaskSource.SetResult(handle);
            reused.GetResult();
        }
        finally { PlayerLoopHelper.SetStrategy(timing, new ManagedPlayerLoop(timerDriven: true)); }
    }

    private static void RealtimeDelayControl()
    {
        using var pump = new ManagedPlayerLoop();
        const PlayerLoopTiming timing = PlayerLoopTiming.LastPreUpdate;
        PlayerLoopHelper.SetStrategy(timing, pump);

        var stale = LuminTask.Delay(Timeout.Infinite, timing);
        stale.SetResult();
        stale.GetResult();
        var reused = LuminTaskSource.Create(out var handle).SuppressCancellationThrow();

        using var cancel = new CancellationTokenSource();
        var unregistered = LuminTask.Delay(Timeout.Infinite, timing, cancel.Token);
        var registered = LuminTask.Delay(Timeout.Infinite, timing, cancel.Token).SuppressCancellationThrow();
        pump.RunCore();
        Assert.False(reused.IsCompleted || unregistered.IsCompleted || registered.IsCompleted);

        cancel.Cancel();
        Assert.False(unregistered.IsCompleted || registered.IsCompleted);
        pump.RunCore();
        Assert.True(unregistered.SuppressCancellationThrow().GetResult());
        Assert.True(registered.GetResult());
        Assert.True(LuminTaskSource.SetResult(handle));
        Assert.False(reused.GetResult());
    }

    private static void CacheIndex()
    {
        int limit = LuminTaskIdleCache.MaxIdleObjectBytes;
        ILuminCacheNode[] nodes = [new Node<int>(), new Node<string>(), new Node<byte>(), new Node<double>(),
            new Node<short>(), new Node<object>(), new Node<long>(), new Node<char>(), new Node<float>()];
        try
        {
            LuminTaskSource.Trim();
            LuminTaskIdleCache.MaxIdleObjectBytes = 4096;
            for (int round = 0; round < nodes.Length; round++)
            {
                foreach (var node in nodes) LuminTaskIdleCache.Return(node, 48);
                var s = LuminTaskSource.GetStorageStatistics();
                Assert.Equal(nodes.Length * 48, s.IdleObjectBytes);
                Assert.True(s.IdleIndexBytes > 0);
                Assert.True(LuminTaskIdleCache.Take(new TypeDelegator(nodes[0].GetType())) == null);
                for (int i = 0; i < nodes.Length; i++)
                {
                    var expected = nodes[(i * 5 + round) % nodes.Length];
                    Assert.True(ReferenceEquals(expected, LuminTaskIdleCache.Take(expected.GetType())));
                    Assert.True(expected.CacheNext == null);
                }
            }
            LuminTaskIdleCache.MaxIdleObjectBytes = 96;
            foreach (var node in nodes) LuminTaskIdleCache.Return(node, 48);
            Assert.Equal(48, LuminTaskIdleCache.RetainedBytes);
            Assert.Equal(0, LuminTaskSource.GetStorageStatistics().IdleIndexBytes);
        }
        finally
        {
            LuminTaskSource.Trim();
            LuminTaskIdleCache.MaxIdleObjectBytes = limit;
        }
    }

    private static void CacheUnderPressure()
    {
        const int budget = 4096;
        const int charge = 64;
        int previousBudget = LuminTaskIdleCache.MaxIdleObjectBytes;
        var recent = new Node<Guid>[8];
        try
        {
            LuminTaskSource.Trim();
            LuminTaskIdleCache.MaxIdleObjectBytes = budget;
            Seed<byte>();
            Seed<short>();
            Seed<int>();
            Seed<long>();
            Seed<sbyte>();
            Seed<ushort>();
            Seed<uint>();
            Seed<ulong>();

            for (int round = 0; round < 32; round++)
            {
                for (int i = 0; i < recent.Length; i++)
                    recent[i] = (Node<Guid>?)LuminTaskIdleCache.Take(typeof(Node<Guid>)) ?? new Node<Guid>();
                foreach (var node in recent) LuminTaskIdleCache.Return(node, charge);
                Assert.True(LuminTaskIdleCache.RetainedBytes <= budget);
            }

            foreach (var expected in recent.Reverse())
            {
                Assert.True(ReferenceEquals(expected, LuminTaskIdleCache.Take(typeof(Node<Guid>))));
                Assert.True(expected.CacheNext == null);
            }
        }
        finally
        {
            LuminTaskSource.Trim();
            LuminTaskIdleCache.MaxIdleObjectBytes = previousBudget;
        }

        static void Seed<T>()
        {
            for (int i = 0; i < 8; i++) LuminTaskIdleCache.Return(new Node<T>(), charge);
        }
    }

    private static async LuminTask<string> MixedAwait(LuminTask<string> input, ImmediateAwaiter? external)
    {
        var text = await input;
        if (external != null) await external;
        return text;
    }

    private static void MixedRunnerCharges()
    {
        const int width = 12;
        var handles = new ulong[width];
        var jobs = new LuminTask<string>[width];
        var external = new ImmediateAwaiter();
        int budget = LuminTaskIdleCache.MaxIdleObjectBytes;
        int Batch(int externalCount)
        {
            for (int i = 0; i < width; i++)
                jobs[i] = MixedAwait(LuminTaskSource.Create<string>(out handles[i]), i < externalCount ? external : null);
            Assert.Equal(0, LuminTaskSource.GetStorageStatistics().IdleObjectBytes);
            for (int i = 0; i < width; i++)
            {
                LuminTaskSource.SetResult(handles[i], "delivered");
                Assert.Equal("delivered", jobs[i].GetResult());
            }
            return LuminTaskSource.GetStorageStatistics().IdleObjectBytes;
        }

        try
        {
            LuminTaskSource.Trim();
            int direct = Batch(0);
            LuminTaskSource.Trim();
            int delegated = Batch(width);
            Assert.True(delegated > direct);
            LuminTaskSource.Trim();
            Assert.Equal((direct + delegated) / 2, Batch(width / 2));
            Assert.Equal(delegated, Batch(width));

            // Return more runners than fit. Eviction and the next rent must both
            // subtract the evicted node's actual charge from a mixed bucket.
            LuminTaskIdleCache.MaxIdleObjectBytes = direct;
            for (int i = 0; i < 4; i++)
            {
                Batch(width / 2);
                Assert.True(LuminTaskIdleCache.RetainedBytes <= direct);
            }
        }
        finally
        {
            LuminTaskSource.Trim();
            LuminTaskIdleCache.MaxIdleObjectBytes = budget;
        }
    }

    private sealed class ImmediateAwaiter : ICriticalNotifyCompletion
    {
        internal object? Runner;
        internal Action? AfterResume;
        public ImmediateAwaiter GetAwaiter() => this;
        public bool IsCompleted => false;
        public void GetResult() { }
        public void OnCompleted(Action continuation) => UnsafeOnCompleted(continuation);
        public void UnsafeOnCompleted(Action continuation)
        {
            Runner = continuation.Target;
            continuation();
            AfterResume?.Invoke();
        }
    }

    private static async LuminTask<int> Immediate(ImmediateAwaiter awaiter)
    {
        await awaiter;
        return 71;
    }

    private static void InlineRegistration()
    {
        var first = new ImmediateAwaiter();
        first.AfterResume = () =>
        {
            var next = new ImmediateAwaiter();
            Assert.Equal(71, Immediate(next).GetResult());
            Assert.False(ReferenceEquals(first.Runner, next.Runner));
        };
        Assert.Equal(71, Immediate(first).GetResult());
    }

    // The registration frame stays live while a second callback completes on another
    // thread. A nested call to the same async method must get a different runner.
    private static async LuminTask<int> AwaitBoth(ImmediateAwaiter first, LuminTask<int> second)
    {
        await first;
        return await second;
    }

    private static void OverlappingCallbacks()
    {
        var first = new ImmediateAwaiter();
        LuminTaskSource.Rent<int>(out var handle);
        first.AfterResume = () =>
        {
            Task.Run(() => LuminTaskSource.SetResult(handle, 17)).GetAwaiter().GetResult();
            var nested = new ImmediateAwaiter();
            Assert.Equal(23, AwaitBoth(nested, LuminTask.FromResult(23)).GetResult());
            Assert.False(ReferenceEquals(first.Runner, nested.Runner));
        };
        Assert.Equal(17, AwaitBoth(first, LuminTaskSource.ToTask<int>(handle)).GetResult());
    }

    private sealed class ThrowingAwaiter : ICriticalNotifyCompletion
    {
        internal Action? Late;
        internal bool Continued;
        public ThrowingAwaiter GetAwaiter() => this;
        public bool IsCompleted => false;
        public void GetResult() { }
        public void OnCompleted(Action continuation) => UnsafeOnCompleted(continuation);
        public void UnsafeOnCompleted(Action continuation)
        {
            Late = continuation;
            throw new FormatException("registration");
        }
    }

    private static async LuminTask AfterFailure(ThrowingAwaiter source)
    {
        await source;
        source.Continued = true;
    }

    private static void FailedRegistration()
    {
        var first = new ThrowingAwaiter();
        try { AfterFailure(first).GetResult(); Assert.Fail("expected registration failure"); }
        catch (FormatException) { }
        var second = new ThrowingAwaiter();
        try { AfterFailure(second).GetResult(); Assert.Fail("expected registration failure"); }
        catch (FormatException) { }
        Assert.False(ReferenceEquals(first.Late!.Target, second.Late!.Target));
        first.Late();
        second.Late();
        Assert.False(first.Continued || second.Continued);
    }

    private static void ConcurrentOwnership()
    {
        for (int i = 0; i < 256; i++)
        {
            LuminTaskSource.Rent<int>(out var handle);
            int writers = 0, readers = 0;
            Parallel.For(0, 2, index =>
            {
                if (LuminTaskSource.SetResult(handle, index))
                    Interlocked.Increment(ref writers);
            });
            Parallel.For(0, 2, _ =>
            {
                try { LuminTaskSource.ToTask<int>(handle).GetResult(); }
                catch (InvalidOperationException) { return; }
                Interlocked.Increment(ref readers);
            });
            Assert.Equal(1, writers);
            Assert.Equal(1, readers);
        }
    }

    private static void ManagedResults()
    {
        var task = LuminTaskSource.Create<(object, long, long)>(out var handle);
        var marker = new object();
        LuminTaskSource.SetResult(handle, (marker, 1L, 2L));
        LuminTaskSource.Trim();
        GC.Collect(2, GCCollectionMode.Forced, blocking: true, compacting: true);
        Assert.True(ReferenceEquals(marker, task.GetResult().Item1));
        var userBox = StateTuple.Create(7);
        var asObject = LuminTaskSource.Create<object>(out handle);
        LuminTaskSource.SetResult<object>(handle, userBox);
        Assert.True(ReferenceEquals(userBox, asObject.GetResult()));
        Assert.Equal(7, userBox.Item);
        userBox.Dispose();
    }

    private static void SlotSnapshots()
    {
        LuminTaskSource.Trim();
        const int fillers = 33;
        var handles = new ulong[fillers];
        for (int i = 0; i < handles.Length; i++) LuminTaskSource.Rent(out handles[i]);

        var task = LuminTaskSource.Create<int>(out ulong observed);
        var canceledTask = LuminTaskSource.Create(out ulong canceled);
        var faultedTask = LuminTaskSource.Create(out ulong faulted);
        task.OnCompleted(static () => { });
        Assert.True(LuminTaskSource.SetCanceled(canceled));
        Assert.True(LuminTaskSource.SetException(faulted, new InvalidOperationException()));

        var snapshots = new LuminTaskSlotSnapshot[LuminTaskBag.GetLiveCount() + 1];
        Assert.Equal(0, LuminTaskSource.CopyActiveSlots(Span<LuminTaskSlotSnapshot>.Empty, out int active));
        Assert.Equal(1, LuminTaskSource.CopyActiveSlots(snapshots.AsSpan(0, 1), out int truncatedActive));
        Assert.Equal(active, truncatedActive);
        int count = LuminTaskSource.CopyActiveSlots(snapshots, out active);
        Assert.Equal(active, count);
        Assert.Equal(0UL, snapshots[count].Handle);
        for (int i = 1; i < count; i++) Assert.True(snapshots[i - 1].SlotId < snapshots[i].SlotId);
        var row = Array.Find(snapshots, slot => slot.Handle == observed);
        Assert.Equal(observed >> 16, row.Generation);
        Assert.Equal(LuminTaskStatus.Pending, row.Status);
        Assert.True(row.HasRegisteredConsumer);
        Assert.Equal(LuminTaskStatus.Canceled, Array.Find(snapshots, slot => slot.Handle == canceled).Status);
        row = Array.Find(snapshots, slot => slot.Handle == faulted);
        Assert.Equal(LuminTaskStatus.Faulted, row.Status);
        Assert.False(row.HasRegisteredConsumer);

        Assert.True(LuminTaskSource.SetResult(observed, 42));
        count = LuminTaskSource.CopyActiveSlots(snapshots, out _);
        row = Array.Find(snapshots, slot => slot.Handle == observed);
        Assert.Equal(LuminTaskStatus.Succeeded, row.Status);
        Assert.True(row.HasRegisteredConsumer);
        Assert.Equal(42, task.GetResult());
        canceledTask.Forget();
        faultedTask.Forget(static _ => { });
        foreach (ulong handle in handles)
        {
            Assert.True(LuminTaskSource.SetResult(handle));
            LuminTaskSource.ToTask(handle).GetResult();
        }

        LuminTaskSource.Trim();
        count = LuminTaskSource.CopyActiveSlots(snapshots, out _);
        foreach (var slot in snapshots.AsSpan(0, count)) Assert.True(slot.Handle != observed &&
            slot.Handle != canceled && slot.Handle != faulted && !handles.Contains(slot.Handle));
    }

    private static void LateRegistrationAndReuse()
    {
        for (int i = 0; i < 256; i++)
        {
            LuminTaskSource.Rent<int>(out ulong old);
            Assert.True(LuminTaskSource.SetResult(old, 17));
            int called = 0, accepted = 0;
            ulong fresh = 0;
            Parallel.Invoke(() =>
            {
                try
                {
                    LuminTaskSource.ToTask<int>(old).OnCompleted(() => Interlocked.Increment(ref called));
                    accepted = 1;
                }
                catch (InvalidOperationException) { }
            }, () =>
            {
                Assert.Equal(17, LuminTaskSource.ToTask<int>(old).GetResult());
                LuminTaskSource.Rent<int>(out fresh);
            });
            Assert.Equal(accepted, called);
            var task = LuminTaskSource.ToTask<int>(fresh);
            task.OnCompleted(() => called++);
            Assert.True(LuminTaskSource.SetResult(fresh, 23));
            Assert.Equal(accepted + 1, called);
            Assert.Equal(23, task.GetResult());
        }
    }

    private static async LuminTask<object> HoldUntil(LuminTask wait, object value)
    {
        await wait;
        return value;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static WeakReference ConsumeWinner(out ulong loser)
    {
        var value = new object();
        LuminTaskSource.Rent<object>(out loser);
        var joined = LuminTask.WhenAny<object>(new[] {
            HoldUntil(LuminTaskSource.Create(out var signal), value), LuminTaskSource.ToTask<object>(loser)
        });
        LuminTaskSource.SetResult(signal);
        Assert.True(ReferenceEquals(value, joined.GetResult().result));
        return new WeakReference(value);
    }

    private static void WinnerCanBeCollected()
    {
        var weak = ConsumeWinner(out var loser);
        try
        {
            GC.Collect(2, GCCollectionMode.Forced, blocking: true, compacting: true);
            Assert.False(weak.IsAlive);
        }
        finally { LuminTaskSource.SetResult<object>(loser, null!); }
    }

    private static void RejectedAdmission()
    {
        int before = LuminTaskBag.GetLiveCount();
        try { LuminTask.Delay(100, (PlayerLoopTiming)250).Forget(); Assert.Fail("invalid timing"); }
        catch (ArgumentOutOfRangeException) { }
        catch (IndexOutOfRangeException) { }
        Assert.Equal(before, LuminTaskBag.GetLiveCount());
    }

    private static void Shutdown()
    {
        var pump = new ManagedPlayerLoop();
        PlayerLoopHelper.SetStrategy(PlayerLoopTiming.EarlyUpdate, pump);
        var child = LuminTaskSource.Create<int>(out var handle);
        var next = child.ContinueWith(static n => n + 1, PlayerLoopTiming.EarlyUpdate);
        pump.Dispose();
        try { next.GetResult(); Assert.Fail("expected cancellation"); }
        catch (OperationCanceledException) { }
        LuminTaskSource.SetResult(handle, 2);
        Assert.False(LuminTaskSource.SetResult(handle, 3));
    }

    private static async LuminTask<int> CaptureValue(AsyncLocal<int> value, LuminTask signal)
    {
        await signal.ConfigureAwait(true);
        return value.Value;
    }

    private static void CaptureContext()
    {
        var value = new AsyncLocal<int> { Value = 27 };
        var task = CaptureValue(value, LuminTaskSource.Create(out var handle));
        value.Value = 81;
        LuminTaskSource.SetResult(handle);
        Assert.Equal(27, task.GetResult());
        Assert.Equal(81, value.Value);
    }

    private static async LuminTask WhenEachDelivery()
    {
        LuminTaskSource.Rent<string>(out var first);
        LuminTaskSource.Rent<string>(out var second);
        var iterator = LuminTask.WhenEach(new[] { LuminTaskSource.ToTask<string>(first),
            LuminTask.FromResult("inline"), LuminTaskSource.ToTask<string>(second) }).GetAsyncEnumerator();
        Assert.True(await iterator.MoveNextAsync());
        Assert.Equal("inline", iterator.Current.GetResult());
        var move = iterator.MoveNextAsync();
        var error = new FormatException("child");
        LuminTaskSource.SetException(second, error);
        Assert.True(await move);
        Assert.True(ReferenceEquals(error, iterator.Current.Exception));
        LuminTaskSource.SetResult(first, "last");
        Assert.True(await iterator.MoveNextAsync());
        Assert.Equal("last", iterator.Current.GetResult());
        Assert.False(await iterator.MoveNextAsync());
        await iterator.DisposeAsync();
    }

    private static async LuminTask EarlyDispose()
    {
        int before = LuminTaskBag.GetLiveCount();
        LuminTaskSource.Rent<string>(out var handle);
        var each = LuminTask.WhenEach(new[] { LuminTaskSource.ToTask<string>(handle) });
        var iterator = each.GetAsyncEnumerator();
        var move = iterator.MoveNextAsync();
        await iterator.DisposeAsync();
        Assert.False(await move);
        LuminTaskSource.SetResult(handle, "late");
        Assert.Equal(before, LuminTaskBag.GetLiveCount());
    }

    private static void CancellationConsumption()
    {
        int live = LuminTaskBag.GetLiveCount();
        using var source = new CancellationTokenSource();
        source.Cancel();
        foreach (var token in new[] { default, source.Token })
        {
            var pending = LuminTaskSource.Create(out var handle).SuppressCancellationThrow();
            LuminTaskSource.SetCanceled(handle, token);
            Assert.True(pending.GetResult());
            Assert.True(LuminTask.FromCanceled<string>(token).SuppressCancellationThrow().GetResult().IsCanceled);

            Exception? seen = null;
            var forgotten = LuminTaskSource.Create<(object, long, long)>(out handle);
            forgotten.Forget(error => seen = error);
            LuminTaskSource.SetCanceled(handle, token);
            Assert.Equal(token, ((OperationCanceledException)seen!).CancellationToken);
            seen = null;
            LuminTask.FromCanceled(token).Forget(error => seen = error);
            Assert.Equal(token, ((OperationCanceledException)seen!).CancellationToken);
        }
        var failure = new FormatException();
        var checkedResult = LuminTaskSource.Create<int>(out var failed).SuppressCancellationThrow();
        LuminTaskSource.SetException(failed, failure);
        try { checkedResult.GetResult(); Assert.Fail("expected the original fault"); }
        catch (FormatException ex) { Assert.True(ReferenceEquals(failure, ex)); }

        // A result implementing the pool interface belongs to the caller.
        var userBox = StateTuple.Create(37);
        var reference = LuminTaskSource.Create<object>(out var resultHandle);
        LuminTaskSource.SetResult(resultHandle, (object)userBox);
        reference.Forget();
        Assert.Equal(37, userBox.Item);
        userBox.Dispose();
        Assert.Equal(live, LuminTaskBag.GetLiveCount());
    }

    private static void EnumerationOwnership()
    {
        var one = LuminTask.FromResult("one");
        var batch = LuminTask.WhenEach(one, LuminTask.FromResult("two"), one, LuminTask.FromResult("four"));
        var reader = batch.GetAsyncEnumerator();
        Assert.True(reader.Current.Result == null);
        foreach (string value in new[] { "one", "two", "one", "four" })
        {
            Assert.True(reader.MoveNextAsync().GetResult());
            Assert.Equal(value, reader.Current.GetResult());
        }
        Assert.False(reader.MoveNextAsync().GetResult());
        Assert.Equal("four", reader.Current.GetResult());
        reader.DisposeAsync().GetResult();
        Assert.True(reader.Current.Result == null);
        Assert.False(reader.MoveNextAsync().GetResult());
        try { batch.GetAsyncEnumerator(); Assert.Fail("expected single consumption"); }
        catch (InvalidOperationException) { }

        using var stop = new CancellationTokenSource();
        reader = LuminTask.WhenEach(one, one).GetAsyncEnumerator(stop.Token);
        Assert.True(reader.MoveNextAsync().GetResult());
        stop.Cancel();
        try { reader.MoveNextAsync().GetResult(); Assert.Fail("expected canceled MoveNext"); }
        catch (OperationCanceledException e) { Assert.Equal(stop.Token, e.CancellationToken); }
        reader.DisposeAsync().GetResult();
        Assert.False(reader.MoveNextAsync().GetResult());

        var inline = new[] { LuminTask.FromResult("first"), LuminTask.FromResult("second") };
        var enumerable = LuminTask.WhenEach(inline);
        var first = enumerable.GetAsyncEnumerator();
        Array.Clear(inline);
        try { enumerable.GetAsyncEnumerator(); Assert.Fail("expected single consumption"); }
        catch (InvalidOperationException) { }
        Assert.True(first.MoveNextAsync().GetResult());
        Assert.Equal("first", first.Current.Result);
        Assert.True(first.MoveNextAsync().GetResult());
        Assert.Equal("second", first.Current.Result);
        first.DisposeAsync().GetResult();
        Assert.False(first.MoveNextAsync().GetResult());

        var old = LuminTask.WhenEach(LuminTaskSource.Create<string>(out var early)).GetAsyncEnumerator();
        var waiting = old.MoveNextAsync();
        old.DisposeAsync().GetResult();
        Assert.False(waiting.GetResult());
        var next = LuminTask.WhenEach(LuminTaskSource.Create<string>(out var current)).GetAsyncEnumerator();
        var pending = next.MoveNextAsync();
        LuminTaskSource.SetCanceled(early);
        Assert.False(pending.IsCompleted);
        LuminTaskSource.SetResult(current, "next");
        Assert.True(pending.GetResult());
        Assert.Equal("next", next.Current.Result);
        next.DisposeAsync().GetResult();

        var reused = LuminTask.WhenEach(LuminTaskSource.Create<string>(out var last)).GetAsyncEnumerator();
        old.DisposeAsync().GetResult();
        Assert.False(next.MoveNextAsync().GetResult());
        LuminTaskSource.SetResult(last, "last");
        Assert.True(reused.MoveNextAsync().GetResult());
        Assert.Equal("last", reused.Current.Result);
        reused.DisposeAsync().GetResult();
    }

    private static void ReentrantEnumeration()
    {
        var old = LuminTask.WhenEach(LuminTaskSource.Create<string>(out var handle)).GetAsyncEnumerator();
        var next = old;
        var move = old.MoveNextAsync();
        ulong second = 0;
        move.OnCompleted(() =>
        {
            Assert.True(move.GetResult());
            Assert.Equal("one", old.Current.Result);
            old.DisposeAsync().GetResult();
            next = LuminTask.WhenEach(LuminTaskSource.Create<string>(out second)).GetAsyncEnumerator();
        });
        LuminTaskSource.SetResult(handle, "one");
        Assert.False(old.MoveNextAsync().GetResult());
        var waiting = next.MoveNextAsync();
        LuminTaskSource.SetResult(second, "two");
        Assert.True(waiting.GetResult());
        Assert.Equal("two", next.Current.Result);
        next.DisposeAsync().GetResult();

        using var lifetime = new CancellationTokenSource();
        var cancelable = LuminTask.WhenEach(LuminTaskSource.Create<string>(out var late))
            .GetAsyncEnumerator(lifetime.Token);
        var canceledMove = cancelable.MoveNextAsync();
        lifetime.Cancel();
        try { canceledMove.GetResult(); Assert.Fail("expected canceled MoveNext"); }
        catch (OperationCanceledException ex) { Assert.Equal(lifetime.Token, ex.CancellationToken); }
        cancelable.DisposeAsync().GetResult();
        LuminTaskSource.SetCanceled(late, lifetime.Token);
    }

    private static async LuminTask ForwardedOutcomes()
    {
        using var lifetime = new CancellationTokenSource();
        var limit = TimeSpan.FromSeconds(10);
        var marker = new object();
        var large = LuminTaskSource.Create<(object, long, long)>(out var h).WaitAsync(lifetime.Token).Timeout(limit);
        LuminTaskSource.SetResult(h, (marker, 41L, 73L));
        Assert.Equal((marker, 41L, 73L), await large);

        var reference = LuminTaskSource.Create<object>(out h).Timeout(limit).WaitAsync(lifetime.Token);
        LuminTaskSource.SetResult(h, marker);
        Assert.True(ReferenceEquals(marker, await reference));

        var viewed = (LuminTask)LuminTaskSource.Create<(object, long, long)>(out h);
        var discard = viewed.Timeout(limit);
        LuminTaskSource.SetResult(h, (marker, 1L, 2L));
        await discard;

        var error = new FormatException("original");
        var fault = LuminTaskSource.Create<int>(out h).Timeout(limit).WaitAsync(lifetime.Token)
            .ContinueWith(static _ => throw new AssertException("faulted input ran a callback"), PlayerLoopTiming.DotNet);
        LuminTaskSource.SetException(h, error);
        try { await fault; Assert.Fail("expected the original fault"); }
        catch (FormatException ex) { Assert.True(ReferenceEquals(error, ex)); }

        using var canceled = new CancellationTokenSource();
        canceled.Cancel();
        var input = LuminTaskSource.Create<int>(out h).WaitAsync(lifetime.Token).Timeout(limit);
        LuminTaskSource.SetCanceled(h, canceled.Token);
        try { await input; Assert.Fail("expected cancellation"); }
        catch (OperationCanceledException ex) { Assert.Equal(canceled.Token, ex.CancellationToken); }

        var callback = LuminTask.FromResult(3).ContinueWith(static n => LuminTask.FromResult((new object(), 1L, (long)n)));
        Assert.Equal(3L, (await callback).Item3);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static WeakReference DisposedLazyValue(out AsyncLazy<object> copy)
    {
        var value = new object();
        var lazy = new AsyncLazy<object>(() => value, AsyncLazyFlags.ExecuteOnCallingThread);
        copy = lazy;
        Assert.True(ReferenceEquals(value, lazy.Task.GetResult()));
        lazy.Dispose();
        return new WeakReference(value);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static WeakReference DisposePendingFactory(out LuminTask<int> wait, out ulong handle)
    {
        var marker = new object();
        LuminTaskSource.Rent<int>(out handle);
        var input = handle;
        var lazy = new AsyncLazy<int>(() => { GC.KeepAlive(marker); return LuminTaskSource.ToTask<int>(input); }, AsyncLazyFlags.ExecuteOnCallingThread);
        wait = lazy.Task;
        lazy.Dispose();
        return new WeakReference(marker);
    }

    private static void LazyLifetime()
    {
        var weak = DisposedLazyValue(out var retainedCopy);
        GC.Collect(2, GCCollectionMode.Forced, blocking: true, compacting: true);
        Assert.False(weak.IsAlive);
        GC.KeepAlive(retainedCopy);

        var capture = DisposePendingFactory(out var pending, out var producer);
        GC.Collect(2, GCCollectionMode.Forced, blocking: true, compacting: true);
        bool retainedFactory = capture.IsAlive;
        LuminTaskSource.SetResult(producer, 13);
        Assert.Equal(13, pending.GetResult());
        Assert.False(retainedFactory, "pending resolver retained the disposed factory");

        ulong handle = 0;
        var lazy = new AsyncLazy<int>(() => LuminTaskSource.Create<int>(out handle), AsyncLazyFlags.ExecuteOnCallingThread);
        var first = lazy.Task;
        var second = lazy.Task;
        lazy.Dispose();
        try { lazy.Task.Forget(); Assert.Fail("expected disposed lazy"); }
        catch (ObjectDisposedException) { }
        LuminTaskSource.SetResult(handle, 7);
        Assert.Equal(7, first.GetResult());
        Assert.Equal(7, second.GetResult());
    }

    private static void WideAny()
    {
        var tasks = new LuminTask[96];
        var handles = new ulong[tasks.Length];
        for (int i = 0; i < tasks.Length; i++) tasks[i] = LuminTaskSource.Create(out handles[i]);
        var winner = LuminTask.WhenAny(tasks);
        LuminTaskSource.SetResult(handles[81]);
        Assert.Equal(81, winner.GetResult());
        for (int i = 0; i < tasks.Length; i++)
            if (i != 81) LuminTaskSource.SetCanceled(handles[i]);
    }

    private static void CancellationAllocation()
    {
        using var source = new CancellationTokenSource();
        source.Cancel();
        var token = source.Token;
        long mark = 0;
        for (int i = 0; i < 1152; i++)
        {
            if (i == 128) mark = GC.GetAllocatedBytesForCurrentThread();
            ConsumeCanceledPair(token);
        }
        Assert.Equal(0L, GC.GetAllocatedBytesForCurrentThread() - mark);
    }

    private static void ConsumeCanceledPair(CancellationToken token)
    {
        var checkedTask = LuminTaskSource.Create<int>(out var handle).SuppressCancellationThrow();
        LuminTaskSource.SetCanceled(handle, token);
        var result = checkedTask.GetResult();
        Assert.True(result.IsCanceled);
        LuminTask.FromCanceled(token).Forget();
    }

    private static async LuminTask<int> Echo(LuminTask<int> task) => await task;

    private static void CrossThreadAllocation()
    {
        const int warm = 128, count = 2048;
        using var start = new AutoResetEvent(false);
        using var finish = new AutoResetEvent(false);
        ulong handle = 0;
        long remoteBytes = 0;
        var worker = new Thread(() =>
        {
            long mark = 0;
            for (int i = 0; i < warm + count; i++)
            {
                if (i == warm) mark = GC.GetAllocatedBytesForCurrentThread();
                start.WaitOne();
                LuminTaskSource.SetResult(handle, i);
                finish.Set();
            }
            remoteBytes = GC.GetAllocatedBytesForCurrentThread() - mark;
        });
        worker.Start();
        long baseline = 0;
        for (int i = 0; i < warm + count; i++)
        {
            if (i == warm) baseline = GC.GetAllocatedBytesForCurrentThread();
            var result = Echo(LuminTaskSource.Create<int>(out handle));
            start.Set();
            finish.WaitOne();
            int received = result.GetAwaiter().GetResult();
            if (received != i) throw new InvalidOperationException();
        }
        long bytes = GC.GetAllocatedBytesForCurrentThread() - baseline;
        worker.Join();
        Assert.True(bytes <= 64 && remoteBytes <= 64, $"caller={bytes}, completer={remoteBytes}");
    }
}
