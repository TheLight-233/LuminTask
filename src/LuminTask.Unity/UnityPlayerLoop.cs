#if UNITY_2019_3_OR_NEWER
#define UNITY_PLAYERLOOP_V2
#endif

using System;
using Stopwatch = System.Diagnostics.Stopwatch;
using System.Threading;
using LuminThread;
using LuminThread.Interface;
using UnityEngine;
using UnityEngine.Scripting;

#if UNITY_PLAYERLOOP_V2
using UnityEngine.LowLevel;
using PlayerLoopType = UnityEngine.PlayerLoop;
#else
using UnityEngine.Experimental.LowLevel;
using PlayerLoopType = UnityEngine.Experimental.PlayerLoop;
#endif

#if UNITY_EDITOR
using UnityEditor;
#endif

namespace LuminThread.Unity
{
    /// <summary>
    /// Unity main-thread strategy. It consumes the same single AddAction ABI as every other
    /// strategy - a LuminTaskState plus a cached managed MoveNext - so this assembly contains no
    /// calli site for UnityLinker to analyze.
    /// </summary>
    internal sealed class UnityMainThreadPlayLoopStrategy : ManagedPlayerLoop
    {
        private static int s_maintenanceFrames;
        private static long s_lastMaintenance;
        internal readonly PlayerLoopSystem.UpdateFunction UpdateDelegate;
        internal UnityMainThreadPlayLoopStrategy(PlayerLoopTiming timing)
        {
            if (timing == PlayerLoopTiming.LastPostLateUpdate) UpdateDelegate = RunWithMaintenance;
            else UpdateDelegate = RunCore;
#if UNITY_WEBGL && !UNITY_EDITOR
            // Web players progress the default DotNet timing on the main thread.
            if (timing == PlayerLoopTiming.Update)
            {
                var fallback = new ManagedPlayerLoop();
                PlayerLoopHelper.SetStrategy(PlayerLoopTiming.DotNet, fallback);
                UpdateDelegate += fallback.RunCore;
            }
#endif
        }

        private void RunWithMaintenance()
        {
            RunCore();
            s_maintenanceFrames = (s_maintenanceFrames + 1) & 63;
            if (s_maintenanceFrames != 0) return;
            long now = Stopwatch.GetTimestamp();
            if (now - s_lastMaintenance < 5 * Stopwatch.Frequency) return;
            s_lastMaintenance = now;
            ReclaimIdleSlotPages();
        }
    }

    internal static class UnityPlayerLoopInjector
    {
        private sealed class LuminTaskPlayerLoopRunner { }

        // Unity phases match the first/last pairs in PlayerLoopTiming.
        private static readonly Type[] s_loopTypes =
        {
            typeof(PlayerLoopType.Initialization),
            typeof(PlayerLoopType.EarlyUpdate),
            typeof(PlayerLoopType.FixedUpdate),
            typeof(PlayerLoopType.PreUpdate),
            typeof(PlayerLoopType.Update),
            typeof(PlayerLoopType.PreLateUpdate),
            typeof(PlayerLoopType.PostLateUpdate),
#if UNITY_2020_2_OR_NEWER
            typeof(PlayerLoopType.TimeUpdate),
#endif
        };

        private static readonly UnityMainThreadPlayLoopStrategy[] s_strategies =
            new UnityMainThreadPlayLoopStrategy[s_loopTypes.Length * 2];

        private static int s_initialized;
#if UNITY_EDITOR
        [InitializeOnLoadMethod]
        private static void RegisterEditorCallbacks()
        {
            EditorApplication.playModeStateChanged -= OnPlayModeStateChanged;
            EditorApplication.playModeStateChanged += OnPlayModeStateChanged;
        }
#endif


#if UNITY_2020_1_OR_NEWER
        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.AfterAssembliesLoaded)]
#else
        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.BeforeSceneLoad)]
