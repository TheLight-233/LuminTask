using LuminThread;

namespace LuminTaskUnitTest;

internal static class AdapterContexts
{
    private sealed class QueueContext : SynchronizationContext
    {
        internal readonly Queue<(SendOrPostCallback Callback, object? State)> Posts = new();
        public override void Post(SendOrPostCallback d, object? state) => Posts.Enqueue((d, state));
    }

    internal static void Flags()
    {
        var ambient = new AsyncLocal<string?>();
        var saved = SynchronizationContext.Current;
        try
        {
            foreach (bool typed in new[] { false, true })
            foreach (bool schedule in new[] { false, true })
            foreach (bool flow in new[] { false, true })
            foreach (bool late in new[] { false, true })
            {
                var queue = new QueueContext();
                string? observed = null;
                Action callback = () => observed = ambient.Value;
                ulong handle;
                // An earlier LuminTask context policy must not override the ValueTask flags.
                ValueTask<int> value = default;
                ValueTask empty = default;
                if (typed) value = LuminTaskSource.Create<int>(out handle).ConfigureAwait(true).AsValueTask();
                else empty = LuminTaskSource.Create(out handle).ConfigureAwait(true).AsValueTask();
                void Publish()
                {
                    if (typed) LuminTaskSource.SetResult(handle, 17);
                    else LuminTaskSource.SetResult(handle);
                }
                if (late) Publish();
                ambient.Value = "registration";
                SynchronizationContext.SetSynchronizationContext(queue);
                if (typed)
                {
                    var awaiter = value.ConfigureAwait(schedule).GetAwaiter();
                    if (flow) awaiter.OnCompleted(callback); else awaiter.UnsafeOnCompleted(callback);
                }
                else
                {
                    var awaiter = empty.ConfigureAwait(schedule).GetAwaiter();
                    if (flow) awaiter.OnCompleted(callback); else awaiter.UnsafeOnCompleted(callback);
                }
                SynchronizationContext.SetSynchronizationContext(null);
                ambient.Value = "publisher";
                if (!late) Publish();
                Assert.Equal(schedule ? 1 : 0, queue.Posts.Count);
                if (schedule)
                {
                    Assert.True(observed == null);
                    ambient.Value = "dispatcher";
                    var item = queue.Posts.Dequeue();
                    item.Callback(item.State);
                    Assert.Equal("dispatcher", ambient.Value);
                }
                Assert.Equal(flow ? "registration" : schedule ? "dispatcher" : late ? "registration" : "publisher", observed);
                if (typed) Assert.Equal(17, value.Result);
                else empty.GetAwaiter().GetResult();
            }
        }
        finally { SynchronizationContext.SetSynchronizationContext(saved); }
    }

    internal static void Scheduler()
    {
        var pair = new ConcurrentExclusiveSchedulerPair();
        var local = new AsyncLocal<string?>();
        var finished = new TaskCompletionSource<(TaskScheduler, string?)>();
        var task = LuminTaskSource.Create(out ulong handle).AsValueTask();
        Task.Factory.StartNew(() =>
        {
            local.Value = "registration";
            var previous = SynchronizationContext.Current;
            try
            {
                SynchronizationContext.SetSynchronizationContext(new SynchronizationContext());
                using (ExecutionContext.SuppressFlow())
                    task.GetAwaiter().OnCompleted(() => finished.SetResult((TaskScheduler.Current, local.Value)));
            }
            finally { SynchronizationContext.SetSynchronizationContext(previous); }
        }, CancellationToken.None, TaskCreationOptions.None, pair.ExclusiveScheduler).GetAwaiter().GetResult();
        LuminTaskSource.SetResult(handle);
        var (scheduler, seen) = finished.Task.WaitAsync(TimeSpan.FromSeconds(5)).GetAwaiter().GetResult();
        Assert.True(ReferenceEquals(pair.ExclusiveScheduler, scheduler));
        Assert.True(seen != "registration");
        task.GetAwaiter().GetResult();

        var late = LuminTaskSource.Create<int>(out var completed).AsValueTask();
        LuminTaskSource.SetResult(completed, 23);
        var delivered = new TaskCompletionSource<(TaskScheduler, string?)>();
        Task.Factory.StartNew(() =>
        {
            local.Value = "late registration";
            late.GetAwaiter().UnsafeOnCompleted(() => delivered.SetResult((TaskScheduler.Current, local.Value)));
        }, CancellationToken.None, TaskCreationOptions.None, pair.ExclusiveScheduler).GetAwaiter().GetResult();
        (scheduler, seen) = delivered.Task.WaitAsync(TimeSpan.FromSeconds(5)).GetAwaiter().GetResult();
        Assert.True(ReferenceEquals(pair.ExclusiveScheduler, scheduler));
        Assert.True(seen != "late registration");
        Assert.Equal(23, late.Result);
        pair.Complete();
    }
}
