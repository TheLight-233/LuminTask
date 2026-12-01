using System;
using UnityEngine;

#if BUSINESS_LUMIN
using LuminThread;
using Pending = LuminThread.LuminTask;
using ScoreTask = LuminThread.LuminTask<int>;
using VisualTask = LuminThread.LuminTask<GameplayVisual>;
using RouteTask = LuminThread.LuminTask<UnityEngine.Vector3>;
#elif BUSINESS_UNI
using Cysharp.Threading.Tasks;
using Pending = Cysharp.Threading.Tasks.UniTask;
using ScoreTask = Cysharp.Threading.Tasks.UniTask<int>;
using VisualTask = Cysharp.Threading.Tasks.UniTask<GameplayVisual>;
using RouteTask = Cysharp.Threading.Tasks.UniTask<UnityEngine.Vector3>;
#else
using System.Threading.Tasks;
using Pending = System.Threading.Tasks.Task;
using ScoreTask = System.Threading.Tasks.Task<int>;
using VisualTask = System.Threading.Tasks.Task<GameplayVisual>;
using RouteTask = System.Threading.Tasks.Task<UnityEngine.Vector3>;
#endif

internal readonly struct GameplayVisual
{
    internal readonly GameObject View;
    internal readonly Vector3 Scale;
    internal readonly int ScoreBonus;

    internal GameplayVisual(GameObject view, Vector3 scale, int scoreBonus)
    {
        View = view;
        Scale = scale;
        ScoreBonus = scoreBonus;
    }
}

// The actor wave models parallel visual preparation and spawn cooldown, then
// waits for input and advances the animation and score presentation over frames.
internal sealed class Gameplay
{
    private const int WavesPerCatalog = 16;
    private readonly int _expectedScore;
    private readonly Actor[] _actors;
    private readonly ScoreTask[] _results;
    private readonly Transform _scoreBar;
    private int _wavesToCatalogRefresh, _catalogScore;
    private bool _inFlight;

    internal Gameplay(int width, Transform scene, GameObject actorTemplate)
    {
        _actors = new Actor[width];
        _results = new ScoreTask[width];
        int expected = LuminBench.Workload.ExpectedScore;
        for (int i = 0; i < width; i++)
        {
            _actors[i] = new Actor(i, UnityEngine.Object.Instantiate(actorTemplate, scene));
            expected += ExpectedActorScore(i);
        }
        _expectedScore = expected;

        var scoreBar = UnityEngine.Object.Instantiate(actorTemplate, scene);
        scoreBar.SetActive(true);
        _scoreBar = scoreBar.transform;
        _scoreBar.localPosition = new Vector3(0, -4, 0);
        _scoreBar.localScale = new Vector3(0.1f, 0.2f, 1);
    }

    internal void Start()
    {
        if (_inFlight) throw new InvalidOperationException("The previous gameplay wave is still active.");
        if (_wavesToCatalogRefresh == 0)
        {
            // Load the region's catalog at wave boundaries before actor work starts.
            _catalogScore = LuminBench.Workload.Run();
            if (_catalogScore != LuminBench.Workload.ExpectedScore)
                throw new InvalidOperationException("The gameplay catalog returned an unexpected score.");
            _wavesToCatalogRefresh = WavesPerCatalog;
        }
        _wavesToCatalogRefresh--;
        _inFlight = true;
        int frame = Time.frameCount;
        for (int i = 0; i < _actors.Length; i++)
        {
            var actor = _actors[i];
            actor.StartFrame = frame;
            actor.FinishedFrame = -1;
            _results[i] = RunActor(actor);
        }
        VerifyPending();
    }

    internal void VerifyPending()
    {
        for (int i = 0; i < _results.Length; i++)
            if (_results[i].GetAwaiter().IsCompleted)
                throw new InvalidOperationException("An actor finished before the gameplay wave advanced.");
    }

