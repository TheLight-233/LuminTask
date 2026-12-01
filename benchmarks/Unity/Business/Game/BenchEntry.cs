using System;
#if UNITY_WEBGL && !UNITY_EDITOR
using System.Collections;
#endif
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text;
using System.Threading;
using LuminTaskBenchmarks;
using UnityEngine;
using UnityEngine.Scripting;

#if BUSINESS_LUMIN
using Business = LuminTaskBenchmarks.LuminBusiness;
#elif BUSINESS_UNI
using Business = LuminTaskBenchmarks.UniBusiness;
#else
using Business = LuminTaskBenchmarks.TaskBusiness;
#endif

public sealed class BenchEntry : MonoBehaviour
{
#if BUSINESS_LUMIN_1
    private const string Library = "LuminTask 1.0.7";
#elif BUSINESS_LUMIN
    private const string Library = "LuminTask";
#elif BUSINESS_UNI
    private const string Library = "UniTask";
#else
    private const string Library = "Task";
#endif
    private static readonly BusinessScenario[] ManualScenarios =
        { BusinessScenario.Order, BusinessScenario.Mixed, BusinessScenario.FanOut };
    private static readonly int[] Widths = { 1, 32 };
    private const int WaveTimeoutSeconds = 5;
    [SerializeField] private GameObject _actorTemplate;
    private readonly StringBuilder _report = new StringBuilder();
    private int _orders, _warmupOrders, _windows, _frameBatches, _warmupFrameBatches;
    private int _widthIndex, _frameBatch, _frameWindow, _startedFrame, _frameCollections;
    private int _observedFrames, _windowFrames, _consumedFrame = -1;
    private long _startedAt, _frameTicks, _frameChecksum;
    private long _waveUpdateTicks, _waveTailTicks, _waveWorkTicks;
    private long _windowUpdateTicks, _windowTailTicks, _windowWorkTicks;
    private long _startedLibraryUpdate, _startedLibraryTail, _windowLibraryUpdate, _windowLibraryTail;
    private bool _measureLibrary;
    private bool _frameInProgress, _running;
    private MiniGame _frameBusiness;
    private Gameplay _gameplay;
#if !UNITY_WEBGL || UNITY_EDITOR
    private GameResidency _residency;
#endif
#if UNITY_WEBGL && !UNITY_EDITOR
    private IEnumerator _webManual;
#endif

