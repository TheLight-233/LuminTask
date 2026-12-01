using System;
using UnityEngine;

#if BUSINESS_LUMIN
using LuminThread;
using Result = LuminThread.LuminTask<int>;
#elif BUSINESS_UNI
using Cysharp.Threading.Tasks;
using Result = Cysharp.Threading.Tasks.UniTask<int>;
#else
using System.Threading.Tasks;
using Result = System.Threading.Tasks.Task<int>;
#endif

// A wave starts in LateUpdate. Actors obtain their spawn slot in Update, move,
// and return to the pool once their animation frames finish.
internal sealed class MiniGame
{
    internal const int WaveFrames = 3;
    private readonly Result[] _results;
    private readonly GameObject[] _actors;
    private readonly Transform _scoreBar;
#if !BUSINESS_LUMIN && !BUSINESS_UNI
    private readonly TaskCompletionSource<bool>[] _pending;
    private readonly int[] _due;
#endif

    internal MiniGame(int width, Transform scene, GameObject actorTemplate)
    {
        _results = new Result[width];
        _actors = new GameObject[width];
#if !BUSINESS_LUMIN && !BUSINESS_UNI
        _pending = new TaskCompletionSource<bool>[width];
        _due = new int[width];
#endif
        for (int i = 0; i < width; i++)
        {
            _actors[i] = UnityEngine.Object.Instantiate(actorTemplate, scene);
        }
        var scoreBar = UnityEngine.Object.Instantiate(actorTemplate, scene);
        scoreBar.SetActive(true);
        _scoreBar = scoreBar.transform;
        _scoreBar.localPosition = new Vector3(0, -4, 0);
        _scoreBar.localScale = new Vector3(0.1f, 0.2f, 1);
    }

    internal void Start()
    {
        for (int i = 0; i < _results.Length; i++) _results[i] = Run(i);
    }

    internal void VerifyPending()
    {
        for (int i = 0; i < _results.Length; i++)
            if (_results[i].GetAwaiter().IsCompleted)
                throw new InvalidOperationException("Frame workload resumed too early.");
    }

    internal int Consume()
    {
        int checksum = 0;
        for (int i = 0; i < _results.Length; i++)
        {
            var awaiter = _results[i].GetAwaiter();
            if (!awaiter.IsCompleted)
                throw new InvalidOperationException("Frame workload missed its due frame.");
            checksum += awaiter.GetResult();
            _results[i] = default;
        }
        _scoreBar.localScale = new Vector3(checksum / (float)(_results.Length * _results.Length * 2), 0.2f, 1);
        return checksum;
    }

    internal int ExpectedScore()
    {
        int total = 0;
        for (int i = 0; i < _results.Length; i++) total += Score(i, FirstDelay(i));
        return total;
    }

    internal void Destroy()
    {
        foreach (var actor in _actors) UnityEngine.Object.Destroy(actor);
        UnityEngine.Object.Destroy(_scoreBar.gameObject);
    }

    private async Result Run(int index)
    {
        int first = FirstDelay(index);
        int second = WaveFrames - first;
#if BUSINESS_LUMIN
        await LuminTask.DelayFrame(first, PlayerLoopTiming.Update);
#elif BUSINESS_UNI
        await UniTask.DelayFrame(first, PlayerLoopTiming.Update);
#else
        await Schedule(index, first);
#endif
        var actor = _actors[index];
        var body = actor.transform;
        body.localPosition = new Vector3((index & 7) * 1.2f - 4.2f, (index >> 3) * 1.2f - 1.8f, 0);
        actor.SetActive(true);
#if BUSINESS_LUMIN
        await LuminTask.DelayFrame(second, PlayerLoopTiming.Update);
#elif BUSINESS_UNI
        await UniTask.DelayFrame(second, PlayerLoopTiming.Update);
#else
        await Schedule(index, second);
#endif
        body.localPosition += new Vector3(first * 0.25f, 0.5f, 0);
        actor.SetActive(false);
        return Score(index, first);
    }

    private static int FirstDelay(int index) => 1 + (index & 1);
    private static int Score(int index, int first) => (index + 1) * 11 + first * 3;

#if !BUSINESS_LUMIN && !BUSINESS_UNI
    // Task has no frame-delay API. A preallocated table maps one pending delay
    // per order to the Unity frame on which the real Task completes.
    private Task<bool> Schedule(int order, int frames)
    {
        var source = new TaskCompletionSource<bool>();
        _due[order] = Time.frameCount + frames;
        _pending[order] = source;
        return source.Task;
    }
#endif

    internal void Tick()
    {
#if !BUSINESS_LUMIN && !BUSINESS_UNI
        for (int i = 0; i < _pending.Length; i++)
        {
            var source = _pending[i];
            if (source == null || Time.frameCount < _due[i]) continue;
            _pending[i] = null;
            source.SetResult(true);
        }
#endif
    }
}
