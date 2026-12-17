# Connection API 2.0

The only provider-neutral entry point for application I/O is `CloudTransportFactory.Create`.
It returns an asynchronously disposable `CloudConnection`. Provider classes, low-level
transport interfaces and the internal read observation are implementation details.
Use one connection for each configured account/root. Never share a credential-store
target between independent accounts. A connection does not represent synchronization
state and does not implement conflict resolution, backup retention or scheduling.

## Example

```csharp
await using var connection = CloudTransportFactory.Create(options, services,
    new CloudExecutionPolicy { OperationTimeout = TimeSpan.FromSeconds(45) });
var status = await connection.CheckAsync(ct);
if (status.Availability != CloudAvailability.Available)
{
    // Localize the stable Issue.Code and Issue.Action in the host.
    Console.WriteLine(status.Issue?.Message);
    return;
}
var objects = await connection.ListAsync("backups", ct);
var metadata = await connection.GetInfosAsync(objects.Select(x => x.Path), ct);
// Batch destinations must be distinct, unused paths in caller-owned directories.
await connection.DownloadManyAsync(requests, ct);
if (connection.Capabilities.AtomicServerCompareAndSwap)
{
    // Verify the chosen endpoint actually enforces conditional writes before trusting CAS.
    var revision = await connection.ReadRevisionAsync("state.json", ct);
    await connection.UploadConditionalAsync(localFile, "state.json", revision, ct);
}
```

`LoginAsync` is exposed on every connection; inspect `SupportsInteractiveLogin` first.
Credential-based providers require the host to update its credential store and reopen the
connection after changing credentials. Google OAuth continues to own the loopback listener,
PKCE, expected-account verification and token refresh. The host supplies a browser launcher.
The existing Proton CLI login launcher remains a host integration point in stage 1.

## Execution and isolation

- One provider instance, one per-connection queue, one operation observation cache and
  independent metrics. Read batches share metadata and provider path traversal; every new
  logical operation sees a new observation. No cache is used for mutation, and no observation
  is a lock or a guarantee about external writers.
- A logical deadline includes queue wait, provider calls and retries. Authentication has a
  separate deadline. The provider's existing timeout also limits individual HTTP/CLI calls.
- Only reads/probes retry transient/rate-limited failures (maximum two attempts by default).
  Respect `Retry-After` or stop if its delay exceeds policy. Writes are not replayed; an ambiguous
  write reports `WRITE_OUTCOME_UNKNOWN` with the underlying code. A cancellation after mutation
  dispatch can be ambiguous as well. Inspect the remote state before another mutation.
- User cancellation before mutation dispatch is `OperationCanceledException`; deadline
  expiration is a normalized `OPERATION_TIMEOUT`. Cancellation is cooperative, so a custom
  CLI runner or host callback must honor the documented contract. A confirmed completion is
  not changed to a failure just because cancellation races with acknowledgement.
- `DisposeAsync` waits for the active operation; queued operations do not begin after closing.
- `DownloadAsync` and `DownloadManyAsync` stage beside each destination and publish by
  no-overwrite rename only after verification by the adapter. A failed batch attempts rollback
  of files published by that call. This is not a multi-file filesystem transaction; the caller
  must own the destination directory exclusively, discard outputs after any failure and verify
  application-level hashes before replacing live data. Temporary-file cleanup is best effort.
- Google and Proton `CreateNew` is still not atomic CAS. The capability flags describe the
  server mechanism, not a certification of the chosen endpoint.
- S3, R2, WebDAV and Google authentication isolation depends on distinct host credential targets.
  Proton still uses the official CLI's OS-user session; independent account isolation is **not**
  promised. `SupportsIndependentAuthenticationProfiles` is false for Proton. Do not configure
  multiple independent Proton identities until the CLI profile/identity work is qualified.

## Diagnostics and events

`CheckAsync` returns a `CloudConnectionStatus` instead of conflating an outage and lost
login. `DiagnoseAsync(extended: true)` adds a read-only inventory check of the configured
remote root. A failed earlier step marks subsequent checks `NotRun`. The check reports
observations rather than claiming a separate DNS/TLS probe or confirmed write permission.
Configuration errors discovered while opening the provider are included in the report.

`CloudOperationException.Issue` contains a safe message, stable code, category, recovery
action, optional retry delay and write-outcome uncertainty. HTTP 403 is access denied,
not proof that login was lost; DNS/TLS/network failures are distinct. Unrecognized provider
errors are not presented as confirmed authentication failures. The exception never embeds
raw response text or the original exception. Argument validation and local destination
ownership errors may also be reported before an operation starts.

`CloudTransportServices.OperationEvents` receives connection/operation IDs, provider,
operation, phase, attempt, elapsed time and the safe issue. The host can localize codes and
persist logs. Callbacks must be short and must not synchronously re-enter the connection.
Existing transfer-progress and legacy event callbacks remain available. `Metrics` on the
connection reports HTTP, CLI, cache and confirmed payload counters; `ExecutionMetrics`
reports logical operations, attempts, retries, failures, cancellation and queue/execution
elapsed time. Counters are not a count of internal cloud-server requests. The facade owns
its own counters rather than reusing an externally supplied metrics instance.

## Qualification

The first 2.x stage leaves CLI installation/update, OS-user session isolation, detailed
Proton log analysis and the real-provider acceptance harness to stage 2. The read-only
report does not perform write/delete probes. Existing isolated provider/CLI tests and new
connection-level regression tests run from the existing Windows build and CI entry point.
A successful simulation does not establish real-provider authentication or CAS semantics.