    private void Start()
    {
        try
        {
#if UNITY_WEBGL && !UNITY_EDITOR
            _orders = 4096;
            _warmupOrders = 2048;
#else
            _orders = ReadCount("-benchOrders", 160000);
            _warmupOrders = ReadCount("-benchWarmupOrders", 32000);
#endif
            _windows = ReadCount("-benchWindows", 5);
            _frameBatches = ReadCount("-benchFrameBatches", 24);
            _warmupFrameBatches = ReadCount("-benchWarmupFrameBatches", 4);
            if (_orders % 32 != 0 || _warmupOrders % 32 != 0)
                throw new ArgumentException("Order counts must be multiples of 32.");
            int targetFrameRate = ReadCount("-benchTargetFrameRate", -1);
            Application.targetFrameRate = targetFrameRate;
            QualitySettings.vSyncCount = 0;
            _report.AppendLine("library=" + Library);
            _report.AppendLine("unity=" + Application.unityVersion);
#if ENABLE_IL2CPP
            _report.AppendLine("backend=IL2CPP");
#else
            _report.AppendLine("backend=Mono");
#endif
            _report.AppendLine("cpu=" + SystemInfo.processorType);
            _report.AppendLine("cpu_threads=" + SystemInfo.processorCount);
            _report.AppendLine("system=" + SystemInfo.operatingSystem);
            _report.AppendLine("platform=" + Application.platform);
            _report.AppendLine("pointer_bytes=" + IntPtr.Size);
            _report.AppendLine("memory_mib=" + SystemInfo.systemMemorySize);
            _report.AppendLine("stopwatch_frequency=" + Stopwatch.Frequency);
            _report.AppendLine("target_frame_rate=" + targetFrameRate);
#if !UNITY_WEBGL || UNITY_EDITOR
            var residencyScenario = ReadArgument("-benchResidencyScenario");
            if (residencyScenario != null)
            {
                int width = ReadCount("-benchResidencyWidth", 1);
                if (width != 1 && width != 32) throw new ArgumentOutOfRangeException(nameof(width));
                _residency = new GameResidency(residencyScenario, width, _warmupOrders, _frameBatches,
                    _windows, transform, _actorTemplate);
                return;
            }
#endif
#if UNITY_WEBGL && !UNITY_EDITOR
            _report.AppendLine("allocation_metric=unavailable");
#else
            _report.AppendLine("allocation_metric=process heap delta with collection disabled");
#endif
            _report.AppendLine("active_time=wave start and consumption plus whole Update and PostLateUpdate subtrees including LastPostLateUpdate");
            _report.AppendLine("frame_workloads=GameWave three frames; GameBusiness actual frames until completion");
            _report.AppendLine("scenario,width,window,batches,ns_per_batch,collections,heap_bytes_per_batch,checksum,frames,active_ns_per_wave,update_ns_per_wave,post_late_update_ns_per_wave,start_consume_ns_per_wave,library_update_ns_per_wave,library_tail_ns_per_wave");
#if UNITY_WEBGL && !UNITY_EDITOR
            // Leave a frame boundary between windows so the browser can collect.
            _webManual = MeasureManual();
#else
            var previous = SynchronizationContext.Current;
            SynchronizationContext.SetSynchronizationContext(null);
            try { MeasureManual(); }
            finally { SynchronizationContext.SetSynchronizationContext(previous); }
            StartFrameBenchmark();
#endif
        }
        catch (Exception error) { Fail(error); }
    }

#if UNITY_WEBGL && !UNITY_EDITOR
    private IEnumerator MeasureManual()
#else
    private void MeasureManual()
#endif
    {
        foreach (int width in Widths)
        {
            using var business = new Business(width);
            foreach (var scenario in ManualScenarios)
            {
                int expected = BusinessWorkload.Expected(scenario, width);
                CheckChecksum(business.Run(scenario, verify: true), expected, 1);
                int batches = _orders / width;
                CheckChecksum(RunBatches(business, scenario, _warmupOrders / width), expected, _warmupOrders / width);
#if UNITY_WEBGL && !UNITY_EDITOR
                yield return null;
#endif
                for (int window = 1; window <= _windows; window++)
                {
                    int collections = GC.CollectionCount(0);
                    long start = Stopwatch.GetTimestamp();
                    long checksum = RunBatches(business, scenario, batches);
                    long elapsed = Stopwatch.GetTimestamp() - start;
                    CheckChecksum(checksum, expected, batches);
#if UNITY_WEBGL && !UNITY_EDITOR
                    yield return null;
#endif
                    WriteRow(scenario.ToString(), width, window, batches, elapsed, GC.CollectionCount(0) - collections, "", checksum, 0, "");
                }
#if !UNITY_WEBGL || UNITY_EDITOR
                MeasureHeap(business, scenario, width, expected);
#endif
            }
        }
    }

#if !UNITY_WEBGL || UNITY_EDITOR
    private void MeasureHeap(Business business, BusinessScenario scenario, int width, int expected)
    {
        int batches = _warmupOrders / width;
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();
        var previous = GarbageCollector.GCMode;
        long bytes, checksum;
        try
        {
            GarbageCollector.GCMode = GarbageCollector.Mode.Disabled;
            long before = GC.GetTotalMemory(false);
            checksum = RunBatches(business, scenario, batches);
            bytes = GC.GetTotalMemory(false) - before;
        }
        finally { GarbageCollector.GCMode = previous; }
        CheckChecksum(checksum, expected, batches);
        WriteRow(scenario.ToString(), width, 0, batches, 0, 0, Format((double)bytes / batches), checksum, 0, "");
    }
#endif

    private static long RunBatches(Business business, BusinessScenario scenario, int batches)
    {
        long checksum = 0;
        for (int i = 0; i < batches; i++)
            checksum += business.Run(scenario);
        return checksum;
    }

    private void Update()
    {
#if !UNITY_WEBGL || UNITY_EDITOR
        if (_residency != null)
        {
            try { _residency.Tick(); }
            catch (Exception error) { Fail(error); }
            return;
        }
#endif
#if UNITY_WEBGL && !UNITY_EDITOR
        if (_webManual != null)
        {
            var previous = SynchronizationContext.Current;
            SynchronizationContext.SetSynchronizationContext(null);
            try
            {
                if (!_webManual.MoveNext())
                {
                    _webManual = null;
                    StartFrameBenchmark();
                }
            }
            catch (Exception error) { Fail(error); }
            finally { SynchronizationContext.SetSynchronizationContext(previous); }
            return;
        }
#endif
        if (!_running) return;
        try
        {
            if (_gameplay != null) _gameplay.Tick();
            else _frameBusiness.Tick();
        }
        catch (Exception error) { Fail(error); }
    }

