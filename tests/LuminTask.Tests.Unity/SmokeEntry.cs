using System;
using System.Collections;
using System.Threading;
using LuminThread;
using LuminThread.Unity;
using UnityEngine;
using UnityEngine.Events;

public sealed partial class SmokeEntry : MonoBehaviour
{
    private float _deadline;
    private bool _finished;
    private LuminTask _test;

    private void Start()
    {
        _deadline = Time.realtimeSinceStartup + 30;
        _test = Run();
    }

    private void Update()
    {
        if (_finished || (!_test.IsCompleted && Time.realtimeSinceStartup < _deadline)) return;
        _finished = true;
        try
        {
            if (!_test.IsCompleted) throw new TimeoutException("Unity smoke test did not complete.");
            _test.GetResult();
            LuminTaskSource.Trim();
            Check(LuminTaskSource.GetStorageStatistics().ActiveSlots == 0, "Player leaked task slots");
            Debug.Log("LUMIN_UNITY_TEST_PASS");
            Application.Quit(0);
        }
        catch (Exception error)
        {
            Debug.LogError("LUMIN_UNITY_TEST_FAIL");
            Debug.LogException(error);
            Application.Quit(1);
        }
    }

    private async LuminTask Run()
    {
        Check(PlayerLoopHelper.DefaultTiming == PlayerLoopTiming.Update, "Unity default timing");
        int start = Time.frameCount;
        await LuminTask.DelayFrame(2, PlayerLoopTiming.LastUpdate);
        Check(Time.frameCount > start, "DelayFrame completed in the original frame");
        await LuminTask.Delay(2, PlayerLoopTiming.Update);
        var item = await LuminTask.FromResult(3).ContinueWith(value =>
            LuminTask.FromResult(new Inventory { Item = "map", Count = value }));
        Check(item.Count == 3 && item.Item == "map", "Continuation returned a different managed result");
        await CheckSchedulingAndJoins();
        await CheckValueTaskContext();
        CheckRunnerLayout();
        CheckWideResults();
        var asset = await Resources.LoadAsync<TextAsset>("lumin-smoke").ToLuminTask();
        Check(asset is TextAsset text && text.text == "lumin", "ResourceRequest result");

        await CheckEvents();
        CheckOptionalAdapters();
        await CheckCoroutines();
    }

    private static async LuminTask CheckSchedulingAndJoins()
    {
        await LuminTask.WaitUntil(Time.frameCount, static start => Time.frameCount > start);
        await LuminTask.WaitWhile(static () => false, PlayerLoopTiming.Update);
        var a = LuminTaskSource.Create<int>(out var first);
        var b = LuminTaskSource.Create<string>(out var second);
        var race = LuminTask.WhenAny(a, b);
        LuminTaskSource.SetResult(second, "win");
        var winner = await race;
        Check(winner.winArgumentIndex == 1 && winner.result2 == "win", "Typed race");
        LuminTaskSource.SetResult(first, 1);

        var all = LuminTask.WhenAll(LuminTaskSource.Create<int>(out first), LuminTask.FromResult("joined"));
        LuminTaskSource.SetResult(first, 2);
        var result = await all;
        Check(result.Item1 == 2 && result.Item2 == "joined", "Typed join");

        using var stop = new CancellationTokenSource();
        await LuminTask.Yield(PlayerLoopTiming.Update, stop.Token, cancelImmediately: true);
        var pending = LuminTask.Yield(PlayerLoopTiming.Update, stop.Token, cancelImmediately: true);
        stop.Cancel();
        try { await pending; throw new InvalidOperationException("Expected cancellation"); }
        catch (OperationCanceledException e) { Check(e.CancellationToken == stop.Token, "Cancellation identity"); }
        await LuminTask.DelayFrame(1);
    }

    partial void CheckOptionalAdapters();

    private struct Inventory
    {
        internal string Item;
        internal long Count;
    }

    private static async LuminTask<string> ReadInventory(LuminTask<Inventory> inventory, LuminTask ready)
    {
        var result = await inventory;
        await ready;
        Check(result.Count == 3, "Runner lost the managed payload across suspension");
        return result.Item;
    }

