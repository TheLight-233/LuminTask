using System;
using System.Collections;
using System.Text;
using UnityEngine;

internal sealed class PhasedGameResidency
{
    private const int SampleWaves = 32;
    private const int BusyWaves = 512;
    private const int QuietWaves = 640;
    private const int ReturnWaves = 64;
    private const double PaceSeconds = 0.025;
    private readonly Gameplay _busy, _quiet;
    private readonly IEnumerator _steps;
    private readonly Sample[] _samples = new Sample[1 + (BusyWaves + QuietWaves + ReturnWaves) / SampleWaves];
    private int _sampleCount;
    private Gameplay _current;

    internal PhasedGameResidency(Transform scene, GameObject actorTemplate)
    {
        _busy = new Gameplay(32, scene, actorTemplate);
        _quiet = new Gameplay(1, scene, actorTemplate);
        _steps = Measure();
    }

    internal void Tick() => _current?.Tick();

    internal bool Advance() => _steps.MoveNext();

    private IEnumerator Measure()
    {
        yield return null;
        yield return null;
        double start = Time.realtimeSinceStartupAsDouble;
        Record("scene", 0, 0, start);
        for (int phase = 0; phase < 3; phase++)
        {
            bool quiet = phase == 1;
            _current = quiet ? _quiet : _busy;
            int expected = _current.ExpectedScore();
            int waves = quiet ? QuietWaves : phase == 0 ? BusyWaves : ReturnWaves;
            string label = quiet ? "quiet" : phase == 0 ? "busy" : "return";
            double phaseStart = Time.realtimeSinceStartupAsDouble;
            long checksum = 0;
            for (int wave = 1; wave <= waves; wave++)
            {
                double deadline = Time.realtimeSinceStartupAsDouble + 5;
                _current.Start();
                do
                {
                    yield return null;
                    if (Time.realtimeSinceStartupAsDouble >= deadline)
                        throw new InvalidOperationException("Phased wave did not complete.");
                } while (!_current.IsCompleted);
                int score = _current.Consume();
                if (score != expected) throw new InvalidOperationException("Phased wave checksum mismatch.");
                checksum += score;
                // Keep gameplay alive between waves and allow scheduled pool returns to run.
                yield return null;
                if (phase < 2)
                {
                    double next = phaseStart + wave * PaceSeconds;
                    while (Time.realtimeSinceStartupAsDouble < next) yield return null;
                }
                if (wave % SampleWaves == 0) Record(label, wave, checksum, start);
            }
        }
    }

    private void Record(string phase, int wave, long checksum, double start)
    {
        var sample = new Sample
        {
            Phase = phase,
            Milliseconds = (long)((Time.realtimeSinceStartupAsDouble - start) * 1000),
            Wave = wave,
            Checksum = checksum,
            Managed = GC.GetTotalMemory(false),
            Collections = GC.CollectionCount(0)
        };
#if BUSINESS_LUMIN && !BUSINESS_LUMIN_1
        sample.Storage = LuminThread.LuminTaskSource.GetStorageStatistics();
        if (sample.Storage.ActiveSlots != 0)
            throw new InvalidOperationException("Outstanding slots at a phased wave boundary.");
#endif
        _samples[_sampleCount++] = sample;
    }

    internal void Write(StringBuilder report)
    {
        report.AppendLine("residency_gc=default");
        report.AppendLine("residency_scope=32 actors every 25 ms, 1 actor every 25 ms, then 32 actors at normal speed; both scenes remain alive");
        report.AppendLine("phase,milliseconds,waves,checksum,managed_used_bytes,collections,lumin_active_slots,lumin_backed_slots,lumin_peak_active_slots,lumin_slot_bytes,lumin_directory_bytes,lumin_idle_bytes,lumin_index_bytes,lumin_scheduler_bytes");
        for (int i = 0; i < _sampleCount; i++)
        {
            var sample = _samples[i];
            report.Append(sample.Phase).Append(',').Append(sample.Milliseconds).Append(',').Append(sample.Wave)
                .Append(',').Append(sample.Checksum).Append(',').Append(sample.Managed).Append(',').Append(sample.Collections);
#if BUSINESS_LUMIN && !BUSINESS_LUMIN_1
            var storage = sample.Storage;
            report.Append(',').Append(storage.ActiveSlots).Append(',').Append(storage.BackedSlots)
                .Append(',').Append(storage.PeakActiveSlots).Append(',').Append(storage.SlotArrayBytes)
                .Append(',').Append(storage.DirectoryArrayBytes).Append(',').Append(storage.IdleObjectBytes)
                .Append(',').Append(storage.IdleIndexBytes).Append(',').Append(storage.SchedulerArrayBytes);
#else
            report.Append(",,,,,,,,");
#endif
            report.AppendLine();
        }
    }

    private struct Sample
    {
        internal string Phase;
        internal int Wave, Collections;
        internal long Milliseconds, Checksum, Managed;
#if BUSINESS_LUMIN && !BUSINESS_LUMIN_1
        internal LuminThread.LuminTaskStorageStatistics Storage;
#endif
    }
}
