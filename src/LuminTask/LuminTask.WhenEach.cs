using System.Collections.Generic;
using System.Runtime.CompilerServices;
using LuminThread.Interface;
using LuminThread.TaskSource.Promise;

namespace LuminThread;

public partial struct LuminTask
{
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static ILuminTaskAsyncEnumerable<WhenEachResult<T>> WhenEach<T>(LuminTask<T>[] tasks)
    {
        return new WhenEachPromise<T>(tasks);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static ILuminTaskAsyncEnumerable<WhenEachResult<T>> WhenEach<T>(IEnumerable<LuminTask<T>> tasks)
    {
        return new WhenEachPromise<T>(tasks);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static ILuminTaskAsyncEnumerable<WhenEachResult<T>> WhenEach<T>(LuminTask<T> task1)
    {
        if (task1._handle == 0)
            return new InlineBatch<T>(1, task1._result!);
        return new WhenEachPromise<T>([task1], owned: true);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static ILuminTaskAsyncEnumerable<WhenEachResult<T>> WhenEach<T>(LuminTask<T> task1, LuminTask<T> task2)
    {
        if ((task1._handle | task2._handle) == 0)
            return new InlineBatch<T>(2, task1._result!, task2._result!);
        return new WhenEachPromise<T>([task1, task2], owned: true);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static ILuminTaskAsyncEnumerable<WhenEachResult<T>> WhenEach<T>(LuminTask<T> task1, LuminTask<T> task2, LuminTask<T> task3)
    {
        if ((task1._handle | task2._handle | task3._handle) == 0)
            return new InlineBatch<T>(3, task1._result!, task2._result!, task3._result!);
        return new WhenEachPromise<T>([task1, task2, task3], owned: true);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static ILuminTaskAsyncEnumerable<WhenEachResult<T>> WhenEach<T>(LuminTask<T> task1, LuminTask<T> task2, LuminTask<T> task3, LuminTask<T> task4)
    {
        if ((task1._handle | task2._handle | task3._handle | task4._handle) == 0)
            return new InlineBatch<T>(4, task1._result!, task2._result!, task3._result!, task4._result!);
        return new WhenEachPromise<T>([task1, task2, task3, task4], owned: true);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static ILuminTaskAsyncEnumerable<WhenEachResult<T>> WhenEach<T>(LuminTask<T> task1, LuminTask<T> task2, LuminTask<T> task3, LuminTask<T> task4, LuminTask<T> task5)
    {
        return new WhenEachPromise<T>([task1, task2, task3, task4, task5], owned: true);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static ILuminTaskAsyncEnumerable<WhenEachResult<T>> WhenEach<T>(LuminTask<T> task1, LuminTask<T> task2, LuminTask<T> task3, LuminTask<T> task4, LuminTask<T> task5, LuminTask<T> task6)
    {
        return new WhenEachPromise<T>([task1, task2, task3, task4, task5, task6], owned: true);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static ILuminTaskAsyncEnumerable<WhenEachResult<T>> WhenEach<T>(LuminTask<T> task1, LuminTask<T> task2, LuminTask<T> task3, LuminTask<T> task4, LuminTask<T> task5, LuminTask<T> task6, LuminTask<T> task7)
    {
        return new WhenEachPromise<T>([task1, task2, task3, task4, task5, task6, task7], owned: true);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static ILuminTaskAsyncEnumerable<WhenEachResult<T>> WhenEach<T>(LuminTask<T> task1, LuminTask<T> task2, LuminTask<T> task3, LuminTask<T> task4, LuminTask<T> task5, LuminTask<T> task6, LuminTask<T> task7, LuminTask<T> task8)
    {
        return new WhenEachPromise<T>([task1, task2, task3, task4, task5, task6, task7, task8], owned: true);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static ILuminTaskAsyncEnumerable<WhenEachResult<T>> WhenEach<T>(LuminTask<T> task1, LuminTask<T> task2, LuminTask<T> task3, LuminTask<T> task4, LuminTask<T> task5, LuminTask<T> task6, LuminTask<T> task7, LuminTask<T> task8, LuminTask<T> task9)
    {
        return new WhenEachPromise<T>([task1, task2, task3, task4, task5, task6, task7, task8, task9], owned: true);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static ILuminTaskAsyncEnumerable<WhenEachResult<T>> WhenEach<T>(LuminTask<T> task1, LuminTask<T> task2, LuminTask<T> task3, LuminTask<T> task4, LuminTask<T> task5, LuminTask<T> task6, LuminTask<T> task7, LuminTask<T> task8, LuminTask<T> task9, LuminTask<T> task10)
    {
        return new WhenEachPromise<T>([task1, task2, task3, task4, task5, task6, task7, task8, task9, task10], owned: true);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static ILuminTaskAsyncEnumerable<WhenEachResult<T>> WhenEach<T>(LuminTask<T> task1, LuminTask<T> task2, LuminTask<T> task3, LuminTask<T> task4, LuminTask<T> task5, LuminTask<T> task6, LuminTask<T> task7, LuminTask<T> task8, LuminTask<T> task9, LuminTask<T> task10, LuminTask<T> task11)
    {
        return new WhenEachPromise<T>([task1, task2, task3, task4, task5, task6, task7, task8, task9, task10, task11], owned: true);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static ILuminTaskAsyncEnumerable<WhenEachResult<T>> WhenEach<T>(LuminTask<T> task1, LuminTask<T> task2, LuminTask<T> task3, LuminTask<T> task4, LuminTask<T> task5, LuminTask<T> task6, LuminTask<T> task7, LuminTask<T> task8, LuminTask<T> task9, LuminTask<T> task10, LuminTask<T> task11, LuminTask<T> task12)
    {
        return new WhenEachPromise<T>([task1, task2, task3, task4, task5, task6, task7, task8, task9, task10, task11, task12], owned: true);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static ILuminTaskAsyncEnumerable<WhenEachResult<T>> WhenEach<T>(LuminTask<T> task1, LuminTask<T> task2, LuminTask<T> task3, LuminTask<T> task4, LuminTask<T> task5, LuminTask<T> task6, LuminTask<T> task7, LuminTask<T> task8, LuminTask<T> task9, LuminTask<T> task10, LuminTask<T> task11, LuminTask<T> task12, LuminTask<T> task13)
    {
        return new WhenEachPromise<T>([task1, task2, task3, task4, task5, task6, task7, task8, task9, task10, task11, task12, task13], owned: true);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static ILuminTaskAsyncEnumerable<WhenEachResult<T>> WhenEach<T>(LuminTask<T> task1, LuminTask<T> task2, LuminTask<T> task3, LuminTask<T> task4, LuminTask<T> task5, LuminTask<T> task6, LuminTask<T> task7, LuminTask<T> task8, LuminTask<T> task9, LuminTask<T> task10, LuminTask<T> task11, LuminTask<T> task12, LuminTask<T> task13, LuminTask<T> task14)
    {
        return new WhenEachPromise<T>([task1, task2, task3, task4, task5, task6, task7, task8, task9, task10, task11, task12, task13, task14], owned: true);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static ILuminTaskAsyncEnumerable<WhenEachResult<T>> WhenEach<T>(LuminTask<T> task1, LuminTask<T> task2, LuminTask<T> task3, LuminTask<T> task4, LuminTask<T> task5, LuminTask<T> task6, LuminTask<T> task7, LuminTask<T> task8, LuminTask<T> task9, LuminTask<T> task10, LuminTask<T> task11, LuminTask<T> task12, LuminTask<T> task13, LuminTask<T> task14, LuminTask<T> task15)
    {
        return new WhenEachPromise<T>([task1, task2, task3, task4, task5, task6, task7, task8, task9, task10, task11, task12, task13, task14, task15], owned: true);
    }
}
