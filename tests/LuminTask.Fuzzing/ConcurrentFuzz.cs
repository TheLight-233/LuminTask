using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using System.Text.Json;
using LuminThread;
using LuminThread.Utility;

internal static class ConcurrentFuzz
{
    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true };
    private static readonly string[] Actors = ["result", "alternate", "awaiter", "trim"];

    public static int Run(string[] args)
    {
        if (args is ["--replay", var casePath, ..] && args.Length <= 3)
            return Replay(casePath, args.Length == 3 ? int.Parse(args[2]) : 1);
        if (args is ["--regressions", var directory])
        {
            var fixtures = Directory.GetFiles(directory, "*.json").Order(StringComparer.Ordinal).ToArray();
            if (fixtures.Length == 0) throw new InvalidDataException("No regression schedules found.");
            foreach (string fixture in fixtures)
            {
                Console.WriteLine($"Replaying {Path.GetFileName(fixture)}");
                int result = Replay(fixture, 1);
                if (result != 0) return result;
            }
            return 0;
        }
        if (args is not ["--guided", var seedText, var iterationsText, var output])
            throw new ArgumentException("Usage: --guided <seed> <iterations> <output-directory> | --replay <case.json> [attempts] | --regressions <directory>");
        int seed = int.Parse(seedText);
        int iterations = int.Parse(iterationsText);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(iterations);
        Directory.CreateDirectory(output);

        var random = new Random(seed);
        var corpus = new List<Evidence>();
        var seen = new HashSet<string>();
        using var scheduler = new Scheduler();
        for (int i = 0; i < iterations; i++)
        {
            Plan plan = i < 6 ? SeedPlan(i) : Mutate(corpus[random.Next(corpus.Count)].Plan, random);
            var evidence = Exercise(plan, scheduler, seed, i);
            if (evidence.Error != null)
            {
                string file = Path.Combine(output, "failure.json");
                Save(file, evidence);
                Console.Error.WriteLine(evidence.Error);
                Console.Error.WriteLine($"Replay with --replay \"{file}\"");
                return 1;
            }

            if (i == 0) Save(Path.Combine(output, "example.json"), evidence);
            bool interesting = false;
            foreach (string feature in Features(evidence)) interesting |= seen.Add(feature);
            if (interesting) corpus.Add(evidence);
        }
        Save(Path.Combine(output, "corpus.json"), corpus);
        string[] covered = corpus.SelectMany(item => item.Edges.SelectMany(edges => edges)).Distinct().Order().ToArray();
        Save(Path.Combine(output, "coverage.json"), new { seed, iterations, cases = corpus.Count, features = seen.Count, covered });
        Console.WriteLine($"seed={seed} iterations={iterations} corpus={corpus.Count} features={seen.Count} branches={covered.Length}");
        Console.WriteLine(string.Join(", ", covered));
        if (iterations >= 6)
        {
            var missing = Enum.GetValues<RuntimeEdge>().Where(edge => edge != RuntimeEdge.PendingContention)
                .Select(edge => edge.ToString()).Except(covered).ToArray();
            if (missing.Length != 0)
            {
                Console.Error.WriteLine($"The seed schedules lost runtime coverage: {string.Join(", ", missing)}");
                return 1;
            }
        }
        return 0;
    }

    private static int Replay(string path, int attempts)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(attempts);
        var saved = JsonSerializer.Deserialize<Evidence>(File.ReadAllText(path), Json)
            ?? throw new InvalidDataException("Missing replay evidence.");
        using var scheduler = new Scheduler();
        for (int i = 0; i < attempts; i++)
        {
            var replayed = Exercise(saved.Plan, scheduler, saved.Seed, saved.Iteration);
            if (replayed.Error != null || i + 1 == attempts)
                Console.WriteLine(JsonSerializer.Serialize(replayed, Json));
            if (replayed.Error != null)
            {
                if (saved.Error != null && ErrorHeader(saved.Error) != ErrorHeader(replayed.Error))
                {
                    Console.Error.WriteLine("Replay failed with a different error.");
                    return 2;
                }
                return 1;
            }
            if (saved.Error == null && saved.Plan.ParallelAt < 0 && (saved.Winner != replayed.Winner ||
                !saved.Trace.Skip(Actors.Length).SequenceEqual(replayed.Trace.Skip(Actors.Length))))
            {
                Console.Error.WriteLine("The recorded checkpoint order or winner changed.");
                return 2;
            }
        }
        if (saved.Error == null) return 0;
        Console.Error.WriteLine($"The recorded failure did not recur in {attempts} attempt(s).");
        return 2;
    }

    private static string ErrorHeader(string error) => error.Split('\n', 2)[0].TrimEnd();

    private static Plan SeedPlan(int index)
    {
        int[] order = (index % 3) switch
        {
            0 => [2, 0, 3, 1, 2, 3, 0, 1],
            1 => [0, 2, 1, 3, 2, 0, 1, 3],
            _ => [1, 2, 3, 0, 2, 1, 3, 0]
        };
        return new Plan(1, index, index % 3, index >= 3, order, index < 3 ? -1 : 0);
    }

    private static Plan Mutate(Plan parent, Random random)
    {
        int[] order = (int[])parent.Order.Clone();
        int swaps = random.Next(1, 5);
        for (int i = 0; i < swaps; i++)
        {
            int at = random.Next(order.Length - 1);
            (order[at], order[at + 1]) = (order[at + 1], order[at]);
        }
        int parallelAt = random.Next(2) == 0 ? -1 : random.Next(order.Length - 1);
        if (parallelAt >= 0 && order[parallelAt] == order[parallelAt + 1]) parallelAt = -1;
        return new Plan(1, random.Next(), random.Next(4) == 0 ? random.Next(3) : parent.Layout,
            random.Next(4) == 0 ? !parent.Fault : parent.Fault, order, parallelAt);
    }

    private static IEnumerable<string> Features(Evidence evidence)
    {
        for (int actor = 0; actor < evidence.Edges.Length; actor++)
            foreach (string edge in evidence.Edges[actor])
                yield return $"{actor}:{edge}";
        for (int i = Actors.Length + 1; i < evidence.Trace.Length; i++)
        {
            string previous = evidence.Trace[i - 1];
            string current = evidence.Trace[i];
            yield return $"{previous}>{current}";
        }
    }

    private static Evidence Exercise(Plan plan, Scheduler scheduler, int seed, int iteration)
    {
        if (plan.Version != 1 || plan.Layout is < 0 or > 2 || plan.Order.Length != 8 ||
            Enumerable.Range(0, Actors.Length).Any(actor => plan.Order.Count(id => id == actor) != 2) ||
            plan.ParallelAt is < -1 or > 6 ||
            plan.ParallelAt >= 0 && plan.Order[plan.ParallelAt] == plan.Order[plan.ParallelAt + 1])
            throw new InvalidDataException("Invalid checkpoint schedule.");

        var trace = new ConcurrentQueue<string>();
        ulong[] coverage = new ulong[Actors.Length + 1];
        string? winner = null, error = null;
        FuzzProbe.Edges = 0;
        try
        {
            LuminTaskSource.Trim();
            switch (plan.Layout)
            {
                case 0: Race(plan, scheduler, plan.Value, trace, coverage, ref winner); break;
                case 1: Race(plan, scheduler, plan.Value.ToString(System.Globalization.CultureInfo.InvariantCulture), trace, coverage, ref winner); break;
                case 2: Race(plan, scheduler, (plan.Value, new object()), trace, coverage, ref winner); break;
            }
            Require(LuminTaskSource.GetStorageStatistics().ActiveSlots == 0, "The race leaked an active slot.");
            var stats = LuminTaskSource.GetStorageStatistics();
            Require(stats.IdleIndexBytes + stats.IdleObjectBytes <= LuminTaskIdleCache.MaxIdleObjectBytes, "The race exceeded the idle budget.");
            LuminTaskSource.Trim();
            stats = LuminTaskSource.GetStorageStatistics();
            Require(stats.SlotArrayBytes + stats.DirectoryArrayBytes + stats.SchedulerArrayBytes +
                stats.IdleIndexBytes + stats.IdleObjectBytes == 0, "Trim retained storage after the race.");
        }
        catch (Exception ex) { error = ex.ToString(); }
        coverage[^1] = FuzzProbe.Edges;
        return new Evidence(seed, iteration, Build, plan, winner, trace.ToArray(), coverage.Select(mask =>
            Enum.GetValues<RuntimeEdge>().Where(edge => (mask & (1UL << (int)edge)) != 0)
                .Select(edge => edge.ToString()).ToArray()).ToArray(), error);
    }

    private static void Race<T>(Plan plan, Scheduler scheduler, T value, ConcurrentQueue<string> trace,
        ulong[] coverage, ref string? winner)
    {
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        var fault = new InvalidOperationException("alternate publication");
        var task = LuminTaskSource.Create<T>(out var handle);
        bool resultWon = false, alternateWon = false;
        int callbacks = 0;
        string? observation = null;
        Exception? callbackError = null;

        void Observe()
        {
            trace.Enqueue($"{FuzzProbe.Actor}:callback");
            try
            {
                Require(Interlocked.Increment(ref callbacks) == 1, "Continuation was invoked twice.");
                try
                {
                    Require(EqualityComparer<T>.Default.Equals(task.GetAwaiter().GetResult(), value), "Result changed.");
                    observation = "result";
                }
                catch (OperationCanceledException ex) when (ex.CancellationToken == cancellation.Token) { observation = "cancel"; }
                catch (Exception ex) when (ReferenceEquals(ex, fault)) { observation = "fault"; }

                var next = LuminTaskSource.Create<T>(out var replacement);
                trace.Enqueue($"{FuzzProbe.Actor}:replacement");
                Require(!LuminTaskSource.SetResult(handle, value), "A stale producer completed a replacement.");
                Require(LuminTaskSource.SetResult(replacement, value) &&
                    EqualityComparer<T>.Default.Equals(next.GetResult(), value), "Replacement task was corrupted.");
            }
            catch (Exception ex) { callbackError = ex; }
        }

        Action[] operations =
        [
            () => resultWon = LuminTaskSource.SetResult(handle, value),
            () => alternateWon = plan.Fault ? LuminTaskSource.SetException(handle, fault) :
                LuminTaskSource.SetCanceled(handle, cancellation.Token),
            () => task.GetAwaiter().UnsafeOnCompleted(Observe),
            LuminTaskSource.Trim
        ];
        scheduler.Execute(plan, operations, trace, coverage);
        if (callbackError != null) throw new InvalidOperationException("Continuation failed.", callbackError);
        Require(resultWon ^ alternateWon, "Exactly one producer must win.");
        winner = resultWon ? "result" : plan.Fault ? "fault" : "cancel";
        Require(callbacks == 1 && observation == winner, "Outcome did not match the winning producer.");
        LuminTaskSource.Trim();
        Require(!LuminTaskSource.SetResult(handle, value), "A detached slot accepted a stale producer.");
    }

    private static void Save<T>(string path, T value) => File.WriteAllText(path, JsonSerializer.Serialize(value, Json));

    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    private sealed record Plan(int Version, int Value, int Layout, bool Fault, int[] Order, int ParallelAt);
    private sealed record Evidence(int Seed, int Iteration, string Runtime, Plan Plan, string? Winner, string[] Trace,
        string[][] Edges, string? Error);

    private static readonly string Build = $"{RuntimeInformation.FrameworkDescription}, {RuntimeInformation.ProcessArchitecture}, {RuntimeInformation.OSDescription}, " +
