#if !UNITY_WEBGL || UNITY_EDITOR
using System;
using System.Collections;
using System.Text;
using System.Threading;
using LuminTaskBenchmarks;
using UnityEngine;
using UnityEngine.Profiling;

#if BUSINESS_LUMIN
using Business = LuminTaskBenchmarks.LuminBusiness;
#elif BUSINESS_UNI
using Business = LuminTaskBenchmarks.UniBusiness;
#else
using Business = LuminTaskBenchmarks.TaskBusiness;
#endif

internal sealed class GameResidency
{
    private const int MaxOrdersPerFrame = 256;
    private readonly string _scenario;
    private readonly int _width, _windows, _batches, _expected;
    private readonly Business _business;
    private readonly BusinessScenario _manual;
    private readonly MiniGame _game;
    private readonly Gameplay _gameplay;
    private readonly IEnumerator _steps;
    private readonly PhasedGameResidency _phased;
    private readonly Record[] _records;

    internal GameResidency(string scenario, int width, int orders, int waves, int windows,
        Transform scene, GameObject actorTemplate)
    {
        _scenario = scenario;
        _width = width;
        _windows = windows;
        if (scenario == "PhasedGameBusiness")
        {
            _phased = new PhasedGameResidency(scene, actorTemplate);
            return;
        }
        _records = new Record[windows + 2];
        if (scenario == "GameWave")
        {
            _game = new MiniGame(width, scene, actorTemplate);
            _expected = _game.ExpectedScore();
            _batches = waves;
        }
        else if (scenario == "GameBusiness")
        {
            _gameplay = new Gameplay(width, scene, actorTemplate);
            _expected = _gameplay.ExpectedScore();
            _batches = waves;
        }
        else
        {
            if (!Enum.TryParse(scenario, out _manual) || _manual == BusinessScenario.Frame)
                throw new ArgumentException("Unknown residency scenario: " + scenario);
            _business = new Business(width);
            _expected = BusinessWorkload.Expected(_manual, width);
            _batches = orders / width;
        }
        _steps = Measure();
    }

    internal void Tick()
    {
        if (_phased != null) _phased.Tick();
        else if (_gameplay != null) _gameplay.Tick();
        else _game?.Tick();
    }

    // The caller advances one step per LateUpdate, after each library's Update.
    internal bool Advance() => _phased != null ? _phased.Advance() : _steps.MoveNext();

    private IEnumerator Measure()
    {
        yield return null;
        yield return null;
        _records[0].Sample();
        _records[0].RecordManagedCheckpoint(afterCollection: false);
        for (int window = 1; window < _records.Length; window++)
        {
            int collections = GC.CollectionCount(0);
            int lastCollections = collections;
            int firstFrame = Time.frameCount;
            long checksum = 0;
            for (int completed = 0; completed < _batches;)
            {
                if (_game != null)
                {
                    int startFrame = Time.frameCount;
                    _game.Start();
                    _game.VerifyPending();
                    for (int frame = 1; frame <= MiniGame.WaveFrames; frame++)
                    {
                        yield return null;
                        if (Time.frameCount != startFrame + frame)
                            throw new InvalidOperationException("Skipped a GameWave residency frame.");
                        if (frame < MiniGame.WaveFrames) _game.VerifyPending();
                    }
                    checksum += _game.Consume();
                    completed++;
                }
                else if (_gameplay != null)
                {
                    double deadline = Time.realtimeSinceStartupAsDouble + 5;
                    _gameplay.Start();
                    do
                    {
                        yield return null;
                        if (Time.realtimeSinceStartupAsDouble >= deadline)
                            throw new InvalidOperationException("GameBusiness residency wave did not complete.");
                    } while (!_gameplay.IsCompleted);
                    checksum += _gameplay.Consume();
                    // Sample after the previous frame's pool returns have run.
                    yield return null;
                    completed++;
                }
                else
                {
                    int count = Math.Min(MaxOrdersPerFrame / _width, _batches - completed);
                    checksum += RunManual(count, verifyFirst: window == 1 && completed == 0);
                    completed += count;
                }
                _records[window].Sample();
                int observedCollections = GC.CollectionCount(0);
                _records[window].RecordManagedCheckpoint(observedCollections != lastCollections);
                lastCollections = observedCollections;
                if (_business != null) yield return null;
            }
            if (checksum != (long)_expected * _batches)
                throw new InvalidOperationException("Residency checksum mismatch.");
            // Observe default GC and engine work through the end of the final frame.
            if (_game != null) yield return null;
            var record = _records[window];
            record.Sample();
            record.Collections = GC.CollectionCount(0) - collections;
            record.Frames = Time.frameCount - firstFrame;
            record.Checksum = checksum;
            _records[window] = record;
        }
    }

    private long RunManual(int count, bool verifyFirst)
    {
        var previous = SynchronizationContext.Current;
        SynchronizationContext.SetSynchronizationContext(null);
        try
        {
            long checksum = 0;
            for (int i = 0; i < count; i++)
                checksum += _business.Run(_manual, verifyFirst && i == 0);
            return checksum;
        }
        finally { SynchronizationContext.SetSynchronizationContext(previous); }
    }

