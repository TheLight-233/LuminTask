namespace LuminThread;

internal enum RuntimeEdge
{
    MissingPage, TerminalSlot, StaleGeneration, PendingContention,
    RegisterTerminal, RegisterPending, PublishResult, PublishFault, PublishCancellation,
    PublishWithContinuation, PublishWithoutContinuation, InlineResult, ReferenceResult, CellResult, TrimEmptyPage
}

internal static class FuzzProbe
{
    [ThreadStatic] internal static ulong Edges;
    [ThreadStatic] internal static string? Actor;
    [ThreadStatic] internal static Action? AfterPublish;

    internal static void Hit(RuntimeEdge edge) => Edges |= 1UL << (int)edge;

    internal static void Published()
    {
        var checkpoint = AfterPublish;
        AfterPublish = null;
        checkpoint?.Invoke();
    }
}
