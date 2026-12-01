using System.Runtime.InteropServices;
using LuminThread;
using LuminThread.Utility;

namespace LuminTaskUnitTest;

public static class Program
{
    public static async LuminTask<int> Add(int a, int b)
    {
        return await LuminTask.Run(() => a + b);
    }
    
    public static async Task<int> Main(string[] args)
    {
        if (args.Length > 2)
            throw new ArgumentException("Usage: LuminTask.Tests [junit-path] [expected-architecture]");
        if (args.Length == 2 && !RuntimeInformation.ProcessArchitecture.ToString().Equals(args[1], StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException($"Expected {args[1]}, found {RuntimeInformation.ProcessArchitecture}.");
        Console.WriteLine("==================== LuminTask Unit Tests ====================");
#if DEBUG
        Console.WriteLine("Build      : DEBUG  (leak tracker active — LiveCount is meaningful)");
#else
        Console.WriteLine("Build      : RELEASE (Bag live count remains active)");
#endif
        Console.WriteLine($"Runtime    : {RuntimeInformation.FrameworkDescription}");
        Console.WriteLine($"Processors : {Environment.ProcessorCount}");
        Console.WriteLine("==============================================================");
        Console.WriteLine();

        var r = new TestRunner();

        r.BeginGroup("ResultStorage");
        await ResultStorageTests.RunAll(r);
        Console.WriteLine();
        
        r.BeginGroup("Basic");
        await BasicTests.RunAll(r);
        Console.WriteLine();

        r.BeginGroup("Runtime");
        await RuntimeV2Tests.RunAll(r);

        r.BeginGroup("Combinators");
        await CombinatorTests.RunAll(r);
        Console.WriteLine();

        r.BeginGroup("CompletionSource");
        await CompletionSourceTests.RunAll(r);
        Console.WriteLine();

        r.BeginGroup("AsyncEx");
        await AsyncExTests.RunAll(r);
        Console.WriteLine();

        r.BeginGroup("Stress");
        await StressTests.RunAll(r);
        Console.WriteLine();

        r.BeginGroup("Leak");
        await LeakTests.RunAll(r);

        // Let asynchronous cleanup drain before the final leak snapshot.
        await Task.Delay(100);

        var live = LuminTaskBag.GetLiveCount();
        var tracked = LuminTaskLeakTracker.LiveCount;
        Console.WriteLine($"Outstanding LuminTask sources at exit: {live}");
        if (live > 0 || tracked > 0)
        {
            Console.WriteLine($"DEBUG tracker outstanding: {tracked}");
            LuminTaskLeakTracker.DumpLeaks();
        }
        r.Record("All slots returned", TimeSpan.Zero, live == 0 && tracked == 0 ? null : $"Active: {live}, tracked: {tracked}");
        if (args.Length > 0) r.WriteReport(args[0]);

        Console.WriteLine($"RESULT: {r.Passed} passed, {r.Failed} failed");
        return r.Failed == 0 ? 0 : 1;
    }
}