    private void StartFrameBenchmark()
    {
        _measureLibrary = Array.IndexOf(Environment.GetCommandLineArgs(), "-benchLoopTrace") >= 0;
        var callbacks = FrameTiming.Install(OnFrameComplete, _measureLibrary);
        if (_measureLibrary)
            _report.AppendLine($"library_loop_callbacks_per_frame={callbacks.Update},{callbacks.Tail}");
        _frameBusiness = new MiniGame(Widths[0], transform, _actorTemplate);
        _frameBatch = -_warmupFrameBatches;
        _running = true;
    }

    private void LateUpdate()
    {
#if !UNITY_WEBGL || UNITY_EDITOR
        if (_residency != null)
        {
            try
            {
                if (!_residency.Advance())
                {
                    _residency.Write(_report);
                    Finish();
                }
            }
            catch (Exception error) { Fail(error); }
            return;
        }
#endif
        if (!_running || !_frameInProgress) return;
        try
        {
            int frame = Time.frameCount;
            if (_gameplay != null)
            {
                if (!_gameplay.IsCompleted)
                {
                    if (Stopwatch.GetTimestamp() - _startedAt > WaveTimeoutSeconds * Stopwatch.Frequency)
                        throw new InvalidOperationException("GameBusiness wave did not complete.");
                    return;
                }
            }
            else
            {
                int frames = frame - _startedFrame;
                if (frames < MiniGame.WaveFrames)
                {
                    _frameBusiness.VerifyPending();
                    return;
                }
                if (frames != MiniGame.WaveFrames)
                    throw new InvalidOperationException("Unexpected GameWave consumption frame.");
            }
            if (_consumedFrame == frame) throw new InvalidOperationException("A wave was consumed twice in one frame.");
            long before = Stopwatch.GetTimestamp();
            int score = _gameplay != null ? _gameplay.Consume() : _frameBusiness.Consume();
            _waveWorkTicks += Stopwatch.GetTimestamp() - before;
            int expected = _gameplay != null ? _gameplay.ExpectedScore() : _frameBusiness.ExpectedScore();
            if (score != expected) throw new InvalidOperationException("Wave score mismatch.");
            _frameChecksum += score;
            _consumedFrame = frame;
        }
        catch (Exception error) { Fail(error); }
    }

    // Runs after the last PostLateUpdate subsystem. UniTask returns its IL2CPP
    // state-machine runner here after Consume scheduled that return in LateUpdate.
    private void OnFrameComplete(int frame, long tailTicks, long finishedAt)
    {
        if (!_running) return;
        try
        {
            if (_frameInProgress)
            {
                int frames = frame - _startedFrame;
                if (frames != ++_observedFrames || (_gameplay == null && frames > MiniGame.WaveFrames))
                    throw new InvalidOperationException("Skipped a frame benchmark observation.");
                _waveUpdateTicks += FrameTiming.UpdateElapsed(frame);
                _waveTailTicks += tailTicks;
                if (_consumedFrame != frame)
                {
                    if (_gameplay == null && frames == MiniGame.WaveFrames)
                        throw new InvalidOperationException("GameWave was not consumed before PostLateUpdate ended.");
                    return;
                }
                _frameTicks += finishedAt - _startedAt;
                _windowFrames += frames;
                _windowUpdateTicks += _waveUpdateTicks;
                _windowTailTicks += _waveTailTicks;
                _windowWorkTicks += _waveWorkTicks;
                if (_measureLibrary)
                {
                    _windowLibraryUpdate += FrameTiming.LibraryUpdateTicks - _startedLibraryUpdate;
                    _windowLibraryTail += FrameTiming.LibraryTailTicks - _startedLibraryTail;
                }
                if (++_frameBatch == 0)
                    ResetFrameWindow();
                if (_frameBatch == _frameBatches)
                {
                    int width = Widths[_widthIndex];
                    WriteRow(_gameplay != null ? "GameBusiness" : "GameWave", width, ++_frameWindow, _frameBatches, _frameTicks,
                        GC.CollectionCount(0) - _frameCollections, "", _frameChecksum, _windowFrames,
                        FormatFrameTicks(_windowUpdateTicks + _windowTailTicks + _windowWorkTicks),
                        FormatFrameTicks(_windowUpdateTicks), FormatFrameTicks(_windowTailTicks), FormatFrameTicks(_windowWorkTicks),
                        _measureLibrary ? FormatFrameTicks(_windowLibraryUpdate) : "",
                        _measureLibrary ? FormatFrameTicks(_windowLibraryTail) : "");
                    if (_frameWindow == _windows)
                    {
                        if (!NextFrameCase()) return;
                        _frameWindow = 0;
                        _frameBatch = -_warmupFrameBatches;
                    }
                    ResetFrameWindow();
                }
            }
            _startedFrame = frame;
            _observedFrames = 0;
            _waveUpdateTicks = _waveTailTicks = 0;
            if (_measureLibrary)
            {
                _startedLibraryUpdate = FrameTiming.LibraryUpdateTicks;
                _startedLibraryTail = FrameTiming.LibraryTailTicks;
            }
            _startedAt = Stopwatch.GetTimestamp();
            if (_gameplay != null) _gameplay.Start();
            else _frameBusiness.Start();
            _waveWorkTicks = Stopwatch.GetTimestamp() - _startedAt;
            if (_gameplay == null) _frameBusiness.VerifyPending();
            _frameInProgress = true;
        }
        catch (Exception error) { Fail(error); }
    }

