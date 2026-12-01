# Diagnostics

## Unity Task Monitor

Open **Window → LuminTask → Task Monitor** in Unity 2022.2 or later. The window ships in the Unity ZIP and is available in the Editor. **Auto Refresh** samples twice per second while the window is open. **Refresh** takes a fresh snapshot on demand.

| View | What to look for |
| --- | --- |
| Pending | A wait that stays pending after the expected frame, event, completion signal or cancellation. |
| Completed | A succeeded, faulted or canceled slot that is still leased. |
| Completed without consumer | A persistent completed slot whose caller may have missed an `await`, ownership transfer or `Forget()`. |

A slot ID persists when the slot is reused. Its generation identifies a particular lease. **Observed for** measures time since this window first saw that generation. It starts at zero when the window opens or first sees the row. A fresh completion can remain leased briefly before the caller consumes it. Slots rented and returned between samples can pass unseen. Synchronous success stays in the task value and uses no slot.

### Read slots from .NET

`LuminTaskSource.CopyActiveSlots` also works outside Unity. The call uses the supplied buffer and copies slot identities, statuses and consumer flags. It briefly holds the allocator gate to stabilize identities. Producers can still publish outcomes while the snapshot is being copied. Treat handles in the result as diagnostic IDs.

```csharp
using System;
using LuminThread;

Span<LuminTaskSlotSnapshot> slots = stackalloc LuminTaskSlotSnapshot[64];
int copied = LuminTaskSource.CopyActiveSlots(slots, out int active);
Console.WriteLine($"Sampled {copied} of {active} leased slots");
foreach (var slot in slots[..copied])
    Console.WriteLine($"{slot.SlotId}/{slot.Generation} {slot.Status}");
```

## Contract analyzer

Install `LuminTask` to get the Roslyn analyzer and code fixes together. Roslyn IDEs with C# Workspaces support load the fixes from the package. The runtime also checks slot ownership. [Unity analyzer installation](../eng/Unity-Installation.md)

| ID | Severity | Contract |
| --- | --- | --- |
| `LUM1001` | Error | Consume a task on each path or transfer its ownership. |
| `LUM1002` | Error | Consume a single pending task once, including copies of its handle. |
| `LUM1003` | Error | Reserve `Result` for synchronous task values. |
| `LUM1004` | Error | Complete a created completion source. |
| `LUM1005` | Error | Use `Forget()` for deliberate fire-and-forget. |
| `LUM1006` | Warning | Review multiple completions of the same source. |
| `LUM1007` | Warning | Review ownership of tasks kept in fields. |
| `LUM1008` | Error | Complete a rented task handle. |
| `LUM9999` | Warning | Report analyzer failures with a minimal case. |

The analyzer inspects declared methods and cannot prove every usage through fields, dynamic dispatch or compiler-generated entry points. Keep ownership explicit in those cases.

The IDE can consume safely abandoned tasks with `Forget()` for `LUM1001` and `LUM1005`, and replace a `Result` access with `await` for `LUM1003` in a valid async context. Each edit is checked against the compiler and ownership diagnostics before it is offered. Use individual edits to preserve the single-consumption contract.
