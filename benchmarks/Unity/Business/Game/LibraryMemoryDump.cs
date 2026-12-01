#if BUSINESS_OWNED_MEMORY_DUMP
using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using System.Runtime.CompilerServices;
#if BUSINESS_LUMIN_1
using System.Runtime.InteropServices;
#endif

#if BUSINESS_LUMIN
using LuminThread;
using LuminThread.Unity;
using LuminThread.Utility;
#else
using Cysharp.Threading.Tasks;
using UnityEngine.LowLevel;
#endif

// CDB saves the full dump at BeforeMark and records object addresses at Mark.
// IL2CPP's Win64 collector does not move the objects while the census runs.
internal sealed class LibraryMemoryDump
{
    private const int Idle = 1, Index = 2, Slots = 3, Loop = 4;
    private const BindingFlags Fields = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly;
    private static volatile object _markedObject;
    private static volatile int _marker;
    private readonly HashSet<object> _seen = new HashSet<object>(new ObjectIdentity());

    internal static int Capture()
    {
        BeforeMark();
        var census = new LibraryMemoryDump();
        census.ReadPools();
        census.ReadScheduler();
        _markedObject = null;
        return census._seen.Count;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void BeforeMark() => _marker = 0;

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void Mark(object instance, int category)
    {
        _markedObject = instance;
        _marker = category;
    }

    private bool Add(object instance, int category)
    {
        if (instance == null || !_seen.Add(instance)) return false;
        if (instance.GetType().IsValueType)
            throw new InvalidOperationException("A temporary boxed value reached the dump census.");
        Mark(instance, category);
        return true;
    }

    private static object Static(Type type, string name) =>
        (type.GetField(name, Fields | BindingFlags.Static) ??
            throw new MissingFieldException(type.FullName, name)).GetValue(null);

    private static object Read(object instance, string name, bool optional = false)
    {
        for (var type = instance.GetType(); type != null; type = type.BaseType)
        {
            var field = type.GetField(name, Fields | BindingFlags.Instance);
            if (field != null) return field.GetValue(instance);
        }
        if (optional) return null;
        throw new MissingFieldException(instance.GetType().FullName, name);
    }

    private void AddDelegateFields(object instance, int category)
    {
        for (var type = instance.GetType(); type != null; type = type.BaseType)
            foreach (var field in type.GetFields(Fields | BindingFlags.Instance))
                if (typeof(Delegate).IsAssignableFrom(field.FieldType))
                    AddDelegate(field.GetValue(instance) as Delegate, category);
    }

    private void AddDelegate(Delegate callback, int category)
    {
        if (Add(callback, category) && Read(callback, "delegates", optional: true) is Array delegates)
        {
            Add(delegates, category);
            foreach (Delegate item in delegates) AddDelegate(item, category);
        }
    }

#if BUSINESS_LUMIN_1
    private void ReadPools()
    {
        var bag = typeof(LuminTaskBag);
        AddArrayTree((Array)Static(bag, "_chunks"), Slots);
        AddArrayTree((Array)Static(bag, "_freeNextChunks"), Slots);
        Add(Static(bag, "_expandLock"), Slots);
        var cold = (Array)Static(bag, "_cold");
        Add(cold, Slots);
        foreach (var block in cold)
        {
            if (!Add(block, Slots)) continue;
            foreach (var field in block.GetType().GetFields(Fields | BindingFlags.Instance))
                if (field.FieldType.IsArray) AddArrayTree((Array)field.GetValue(block), Slots);
        }
        var timer = Static(bag, "_coldTrimTimer");
        if (Add(timer, Slots)) AddDelegateFields(timer, Slots);

        foreach (var pool in LegacyPoolTypes())
        {
            if (pool.Name == "StatePool`1")
            {
                AddLegacyNodes(Static(pool, "_fastItem"), "Next");
                AddLegacyNodes(Static(pool, "_overflow"), "Next");
            }
            else
            {
                // GameBusiness drives all state machines on this PlayerLoop thread.
                AddLegacyNodes(Static(pool, "_freeList"), "_next");
            }
        }
    }

    private void AddArrayTree(Array array, int category)
    {
        if (!Add(array, category) || !typeof(Array).IsAssignableFrom(array.GetType().GetElementType()))
            return;
        foreach (Array child in array) AddArrayTree(child, category);
    }

    private void AddLegacyNodes(object node, string next)
    {
        for (; node != null; node = Read(node, next))
        {
            if (!Add(node, Idle)) throw new InvalidOperationException("Duplicate LuminTask 1.0 cache node.");
            AddDelegateFields(node, Idle);
        }
    }

    private void ReadScheduler()
    {
        var strategies = (Array)Static(typeof(PlayerLoopHelper), "_strategies");
        var injected = typeof(UnityPlayerLoopInjector);
        Add(Static(injected, "s_strategies"), Loop);
        Add(Static(injected, "s_injectionPoints"), Loop);
        Add(strategies, Loop);
        foreach (var strategy in strategies)
        {
            if (!Add(strategy, Loop)) continue;
            Add(Read(strategy, "_initLock"), Loop);
            AddDelegate(Read(strategy, "UpdateDelegate", optional: true) as Delegate, Loop);
            AddLegacyQueue(Read(strategy, "_incomingTasks"));
            AddLegacyQueue(Read(strategy, "_continuations"));
            var active = Read(strategy, "_activeTasks");
            if (Add(active, Loop) && Read(active, "_items") is Array items && items.Length != 0)
                Add(items, Loop);
        }
    }

    private void AddLegacyQueue(object queue)
    {
        if (!Add(queue, Loop)) return;
        Add(Read(queue, "_crossSegmentLock"), Loop);
        for (var segment = Read(queue, "_head"); segment != null; segment = Read(segment, "_nextSegment"))
        {
            if (!Add(segment, Loop)) throw new InvalidOperationException("Duplicate legacy queue segment.");
            Add(Read(segment, "_slots"), Loop);
        }
    }

    // Enumerate initialized closed IL2CPP types after the dump so there is no
    // diagnostic registry retaining pool objects during the workload.
    private static List<IntPtr> _legacyClasses;

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate void ClassVisitor(IntPtr klass, IntPtr context);

    [DllImport("GameAssembly", CallingConvention = CallingConvention.Cdecl)]
    private static extern void il2cpp_class_for_each(ClassVisitor callback, IntPtr context);

    [DllImport("GameAssembly", CallingConvention = CallingConvention.Cdecl)]
    private static extern IntPtr il2cpp_class_get_name(IntPtr klass);

    [DllImport("GameAssembly", CallingConvention = CallingConvention.Cdecl)]
    private static extern IntPtr il2cpp_class_get_namespace(IntPtr klass);

    [DllImport("GameAssembly", CallingConvention = CallingConvention.Cdecl)]
    private static extern IntPtr il2cpp_class_get_type(IntPtr klass);

    [DllImport("GameAssembly", CallingConvention = CallingConvention.Cdecl)]
    private static extern IntPtr il2cpp_type_get_object(IntPtr type);

    [AOT.MonoPInvokeCallback(typeof(ClassVisitor))]
    private static void RecordLegacyClass(IntPtr klass, IntPtr context) => _legacyClasses.Add(klass);

    private static IEnumerable<Type> LegacyPoolTypes()
    {
        _legacyClasses = new List<IntPtr>();
        il2cpp_class_for_each(RecordLegacyClass, IntPtr.Zero);
        var classes = _legacyClasses;
        _legacyClasses = null;
        foreach (IntPtr klass in classes)
        {
            var name = Marshal.PtrToStringAnsi(il2cpp_class_get_name(klass));
            if (name != "StatePool`1" && name != "StateMachineBox`1") continue;
            var ns = Marshal.PtrToStringAnsi(il2cpp_class_get_namespace(klass));
            if (ns != "LuminThread.Utility" && ns != "LuminThread.CompilerServices") continue;
            var handle = il2cpp_type_get_object(il2cpp_class_get_type(klass));
            var type = Unsafe.As<IntPtr, Type>(ref handle);
            if (!type.ContainsGenericParameters) yield return type;
        }
    }
#elif BUSINESS_LUMIN
    private void ReadPools()
    {
        var cache = typeof(LuminTaskIdleCache);
        AddCacheNodes((ILuminCacheNode)Static(cache, "_first"));
        if (Static(cache, "_buckets") is Array buckets)
        {
            Add(buckets, Index);
            foreach (var bucket in buckets) AddCacheNodes((ILuminCacheNode)Read(bucket, "Head"));
        }

        var store = cache.Assembly.GetType("LuminThread.SlotStore", throwOnError: true);
        var directory = (Array)Static(store, "_directory");
        Add(directory, Slots);
        foreach (var entry in directory)
        {
            if (!Add(Read(entry, "Page"), Slots)) continue;
            var page = Read(entry, "Page");
            foreach (var field in page.GetType().GetFields(Fields | BindingFlags.Instance))
                if (field.FieldType.IsArray) Add(field.GetValue(page), Slots);
        }
    }

    private void AddCacheNodes(ILuminCacheNode node)
    {
        for (; node != null; node = node.CacheNext)
        {
            if (!Add(node, Idle)) throw new InvalidOperationException("Duplicate LuminTask cache node.");
            AddDelegateFields(node, Idle);
        }
    }

    private void ReadScheduler()
    {
        var strategies = (Array)Static(typeof(PlayerLoopHelper), "_strategies");
        var injected = typeof(UnityPlayerLoopInjector);
        Add(Static(injected, "s_strategies"), Loop);
        Add(Static(injected, "s_loopTypes"), Loop);
        Add(strategies, Loop);
        foreach (var strategy in strategies)
        {
            if (!Add(strategy, Loop)) continue;
            AddDelegate(Read(strategy, "UpdateDelegate", optional: true) as Delegate, Loop);
            var buffers = Read(strategy, "_buffers");
            if (!Add(buffers, Loop)) continue;
            Add(Read(buffers, "Active"), Loop);
            Add(Read(Read(buffers, "Incoming"), "_items"), Loop);
            Add(Read(Read(buffers, "Continuations"), "_items"), Loop);
        }
    }
#else
    private void ReadPools()
    {
        var sizes = (IDictionary)Static(typeof(TaskPool), "sizes");
        Add(sizes, Index);
        Add(Read(sizes, "_buckets"), Index);
        Add(Read(sizes, "_entries"), Index);
        foreach (Delegate getter in sizes.Values) AddDelegate(getter, Index);
        foreach (var (type, size) in TaskPool.GetCacheSizeInfo())
        {
            if (size == 0) continue;
            int count = 0;
            for (var node = Read(Static(type, "pool"), "root"); node != null; node = Read(node, "nextNode"))
            {
                if (!Add(node, Idle)) throw new InvalidOperationException("Duplicate UniTask cache node.");
                AddDelegateFields(node, Idle);
                count++;
            }
            if (count != size) throw new InvalidOperationException("UniTask pool size changed for " + type);
        }
    }

    private void ReadScheduler()
    {
        var helper = typeof(PlayerLoopHelper);
        foreach (var runner in ReadLoopArray(helper, "runners", "ThrowMarkerPlayerLoopRunner"))
        {
            Add(Read(runner, "loopItems"), Loop);
            Add(Read(runner, "runningAndQueueLock"), Loop);
            Add(Read(runner, "arrayLock"), Loop);
            AddDelegate((Delegate)Read(runner, "unhandledExceptionCallback"), Loop);
            var queue = Read(runner, "waitQueue");
            Add(queue, Loop);
            Add(Read(queue, "array"), Loop);
        }
        foreach (var queue in ReadLoopArray(helper, "yielders", "ThrowMarkerContinuationQueue"))
        {
            Add(Read(queue, "actionList"), Loop);
            Add(Read(queue, "waitingList"), Loop);
        }
        var context = typeof(UniTaskSynchronizationContext);
        Add(Static(context, "actionList"), Loop);
        Add(Static(context, "waitingList"), Loop);
        AddLoopDelegates(PlayerLoop.GetCurrentPlayerLoop());
    }

    private IEnumerable<object> ReadLoopArray(Type helper, string name, string marker)
    {
        var entries = (Array)Static(helper, name);
        Add(entries, Loop);
        foreach (var entry in entries)
            if (Add(entry, Loop)) yield return entry;
        var fallback = Static(helper, marker);
        if (Add(fallback, Loop)) yield return fallback;
    }

    private void AddLoopDelegates(PlayerLoopSystem system)
    {
        var type = system.type;
        if (type == typeof(UniTaskSynchronizationContext) || type?.DeclaringType == typeof(UniTaskLoopRunners))
            AddDelegate(system.updateDelegate, Loop);
        if (system.subSystemList != null)
            foreach (var child in system.subSystemList) AddLoopDelegates(child);
    }
#endif

    private sealed class ObjectIdentity : IEqualityComparer<object>
    {
        bool IEqualityComparer<object>.Equals(object x, object y) => ReferenceEquals(x, y);
        int IEqualityComparer<object>.GetHashCode(object instance) => RuntimeHelpers.GetHashCode(instance);
    }
}
#endif