    private bool NextFrameCase()
    {
        _widthIndex++;
        if (_gameplay != null)
        {
            if (_widthIndex == Widths.Length)
            {
                Finish();
                return false;
            }
            _gameplay.Destroy();
            _gameplay = new Gameplay(Widths[_widthIndex], transform, _actorTemplate);
            return true;
        }

        _frameBusiness.Destroy();
        if (_widthIndex == Widths.Length)
        {
            _widthIndex = 0;
            _frameBusiness = null;
            _gameplay = new Gameplay(Widths[0], transform, _actorTemplate);
        }
        else
        {
            _frameBusiness = new MiniGame(Widths[_widthIndex], transform, _actorTemplate);
        }
        return true;
    }

    private void ResetFrameWindow()
    {
        if (_frameBatch > 0) _frameBatch = 0;
        _frameTicks = _frameChecksum = 0;
        _windowFrames = 0;
        _windowUpdateTicks = _windowTailTicks = _windowWorkTicks = 0;
        _windowLibraryUpdate = _windowLibraryTail = 0;
        _frameCollections = GC.CollectionCount(0);
    }

    private void WriteRow(string scenario, int width, int window, int batches, long ticks,
        int collections, string bytes, long checksum, int frames, string active,
        string update = "", string postLateUpdate = "", string startConsume = "", string libraryUpdate = "", string libraryTail = "")
    {
        _report.Append(scenario).Append(',').Append(width).Append(',').Append(window).Append(',')
            .Append(batches).Append(',').Append(window == 0 ? "" : Format(ticks * 1e9 / Stopwatch.Frequency / batches))
            .Append(',').Append(collections).Append(',').Append(bytes).Append(',').Append(checksum)
            .Append(',').Append(frames).Append(',').Append(active)
            .Append(',').Append(update).Append(',').Append(postLateUpdate).Append(',').Append(startConsume)
            .Append(',').Append(libraryUpdate).Append(',').Append(libraryTail).AppendLine();
    }

    private string FormatFrameTicks(long ticks) => Format(ticks * 1e9 / Stopwatch.Frequency / _frameBatches);

    private void Finish()
    {
#if BUSINESS_LUMIN
        int live = LuminThread.LuminTaskBag.GetLiveCount();
        _report.AppendLine("live=" + live);
        if (live != 0) throw new InvalidOperationException("LuminTask slots remain active.");
#endif
        _report.AppendLine("status=passed");
        Publish(0);
    }

    private void Fail(Exception error)
    {
        _report.AppendLine("error=" + error);
        Publish(1);
    }

    private void Publish(int exitCode)
    {
        _running = false;
#if !UNITY_WEBGL || UNITY_EDITOR
        _residency = null;
#endif
#if UNITY_WEBGL && !UNITY_EDITOR
        (_webManual as IDisposable)?.Dispose();
        _webManual = null;
#endif
#if !UNITY_WEBGL || UNITY_EDITOR
        var output = ReadArgument("-benchOut") ?? Path.Combine(Application.persistentDataPath, "unity-business.txt");
        File.WriteAllText(output, _report.ToString());
#endif
        UnityEngine.Debug.Log("UNITY_BUSINESS_REPORT\n" + _report);
        Application.Quit(exitCode);
    }

    private static void CheckChecksum(long actual, int expected, int batches)
    {
        if (actual != (long)expected * batches)
            throw new InvalidOperationException("Manual workload checksum mismatch.");
    }

    private static string Format(double value) => value.ToString("F4", CultureInfo.InvariantCulture);

    private static int ReadCount(string key, int fallback)
    {
        var value = ReadArgument(key);
        if (value == null) return fallback;
        if (int.TryParse(value, out int parsed) && parsed > 0) return parsed;
        throw new ArgumentException("Expected a positive count for " + key);
    }

    private static string ReadArgument(string key)
    {
#if UNITY_WEBGL && !UNITY_EDITOR
        return null;
#else
        var args = Environment.GetCommandLineArgs();
        int index = Array.IndexOf(args, key);
        return index >= 0 && index + 1 < args.Length ? args[index + 1] : null;
#endif
    }
}
