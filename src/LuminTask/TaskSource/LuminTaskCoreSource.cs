using System;
using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;
using System.Threading;
using LuminThread.CompilerServices;
using LuminThread.Interface;
using LuminThread.Utility;

namespace LuminThread;

public static partial class LuminTaskSource
{
    internal const long Active = 4;
    private const long Busy = 8;
    internal const long Registered = 16;
    private const long Capture = 32;
    // Before registration this bit requests context capture. Once registered it
    // marks a delegate continuation. A plain runner needs only Registered.
    private const long DelegateRegistration = Registered | Capture;
    internal const int KindShift = 6;
    internal const long KindMask = 31L << KindShift;
    // Bits 11..15 hold index + 1 for an inline observer. Zero is a normal await.
    private const int ObserverShift = 11;
    internal const int ObserverIndexCount = 31;
    private const long ObserverMask = (long)ObserverIndexCount << ObserverShift;
    internal const long Reference = 17L << KindShift;
    internal const long Cell = 18L << KindShift;
    internal const long StatusMask = 3;
    private const long IdentityMask = ~65535L;
    private const long PendingMask = IdentityMask | Active | StatusMask;
    // Only ConfigureAwait opts a slot into capture. Keep the capture implementation
    // reachable from that API so a player using only plain awaits can strip it.
    private static volatile Action<ulong, Action<object>?, object?>? _registerCaptured;

    public static void Trim()
    {
        SlotStore.Trim();
        LuminTaskIdleCache.Trim();
        PlayerLoopHelper.TrimBuffers();
    }

#if NET8_0_OR_GREATER
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
#endif
    internal static long ReadControl(ulong handle)
    {
        var page = SlotStore.Find(handle, out int offset);
        if (page == null) LuminTaskExceptionHelper.ThrowStaleHandle();
        long control = Volatile.Read(ref page.GetControl(offset));
        if (!Matches(control, handle)) LuminTaskExceptionHelper.ThrowStaleHandle();
        return control;
    }

#if NET8_0_OR_GREATER
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static bool Matches(long control, ulong handle) =>
        (control & (IdentityMask | Active)) == (((long)handle & IdentityMask) | Active);
#else
    internal static bool Matches(long control, ulong handle) =>
        (control & Active) != 0 && ((control ^ (long)handle) & IdentityMask) == 0;
#endif

