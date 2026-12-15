using System;
using System.Collections;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Threading;
using LuminThread.TaskSource;
using LuminThread.Utility;

namespace LuminThread.AsyncEx;

public interface IAsyncWaitQueue<T>
{
    bool IsEmpty { get; }
    LuminTask<T> Enqueue();
    void Dequeue(T? result = default);
    bool TryDequeue(T? result = default);
    void DequeueAll(T? result = default);
    bool TryCancel(LuminTask task, CancellationToken cancellationToken);
    void CancelAll(CancellationToken cancellationToken);
}

/// <summary>非泛型拥有者抽象：共享节点池的取消回调经此分发回具体泛型队列。</summary>
internal interface IWaitNodeOwner
{
    void OnNodeCanceled(WaitNode node);
}

/// <summary>
/// 等待节点：字段全部非泛型，可在不同 T 的队列间共享同一池，避免每封闭 T 各留一份空闲链。
/// </summary>
internal sealed class WaitNode : ILuminCacheNode
{
    public ILuminCacheNode? CacheNext { get; set; }
    internal WaitNode? Next;
    internal WaitNode? Previous;
    internal IWaitNodeOwner? Owner;
    internal LuminTaskHandle Handle;
    internal CancellationTokenRegistration Registration;
    internal CancellationToken CancellationToken;
    internal bool HasRegistration;
    internal bool IsQueued;
}

/// <summary>
/// 非泛型节点池：WaitNode 不被任一 T 绑定，所有封闭队列共享同一套空闲链，
/// 消除"每封闭 T 各持一份有界池"造成的重复驻留。
/// </summary>
internal static class WaitNodePool
{
    private static readonly Action<object> s_cancellationCallback = CancellationCallback;

    internal static Action<object> CancellationCallbackDelegate => s_cancellationCallback;

    internal static WaitNode Rent() => (WaitNode?)LuminTaskIdleCache.Take(typeof(WaitNode)) ?? new WaitNode();

    internal static void Return(WaitNode node)
    {
        node.Owner = null;
        node.Handle = 0;
        node.Registration = default;
        node.CancellationToken = default;
        node.HasRegistration = false;
        node.IsQueued = false;
        node.Previous = null;

        node.Next = null;
        LuminTaskIdleCache.Return(node, 128);
    }

    private static void CancellationCallback(object state)
    {
        var node = (WaitNode)state;
        node.Owner?.OnNodeCanceled(node);
    }
}

/// <summary>
/// 队列机制的非泛型部分：侵入式链、锁、取消注册与批量摘链都与 T 无关，只有"写回结果"需要 T，
/// 因此它们留在下面的泛型适配层。泛型层继承本类，字段与行为仍只有一份实例，不新增 core 对象；
/// 每个封闭 T 只需再生成出队/入队的类型化薄层（原先每 T 要复制整份队列实现约 1.2 KB IL）。
/// 等待节点与空闲链本身已由 WaitNodePool 非泛型共享。
/// </summary>
internal abstract class AsyncWaitQueueCore : IWaitNodeOwner
{
    private readonly bool _newestFirst;
    protected AsyncWaitQueueCore(bool newestFirst) => _newestFirst = newestFirst;
    protected abstract ulong RentResultSlot();
    private WaitNode? _head;
    private WaitNode? _tail;
    protected readonly object _queueLock = new();

    /// <summary>释放注册：优先非阻塞 Unregister；仅回调已在途时回退到阻塞的 Dispose 保证安全。</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    protected static void ReleaseRegistration(WaitNode node)
    {
        if (!node.HasRegistration)
            return;

        node.Registration.Release();
        node.HasRegistration = false;
    }

    void IWaitNodeOwner.OnNodeCanceled(WaitNode node)
    {
        lock (_queueLock)
        {
            if (!node.IsQueued)
                return;

            UnlinkLocked(node);
        }

        LuminTaskSource.TrySetCanceled(node.Handle, node.CancellationToken);

        // 回调自身在执行中：不入池，仅清除引用，避免与后续租用者纠缠。
        node.Owner = null;
        node.Handle = 0;
        node.Registration = default;
        node.CancellationToken = default;
        node.HasRegistration = false;
    }

    public bool IsEmpty
    {
        get { lock (_queueLock) return _head == null; }
    }

    /// <summary>在锁内租用句柄与节点并追加到队尾，返回句柄供泛型层包装为任务。</summary>
    protected LuminTaskHandle EnqueueCore()
    {
        lock (_queueLock)
        {
            var handle = RentResultSlot();
            var node = WaitNodePool.Rent();
            node.Owner = this;
            node.Handle = handle;
            node.IsQueued = true;
            AppendLocked(node);
            return handle;
        }
    }

    /// <summary>入队并（可选）登记取消。令牌已取消时返回 false，不租用任何槽位。</summary>
    protected bool TryEnqueueWithCancellation(CancellationToken cancellationToken, out LuminTaskHandle handle)
    {
        if (cancellationToken.IsCancellationRequested)
        {
            handle = default;
            return false;
        }

        lock (_queueLock)
        {
            var rented = RentResultSlot();
            var node = WaitNodePool.Rent();
            node.Owner = this;
            node.Handle = rented;
            node.IsQueued = true;
            AppendLocked(node);
            handle = rented;

            if (cancellationToken.CanBeCanceled)
            {
                node.CancellationToken = cancellationToken;
                var registration = cancellationToken.RegisterWithoutCaptureExecutionContext(
                    WaitNodePool.CancellationCallbackDelegate,
                    node);

                if (node.IsQueued)
                {
                    node.Registration = registration;
                    node.HasRegistration = true;
                }
                else
                {
                    registration.Dispose();
                }
            }
        }

        return true;
    }