    internal void Write(StringBuilder report)
    {
        if (_phased != null)
        {
            _phased.Write(report);
            return;
        }
#if BUSINESS_OWNED_MEMORY_DUMP
        if (_scenario == "GameBusiness")
            report.AppendLine("dump_owned_objects=" + LibraryMemoryDump.Capture());
#endif
        report.AppendLine("residency_gc=default");
        report.AppendLine("residency_scope=fresh process per scenario and width; post-batch or post-wave checkpoints; managed_used_bytes is the window end; peak is maximum observed per window");
        report.AppendLine("residency_scenario,width,phase,window,batches,collections,checksum,managed_used_bytes,managed_reserved_bytes,unity_reserved_bytes,working_set_bytes,private_bytes,peak_managed_used_bytes,peak_managed_reserved_bytes,peak_unity_reserved_bytes,peak_working_set_bytes,peak_private_bytes,lumin_active_slots,lumin_peak_active_slots,lumin_idle_object_bytes,lumin_idle_index_bytes,lumin_slot_array_bytes,lumin_directory_bytes,lumin_scheduler_bytes,managed_checkpoint_samples,managed_checkpoint_sum_bytes,managed_after_gc_samples,managed_after_gc_sum_bytes,frames");
        for (int i = 0; i < _records.Length; i++)
        {
            var sample = _records[i];
            string phase = i == 0 ? "baseline" : i == 1 ? "warmup" : "steady";
            report.Append(_scenario).Append(',').Append(_width).Append(',').Append(phase)
                .Append(',').Append(Math.Max(0, i - 1)).Append(',').Append(i == 0 ? 0 : _batches)
                .Append(',').Append(sample.Collections).Append(',').Append(sample.Checksum)
                .Append(',').Append(sample.ManagedUsed).Append(',').Append(sample.ManagedReserved)
                .Append(',').Append(sample.UnityReserved).Append(',').Append(sample.WorkingSet)
                .Append(',').Append(sample.Private).Append(',').Append(sample.PeakManagedUsed)
                .Append(',').Append(sample.PeakManagedReserved).Append(',').Append(sample.PeakUnityReserved)
                .Append(',').Append(sample.PeakWorkingSet).Append(',').Append(sample.PeakPrivate);
#if BUSINESS_LUMIN && !BUSINESS_LUMIN_1
            var storage = sample.Storage;
            report.Append(',').Append(storage.ActiveSlots).Append(',').Append(storage.PeakActiveSlots)
                .Append(',').Append(storage.IdleObjectBytes).Append(',').Append(storage.IdleIndexBytes)
                .Append(',').Append(storage.SlotArrayBytes).Append(',').Append(storage.DirectoryArrayBytes)
                .Append(',').Append(storage.SchedulerArrayBytes);
#else
            report.Append(",,,,,,,");
#endif
            report.Append(',').Append(sample.ManagedCheckpointSamples).Append(',').Append(sample.ManagedCheckpointSum)
                .Append(',').Append(sample.ManagedAfterGcSamples).Append(',').Append(sample.ManagedAfterGcSum)
                .Append(',').Append(sample.Frames).AppendLine();
        }
#if BUSINESS_UNI
        // Read counters after the final sample, leaving measurement checkpoints intact.
        foreach (var (type, size) in Cysharp.Threading.Tasks.TaskPool.GetCacheSizeInfo())
            if (size != 0) report.Append("unitask_pool=").Append(size).Append(' ').Append(type).AppendLine();
#endif
    }

    private struct Record
    {
        internal long ManagedUsed, ManagedReserved, UnityReserved, WorkingSet, Private;
        internal long PeakManagedUsed, PeakManagedReserved, PeakUnityReserved, PeakWorkingSet, PeakPrivate;
        internal long Checksum, ManagedCheckpointSum, ManagedAfterGcSum;
        internal int Collections, Frames, ManagedCheckpointSamples, ManagedAfterGcSamples;
#if BUSINESS_LUMIN && !BUSINESS_LUMIN_1
        internal LuminThread.LuminTaskStorageStatistics Storage;
#endif

        internal void RecordManagedCheckpoint(bool afterCollection)
        {
            ManagedCheckpointSamples++;
            ManagedCheckpointSum += ManagedUsed;
            if (afterCollection)
            {
                ManagedAfterGcSamples++;
                ManagedAfterGcSum += ManagedUsed;
            }
        }

        internal void Sample()
        {
            ManagedUsed = GC.GetTotalMemory(false);
            ManagedReserved = Profiler.GetMonoHeapSizeLong();
            UnityReserved = Profiler.GetTotalReservedMemoryLong();
            ProcessMemory.Snapshot(out WorkingSet, out Private);
            PeakManagedUsed = Math.Max(PeakManagedUsed, ManagedUsed);
            PeakManagedReserved = Math.Max(PeakManagedReserved, ManagedReserved);
            PeakUnityReserved = Math.Max(PeakUnityReserved, UnityReserved);
            if (WorkingSet < 0) PeakWorkingSet = WorkingSet;
            else PeakWorkingSet = Math.Max(PeakWorkingSet, WorkingSet);
            if (Private < 0) PeakPrivate = Private;
            else PeakPrivate = Math.Max(PeakPrivate, Private);
#if BUSINESS_LUMIN && !BUSINESS_LUMIN_1
            Storage = LuminThread.LuminTaskSource.GetStorageStatistics();
            if (Storage.ActiveSlots != 0)
                throw new InvalidOperationException("Residency snapshot has outstanding LuminTask slots.");
#elif BUSINESS_LUMIN_1
            if (LuminThread.LuminTaskBag.GetLiveCount() != 0)
                throw new InvalidOperationException("Residency snapshot has outstanding LuminTask slots.");
#endif
        }
    }
}
#endif