#endif
        private static void Initialize()
        {
            if (Interlocked.Exchange(ref s_initialized, 1) != 0)
                return;

            // Frame-loop scheduling is the natural Unity default; APIs whose timing argument is
            // omitted resolve through this field. Applications may override it during startup.
            if (PlayerLoopHelper.DefaultTiming == PlayerLoopTiming.DotNet)
                PlayerLoopHelper.DefaultTiming = PlayerLoopTiming.Update;

            try
            {
                if (SynchronizationContext.Current != null)
                    PlayerLoopHelper.RegisterMainThread(SynchronizationContext.Current);
                for (var i = 0; i < s_strategies.Length; i++)
                {
                    var timing = (PlayerLoopTiming)i;
                    var strategy = new UnityMainThreadPlayLoopStrategy(timing);
                    s_strategies[i] = strategy;
                    PlayerLoopHelper.SetStrategy(timing, strategy);
                }

                var playerLoop = PlayerLoop.GetCurrentPlayerLoop();
                InjectPlayerLoopSystems(ref playerLoop);
                PlayerLoop.SetPlayerLoop(playerLoop);
                Application.lowMemory -= LuminTaskSource.Trim;
                Application.lowMemory += LuminTaskSource.Trim;

#if UNITY_EDITOR
                EditorApplication.playModeStateChanged -= OnPlayModeStateChanged;
                EditorApplication.playModeStateChanged += OnPlayModeStateChanged;
#endif
            }
            catch
            {
                ShutdownStrategies();
                Volatile.Write(ref s_initialized, 0);
                throw;
            }
        }

        private static void InjectPlayerLoopSystems(ref PlayerLoopSystem playerLoop)
        {
            var systems = playerLoop.subSystemList;
            if (systems == null || systems.Length == 0)
                return;

            systems = (PlayerLoopSystem[])systems.Clone();
            for (var systemIndex = 0; systemIndex < systems.Length; systemIndex++)
            {
                var system = systems[systemIndex];
                var phase = 0;
                while (phase < s_loopTypes.Length && s_loopTypes[phase] != system.type)
                    phase++;
                if (phase == s_loopTypes.Length)
                    continue;

                var oldSystems = system.subSystemList;
                var retainedCount = 0;
                if (oldSystems != null)
                {
                    for (var i = 0; i < oldSystems.Length; i++)
                    {
                        if (oldSystems[i].type != typeof(LuminTaskPlayerLoopRunner))
                            retainedCount++;
                    }
                }

                var newSystems = new PlayerLoopSystem[retainedCount + 2];
                var firstTiming = phase * 2;
                newSystems[0] = CreateRunner(s_strategies[firstTiming]);
                var writeIndex = 1;

                if (oldSystems != null)
                {
                    for (var i = 0; i < oldSystems.Length; i++)
                    {
                        if (oldSystems[i].type != typeof(LuminTaskPlayerLoopRunner))
                            newSystems[writeIndex++] = oldSystems[i];
                    }
                }

                newSystems[writeIndex] = CreateRunner(s_strategies[firstTiming + 1]);

                system.subSystemList = newSystems;
                systems[systemIndex] = system;
            }

            playerLoop.subSystemList = systems;
        }

        private static PlayerLoopSystem CreateRunner(UnityMainThreadPlayLoopStrategy strategy)
        {
            return new PlayerLoopSystem
            {
                type = typeof(LuminTaskPlayerLoopRunner),
                updateDelegate = strategy.UpdateDelegate
            };
        }

#if UNITY_EDITOR
        private static void OnPlayModeStateChanged(PlayModeStateChange state)
        {
            if (state == PlayModeStateChange.EnteredPlayMode)
            {
                Initialize();
                return;
            }

            if (state != PlayModeStateChange.ExitingPlayMode)
                return;

            var playerLoop = PlayerLoop.GetCurrentPlayerLoop();
            RemovePlayerLoopSystems(ref playerLoop);
            PlayerLoop.SetPlayerLoop(playerLoop);

            ShutdownStrategies();
            Volatile.Write(ref s_initialized, 0);
        }

        private static void RemovePlayerLoopSystems(ref PlayerLoopSystem playerLoop)
        {
            var systems = playerLoop.subSystemList;
            if (systems == null)
                return;

            systems = (PlayerLoopSystem[])systems.Clone();
            for (var systemIndex = 0; systemIndex < systems.Length; systemIndex++)
            {
                var system = systems[systemIndex];
                var oldSystems = system.subSystemList;
                if (oldSystems == null)
                    continue;

                var retainedCount = 0;
                for (var i = 0; i < oldSystems.Length; i++)
                {
                    if (oldSystems[i].type != typeof(LuminTaskPlayerLoopRunner))
                        retainedCount++;
                }

                if (retainedCount == oldSystems.Length)
                    continue;

                var newSystems = new PlayerLoopSystem[retainedCount];
                var writeIndex = 0;
                for (var i = 0; i < oldSystems.Length; i++)
                {
                    if (oldSystems[i].type != typeof(LuminTaskPlayerLoopRunner))
                        newSystems[writeIndex++] = oldSystems[i];
                }

                system.subSystemList = newSystems;
                systems[systemIndex] = system;
            }

            playerLoop.subSystemList = systems;
        }
#endif

        private static void ShutdownStrategies()
        {
            Application.lowMemory -= LuminTaskSource.Trim;
            PlayerLoopHelper.UnregisterMainThread();
            for (var i = 0; i < s_strategies.Length; i++)
            {
                s_strategies[i]?.Dispose();
                s_strategies[i] = null;
            }
        }
    }
}