    /// <summary>从队首摘下一个节点，未持有节点时为 null。</summary>
    protected WaitNode? PopFrontNode()
    {
        lock (_queueLock)
        {
            var node = _head;
            if (node == null)
                return null;

            _head = node.Next;
            if (_head == null)
                _tail = null;
            else
                _head.Previous = null;

            node.Next = node.Previous = null;
            node.IsQueued = false;
            return node;
        }
    }

    /// <summary>锁内摘下整个队列，返回头节点；调用方在锁外逐个完成。</summary>
    internal WaitNode? DetachAllNodes()
    {
        lock (_queueLock)
        {
            var head = _head;
            if (head == null)
                return null;

            for (var node = head; node != null; node = node.Next)
                node.IsQueued = false;

            _head = _tail = null;
            return head;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void AppendLocked(WaitNode node)
    {
        if (_newestFirst && _head != null)
        {
            node.Next = _head;
            _head.Previous = node;
            _head = node;
            return;
        }
        if (_tail == null)
        {
            _head = _tail = node;
        }
        else
        {
            node.Previous = _tail;
            _tail.Next = node;
            _tail = node;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void UnlinkLocked(WaitNode node)
    {
        if (node.Previous == null)
            _head = node.Next;
        else
            node.Previous.Next = node.Next;

        if (node.Next == null)
            _tail = node.Previous;
        else
            node.Next.Previous = node.Previous;

        node.Next = node.Previous = null;
        node.IsQueued = false;
    }

    public bool TryCancel(LuminTask task, CancellationToken cancellationToken)
    {
        WaitNode? node = null;
        lock (_queueLock)
        {
            for (var current = _head; current != null; current = current.Next)
            {
                if (current.Handle != task._handle)
                    continue;

                UnlinkLocked(current);
                node = current;
                break;
            }
        }

        if (node == null)
            return false;

        ReleaseRegistration(node);
        LuminTaskSource.TrySetCanceled(node.Handle, cancellationToken);
        WaitNodePool.Return(node);
        return true;
    }

    public void CancelAll(CancellationToken cancellationToken) => CancelBatch(DetachAllNodes(), cancellationToken);

    internal static void CancelBatch(WaitNode? head, CancellationToken cancellationToken)
    {
        for (var node = head; node != null;)
        {
            var next = node.Next;
            ReleaseRegistration(node);
            LuminTaskSource.TrySetCanceled(node.Handle, cancellationToken);
            WaitNodePool.Return(node);
            node = next;
        }
    }
}

/// <summary>
/// 泛型适配层：只负责"用 T 写回结果"和把句柄包装成 LuminTask&lt;T&gt;。
/// 队列机制全部继承自非泛型基类，故每个封闭 T 的实例化体量大幅下降。
/// </summary>
internal sealed class DefaultAsyncWaitQueue<T> : AsyncWaitQueueCore, IAsyncWaitQueue<T>
{
    internal DefaultAsyncWaitQueue(bool newestFirst = false) : base(newestFirst) { }

    protected override ulong RentResultSlot() => LuminTaskResultBridge.Rent<T>();
    public LuminTask<T> Enqueue()
    {
        return new LuminTask<T>(EnqueueCore());
    }

    public LuminTask<T> EnqueueWithCancellation(CancellationToken cancellationToken)
    {
        return TryEnqueueWithCancellation(cancellationToken, out var handle)
            ? new LuminTask<T>(handle)
            : LuminTask.FromCanceled<T>(cancellationToken);
    }

    public void Dequeue(T? result = default)
    {
        var node = PopFrontNode();
        if (node != null)
            CompleteNode(node, result);
    }

    public bool TryDequeue(T? result = default)
    {
        var node = PopFrontNode();
        if (node == null)
            return false;

        CompleteNode(node, result);
        return true;
    }

    public void DequeueAll(T? result = default) => CompleteBatch(DetachAllNodes(), result);

    internal static void CompleteBatch(WaitNode? head, T? result)
    {
        for (var node = head; node != null;)
        {
            var next = node.Next;
            CompleteNode(node, result);
            node = next;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void CompleteNode(WaitNode node, T? result)
    {
        ReleaseRegistration(node);
        LuminTaskResultBridge.TrySetResult(node.Handle, in result);
        WaitNodePool.Return(node);
    }
}

internal static class WaitTimeout
{
    // Let the runtime enforce its platform-specific range and sub-millisecond rounding.
    internal static bool CanAcquireImmediately(TimeSpan timeout) =>
        timeout.Ticks >= TimeSpan.TicksPerMillisecond &&
        timeout.Ticks <= (long)int.MaxValue * TimeSpan.TicksPerMillisecond;

    internal static async LuminTask Finish(LuminTask wait, CancellationTokenSource timer)
    {
        using (timer) await wait.ConfigureAwait(false);
    }

    internal static async LuminTask<T> Finish<T>(LuminTask<T> wait, CancellationTokenSource timer)
    {
        using (timer) return await wait.ConfigureAwait(false);
    }
}

internal static class AsyncWaitQueueExtensions
{
    public static LuminTask<T> Enqueue<T>(this IAsyncWaitQueue<T> queue, CancellationToken cancellationToken)
    {
        if (queue is DefaultAsyncWaitQueue<T> defaultQueue)
        {
            return defaultQueue.EnqueueWithCancellation(cancellationToken);
        }

        if (cancellationToken.IsCancellationRequested)
        {
            return LuminTask.FromCanceled<T>(cancellationToken);
        }

        var task = queue.Enqueue();

        if (cancellationToken.CanBeCanceled)
            RegisterCustomCancellation(queue, task, cancellationToken);
        return task;
    }

    private static void RegisterCustomCancellation<T>(IAsyncWaitQueue<T> queue, LuminTask<T> task, CancellationToken token)
    {
        token.Register(() => queue.TryCancel(task, token), useSynchronizationContext: false);
    }
}
public sealed class LuminDeque<T> : IDisposable, IEnumerable<T>
{
    #region Nested Types

    private struct Iterator
    {
        public int CurIndex;
        public int FirstIndex;
        public int LastIndex;
        public int NodeIndex;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void SetNode(int newNodeIndex, int blockSize)
        {
            NodeIndex = newNodeIndex;
            FirstIndex = 0;
            LastIndex = blockSize;
        }
    }

    #endregion

    private T[][] _map;
    private int _mapSize;
    private Iterator _start;
    private Iterator _finish;
    private int _allocatedStart;
    private int _allocatedEnd;
    private readonly int _blockSize;

    private const int INITIAL_MAP_SIZE = 8;
    private const int MIN_CAPACITY = 4;
    private const int BUFFER_SIZE = 512;

    public int Count
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get
        {
            long nodeCount = _finish.NodeIndex - _start.NodeIndex;
            return (int)(nodeCount * _blockSize) - (_start.CurIndex - _start.FirstIndex) +
                   (_finish.CurIndex - _finish.FirstIndex);
        }
    }

    public bool IsCreated
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get => _map != null;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int CalculateBlockSize()
    {
        int elementSize = System.Runtime.CompilerServices.Unsafe.SizeOf<T>();
        return elementSize < BUFFER_SIZE ? BUFFER_SIZE / elementSize : 1;
    }

    public LuminDeque() : this(MIN_CAPACITY)
    {
    }

    public LuminDeque(int capacity)
    {
        _blockSize = CalculateBlockSize();

        if (capacity < MIN_CAPACITY) capacity = MIN_CAPACITY;

        int numBlocks = capacity / _blockSize + 1;
        _mapSize = Math.Max(INITIAL_MAP_SIZE, numBlocks + 2);

        _map = new T[_mapSize][];

        int startNode = (_mapSize - numBlocks + 1) / 2;
        _allocatedStart = startNode;
        _allocatedEnd = startNode + numBlocks;

        for (int i = startNode; i < _allocatedEnd; i++)
        {
            _map[i] = new T[_blockSize];
        }

        _start.SetNode(startNode, _blockSize);
        _start.CurIndex = _start.FirstIndex;

        _finish.SetNode(startNode, _blockSize);
        _finish.CurIndex = _finish.FirstIndex;
    }

    public LuminDeque(LuminDeque<T> other) : this(other.Count)
    {
        foreach (var item in other) PushBackFast(item);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void ResetToCenter()
    {
        // A trimmed deque may own only a slice away from the directory center.
        int center = Math.Min(Math.Max(_mapSize / 2, _allocatedStart), _allocatedEnd - 1);
        _start.SetNode(center, _blockSize);
        _start.CurIndex = 0;
        _finish = _start;
    }

    public T this[int index]
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get
        {
            int cur = _start.CurIndex + index;
            int last = _start.LastIndex;

            if (cur < last)
                return _map[_start.NodeIndex][cur];

            int offset = (_start.CurIndex - _start.FirstIndex) + index;
            int blockSize = _blockSize;
            int nodeOffset = offset / blockSize;
            int elemOffset = offset - nodeOffset * blockSize;
            return _map[_start.NodeIndex + nodeOffset][elemOffset];
        }
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        set
        {
            int cur = _start.CurIndex + index;
            int last = _start.LastIndex;

            if (cur < last)
            {
                _map[_start.NodeIndex][cur] = value;
                return;
            }

            int offset = (_start.CurIndex - _start.FirstIndex) + index;
            int blockSize = _blockSize;
            int nodeOffset = offset / blockSize;
            int elemOffset = offset - nodeOffset * blockSize;
            _map[_start.NodeIndex + nodeOffset][elemOffset] = value;
        }
    }

    public T Front
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get => _map[_start.NodeIndex][_start.CurIndex];
    }

    public T Back
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get
        {
            int cur = _finish.CurIndex;
            int first = _finish.FirstIndex;
            if (cur != first)
                return _map[_finish.NodeIndex][cur - 1];

            int prevNode = _finish.NodeIndex - 1;
            return _map[prevNode][_blockSize - 1];
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void PushBack(T item)
    {
        EnsureCentered();
        PushBackFast(item);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void PushFront(T item)
    {
        EnsureCentered();
        PushFrontFast(item);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void PushBackFast(T item)
    {
        _map[_finish.NodeIndex][_finish.CurIndex++] = item;
        if (_finish.CurIndex == _blockSize) AdvanceBack();
    }

    private void AdvanceBack()
    {
        if (_finish.NodeIndex + 1 == _mapSize) Recenter();
        int next = _finish.NodeIndex + 1;
        if (next == _allocatedEnd)
        {
            // Move an unused block from the opposite end for sliding windows.
            if (_allocatedStart < _start.NodeIndex)
            {
                _map[next] = _map[_allocatedStart];
                _map[_allocatedStart++] = null!;
            }
            else _map[next] = new T[_blockSize];
            _allocatedEnd++;
        }
        _finish.NodeIndex = next;
        _finish.CurIndex = 0;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void PushFrontFast(T item)
    {
        if (_start.CurIndex == 0) AdvanceFront();
        _map[_start.NodeIndex][--_start.CurIndex] = item;
    }

    private void AdvanceFront()
    {
        if (_start.NodeIndex == 0) Recenter();
        int previous = _start.NodeIndex - 1;
        if (previous < _allocatedStart)
        {
            if (_allocatedEnd > _finish.NodeIndex + 1)
            {
                _map[previous] = _map[--_allocatedEnd];
                _map[_allocatedEnd] = null!;
            }
            else _map[previous] = new T[_blockSize];
            _allocatedStart = previous;
        }
        _start.NodeIndex = previous;
        _start.CurIndex = _blockSize;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static T Take(ref T slot)
    {
        T result = slot;
        if (RuntimeHelpers.IsReferenceOrContainsReferences<T>()) slot = default!;
        return result;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public T PopBackFast()
    {
        if (_finish.CurIndex == 0)
        {
            _finish.NodeIndex--;
            _finish.CurIndex = _blockSize;
        }
        return Take(ref _map[_finish.NodeIndex][--_finish.CurIndex]);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public T PopFrontFast()
    {
        T result = Take(ref _map[_start.NodeIndex][_start.CurIndex++]);
        if (_start.CurIndex == _blockSize)
        {
            _start.NodeIndex++;
            _start.CurIndex = 0;
        }
        return result;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void EnsureCentered()
    {
        if (_start.NodeIndex == _finish.NodeIndex && _start.CurIndex == _finish.CurIndex &&
            _start.NodeIndex != _mapSize / 2) ResetToCenter();
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public T PopBack() => PopBackFast();

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public T PopFront() => PopFrontFast();

    public void Clear()
    {
        if (Count == 0) return;
        if (RuntimeHelpers.IsReferenceOrContainsReferences<T>())
        {
            int first = _start.CurIndex;
            for (int i = _start.NodeIndex; i <= _finish.NodeIndex; i++)
            {
                int end = i == _finish.NodeIndex ? _finish.CurIndex : _blockSize;
                Array.Clear(_map[i], first, end - first);
                first = 0;
            }
        }
        ResetToCenter();
    }

    private void Recenter() => MoveBlocks(AllocatedBlocks >= _mapSize / 2 ? checked(_mapSize * 2) : _mapSize);

    private void MoveBlocks(int size)
    {
        // Keep the entire allocated range contiguous and each block referenced once.
        int count = AllocatedBlocks;
        int start = (size - count) / 2;
        int shift = start - _allocatedStart;
        var target = size == _mapSize ? _map : new T[size][];
        Array.Copy(_map, _allocatedStart, target, start, count);
        if (size == _mapSize)
        {
            if (shift > 0) Array.Clear(target, _allocatedStart, Math.Min(shift, count));
            else Array.Clear(target, Math.Max(_allocatedStart, start + count), Math.Min(-shift, count));
        }
        _map = target;
        _mapSize = size;
        _allocatedStart = start;
        _allocatedEnd = start + count;
        _start.NodeIndex += shift;
        _finish.NodeIndex += shift;
    }

    public void Dispose()
    {
        _map = null!;
        _mapSize = 0;
        _start = default;
        _finish = default;
        _allocatedStart = 0;
        _allocatedEnd = 0;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool TryPopBack(out T result)
    {
        if (Count == 0)
        {
            result = default;
            return false;
        }

        result = PopBack();
        return true;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool TryPopFront(out T result)
    {
        if (Count == 0)
        {
            result = default;
            return false;
        }

        result = PopFront();
        return true;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool TryPeekBack(out T result)
    {
        if (Count == 0)
        {
            result = default;
            return false;
        }

        result = Back;
        return true;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool TryPeekFront(out T result)
    {
        if (Count == 0)
        {
            result = default;
            return false;
        }

        result = Front;
        return true;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool Contains(T item) => IndexOf(item) >= 0;

    public T[] ToArray()
    {
        int count = Count;
        if (count == 0) return Array.Empty<T>();
        var result = new T[count];
        CopyTo(result.AsSpan());
        return result;
    }

    public void CopyTo(T[] array, int arrayIndex = 0)
    {
        if (array == null) throw new ArgumentNullException(nameof(array));
        int remaining = Count;
        if (arrayIndex < 0 || arrayIndex > array.Length - remaining)
            throw new ArgumentOutOfRangeException(nameof(arrayIndex));

        // Array.Copy also supports covariant destination arrays.
        int first = _start.CurIndex;
        for (int i = _start.NodeIndex; remaining > 0; i++)
        {
            int length = Math.Min(remaining, _blockSize - first);
            Array.Copy(_map[i], first, array, arrayIndex, length);
            arrayIndex += length;
            remaining -= length;
            first = 0;
        }
    }

    public void CopyTo(Span<T> destination)
    {
        int remaining = Count;
        if (destination.Length < remaining)
            throw new ArgumentException("Destination span is too small", nameof(destination));
        int first = _start.CurIndex;
        for (int i = _start.NodeIndex; remaining > 0; i++)
        {
            int length = Math.Min(remaining, _blockSize - first);
            _map[i].AsSpan(first, length).CopyTo(destination);
            destination = destination.Slice(length);
            remaining -= length;
            first = 0;
        }
    }

    public bool TryGetSpan(out Span<T> span)
    {
        if (Count == 0)
        {
            span = Span<T>.Empty;
            return true;
        }

        if (_start.NodeIndex == _finish.NodeIndex)
        {
            int length = _finish.CurIndex - _start.CurIndex;
            span = new Span<T>(_map[_start.NodeIndex], _start.CurIndex, length);
            return true;
        }

        span = default;
        return false;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public int IndexOf(T item)
    {
        var comparer = EqualityComparer<T>.Default;
        int index = 0;
        int cur = _start.CurIndex;
        int node = _start.NodeIndex;
        int last = _start.LastIndex;
        int finishCur = _finish.CurIndex;
        int finishNode = _finish.NodeIndex;

        while (node != finishNode || cur != finishCur)
        {
            if (comparer.Equals(_map[node][cur], item))
                return index;

            index++;
            if (++cur == last)
            {
                node++;
                cur = 0;
                last = _blockSize;
            }
        }

        return -1;
    }

    public int LastIndexOf(T item)
    {
        int count = Count;
        if (count == 0) return -1;

        var comparer = EqualityComparer<T>.Default;

        for (int i = count - 1; i >= 0; i--)
        {
            if (comparer.Equals(this[i], item))
                return i;
        }

        return -1;
    }

    public int FindIndex(Func<T, bool> predicate)
    {
        if (predicate == null)
            throw new ArgumentNullException(nameof(predicate));

        int index = 0;
        int cur = _start.CurIndex;
        int node = _start.NodeIndex;
        int last = _start.LastIndex;
        int finishCur = _finish.CurIndex;
        int finishNode = _finish.NodeIndex;

        while (node != finishNode || cur != finishCur)
        {
            if (predicate(_map[node][cur]))
                return index;

            index++;
            if (++cur == last)
            {
                node++;
                cur = 0;
                last = _blockSize;
            }
        }

        return -1;
    }

    public bool TryFind(Func<T, bool> predicate, out T result)
    {
        if (predicate == null)
            throw new ArgumentNullException(nameof(predicate));

        int cur = _start.CurIndex;
        int node = _start.NodeIndex;
        int last = _start.LastIndex;
        int finishCur = _finish.CurIndex;
        int finishNode = _finish.NodeIndex;

        while (node != finishNode || cur != finishCur)
        {
            if (predicate(_map[node][cur]))
            {
                result = _map[node][cur];
                return true;
            }

            if (++cur == last)
            {
                node++;
                cur = 0;
                last = _blockSize;
            }
        }

        result = default;
        return false;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool Exists(Func<T, bool> predicate)
    {
        return FindIndex(predicate) >= 0;
    }

    public bool TrueForAll(Func<T, bool> predicate)
    {
        if (predicate == null)
            throw new ArgumentNullException(nameof(predicate));

        int cur = _start.CurIndex;
        int node = _start.NodeIndex;
        int last = _start.LastIndex;
        int finishCur = _finish.CurIndex;
        int finishNode = _finish.NodeIndex;

        while (node != finishNode || cur != finishCur)
        {
            if (!predicate(_map[node][cur]))
                return false;

            if (++cur == last)
            {
                node++;
                cur = 0;
                last = _blockSize;
            }
        }

        return true;
    }

    public void AddRange(ReadOnlySpan<T> items)
    {
        for (int i = 0; i < items.Length; i++)
            PushBack(items[i]);
    }

    public void AddRangeFast(ReadOnlySpan<T> items)
    {
        for (int i = 0; i < items.Length; i++)
            PushBackFast(items[i]);
    }

    public void Insert(int index, T item)
    {
        int count = Count;
        if (index < 0 || index > count)
            throw new ArgumentOutOfRangeException(nameof(index));

        if (index == 0)
        {
            PushFront(item);
            return;
        }

        if (index == count)
        {
            PushBack(item);
            return;
        }

        if (index <= count / 2)
        {

            PushFront(Front);
            for (int i = 0; i < index; i++)
                this[i] = this[i + 1];
            this[index] = item;
        }
        else
        {

            PushBack(Back);
            for (int i = count - 1; i > index; i--)
                this[i] = this[i - 1];
            this[index] = item;
        }
    }

    public bool Remove(T item)
    {
        int index = IndexOf(item);
        if (index < 0) return false;

        RemoveAt(index);
        return true;
    }

    public void RemoveAt(int index)
    {
        int count = Count;
        if (index < 0 || index >= count)
            throw new ArgumentOutOfRangeException(nameof(index));

        if (index < count / 2)
        {

            for (int i = index; i > 0; i--)
                this[i] = this[i - 1];
            PopFront();
        }
        else
        {

            for (int i = index; i < count - 1; i++)
                this[i] = this[i + 1];
            PopBack();
        }
    }

    public void RemoveRange(int index, int count)
    {
        int size = Count;
        if (index < 0 || count < 0 || index > size - count)
            throw new ArgumentOutOfRangeException();

        if (count == 0) return;

        if (index < size - index - count)
        {
            for (int i = index - 1; i >= 0; i--) this[i + count] = this[i];
            RemoveFrontFast(count);
        }
        else
        {
            for (int i = index + count; i < size; i++) this[i - count] = this[i];
            RemoveBackFast(count);
        }
    }

    public int RemoveAll(Func<T, bool> predicate)
    {
        if (predicate == null)
            throw new ArgumentNullException(nameof(predicate));

        int removed = 0;
        int writeIndex = 0;
        int count = Count;

        while (writeIndex < count && !predicate(this[writeIndex]))
            writeIndex++;

        if (writeIndex == count)
            return 0;

        for (int readIndex = writeIndex + 1; readIndex < count; readIndex++)
        {
            T item = this[readIndex];
            if (!predicate(item))
            {
                this[writeIndex++] = item;
            }
            else
            {
                removed++;
            }
        }

        int toRemove = count - writeIndex;
        for (int i = 0; i < toRemove; i++)
            PopBack();

        return removed + 1;
    }

    public void Reverse()
    {
        int count = Count;
        for (int i = 0; i < count / 2; i++)
        {
            T temp = this[i];
            this[i] = this[count - i - 1];
            this[count - i - 1] = temp;
        }
    }

    public void Reverse(int index, int count)
    {
        if (index < 0 || count < 0 || index + count > Count)
            throw new ArgumentOutOfRangeException();

        for (int i = 0; i < count / 2; i++)
        {
            int left = index + i;
            int right = index + count - 1 - i;
            T temp = this[left];
            this[left] = this[right];
            this[right] = temp;
        }
    }

    public void Sort()
    {
        int count = Count;
        if (count <= 1) return;

        T[] array = ToArray();
        Array.Sort(array);

        for (int i = 0; i < count; i++)
            this[i] = array[i];
    }

    public void Sort(IComparer<T> comparer)
    {
        int count = Count;
        if (count <= 1) return;

        T[] array = ToArray();
        Array.Sort(array, comparer);

        for (int i = 0; i < count; i++)
            this[i] = array[i];
    }

    public void Sort(Comparison<T> comparison)
    {
        if (comparison == null)
            throw new ArgumentNullException(nameof(comparison));

        int count = Count;
        if (count <= 1) return;

        T[] array = ToArray();
        Array.Sort(array, comparison);

        for (int i = 0; i < count; i++)
            this[i] = array[i];
    }

    public int BinarySearch(T item)
    {
        return BinarySearch(item, Comparer<T>.Default);
    }

    public int BinarySearch(T item, IComparer<T> comparer)
    {
        if (comparer == null)
            throw new ArgumentNullException(nameof(comparer));

        int left = 0;
        int right = Count - 1;

        while (left <= right)
        {
            int mid = left + (right - left) / 2;
            int cmp = comparer.Compare(this[mid], item);

            if (cmp == 0)
                return mid;
            else if (cmp < 0)
                left = mid + 1;
            else
                right = mid - 1;
        }

        return ~left;
    }

    public void ForEach(Action<T> action)
    {
        if (action == null)
            throw new ArgumentNullException(nameof(action));

        int cur = _start.CurIndex;
        int node = _start.NodeIndex;
        int last = _start.LastIndex;
        int finishCur = _finish.CurIndex;
        int finishNode = _finish.NodeIndex;

        while (node != finishNode || cur != finishCur)
        {
            action(_map[node][cur]);

            if (++cur == last)
            {
                node++;
                cur = 0;
                last = _blockSize;
            }
        }
    }

    public List<T> FindAll(Func<T, bool> predicate)
    {
        if (predicate == null)
            throw new ArgumentNullException(nameof(predicate));

        var result = new List<T>();
        int cur = _start.CurIndex;
        int node = _start.NodeIndex;
        int last = _start.LastIndex;
        int finishCur = _finish.CurIndex;
        int finishNode = _finish.NodeIndex;

        while (node != finishNode || cur != finishCur)
        {
            if (predicate(_map[node][cur]))
                result.Add(_map[node][cur]);

            if (++cur == last)
            {
                node++;
                cur = 0;
                last = _blockSize;
            }
        }

        return result;
    }

    public LuminDeque<T> GetRange(int index, int count)
    {
        if (index < 0 || count < 0 || index + count > Count)
            throw new ArgumentOutOfRangeException();

        var result = new LuminDeque<T>(count);
        for (int i = 0; i < count; i++)
            result.PushBack(this[index + i]);

        return result;
    }

    public LuminDeque<TOutput> ConvertAll<TOutput>(Func<T, TOutput> converter)
    {
        if (converter == null)
            throw new ArgumentNullException(nameof(converter));

        int count = Count;
        var result = new LuminDeque<TOutput>(count);

        int cur = _start.CurIndex;
        int node = _start.NodeIndex;
        int last = _start.LastIndex;
        int finishCur = _finish.CurIndex;
        int finishNode = _finish.NodeIndex;

        while (node != finishNode || cur != finishCur)
        {
            result.PushBack(converter(_map[node][cur]));

            if (++cur == last)
            {
                node++;
                cur = 0;
                last = _blockSize;
            }
        }

        return result;
    }

    public void TrimExcess()
    {
        if (_mapSize == 0) return;
        int used = _finish.NodeIndex - _start.NodeIndex + 1;
        int size = Math.Max(INITIAL_MAP_SIZE, used + 2);
        if (size < _mapSize)
        {
            _allocatedStart = _start.NodeIndex;
            _allocatedEnd = _finish.NodeIndex + 1;
            MoveBlocks(size);
        }
        else
        {
            Array.Clear(_map, _allocatedStart, _start.NodeIndex - _allocatedStart);
            Array.Clear(_map, _finish.NodeIndex + 1, _allocatedEnd - _finish.NodeIndex - 1);
            _allocatedStart = _start.NodeIndex;
            _allocatedEnd = _finish.NodeIndex + 1;
        }
        if (Count == 0) ResetToCenter();
    }

    public void EnsureCapacity(int capacity)
    {
        int currentCapacity = _mapSize * _blockSize;
        if (capacity > currentCapacity)
        {
            Reserve(capacity);
        }
    }

    public LuminDeque<T> Take(int count)
    {
        int actualCount = Math.Min(count, Count);
        if (actualCount <= 0)
            return new LuminDeque<T>();

        return GetRange(0, actualCount);
    }

    public LuminDeque<T> Skip(int count)
    {
        int totalCount = Count;
        if (count >= totalCount)
            return new LuminDeque<T>();

        int takeCount = totalCount - count;
        return GetRange(count, takeCount);
    }

    public LuminDeque<T> Where(Func<T, bool> predicate)
    {
        if (predicate == null)
            throw new ArgumentNullException(nameof(predicate));

        var result = new LuminDeque<T>();
        int cur = _start.CurIndex;
        int node = _start.NodeIndex;
        int last = _start.LastIndex;
        int finishCur = _finish.CurIndex;
        int finishNode = _finish.NodeIndex;

        while (node != finishNode || cur != finishCur)
        {
            if (predicate(_map[node][cur]))
                result.PushBack(_map[node][cur]);

            if (++cur == last)
            {
                node++;
                cur = 0;
                last = _blockSize;
            }
        }

        return result;
    }

    public LuminDeque<TResult> Select<TResult>(Func<T, TResult> selector)
    {
        if (selector == null) throw new ArgumentNullException(nameof(selector));
        return ConvertAll(selector);
    }

    public int CountBy(Func<T, bool> predicate)
    {
        if (predicate == null)
            throw new ArgumentNullException(nameof(predicate));

        int count = 0;
        int cur = _start.CurIndex;
        int node = _start.NodeIndex;
        int last = _start.LastIndex;
        int finishCur = _finish.CurIndex;
        int finishNode = _finish.NodeIndex;

        while (node != finishNode || cur != finishCur)
        {
            if (predicate(_map[node][cur]))
                count++;

            if (++cur == last)
            {
                node++;
                cur = 0;
                last = _blockSize;
            }
        }

        return count;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool Any(Func<T, bool> predicate)
    {
        return Exists(predicate);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool Any()
    {
        return Count > 0;
    }

    public T FirstOrDefault()
    {
        return Count > 0 ? Front : default;
    }

    public T FirstOrDefault(Func<T, bool> predicate)
    {
        if (predicate == null)
            throw new ArgumentNullException(nameof(predicate));

        return TryFind(predicate, out T result) ? result : default;
    }

    public T LastOrDefault()
    {
        return Count > 0 ? Back : default;
    }

    public T LastOrDefault(Func<T, bool> predicate)
    {
        if (predicate == null)
            throw new ArgumentNullException(nameof(predicate));

        int count = Count;
        for (int i = count - 1; i >= 0; i--)
        {
            if (predicate(this[i]))
                return this[i];
        }

        return default;
    }

    public T ElementAtOrDefault(int index)
    {
        return (index >= 0 && index < Count) ? this[index] : default;
    }

    public TAccumulate Aggregate<TAccumulate>(TAccumulate seed, Func<TAccumulate, T, TAccumulate> func)
    {
        if (func == null)
            throw new ArgumentNullException(nameof(func));

        TAccumulate result = seed;
        int cur = _start.CurIndex;
        int node = _start.NodeIndex;
        int last = _start.LastIndex;
        int finishCur = _finish.CurIndex;
        int finishNode = _finish.NodeIndex;

        while (node != finishNode || cur != finishCur)
        {
            result = func(result, _map[node][cur]);

            if (++cur == last)
            {
                node++;
                cur = 0;
                last = _blockSize;
            }
        }

        return result;
    }

    public T Min()
    {
        int count = Count;
        if (count == 0)
            throw new InvalidOperationException("Deque is empty");

        var comparer = Comparer<T>.Default;
        T min = this[0];

        for (int i = 1; i < count; i++)
        {
            if (comparer.Compare(this[i], min) < 0)
                min = this[i];
        }

        return min;
    }

    public T Max()
    {
        int count = Count;
        if (count == 0)
            throw new InvalidOperationException("Deque is empty");

        var comparer = Comparer<T>.Default;
        T max = this[0];

        for (int i = 1; i < count; i++)
        {
            if (comparer.Compare(this[i], max) > 0)
                max = this[i];
        }

        return max;
    }

    public TResult Min<TResult>(Func<T, TResult> selector) where TResult : IComparable<TResult>
    {
        int count = Count;
        if (count == 0)
            throw new InvalidOperationException("Deque is empty");

        TResult min = selector(this[0]);

        for (int i = 1; i < count; i++)
        {
            TResult value = selector(this[i]);
            if (value.CompareTo(min) < 0)
                min = value;
        }

        return min;
    }

    public TResult Max<TResult>(Func<T, TResult> selector) where TResult : IComparable<TResult>
    {
        int count = Count;
        if (count == 0)
            throw new InvalidOperationException("Deque is empty");

        TResult max = selector(this[0]);

        for (int i = 1; i < count; i++)
        {
            TResult value = selector(this[i]);
            if (value.CompareTo(max) > 0)
                max = value;
        }

        return max;
    }

    public LuminDeque<T> Distinct()
    {
        var result = new LuminDeque<T>();
        var seen = new HashSet<T>();

        int cur = _start.CurIndex;
        int node = _start.NodeIndex;
        int last = _start.LastIndex;
        int finishCur = _finish.CurIndex;
        int finishNode = _finish.NodeIndex;

        while (node != finishNode || cur != finishCur)
        {
            if (seen.Add(_map[node][cur]))
                result.PushBack(_map[node][cur]);

            if (++cur == last)
            {
                node++;
                cur = 0;
                last = _blockSize;
            }
        }

        return result;
    }

    public LuminDeque<T> Concat(LuminDeque<T> other)
    {
        var result = new LuminDeque<T>(Count + other.Count);

        int cur = _start.CurIndex;
        int node = _start.NodeIndex;
        int last = _start.LastIndex;
        int finishCur = _finish.CurIndex;
        int finishNode = _finish.NodeIndex;

        while (node != finishNode || cur != finishCur)
        {
            result.PushBack(_map[node][cur]);

            if (++cur == last)
            {
                node++;
                cur = 0;
                last = _blockSize;
            }
        }

        cur = other._start.CurIndex;
        node = other._start.NodeIndex;
        last = other._start.LastIndex;
        finishCur = other._finish.CurIndex;
        finishNode = other._finish.NodeIndex;

        while (node != finishNode || cur != finishCur)
        {
            result.PushBack(other._map[node][cur]);

            if (++cur == last)
            {
                node++;
                cur = 0;
                last = other._blockSize;
            }
        }

        return result;
    }

    public void Fill(T value, int count)
    {
        if (count < 0)
            throw new ArgumentOutOfRangeException(nameof(count));

        for (int i = 0; i < count; i++)
            PushBack(value);
    }

    public void Swap(ref LuminDeque<T> other)
    {

        var temp = other._map;
        other._map = _map;
        _map = temp;
        (other._mapSize, _mapSize) = (_mapSize, other._mapSize);
        (other._start, _start) = (_start, other._start);
        (other._finish, _finish) = (_finish, other._finish);
        (other._allocatedStart, _allocatedStart) = (_allocatedStart, other._allocatedStart);
        (other._allocatedEnd, _allocatedEnd) = (_allocatedEnd, other._allocatedEnd);
    }

    public int Partition(Func<T, bool> predicate)
    {
        if (predicate == null)
            throw new ArgumentNullException(nameof(predicate));

        int count = Count;
        int writeIndex = 0;

        for (int readIndex = 0; readIndex < count; readIndex++)
        {
            if (predicate(this[readIndex]))
            {
                if (readIndex != writeIndex)
                {
                    T temp = this[writeIndex];
                    this[writeIndex] = this[readIndex];
                    this[readIndex] = temp;
                }

                writeIndex++;
            }
        }

        return writeIndex;
    }

    public void RemoveFrontFast(int count)
    {
        if (count < 0 || count > Count)
            throw new ArgumentOutOfRangeException(nameof(count));

        for (int i = 0; i < count; i++)
            PopFrontFast();
    }

    public void RemoveBackFast(int count)
    {
        if (count < 0 || count > Count)
            throw new ArgumentOutOfRangeException(nameof(count));

        for (int i = 0; i < count; i++)
            PopBackFast();
    }

    public LuminDeque<T> Clone()
    {
        return new LuminDeque<T>(this);
    }

    public List<T> ToList()
    {
        int count = Count;
        var list = new List<T>(count);

        for (int i = 0; i < count; i++)
            list.Add(this[i]);

        return list;
    }

    public HashSet<T> ToHashSet()
    {
        var set = new HashSet<T>();

        int cur = _start.CurIndex;
        int node = _start.NodeIndex;
        int last = _start.LastIndex;
        int finishCur = _finish.CurIndex;
        int finishNode = _finish.NodeIndex;

        while (node != finishNode || cur != finishCur)
        {
            set.Add(_map[node][cur]);

            if (++cur == last)
            {
                node++;
                cur = 0;
                last = _blockSize;
            }
        }

        return set;
    }

    public int Capacity
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get => _mapSize * _blockSize;
    }

    public int AllocatedBlocks
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get => _allocatedEnd - _allocatedStart;
    }

    public void Reserve(int capacity)
    {
        int currentCapacity = _mapSize * _blockSize;
        if (capacity <= currentCapacity) return;

        int blocksNeeded = (capacity + _blockSize - 1) / _blockSize;
        int newMapSize = Math.Max(_mapSize * 2, blocksNeeded + 2);

        MoveBlocks(newMapSize);
    }

    public Enumerator GetEnumerator() => new(this);

    IEnumerator<T> IEnumerable<T>.GetEnumerator() => GetEnumerator();

    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();

    public struct Enumerator : IEnumerator<T>
    {
        private readonly LuminDeque<T> _deque;
        private Iterator _current;
        private bool _started;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal Enumerator(LuminDeque<T> deque)
        {
            _deque = deque;
            _current = deque._start;
            _started = false;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public bool MoveNext()
        {
            if (!_started)
            {
                _started = true;
                return _current.CurIndex != _deque._finish.CurIndex ||
                       _current.NodeIndex != _deque._finish.NodeIndex;
            }

            _current.CurIndex++;
            if (_current.CurIndex == _current.LastIndex)
            {
                _current.SetNode(_current.NodeIndex + 1, _deque._blockSize);
                _current.CurIndex = _current.FirstIndex;
            }

            return _current.CurIndex != _deque._finish.CurIndex || _current.NodeIndex != _deque._finish.NodeIndex;
        }

        public T Current
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            get => _deque._map[_current.NodeIndex][_current.CurIndex];
        }

        object IEnumerator.Current => Current;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void Reset()
        {
            _current = _deque._start;
            _started = false;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void Dispose()
        {
        }
    }
}
