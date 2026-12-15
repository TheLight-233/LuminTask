# Runtime architecture

[简体中文](architecture.cn.md)

| Boundary | Contract |
| --- | --- |
| Task value | A zero handle holds synchronous success. A pending task transfers single-consumption ownership with its slot identity. |
| Global source | One non-generic source owns the slot protocol. A 48-bit generation distinguishes uses of an index. Pages have 32 slots, with at most 32,767 leased slots. |
| Result layout | Values up to 16 B without references stay inline. References are tracked by the GC. Large or reference-containing structures use typed cells. |
| Async builder | A pending, uncaptured LuminTask stores the awaiting runner directly in its slot. Other awaiters can request a lazily bound callback. Each outstanding resume owns a runner lease across reentrancy and cross-thread completion. |
| Publication | Publish outcomes before continuations. Run callbacks outside allocator, cache and slot gates. A late producer cannot publish into a recycled source. |
| Storage | Idle objects and the type index share the 64 KiB default budget. Live slots and scheduler arrays are tracked separately. Trim releases idle pages, cache entries and idle scheduler storage. |
| Dependencies | Core and AsyncEx use managed assemblies with `ref` and `Unsafe`. Unity owns engine objects, subscriptions and scheduling. |

The Unity adapter samples slot demand during normal gameplay. Maintenance releases an empty page after two unchanged observations, keeps the current rental page and at least 32 free slots, and preserves detached-page generations in the directory. Maintenance reuses the current directory. Demand that rises above the retained capacity rents new pages. `Trim()` also clears idle objects and scheduler buffers at an explicit memory boundary.

Each page embeds a contiguous column of control words and uses a bitmap to track free offsets. The slot body holds inline data, a producer and a reference shared by the pending continuation and the terminal result. Publication detaches the continuation before replacing that reference and making the outcome visible. Two independent columns are allocated on demand, one for stateful callbacks and one for pre-rented cells and managed predicate arguments. Both are released with the page. `SlotArrayBytes` includes the embedded control column and the allocated backing array payloads.

`CopyActiveSlots` reads the control column into caller-owned storage while the allocator gate stabilizes lease identities. It reads each slot's state independently, since publication continues on the slot's own gate. The Unity Editor monitor samples through this API. Task allocation, completion and consumption require no recording work for the monitor.

## Player-loop storage and 32-bit reads

The pump snapshots an active prefix at the start of a pass. Actions added while stepping append after that boundary. At the end of the pass, it places the tail after the surviving waits and clears vacated references. Trimming and growth copy the whole occupied range, including the tail. Shutdown drains the tail before the remaining prefix and leaves the borrowed item to the executing callback. Continuations use a separate FIFO of delegates.

A packed awaiter can put its 64-bit handle on a four-byte boundary. On 32-bit targets, typed unaligned accesses must be at most four bytes. Check `Unsafe.SizeOf<IntPtr>()` and copy wider handles and reference-free inline results with `Unsafe.CopyBlockUnaligned`. Preserve native byte order and the complete generation. Reference-containing values stay in GC-tracked storage.

## Cancellation and AOT reachability

Short delay and predicate overloads have no dependency on immediate cancellation. Keep that call graph separate so Unity can strip callback bindings. A cancelable registration owns its callback state until publication detaches it. A callback can run before registration returns, so the registering thread releases the binding itself if the slot is already terminal. Callbacks read the token and generation-checked handle before publication, which may recycle the binding reentrantly.

Only the typed `WhenAny` path needs the indexed tuple publisher. Keep it out of the `WhenAll` path. An externally visible `WhenEach` iterator remains single-use even after disposal. Small inline batches own the values directly and clear them as they are consumed.

## Change constraints

1. Preserve slot generation, single consumption, exception identity and the cancellation token when optimizing an operation.
2. Clear pooled references before returning an object. Keep Unity APIs behind the adapter boundary and preserve their thread requirements.
3. Compare identical workloads before widening a cache or adding a specialization. Record allocation, GC, retained bytes and relevant AOT output sizes separately.
4. Run the relevant tests in Release and Debug. Repository checks enforce runtime assembly and project boundaries. Package and Unity checks exercise the shipped entry points.

[2.0 design record](design/2.0.md)
