#if UNITY_2018_3_OR_NEWER
using System;
using System.Threading;
using LuminTaskBenchmarks;
using LuminThread;
using UnityEngine;
using UnityEngine.Scripting;

public sealed class BenchEntry : MonoBehaviour
{
    private async void Start()
    {
        try
        {
            int main = Thread.CurrentThread.ManagedThreadId;
            await LuminTask.Delay(32, PlayerLoopTiming.LastUpdate);
            if (Thread.CurrentThread.ManagedThreadId != main) throw new InvalidOperationException("Wrong loop thread.");
            using (var fixture = new OrderDepth())
            {
                foreach (bool cross in new[] { false, true })
                foreach (int depth in new[] { 0, 1, 2, 4, 8 })
                {
                    LuminTaskSource.Trim();
                    fixture.Measure(depth, cross, 128);
                    for (int i = 0; i < 5; i++)
                    {
                        var previous = GarbageCollector.GCMode;
                        string row;
                        try
                        {
                            GarbageCollector.GCMode = GarbageCollector.Mode.Disabled;
                            row = fixture.Measure(depth, cross, 256);
                        }
                        finally { GarbageCollector.GCMode = previous; }
                        Debug.Log("DEPTH " + row);
                    }
                }
            }
            Debug.Log("DEPTH_PASS");
            Application.Quit(0);
        }
        catch (Exception error) { Debug.LogException(error); Application.Quit(1); }
    }
}
#endif
