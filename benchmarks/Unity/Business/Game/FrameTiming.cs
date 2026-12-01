using System;
using System.Diagnostics;
using UnityEngine;
using UnityEngine.LowLevel;

// Bracket two subtrees after each library installs its PlayerLoop.
internal static class FrameTiming
{
    private static long _updateStart, _updateElapsed, _postLateUpdateStart;
    private static int _updateFrame = -1;
    private static Action<int, long, long> _frameComplete;
    internal static long LibraryUpdateTicks { get; private set; }
    internal static long LibraryTailTicks { get; private set; }

    private static void BeginUpdate() => _updateStart = Stopwatch.GetTimestamp();

    private static void EndUpdate()
    {
        _updateElapsed = Stopwatch.GetTimestamp() - _updateStart;
        _updateFrame = Time.frameCount;
    }

    private static void BeginPostLateUpdate() => _postLateUpdateStart = Stopwatch.GetTimestamp();

    private static void EndPostLateUpdate()
    {
        long finishedAt = Stopwatch.GetTimestamp();
        _frameComplete(Time.frameCount, finishedAt - _postLateUpdateStart, finishedAt);
    }

    internal static long UpdateElapsed(int frame)
    {
        if (_updateFrame != frame) throw new InvalidOperationException("Unity Update timing probe did not run.");
        return _updateElapsed;
    }

    internal static (int Update, int Tail) Install(Action<int, long, long> frameComplete, bool measureLibrary)
    {
        var loop = PlayerLoop.GetCurrentPlayerLoop();
        var groups = loop.subSystemList;
        int update = Wrap(groups, typeof(UnityEngine.PlayerLoop.Update), BeginUpdate, EndUpdate, measureLibrary, update: true);
        int tail = Wrap(groups, typeof(UnityEngine.PlayerLoop.PostLateUpdate), BeginPostLateUpdate, EndPostLateUpdate, measureLibrary, update: false);
#if BUSINESS_LUMIN || BUSINESS_UNI
        if (measureLibrary && (update == 0 || tail == 0))
            throw new InvalidOperationException("The benchmark library has missing PlayerLoop callbacks.");
#endif
        _frameComplete = frameComplete;
        PlayerLoop.SetPlayerLoop(loop);
        return (update, tail);
    }

    private static int Wrap(PlayerLoopSystem[] groups, Type phase,
        PlayerLoopSystem.UpdateFunction begin, PlayerLoopSystem.UpdateFunction end, bool measureLibrary, bool update)
    {
        int index = Array.FindIndex(groups, system => system.type == phase);
        if (index < 0) throw new InvalidOperationException("Unity player loop phase is missing: " + phase.Name);
        var previous = groups[index].subSystemList;
        var timed = new PlayerLoopSystem[previous.Length + 2];
        Array.Copy(previous, 0, timed, 1, previous.Length);
        timed[0] = new PlayerLoopSystem { type = typeof(FrameTiming), updateDelegate = begin };
        timed[timed.Length - 1] = new PlayerLoopSystem { type = typeof(FrameTiming), updateDelegate = end };
        int measured = 0;
        if (measureLibrary)
        {
            for (int i = 1; i <= previous.Length; i++)
            {
                var callback = timed[i].updateDelegate;
                if (callback == null || !IsLibraryCallback(timed[i].type)) continue;
                timed[i].updateDelegate = () => Measure(callback, update);
                measured++;
            }
        }
        groups[index].subSystemList = timed;
        return measured;
    }

    private static bool IsLibraryCallback(Type type)
    {
#if BUSINESS_LUMIN
        return type?.FullName == "LuminThread.Unity.UnityPlayerLoopInjector+LuminTaskPlayerLoopRunner";
#elif BUSINESS_UNI
        return type?.DeclaringType == typeof(Cysharp.Threading.Tasks.UniTaskLoopRunners) ||
            type?.FullName == "Cysharp.Threading.Tasks.UniTaskSynchronizationContext";
#else
        return false;
#endif
    }

    private static void Measure(PlayerLoopSystem.UpdateFunction callback, bool update)
    {
        long start = Stopwatch.GetTimestamp();
        callback();
        long elapsed = Stopwatch.GetTimestamp() - start;
        if (update) LibraryUpdateTicks += elapsed;
        else LibraryTailTicks += elapsed;
    }
}
