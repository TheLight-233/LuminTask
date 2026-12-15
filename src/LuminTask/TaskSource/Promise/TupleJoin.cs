using System;
using System.Runtime.CompilerServices;
using LuminThread.Utility;

namespace LuminThread.TaskSource.Promise;

// The public heterogeneous overloads have three tuple shapes. Only their typed
// field reads and output construction differ; CombinerNode owns the lifecycle.
// Only WhenAny references Race. A player using WhenAll alone does not need
// to instantiate, construct or publish the extra indexed result tuple.

internal class TupleJoin<T1, T2> : CombinerNode
{
    private T1 _value1 = default!;
    private T2 _value2 = default!;
    protected override int Charge => 96 + Unsafe.SizeOf<T1>() + Unsafe.SizeOf<T2>();

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static TupleJoin<T1, T2> Take() =>
        (TupleJoin<T1, T2>?)LuminTaskIdleCache.Take(typeof(TupleJoin<T1, T2>)) ?? new TupleJoin<T1, T2>();

    internal ulong Register(ulong handle, bool any, in LuminTask<T1> task1, in LuminTask<T2> task2)
    {
        Begin(handle, any, 2);
        try
        {
            _value1 = task1._result!;
            _value2 = task2._result!;
            Watch(task1._handle, 0);
            Watch(task2._handle, 1);
            return handle;
        }
        catch { Reject(); throw; }
        finally { Exit(); }
    }

    protected override void Read(ulong handle, int index)
    {
        switch (index)
        {
            case 0: _value1 = LuminTaskResultBridge.Get<T1>(handle); break;
            case 1: _value2 = LuminTaskResultBridge.Get<T2>(handle); break;
        }
    }

    protected override void Publish(int index)
    {
        var result = (_value1, _value2);
        Clear();
        LuminTaskResultBridge.TrySetResult(Handle, in result);
    }

    internal static TupleJoin<T1, T2> TakeRace() =>
        (Race?)LuminTaskIdleCache.Take(typeof(Race)) ?? new Race();

    private sealed class Race : TupleJoin<T1, T2>
    {
        protected override void Publish(int index)
        {
            var result = (index, index == 0 ? _value1 : default!, index == 1 ? _value2 : default!);
            Clear();
            LuminTaskResultBridge.TrySetResult(Handle, in result);
        }
    }

    protected override void Clear()
    {
        _value1 = default!;
        _value2 = default!;
    }
}

internal class TupleJoin<T1, T2, T3> : CombinerNode
{
    private T1 _value1 = default!;
    private T2 _value2 = default!;
    private T3 _value3 = default!;
    protected override int Charge => 96 + Unsafe.SizeOf<T1>() + Unsafe.SizeOf<T2>() + Unsafe.SizeOf<T3>();

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static TupleJoin<T1, T2, T3> Take() =>
        (TupleJoin<T1, T2, T3>?)LuminTaskIdleCache.Take(typeof(TupleJoin<T1, T2, T3>)) ?? new TupleJoin<T1, T2, T3>();

    internal ulong Register(ulong handle, bool any, in LuminTask<T1> task1, in LuminTask<T2> task2, in LuminTask<T3> task3)
    {
        Begin(handle, any, 3);
        try
        {
            _value1 = task1._result!;
            _value2 = task2._result!;
            _value3 = task3._result!;
            Watch(task1._handle, 0);
            Watch(task2._handle, 1);
            Watch(task3._handle, 2);
            return handle;
        }
        catch { Reject(); throw; }
        finally { Exit(); }
    }

    protected override void Read(ulong handle, int index)
    {
        switch (index)
        {
            case 0: _value1 = LuminTaskResultBridge.Get<T1>(handle); break;
            case 1: _value2 = LuminTaskResultBridge.Get<T2>(handle); break;
            case 2: _value3 = LuminTaskResultBridge.Get<T3>(handle); break;
        }
    }

    protected override void Publish(int index)
    {
        var result = (_value1, _value2, _value3);
        Clear();
        LuminTaskResultBridge.TrySetResult(Handle, in result);
    }

    internal static TupleJoin<T1, T2, T3> TakeRace() =>
        (Race?)LuminTaskIdleCache.Take(typeof(Race)) ?? new Race();

    private sealed class Race : TupleJoin<T1, T2, T3>
    {
        protected override void Publish(int index)
        {
            var result = (index, index == 0 ? _value1 : default!, index == 1 ? _value2 : default!, index == 2 ? _value3 : default!);
            Clear();
            LuminTaskResultBridge.TrySetResult(Handle, in result);
        }
    }

    protected override void Clear()
    {
        _value1 = default!;
        _value2 = default!;
        _value3 = default!;
    }
}

internal class TupleJoin<T1, T2, T3, T4> : CombinerNode
{
    private T1 _value1 = default!;
    private T2 _value2 = default!;
    private T3 _value3 = default!;
    private T4 _value4 = default!;
    protected override int Charge => 96 + Unsafe.SizeOf<T1>() + Unsafe.SizeOf<T2>() + Unsafe.SizeOf<T3>() + Unsafe.SizeOf<T4>();

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static TupleJoin<T1, T2, T3, T4> Take() =>
        (TupleJoin<T1, T2, T3, T4>?)LuminTaskIdleCache.Take(typeof(TupleJoin<T1, T2, T3, T4>)) ?? new TupleJoin<T1, T2, T3, T4>();

    internal ulong Register(ulong handle, bool any, in LuminTask<T1> task1, in LuminTask<T2> task2, in LuminTask<T3> task3, in LuminTask<T4> task4)
    {
        Begin(handle, any, 4);
        try
        {
            _value1 = task1._result!;
            _value2 = task2._result!;
            _value3 = task3._result!;
            _value4 = task4._result!;
            Watch(task1._handle, 0);
            Watch(task2._handle, 1);
            Watch(task3._handle, 2);
            Watch(task4._handle, 3);
            return handle;
        }
        catch { Reject(); throw; }
        finally { Exit(); }
    }

    protected override void Read(ulong handle, int index)
    {
        switch (index)
        {
            case 0: _value1 = LuminTaskResultBridge.Get<T1>(handle); break;
            case 1: _value2 = LuminTaskResultBridge.Get<T2>(handle); break;
            case 2: _value3 = LuminTaskResultBridge.Get<T3>(handle); break;
            case 3: _value4 = LuminTaskResultBridge.Get<T4>(handle); break;
        }
    }

    protected override void Publish(int index)
    {
        var result = (_value1, _value2, _value3, _value4);
        Clear();
        LuminTaskResultBridge.TrySetResult(Handle, in result);
    }

    internal static TupleJoin<T1, T2, T3, T4> TakeRace() =>
        (Race?)LuminTaskIdleCache.Take(typeof(Race)) ?? new Race();

    private sealed class Race : TupleJoin<T1, T2, T3, T4>
    {
        protected override void Publish(int index)
        {
            var result = (index, index == 0 ? _value1 : default!, index == 1 ? _value2 : default!, index == 2 ? _value3 : default!, index == 3 ? _value4 : default!);
            Clear();
            LuminTaskResultBridge.TrySetResult(Handle, in result);
        }
    }

    protected override void Clear()
    {
        _value1 = default!;
        _value2 = default!;
        _value3 = default!;
        _value4 = default!;
    }
}
