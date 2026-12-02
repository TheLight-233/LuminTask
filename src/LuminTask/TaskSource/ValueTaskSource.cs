using System;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using System.Threading.Tasks.Sources;

namespace LuminThread.TaskSource;

// Thin IValueTaskSource wrapper: it holds nothing but a 64-bit handle and forwards every operation
// to the global LuminTaskSource. The token is part of the ValueTask protocol shape; the
// handle's own generation already carries the validation duty, so it is ignored here.
//
// The generic operator LuminTask<T> -> ValueTask<T> was removed on purpose: IL2CPP materialises
// every method of every closed generic type, so that implicit operator alone instantiated
// ValueTaskSource<T> once per LuminTask<T> (152 closures in the bench build) and dragged
// IValueTaskSource<T> along with it. The ToValueTask capability stays reachable through the
// explicit AsValueTask<T>() extension, which only pays the cost where it is actually called.
//
// LuminTaskStatus matches ValueTaskSourceStatus value for value
// (Pending / Succeeded / Faulted / Canceled = 0 / 1 / 2 / 3), so the projection is a plain cast.
public sealed class ValueTaskSource : IValueTaskSource
{
    private readonly LuminTaskHandle _handle;

    public ValueTaskSource(LuminTaskHandle handle)
    {
        _handle = handle;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public ValueTaskSourceStatus GetStatus(short token)
        => (ValueTaskSourceStatus)(int)LuminTaskSource.GetStatus(_handle);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void GetResult(short token) => LuminTaskSource.ConsumeVoid(_handle);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void OnCompleted(Action<object?> continuation, object? state, short token, ValueTaskSourceOnCompletedFlags flags)
        => ValueTaskContinuation.Register(_handle, continuation, state, flags);
}

public sealed class ValueTaskSource<T> : IValueTaskSource<T>
{
    private readonly LuminTaskHandle _handle;

    public ValueTaskSource(LuminTaskHandle handle)
    {
        _handle = handle;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public ValueTaskSourceStatus GetStatus(short token)
        => (ValueTaskSourceStatus)(int)LuminTaskSource.GetStatus(_handle);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public T GetResult(short token) => LuminTaskResultBridge.Get<T>(_handle);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void OnCompleted(Action<object?> continuation, object? state, short token, ValueTaskSourceOnCompletedFlags flags)
        => ValueTaskContinuation.Register(_handle, continuation, state, flags);
}

// Shared by all result types. Only registration with an actual context needs a carrier.
internal sealed class ValueTaskContinuation
{
    private readonly Action<object?> _callback;
    private readonly object? _state, _scheduler;
    private readonly ExecutionContext? _execution;

    private ValueTaskContinuation(Action<object?> callback, object? state, object? scheduler, ExecutionContext? execution)
        => (_callback, _state, _scheduler, _execution) = (callback, state, scheduler, execution);

    internal static void Register(ulong handle, Action<object?> callback, object? state, ValueTaskSourceOnCompletedFlags flags)
    {
        if (callback == null) throw new ArgumentNullException(nameof(callback));
        if (flags != ValueTaskSourceOnCompletedFlags.None)
        {
            object? scheduler = null;
            if ((flags & ValueTaskSourceOnCompletedFlags.UseSchedulingContext) != 0)
            {
                var sync = SynchronizationContext.Current;
                if (sync != null && sync.GetType() != typeof(SynchronizationContext)) scheduler = sync;
                else if (TaskScheduler.Current != TaskScheduler.Default) scheduler = TaskScheduler.Current;
            }
            var execution = (flags & ValueTaskSourceOnCompletedFlags.FlowExecutionContext) != 0
                ? ExecutionContext.Capture() : null;
            if (scheduler != null || execution != null)
            {
                state = new ValueTaskContinuation(callback, state, scheduler, execution);
                callback = static s => ((ValueTaskContinuation)s!).Dispatch();
            }
        }
        LuminTaskSource.RegisterValueTask(handle, callback, state);
    }

    private void Dispatch()
    {
        if (_scheduler == null) { Run(); return; }
        // Post and StartNew can themselves flow the caller's context, including on
        // late registration. Apply only the context captured for this continuation.
        if (ExecutionContext.IsFlowSuppressed()) Post();
        else
        {
            using (ExecutionContext.SuppressFlow()) Post();
        }
    }

    private void Post()
    {
        if (_scheduler is SynchronizationContext sync)
            sync.Post(static s => ((ValueTaskContinuation)s!).Run(), this);
        else
            Task.Factory.StartNew(static s => ((ValueTaskContinuation)s!).Run(), this, CancellationToken.None,
                TaskCreationOptions.DenyChildAttach, (TaskScheduler)_scheduler!);
    }

    private void Run()
    {
        if (_execution == null) LuminTaskSource.Invoke(_callback, _state);
        else ExecutionContext.Run(_execution, static s =>
        {
            var pending = (ValueTaskContinuation)s!;
            LuminTaskSource.Invoke(pending._callback, pending._state);
        }, this);
    }
}
