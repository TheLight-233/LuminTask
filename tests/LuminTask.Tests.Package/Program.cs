using LuminThread;
using LuminThread.AsyncEx;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

#if INVALID_CONSUMPTION
internal static class InvalidConsumer
{
    public static void Main()
    {
        var pending = LuminTask.Yield();
    }
}
#else
if (Environment.Version.Major != 11)
    throw new InvalidOperationException($"Expected the .NET 11 runtime, found {Environment.Version}.");
if (args is [var mode, var architecture] &&
    (!RuntimeInformation.ProcessArchitecture.ToString().Equals(architecture, StringComparison.OrdinalIgnoreCase) ||
        RuntimeFeature.IsDynamicCodeSupported != (mode == "trim")))
    throw new InvalidOperationException($"Unexpected execution mode for {mode} on {architecture}.");

using var loop = new ManagedPlayerLoop();
PlayerLoopHelper.SetStrategy(PlayerLoopTiming.Update, loop);
var output = StartRead(out ulong handle);
if (output.IsCompleted || !LuminTaskSource.SetResult(handle, ("release", 42L)))
    throw new InvalidOperationException("Consumer did not suspend.");
loop.RunCore();
if (output.GetResult() != ("release", 42L))
    throw new InvalidOperationException("The package changed the asynchronous result.");

var mutex = new AsyncLock();
using (await mutex.LockAsync())
{
    if (LuminTaskSource.GetStorageStatistics().ActiveSlots != 0)
        throw new InvalidOperationException("Consumer leaked task slots.");
}
var relay = ReadFailure(LuminTaskSource.Create<int>(out var faultHandle));
var failure = new InvalidOperationException("package failure");
if (!LuminTaskSource.SetException(faultHandle, failure) || !ReferenceEquals(await relay, failure))
    throw new InvalidOperationException("The package changed exception identity.");
using var cancellation = new CancellationTokenSource();
cancellation.Cancel();
var canceled = ReadFailure(LuminTaskSource.Create<int>(out var canceledHandle));
if (!LuminTaskSource.SetCanceled(canceledHandle, cancellation.Token) ||
    await canceled is not OperationCanceledException error || error.CancellationToken != cancellation.Token)
    throw new InvalidOperationException("The package changed the cancellation token.");
if (LuminTaskSource.GetStorageStatistics().ActiveSlots != 0)
    throw new InvalidOperationException("Consumer leaked task slots.");
Console.WriteLine($"LuminTask package consumer passed on .NET {Environment.Version}, {RuntimeInformation.ProcessArchitecture}.");

static LuminTask<(string, long)> StartRead(out ulong handle)
{
    return Read(LuminTaskSource.Create<(string, long)>(out handle));
}

static async LuminTask<(string, long)> Read(LuminTask<(string, long)> source)
{
    var result = await source;
    await LuminTask.DelayFrame(1, PlayerLoopTiming.Update);
    return result;
}

static async Task<Exception?> ReadFailure(LuminTask<int> source)
{
    try { await source; return null; }
    catch (Exception error) { return error; }
}
#endif