    internal bool IsCompleted
    {
        get
        {
            if (!_inFlight) return false;
            for (int i = 0; i < _results.Length; i++)
                if (!_results[i].GetAwaiter().IsCompleted) return false;
            return true;
        }
    }

    internal int Consume()
    {
        if (!IsCompleted) throw new InvalidOperationException("The gameplay wave has pending actors.");
        int checksum = _catalogScore;
        for (int i = 0; i < _results.Length; i++)
        {
            var actor = _actors[i];
            int score = _results[i].GetAwaiter().GetResult();
            if (score != ExpectedActorScore(i) || actor.View.activeSelf || actor.FinishedFrame <= actor.StartFrame)
                throw new InvalidOperationException("An actor did not finish its gameplay sequence.");
            _results[i] = default;
            checksum += score;
        }
        _inFlight = false;
        _scoreBar.localScale = new Vector3(checksum / (float)(_expectedScore + _actors.Length), 0.2f, 1);
        return checksum;
    }

    internal int ExpectedScore() => _expectedScore;

    internal void Destroy()
    {
        if (_inFlight) throw new InvalidOperationException("Consume the gameplay wave before destroying its actors.");
        foreach (var actor in _actors) UnityEngine.Object.Destroy(actor.View);
        UnityEngine.Object.Destroy(_scoreBar.gameObject);
    }

    private async ScoreTask RunActor(Actor actor)
    {
        var visual = PrepareVisual(actor);
        var route = PrepareRoute(actor);
#if BUSINESS_LUMIN
        var (preparedVisual, position) = await LuminTask.WhenAll(visual, route);
#elif BUSINESS_UNI
        var (preparedVisual, position) = await UniTask.WhenAll(visual, route);
#else
        actor.Loads[0] = visual;
        actor.Loads[1] = route;
        await Task.WhenAll(actor.Loads);
        actor.Loads[0] = actor.Loads[1] = null;
        var preparedVisual = visual.GetAwaiter().GetResult();
        var position = route.GetAwaiter().GetResult();
#endif
        return await PlayActor(actor, preparedVisual, position);
    }

    private async VisualTask PrepareVisual(Actor actor)
    {
        await AfterFrames(actor, 1 + (actor.Index & 1));
        return new GameplayVisual(actor.View, Vector3.one * (1 + (actor.Index % 3) * 0.125f),
            VisualBonus(actor.Index));
    }

    private async RouteTask PrepareRoute(Actor actor)
    {
        await SpawnCooldown(actor);
        return new Vector3((actor.Index & 7) * 1.2f - 4.2f, (actor.Index >> 3) * 1.2f - 1.8f, 0);
    }

    private async Pending SpawnCooldown(Actor actor)
    {
        int milliseconds = 2 + actor.Index % 3;
#if BUSINESS_LUMIN
        await LuminTask.Delay(milliseconds, PlayerLoopTiming.Update);
#elif BUSINESS_UNI
        await UniTask.Delay(milliseconds, DelayType.Realtime, PlayerLoopTiming.Update);
#elif UNITY_WEBGL && !UNITY_EDITOR
        // Frame polling supplies the deadline where the player has no timer thread.
        await ScheduleDeadline(actor, milliseconds);
#else
        await Task.Delay(milliseconds);
#endif
    }

    private async ScoreTask PlayActor(Actor actor, GameplayVisual visual, Vector3 position)
    {
        actor.InputReadyFrame = Time.frameCount + 1 + (actor.Index & 1);
        await WaitForInput(actor);
        if (Time.frameCount < actor.InputReadyFrame || !ReferenceEquals(visual.View, actor.View))
            throw new InvalidOperationException("An actor spawned before its input and visual were ready.");

        var body = visual.View.transform;
        body.localPosition = position;
        body.localScale = visual.Scale;
        visual.View.SetActive(true);
        int combo = await AnimateActor(actor, body);
        visual.View.SetActive(false);
        actor.FinishedFrame = Time.frameCount;
        return (actor.Index + 1) * 11 + visual.ScoreBonus + combo;
    }