    // Resolve the control column once. The acquired slot view retains its page.
    // Never hold the slot gate over a pool/allocator lock or a user callback.
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
#if NET8_0_OR_GREATER
    internal static Slot EnterPending(ulong handle, out long control)
#else
    internal static SlotStore.Page? EnterPending(ulong handle, out int offset, out long control)
#endif
    {
#if NET8_0_OR_GREATER
        var page = SlotStore.Find(handle, out int offset);
#if LUMINTASK_FUZZ_COVERAGE
        if (page == null) FuzzProbe.Hit(RuntimeEdge.MissingPage);
#endif
        if (page == null) { control = 0; return default; }
        ref long word = ref page.GetControl(offset);
        long pending = ((long)handle & IdentityMask) | Active;
        control = Volatile.Read(ref word);
#if LUMINTASK_FUZZ_COVERAGE
        if ((control & PendingMask) != pending)
            FuzzProbe.Hit(Matches(control, handle) ? RuntimeEdge.TerminalSlot : RuntimeEdge.StaleGeneration);
#endif
        if ((control & PendingMask) != pending) return default;
        if ((control & Busy) == 0 && Interlocked.CompareExchange(ref word, control | Busy, control) == control)
            return page.GetSlot(offset);
        return TryEnterPendingSlow(ref word, pending, ref control) ? page.GetSlot(offset) : default;
#else
        var page = SlotStore.Find(handle, out offset);
        control = 0;
        if (page != null)
        {
            ref long word = ref page.GetControl(offset);
            long pending = ((long)handle & IdentityMask) | Active;
            control = Volatile.Read(ref word);
            if ((control & PendingMask) == pending)
            {
                bool acquired = false;
                if ((control & Busy) == 0)
                {
                    long expected = control;
                    control = Interlocked.CompareExchange(ref word, expected | Busy, expected);
                    acquired = control == expected;
                }

                if (acquired || TryEnterPendingSlow(ref word, pending, ref control)) return page;
            }
        }
        return null;
#endif
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static bool EnterAwaitedDelay(ref Slot slot, ulong handle, out long control)
    {
        // An ordinary await registers before the next poll. CAS checks the generation and
        // acquires the slot in one operation, without a separate volatile control read.
        long pending = ((long)handle & IdentityMask) | Active;
        long expected = pending | Registered;
        control = Interlocked.CompareExchange(ref slot.Control, expected | Busy, expected);
        return control == expected || TryEnterPendingSlow(ref slot.Control, pending, ref control);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static bool TryEnterPendingSlow(ref long word, long pending, ref long control)
    {
#if LUMINTASK_FUZZ_COVERAGE
        FuzzProbe.Hit(RuntimeEdge.PendingContention);
#endif
        var spin = new SpinWait();
        while ((control & PendingMask) == pending)
        {
            if ((control & Busy) != 0)
            {
                spin.SpinOnce();
                control = Volatile.Read(ref word);
                continue;
            }

            long observed = Interlocked.CompareExchange(ref word, control | Busy, control);
            if (observed == control) return true;
            control = observed;
        }
        return false;
    }

    internal static LuminTaskStatus GetStatus(ulong handle) => (LuminTaskStatus)(ReadControl(handle) & StatusMask);
    internal static bool IsCompleted(ulong handle) => GetStatus(handle) != LuminTaskStatus.Pending;

    internal static void SetContinueOnCapturedContext(ulong handle, bool capture)
    {
        if (handle == 0) return;
        if (capture && _registerCaptured == null) _registerCaptured = RegisterCaptured;
        long set = capture ? Capture : 0;
#if NET8_0_OR_GREATER
        var slot = EnterPending(handle, out long control);
        if (slot.IsNull) control = UpdateTerminal(handle, set, Capture, 0);
#else
        var page = EnterPending(handle, out int i, out long control);
        if (page == null) control = UpdateTerminal(handle, set, Capture, 0);
#endif
        else
        {
            long updated = (control & Registered) == 0 ? (control & ~Capture) | set : control;
#if NET8_0_OR_GREATER
            Volatile.Write(ref slot.Control, updated);
#else
            Volatile.Write(ref page.GetControl(i), updated);
#endif
        }
        CheckRegistration(control);
    }

    internal static void OnCompleted(ulong handle, Action continuation)
    {
        if (continuation == null) throw new ArgumentNullException(nameof(continuation));
        if (handle == 0) { continuation(); return; }
        Register(handle, null, continuation);
    }

    internal static void OnCompleted(ulong handle, Action<object> continuation, object? state)
    {
        if (continuation == null) throw new ArgumentNullException(nameof(continuation));
        Register(handle, continuation, state);
    }

    // ValueTask's registration flags determine capture independently of the LuminTask builder.
    internal static void RegisterValueTask(ulong handle, Action<object?> continuation, object? state)
    {
        long control = RegisterCore(handle, continuation, state, 0);
        CheckRegistration(control);
        if ((control & StatusMask) != 0) Invoke(continuation, state);
    }

    internal static void RegisterRunner(ulong handle, StateMachineBox runner)
    {
        if (handle != 0 && TryRegisterInline(handle, runner, 0)) return;
        OnCompleted(handle, runner.MoveNextAction);
    }

    private static void Register(ulong handle, Action<object>? continuation, object? state)
    {
        long control = RegisterCore(handle, continuation, state, Capture);
#if NET8_0_OR_GREATER
        // An active pending slot with no previous continuation was registered by RegisterCore.
        if ((control & (Active | Registered | Capture | StatusMask)) == Active) return;
#endif
        CheckRegistration(control);
        if ((control & Capture) != 0)
            _registerCaptured!(handle, continuation, state);
        else if ((control & StatusMask) != 0) Invoke(continuation, state);
    }

    private static void RegisterCaptured(ulong handle, Action<object>? continuation, object? state)
    {
        continuation ??= static value => ((Action)value)();
        var context = ExecutionContext.Capture();
        StateTuple<(ExecutionContext, Action<object>, object?)>? wrapper = null;
        if (context != null)
        {
            wrapper = StateTuple.Create((context, continuation, state));
            state = wrapper;
            continuation = RunCaptured;
        }

        long control = RegisterCore(handle, continuation, state, 0);
        if (control == 0 || (control & Registered) != 0)
        {
            wrapper?.Dispose();
            CheckRegistration(control);
        }
        if ((control & StatusMask) != 0) Invoke(continuation, state);
    }

    // Published outcome fields are immutable. Late registration only changes flags,
    // so a CAS races safely with the consumer invalidating the whole generation.
    private static long UpdateTerminal(ulong handle, long set, long clear, long defer)
    {
        var page = SlotStore.Find(handle, out int i);
        if (page == null) return 0;
        ref long word = ref page.GetControl(i);
        long control = Volatile.Read(ref word);
        while (Matches(control, handle) && (control & StatusMask) != 0)
        {
            if ((control & (Registered | defer)) != 0) return control;
            long previous = Interlocked.CompareExchange(ref word, (control & ~clear) | set, control);
            if (previous == control)
            {
#if LUMINTASK_FUZZ_COVERAGE
                FuzzProbe.Hit(RuntimeEdge.RegisterTerminal);
#endif
                return control;
            }
            control = previous;
        }
        return 0;
    }

    private static void CheckRegistration(long control)
    {
        if (control == 0) LuminTaskExceptionHelper.ThrowStaleHandle();
        if ((control & Registered) != 0) LuminTaskExceptionHelper.ThrowAlreadyAwaited();
    }

    private static long RegisterCore(ulong handle, Action<object>? continuation, object? state, long defer)
    {
#if NET8_0_OR_GREATER
        var slot = EnterPending(handle, out long control);
        if (slot.IsNull) return UpdateTerminal(handle, Registered, 0, defer);
#else
        var page = EnterPending(handle, out int i, out long control);
        if (page == null) return UpdateTerminal(handle, Registered, 0, defer);
        var slot = page.GetSlot(i);
#endif
        long updated = control;
        if ((control & (Registered | defer)) == 0)
        {
#if LUMINTASK_FUZZ_COVERAGE
            FuzzProbe.Hit(RuntimeEdge.RegisterPending);
#endif
            if (continuation != null)
            {
                try { slot.SetContinuation(continuation); }
                catch { Volatile.Write(ref slot.Control, control); throw; }
            }
            slot.ContinuationState = state;
            updated |= DelegateRegistration;
        }
        Volatile.Write(ref slot.Control, updated);
        return control;
    }

    internal static bool TryRegisterObserver(ulong handle, SlotObserver observer, int index) =>
        TryRegisterInline(handle, observer, (long)(index + 1) << ObserverShift);

    // Only pending, uncaptured slots can accept a runner or indexed observer directly.
    private static bool TryRegisterInline(ulong handle, object state, long observerBits)
    {
#if NET8_0_OR_GREATER
        var slot = EnterPending(handle, out long control);
        if (slot.IsNull) return false;
#else
        var page = EnterPending(handle, out int i, out long control);
        if (page == null) return false;
        var slot = page.GetSlot(i);
#endif
        if ((control & Capture) != 0)
        {
            Volatile.Write(ref slot.Control, control);
            return false;
        }
        if ((control & Registered) != 0)
        {
            Volatile.Write(ref slot.Control, control);
            LuminTaskExceptionHelper.ThrowAlreadyAwaited();
        }
#if LUMINTASK_FUZZ_COVERAGE
        FuzzProbe.Hit(RuntimeEdge.RegisterPending);
#endif
        slot.ContinuationState = state;
        Volatile.Write(ref slot.Control, control | Registered | observerBits);
        return true;
    }

    internal static void Invoke(Action<object>? callback, object? state)
    {
        try
        {
            if (callback != null) callback(state!);
            else ((Action)state!)();
        }
        catch (Exception ex) { LuminTaskScheduler.PublishUnobservedTaskException(ex); }
    }

    private static void InvokeRunner(StateMachineBox runner)
    {
        try { runner.Resume(); }
        catch (Exception ex) { LuminTaskScheduler.PublishUnobservedTaskException(ex); }
    }

    private static void RunCaptured(object state)
    {
        var wrapper = (StateTuple<(ExecutionContext Context, Action<object> Callback, object? State)>)state;
        try
        {
            ExecutionContext.Run(wrapper.Item.Context, static s =>
            {
                var call = ((StateTuple<(ExecutionContext, Action<object>, object?)>)s!).Item;
                call.Item2(call.Item3!);
            }, wrapper);
        }
        finally { wrapper.Dispose(); }
    }

    internal static bool TrySetResult(ulong handle) => Complete(handle, LuminTaskStatus.Succeeded, null);

    internal static bool TrySetException(ulong handle, Exception error)
    {
        if (error == null) throw new ArgumentNullException(nameof(error));
        return error is OperationCanceledException canceled
            ? TrySetCanceled(handle, canceled.CancellationToken)
            : Complete(handle, LuminTaskStatus.Faulted, ExceptionDispatchInfo.Capture(error));
    }

    internal static bool TrySetCanceled(ulong handle, CancellationToken token = default)
    {
        if (!token.CanBeCanceled) return Complete(handle, LuminTaskStatus.Canceled, null);
        var cell = StatePool<CancellationToken>.Create(in token);
        if (Complete(handle, LuminTaskStatus.Canceled, cell)) return true;
        cell.Dispose();
        return false;
    }

    private static bool Complete(ulong handle, LuminTaskStatus status, object? outcome)
    {
#if NET8_0_OR_GREATER
        var slot = EnterPending(handle, out long control);
        if (slot.IsNull) return false;
#else
        var page = EnterPending(handle, out int i, out long control);
        if (page == null) return false;
        var slot = page.GetSlot(i);
#endif
        var discarded = ReleasePendingValue(ref slot, control & KindMask);
        Publish(ref slot, handle, control & ~KindMask, status, outcome, discarded);
        return true;
    }

    private static IPooledResult? ReleasePendingValue(ref Slot slot, long kind)
    {
        if (kind < Reference) return null;
        var value = slot.TakePendingValue();
        // A predicate argument can itself be a user-owned pooled object.
        return kind == Cell ? (IPooledResult?)value : null;
    }

#if NET8_0_OR_GREATER
    // Inline successes need neither a result reference store nor a discarded cell.
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
#endif
    internal static void Publish(ref Slot slot, ulong handle, long control, LuminTaskStatus status,
        object? outcome = null, IPooledResult? discarded = null)
    {
        var continuation = (control & DelegateRegistration) == DelegateRegistration ? slot.TakeContinuation() : null;
        ref var body = ref slot.Body;
        var state = body.StateOrResult;
        var producer = body.ProducerState;
        // IL2CPP emits a GC write barrier even for a null assignment.
        // A constant null store also avoids a checked write barrier on CoreCLR.
        if (outcome != null) body.StateOrResult = outcome;
        else if (state != null) body.StateOrResult = null;
        if (producer != null) body.ProducerState = null;
        Volatile.Write(ref slot.Control, control | (long)status);
#if LUMINTASK_FUZZ_COVERAGE
        FuzzProbe.Hit(status == LuminTaskStatus.Succeeded ? RuntimeEdge.PublishResult :
            status == LuminTaskStatus.Faulted ? RuntimeEdge.PublishFault : RuntimeEdge.PublishCancellation);
        FuzzProbe.Hit((control & Registered) != 0 ? RuntimeEdge.PublishWithContinuation : RuntimeEdge.PublishWithoutContinuation);
        FuzzProbe.Published();
#endif
        // A consumer may already have recycled the slot.
        discarded?.ReturnToPool();
        producer?.Published();
        if ((control & Registered) == 0) return;
        if ((control & Capture) != 0) Invoke(continuation, state);
        else if ((control & ObserverMask) != 0)
            ((SlotObserver)state!).Completed(handle, (int)((control & ObserverMask) >> ObserverShift) - 1);
        else InvokeRunner((StateMachineBox)state!);
    }

    internal static long TakeResult(ulong handle, out Inline16 data, out object? payload)
    {
        long control = SlotStore.Take(handle, out data, out payload);
        if ((control & StatusMask) != (long)LuminTaskStatus.Succeeded) ThrowForResult(control, payload);
        return control;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void ThrowForResult(long control, object? payload)
    {
        long status = control & StatusMask;
        if (control == 0) LuminTaskExceptionHelper.ThrowStaleHandle();
        if (status == 0) LuminTaskExceptionHelper.ThrowNotCompleted();
        if (status == (long)LuminTaskStatus.Faulted) ((ExceptionDispatchInfo)payload!).Throw();
        var cell = (StateTuple<CancellationToken>?)payload;
        var token = cell?.Item ?? default;
        cell?.Dispose();
        throw new OperationCanceledException(token);
    }

    // A forwarding promise owns one terminal input. Move its payload before giving the input
    // slot back; never hold the input and output gates at the same time or while running a callback.
    internal static bool ForwardIfCompleted(ulong input, ulong output)
    {
        if (!IsCompleted(input)) return false;
        long sourceControl = SlotStore.Take(input, out var data, out var payload);
        if (sourceControl == 0) LuminTaskExceptionHelper.ThrowStaleHandle();
        var status = (LuminTaskStatus)(sourceControl & StatusMask);
        long kind = sourceControl & KindMask;

#if NET8_0_OR_GREATER
        var target = EnterPending(output, out long targetControl);
        if (target.IsNull)
#else
        var to = EnterPending(output, out int j, out long targetControl);
        if (to == null)
#endif
        {
            if (kind == Cell || status == LuminTaskStatus.Canceled) ((IPooledResult?)payload)?.ReturnToPool();
            return true;
        }

#if !NET8_0_OR_GREATER
        var target = to.GetSlot(j);
#endif
        long prepared = targetControl & KindMask;
        IPooledResult? discarded;
        if (status == LuminTaskStatus.Succeeded && prepared != kind)
        {
            if (prepared != 0)
            {
                Volatile.Write(ref target.Control, targetControl);
                if (kind == Cell) ((IPooledResult?)payload)?.ReturnToPool();
                TrySetException(output, new InvalidOperationException("Result storage does not match the requested type."));
                return true;
            }
            // A void view of a typed task discards even a reference-containing result.
            discarded = kind == Cell ? (IPooledResult?)payload : null;
            payload = null;
            kind = 0;
        }
        else discarded = ReleasePendingValue(ref target, prepared);
        target.Data = data;
        Publish(ref target, output, (targetControl & ~KindMask) | kind, status, payload, discarded);
        return true;
    }

    internal static void ConsumeVoid(ulong handle)
    {
        long control = TakeResult(handle, out _, out var payload);
        if ((control & KindMask) == Cell) ((IPooledResult?)payload)?.ReturnToPool();
    }

    internal static bool TryForget(ulong handle)
    {
        long control = SlotStore.Take(handle, out _, out var payload);
        long status = control & StatusMask;
        if (status == 0) return false;
        if ((control & KindMask) == Cell || status == (long)LuminTaskStatus.Canceled)
            ((IPooledResult?)payload)?.ReturnToPool();
        return true;
    }

    internal static void AttachRegistration(ulong handle, CancellationCallbackState binding)
    {
#if NET8_0_OR_GREATER
        var slot = EnterPending(handle, out long control);
        if (slot.IsNull) { binding.Published(); return; }
        slot.ProducerState = binding;
        Volatile.Write(ref slot.Control, control);
#else
        var page = EnterPending(handle, out int i, out long control);
        if (page == null) { binding.Published(); return; }
        var slot = page.GetSlot(i);
        slot.ProducerState = binding;
        Volatile.Write(ref slot.Control, control);
#endif
    }

    internal static void AbandonUnpublished(ulong handle)
    {
        TrySetResult(handle);
        TryForget(handle);
    }
}