    [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential, Pack = 1)]
    private struct PackedNine
    {
        public byte Tag;
        public long Value;
    }

    private static async LuminTask<long> ReadWide(LuminTask<int> first, LuminTask<long> second)
    {
        int tag = await first;
        long value = await second;
        return value ^ tag;
    }

    private static void CheckWideResults()
    {
        const long bits = unchecked((long)0xFEDCBA9876543210UL);
        var a = LuminTaskSource.Create<int>(out var first);
        var b = LuminTaskSource.Create<long>(out var second);
        var result = ReadWide(a, b);
        LuminTaskSource.SetResult(first, 7);
        Check(!result.IsCompleted, "Wide result failed to suspend");
        LuminTaskSource.SetResult(second, bits);
        Check(result.GetResult() == (bits ^ 7), "Wide handle or result lost bits");
        var odd = LuminTaskSource.Create<PackedNine>(out var third);
        LuminTaskSource.SetResult(third, new PackedNine { Tag = 0xAB, Value = bits });
        var item = odd.GetResult();
        Check(item.Tag == 0xAB && item.Value == bits, "Packed result changed");
        var pair = LuminTaskSource.Create<(long, long)>(out var fourth);
        LuminTaskSource.SetResult(fourth, (bits, ~bits));
        var values = pair.GetResult();
        Check(values.Item1 == bits && values.Item2 == ~bits, "Sixteen-byte result changed");
        Debug.Log("LUMIN_WIDE_READ_PASS pointerBytes=" + IntPtr.Size);
    }

    private static void CheckRunnerLayout()
    {
        var input = LuminTaskSource.Create<Inventory>(out var item);
        var ready = LuminTaskSource.Create(out var signal);
        var result = ReadInventory(input, ready);
        LuminTaskSource.SetResult(item, new Inventory { Item = "map", Count = 3 });
        Check(!result.IsCompleted, "Runner skipped its second suspension");
        LuminTaskSource.SetResult(signal);
        Check(result.GetResult() == "map", "Runner resumed with the wrong reference result");
    }

    private static async LuminTask CheckValueTaskContext()
    {
        var local = new AsyncLocal<int> { Value = 7 };
        int main = Thread.CurrentThread.ManagedThreadId;
        var value = LuminTaskSource.Create<int>(out var handle).AsValueTask();
        var resumed = LuminTaskSource.Create<bool>(out var delivery);
        value.GetAwaiter().OnCompleted(() =>
        {
            bool correct = Thread.CurrentThread.ManagedThreadId == main && local.Value == 7;
            LuminTaskSource.SetResult(delivery, value.GetAwaiter().GetResult() == 11 && correct);
        });
        local.Value = 9;
#if UNITY_WEBGL && !UNITY_EDITOR
        LuminTaskSource.SetResult(handle, 11);
#else
        ThreadPool.UnsafeQueueUserWorkItem(_ => LuminTaskSource.SetResult(handle, 11), null);
#endif
        Check(await resumed, "ValueTask registration context");
    }

    private static async LuminTask CheckEvents()
    {
        var signal = new UnityEvent<int>();
        var fired = signal.OnInvokeAsync(default);
        signal.Invoke(42);
        Check(await fired == 42, "UnityEvent result");

        using var cancellation = new CancellationTokenSource();
        var stopped = signal.OnInvokeAsync(cancellation.Token);
        cancellation.Cancel();
        Check((await stopped.SuppressCancellationThrow()).IsCanceled, "UnityEvent cancellation");
        signal.Invoke(7);
        using var handler = signal.GetAsyncEventHandler(default);
        var next = handler.OnValueChangedAsync();
        signal.Invoke(87);
        Check(await next == 87, "Reusable handler result");
    }

    private async LuminTask CheckCoroutines()
    {
        bool finalized = false;
        using var cancellation = new CancellationTokenSource();
        var enumerator = Loop(() => finalized = true).WithCancellation(cancellation.Token);
        cancellation.Cancel();
        Check(await enumerator.SuppressCancellationThrow() && finalized, "IEnumerator cleanup");

        var host = new GameObject("Coroutine host");
        var runner = host.AddComponent<SmokeCoroutineHost>();
        var native = Loop(null).ToLuminTask(runner);
        Destroy(host);
        Check(await native.SuppressCancellationThrow(), "Native coroutine host cancellation");
    }

    private static IEnumerator Loop(Action cleanup)
    {
        try { while (true) yield return null; }
        finally { cleanup?.Invoke(); }
    }

    private static void Check(bool valid, string message)
    {
        if (!valid) throw new InvalidOperationException(message);
    }
}