    private async ScoreTask AnimateActor(Actor actor, Transform body)
    {
        await AfterFrames(actor, 1);
        body.localPosition += new Vector3(0, 0.5f, 0);
        int charge = 1 + (actor.Index & 1);
        await AfterFrames(actor, charge);
        body.localPosition += new Vector3(charge * 0.25f, 0, 0);
        return charge * 3;
    }

    private static int VisualBonus(int index) => 5 + index % 3;

    private static int ExpectedActorScore(int index) => (index + 1) * 11 + VisualBonus(index) + (1 + (index & 1)) * 3;

    private static Pending AfterFrames(Actor actor, int frames)
    {
#if BUSINESS_LUMIN
        return LuminTask.DelayFrame(frames, PlayerLoopTiming.Update);
#elif BUSINESS_UNI
        return UniTask.DelayFrame(frames, PlayerLoopTiming.Update);
#else
        return Schedule(actor, Time.frameCount + frames);
#endif
    }

    private static Pending WaitForInput(Actor actor)
    {
#if BUSINESS_LUMIN
        return LuminTask.WaitUntil(actor, static state => Time.frameCount >= state.InputReadyFrame, PlayerLoopTiming.Update);
#elif BUSINESS_UNI
        return UniTask.WaitUntil(actor, static state => Time.frameCount >= state.InputReadyFrame, PlayerLoopTiming.Update);
#else
        return Schedule(actor, actor.InputReadyFrame);
#endif
    }

#if !BUSINESS_LUMIN && !BUSINESS_UNI
    private static Task Schedule(Actor actor, int frame)
    {
        if (actor.FrameWait != null) throw new InvalidOperationException("An actor already has a frame wait.");
        var source = new TaskCompletionSource<bool>();
        actor.FrameWait = source;
        actor.DueFrame = frame;
        return source.Task;
    }

#if UNITY_WEBGL && !UNITY_EDITOR
    private static Task ScheduleDeadline(Actor actor, int milliseconds)
    {
        if (actor.Timer != null) throw new InvalidOperationException("An actor already has a timer.");
        var source = new TaskCompletionSource<bool>();
        // The realtime deadline can overlap with the visual preparation wait.
        actor.Timer = source;
        actor.TimerDeadline = Time.realtimeSinceStartupAsDouble + milliseconds * 0.001;
        actor.TimerFrame = Time.frameCount + 1;
        return source.Task;
    }
#endif
#endif

    internal void Tick()
    {
#if !BUSINESS_LUMIN && !BUSINESS_UNI
        int frame = Time.frameCount;
        foreach (var actor in _actors)
        {
            var wait = actor.FrameWait;
            if (wait != null && frame >= actor.DueFrame)
            {
                actor.FrameWait = null;
                wait.SetResult(true);
            }
#if UNITY_WEBGL && !UNITY_EDITOR
            var timer = actor.Timer;
            if (timer != null && frame >= actor.TimerFrame && Time.realtimeSinceStartupAsDouble >= actor.TimerDeadline)
            {
                actor.Timer = null;
                timer.SetResult(true);
            }
#endif
        }
#endif
    }

    private sealed class Actor
    {
        internal readonly int Index;
        internal readonly GameObject View;
        internal int StartFrame, InputReadyFrame, FinishedFrame;
#if !BUSINESS_LUMIN && !BUSINESS_UNI
        internal readonly Task[] Loads = new Task[2];
        internal TaskCompletionSource<bool> FrameWait;
        internal int DueFrame;
#if UNITY_WEBGL && !UNITY_EDITOR
        internal TaskCompletionSource<bool> Timer;
        internal int TimerFrame;
        internal double TimerDeadline;
#endif
#endif

        internal Actor(int index, GameObject view)
        {
            Index = index;
            View = view;
        }
    }
}
