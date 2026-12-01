using System.Reflection;
using System.Runtime.CompilerServices;
using BenchmarkDotNet.Running;
using LuminTaskBenchmarks;
using LuminThread;

if (args is ["--verify"])
{
    const BindingFlags methods = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static | BindingFlags.Instance;
    foreach (string method in new[] { "Order", "PrepareOrder", "Fetch", "ConfirmOrder", "Mixed", "FanOut", "Left", "Right", "Animate" })
    {
        var sharedClassic = typeof(TaskBusiness).GetMethod(method, methods)!;
        var sharedRuntime = typeof(RuntimeBusiness).GetMethod(method, methods)!;
        if (!sharedClassic.IsDefined(typeof(AsyncStateMachineAttribute), false) ||
            sharedRuntime.IsDefined(typeof(AsyncStateMachineAttribute), false) ||
            (sharedRuntime.MethodImplementationFlags & MethodImplAttributes.Async) == 0)
            throw new InvalidOperationException($"{method} did not compile in the requested async modes.");
    }

    foreach (var scenario in Enum.GetValues<BusinessScenario>())
    foreach (int count in new[] { 1, 32 })
    {
        LuminTaskSource.Trim();
        var benchmark = new BusinessBenchmark { Scenario = scenario, InFlight = count };
        benchmark.Setup();
        try { benchmark.Verify(); }
        finally { benchmark.Cleanup(); }
    }
    Console.WriteLine("Verified async compilation modes, suspension schedules, checksums, steady allocation and active slots.");
}
else
{
    var summaries = BenchmarkSwitcher.FromAssembly(typeof(BusinessBenchmark).Assembly)
        .Run(args.Length == 0 ? ["--filter", "*BusinessBenchmark*"] : args).ToArray();
    bool informationOnly = args.Contains("--list") || args.Contains("--help") || args.Contains("-h");
    if ((!informationOnly && summaries.Length == 0) || summaries.Any(summary =>
            summary.HasCriticalValidationErrors || summary.Reports.Length == 0 ||
            summary.Reports.Any(report => !report.Success)))
        Environment.ExitCode = 1;
}
