using System.Runtime.CompilerServices;
using System.Threading;

namespace LuminThread.Utility;

// Short non-recursive critical sections in the slot allocator and idle cache.
// Keep the contended yielding path out of the single-threaded player loop.
// Keep each gate in a mutable field so Enter and Exit address the same word.
internal struct StorageGate
{
    private int _held;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal void Enter()
    {
        if (Interlocked.CompareExchange(ref _held, 1, 0) != 0) Wait();
    }

    internal bool TryEnter() => Interlocked.CompareExchange(ref _held, 1, 0) == 0;

    private void Wait()
    {
        var spin = new SpinWait();
        do { spin.SpinOnce(); }
        while (Volatile.Read(ref _held) != 0 || Interlocked.CompareExchange(ref _held, 1, 0) != 0);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal void Exit() => Volatile.Write(ref _held, 0);
}
