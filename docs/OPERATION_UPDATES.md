# Operation updates (2.1)

`CloudTransportServices.OperationUpdates` is an optional synchronous observer. The library
owns connection IDs, operation IDs and a strictly increasing sequence per operation.
The same operation ID is used by legacy `OperationEvents`, detailed updates and the
read-only diagnostic report. Multiple connections can issue callbacks concurrently.
Marshal onto the UI dispatcher in the host; never synchronously re-enter the connection,
wait for another operation, or perform expensive work in the callback. Observer exceptions
are isolated from transport results. Existing `OperationEvents` and `TransferProgress`
continue to work independently.

```csharp
var services = new CloudTransportServices
{
    Secrets = secrets,
    OperationUpdates = update => uiQueue.Enqueue(update)
};
await using var connection = CloudTransportFactory.Create(options, services);
// The host owns one cancellation token source per independent operation.
var report = await connection.DiagnoseDetailedAsync(extended: true, ct: ct);
// If cancelled, retain report.Steps and inspect report.WasCancelled.
// report.OperationStatistics covers this operation alone.
```

## Semantics

- Queue wait and Proton session-lock wait are separate stages; independent connections
  remain concurrent, and the original shared OS-user Proton lock is unchanged. An injected
  Proton runner remains responsible for its own session isolation under the existing contract.
- Configuration, account probe, remote root, interactive login, provider work, HTTP exchange,
  CLI invocation, payload transfer and actual retry delays are observed at existing execution
  boundaries. `ActivityEnded` means the HTTP/CLI invocation exited, not that it succeeded;
  HTTP timing depends on the original handler boundary and does not necessarily include body
  consumption. No DNS/TLS probes, artificial percentages or additional provider requests
  are introduced. A transfer completion is not logical operation completion.
- `Phase` is the logical operation phase. The terminal event retains the last observed stage.
  `DiagnosticStep` and `Transfer` are optional event payloads. A read-only diagnostic emits
  Running and Passed step events as they happen, and final Failed/Cancelled/NotRun states
  before the terminal operation event. A cancellation while queued leaves all steps NotRun.
- `DiagnoseAsync` still throws on user cancellation. `DiagnoseDetailedAsync` instead returns
  a partial report with `WasCancelled`, a CANCELLED issue and all completed steps. The new
  API does not change explicit write diagnostics or their uncertain-write protections.
- `RESOURCE_WAIT_TIMEOUT` identifies an exhausted logical deadline while waiting for the
  connection queue or Proton session. It is not evidence that the cloud is unavailable;
  it does not replace the connection's last observed cloud status. Other deadlines retain
  the existing OPERATION_TIMEOUT code. Raw provider response text is never included.
- `Statistics` contains operation elapsed, queue, session and execution times, attempts,
  retries, logical/cache counts, HTTP/CLI counts and elapsed times, and confirmed payload
  bytes. Counts include every attempt, not provider-internal traffic; transport elapsed
  times may overlap. A queued operation has zero transport counters even when another
  operation is active. Terminal counters are frozen before releasing the connection gate.
- `CloudDiagnosticReport.TransportMetrics` retains its original cumulative meaning.
  `OperationStatistics` is the independent operation snapshot. Callers constructing reports
  themselves can leave the additive properties at their defaults.

No changes to write retry policy, staging, provider traffic, credential storage, NativeAOT
requirements or the full build pipeline are needed to use the new observer.