#if DEBUG
        "Debug";
#else
        "Release";
#endif

    private sealed class Scheduler : IDisposable
    {
        private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);
        private readonly BlockingCollection<Action>[] _mailboxes = Actors.Select(_ => new BlockingCollection<Action>()).ToArray();

        public Scheduler()
        {
            foreach (var inbox in _mailboxes)
                new Thread(() =>
                {
                    foreach (var job in inbox.GetConsumingEnumerable()) job();
                }) { IsBackground = true }.Start();
        }

        public void Execute(Plan plan, Action[] operations, ConcurrentQueue<string> trace, ulong[] coverage)
        {
            using var stop = new CancellationTokenSource();
            var workers = new Worker[Actors.Length];
            for (int actor = 0; actor < workers.Length; actor++)
            {
                int id = actor;
                var worker = workers[id] = new Worker();
                _mailboxes[id].Add(() =>
                {
                    FuzzProbe.Edges = 0;
                    FuzzProbe.Actor = Actors[id];
                    int step = 0;
                    void Pause(string label)
                    {
                        trace.Enqueue($"{Actors[id]}:{label}");
                        var gate = worker.Gates[step++];
                        gate.Reached.Set();
                        gate.Resume.Wait(stop.Token);
                    }
                    try
                    {
                        Pause("start");
                        if (id < 2) FuzzProbe.AfterPublish = () => Pause("published");
                        operations[id]();
                        if (step == 1) Pause("returned");
                    }
                    catch (Exception ex) { worker.Error = ex; }
                    finally
                    {
                        FuzzProbe.AfterPublish = null;
                        coverage[id] = FuzzProbe.Edges;
                        trace.Enqueue($"{Actors[id]}:done");
                        worker.Gates[1].Reached.Set();
                        worker.Done.Set();
                    }
                });
            }

            var stages = new int[Actors.Length];
            try
            {
                foreach (var worker in workers) Wait(worker.Gates[0].Reached, "worker start");
                for (int i = 0; i < plan.Order.Length; i++)
                {
                    int actor = plan.Order[i];
                    int stage = stages[actor]++;
                    if (i == plan.ParallelAt)
                    {
                        int peer = plan.Order[++i];
                        int peerStage = stages[peer]++;
                        workers[actor].Gates[stage].Resume.Set();
                        workers[peer].Gates[peerStage].Resume.Set();
                        WaitForNext(peer, peerStage);
                    }
                    else workers[actor].Gates[stage].Resume.Set();
                    WaitForNext(actor, stage);
                }
                foreach (var worker in workers)
                    if (worker.Error != null) throw new InvalidOperationException("Worker failed.", worker.Error);
            }
            finally
            {
                stop.Cancel();
                foreach (var worker in workers)
                    if (worker.Done.Wait(Timeout)) worker.Dispose();
            }

            void WaitForNext(int actor, int stage) =>
                Wait(stage == 0 ? workers[actor].Gates[1].Reached : workers[actor].Done, Actors[actor]);
        }

        private static void Wait(ManualResetEventSlim signal, string actor)
        {
            if (!signal.Wait(Timeout)) throw new TimeoutException($"No checkpoint from {actor}.");
        }

        public void Dispose()
        {
            foreach (var inbox in _mailboxes) inbox.CompleteAdding();
        }

        private sealed class Worker : IDisposable
        {
            public readonly Gate[] Gates = [new(), new()];
            public readonly ManualResetEventSlim Done = new();
            public Exception? Error;

            public void Dispose()
            {
                Done.Dispose();
                foreach (var gate in Gates)
                {
                    gate.Reached.Dispose();
                    gate.Resume.Dispose();
                }
            }
        }

        public sealed class Gate
        {
            public readonly ManualResetEventSlim Reached = new();
            public readonly ManualResetEventSlim Resume = new();
        }
    }
}
