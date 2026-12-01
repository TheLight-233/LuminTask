using LuminThread.Interface;

namespace LuminThread;

/// <summary>A read-only diagnostic view of a leased slot. This view carries no task ownership.</summary>
public readonly struct LuminTaskSlotSnapshot
{
    /// <summary>Identifies this lease, including its generation.</summary>
    public ulong Handle { get; }
    public int SlotId => (ushort)Handle;
    public ulong Generation => Handle >> 16;
    public LuminTaskStatus Status { get; }

    /// <summary>Whether a consumer or an observer has registered with the slot.</summary>
    public bool HasRegisteredConsumer { get; }

    internal LuminTaskSlotSnapshot(ulong handle, LuminTaskStatus status, bool registered)
    {
        Handle = handle;
        Status = status;
        HasRegisteredConsumer = registered;
    }
}
