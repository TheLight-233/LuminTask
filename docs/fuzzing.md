# Runtime fuzzing

The positional mode exercises joins, concurrent completion and trimming, stale handles, cancellation, player-loop waits, early enumeration disposal and idle storage checks. It takes a seed, iteration count and optional failure report path. The report includes the failing case, original inputs, replay command and exception.

```powershell
dotnet run --project tests/LuminTask.Fuzzing -c Release -- 20261120 50000
dotnet run --project tests/LuminTask.Fuzzing -c Release -- --guided 92773 50000 artifacts/fuzz/guided
dotnet run --project tests/LuminTask.Fuzzing -c Release -- --replay artifacts/fuzz/guided/example.json
```

The guided mode runs two competing producers, an awaiter and a storage trim on four dedicated threads. It mutates schedules retained in the corpus. A schedule enters the corpus when it adds an instrumented runtime edge on an actor or a new observed transition between checkpoints. The executor checks one winning producer, one callback, exact result, exception or cancellation-token identity, reentrant consumption, stale generation rejection after slot reuse and trimming, and zero live slots at quiescence.

The fuzz executable compiles the runtime sources with `LUMINTASK_FUZZ_COVERAGE` to record targeted paths of the production ownership protocol. Checkpoints that can park a worker are outside the slot and pool gates. The main checkpoint is between publication of the terminal control word and dispatch of the continuation, where another thread can observe and recycle that generation while the publisher is paused.

| Artifact | Contents |
| --- | --- |
| `coverage.json` | Seed, iteration count, corpus size, feature count and runtime edge names |
| `corpus.json` | Retained plans with runtime profile, observed checkpoints, winner and per-actor edges |
| `example.json` | A serial-checkpoint schedule replayed by CI |
| `failure.json` | Executable plan with the observed trace and the exception |

Use the same configuration from the report. Replay of a serial-checkpoint schedule verifies the winner and the observed checkpoint order after startup. A plan with a parallel wave releases both actors at that wave and preserves the surrounding order. The OS can still choose an order inside that wave. Use multiple replay attempts for a failure that depends on it.

```powershell
dotnet run --project tests/LuminTask.Fuzzing -c Debug -- --replay artifacts/fuzz/guided/failure.json 100
```

Replay exits with 0 for a matching successful run, 1 for a failure and 2 for changed evidence or a failure that did not recur.

The Fuzz workflow runs three seeds in Release and Debug, with larger iteration counts on pushes to `refactor`, the weekly schedule and manual dispatch.

The built-in seeds must retain coverage of the 14 stable probe edges. Pending-slot contention is reported separately because it depends on a real overlap. CI also replays the checked-in early and late registrations and the fault and cancellation winners in both configurations.

```powershell
dotnet run --project tests/LuminTask.Fuzzing -c Release -- --regressions tests/LuminTask.Fuzzing/Regressions
```
