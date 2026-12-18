using System.Diagnostics;

namespace KeePassXC.CloudTransport;

/// <summary>Provider-neutral connection. Operations are serialized per instance. Dispose asynchronously.
/// The host owns its credential store and must use separate credential targets for independent profiles.
/// Proton uses the CLI's existing OS-user session until profile isolation is supported.</summary>
public sealed class CloudConnection : IAsyncDisposable
{
    private readonly CloudConnectionOptions _options;
    private readonly CloudTransportServices _services;
    private readonly CloudExecutionPolicy _policy;
    private readonly CloudTransportMetrics _metrics = new();
    private readonly CloudReadCache _readCache;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly object _closeGate = new();
    private ICloudTransport? _provider;
    private Task? _closeTask;
    private int _closed;
    private long _operations, _attempts, _retries, _failures, _cancellations, _queueTicks, _executionTicks;
    private CloudConnectionStatus _status = new(CloudAvailability.Unknown, CloudAuthenticationState.Unknown, DateTimeOffset.UtcNow);

    internal CloudConnection(CloudConnectionOptions options, CloudTransportServices services, CloudExecutionPolicy policy)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(services.Secrets);
        policy.Validate(options.Timeout);
        _options = options with { GoogleFolderCacheSeconds = 0 };
        _readCache = new CloudReadCache(_metrics) { Enabled = false };
        var legacyEvents = services.Events;
        _services = services with { Metrics = _metrics, ReadCache = _readCache,
            Events = legacyEvents is null ? null : e => { try { legacyEvents(e); } catch (Exception) { } } };
        _policy = policy;
    }

    public Guid ConnectionId { get; } = Guid.NewGuid();
    public CloudProvider Provider => _options.Provider;
    public CloudCapabilities Capabilities => Provider is CloudProvider.S3 or CloudProvider.CloudflareR2 or CloudProvider.WebDav
        ? new(true, true, true) : new(false, false, false);
    public bool SupportsInteractiveLogin => Provider is CloudProvider.GoogleDrive or CloudProvider.ProtonDrive;
    public bool SupportsNativeBatchDownload => Provider == CloudProvider.ProtonDrive;
    public bool HasLiveByteProgress => Provider != CloudProvider.ProtonDrive;
    public bool SupportsIndependentAuthenticationProfiles => Provider != CloudProvider.ProtonDrive;
    public CloudConnectionStatus LastStatus => Volatile.Read(ref _status);
    public CloudMetricsSnapshot Metrics => _metrics.Snapshot();
    public CloudExecutionSnapshot ExecutionMetrics => new(Interlocked.Read(ref _operations), Interlocked.Read(ref _attempts),
        Interlocked.Read(ref _retries), Interlocked.Read(ref _failures), Interlocked.Read(ref _cancellations),
        TimeSpan.FromTicks(Interlocked.Read(ref _queueTicks)), TimeSpan.FromTicks(Interlocked.Read(ref _executionTicks)));

    private ICloudTransport GetProvider() => _provider ??= CloudTransportFactory.CreateProvider(_options, _services);
    private void Observe(CloudConnectionStatus value) => Volatile.Write(ref _status, value);
    private static CloudConnectionStatus Available() => new(CloudAvailability.Available, CloudAuthenticationState.Authenticated, DateTimeOffset.UtcNow);
    private static CloudConnectionStatus Failed(CloudIssue issue)
    {
        var code = issue.CauseCode ?? issue.Code;
        var auth = code switch
        {
            "AUTH_REQUIRED" => CloudAuthenticationState.AuthenticationRequired,
            "ACCESS_DENIED" => CloudAuthenticationState.AccessDenied,
            "CONFIGURATION" or "CLI_MISSING" or "CLI_INCOMPATIBLE" or "PROTON_SHARED_SESSION" or "REMOTE_ROOT_MISSING" => CloudAuthenticationState.NotConfigured,
            _ => CloudAuthenticationState.Unknown
        };
        var availability = code switch
        {
            "NETWORK_UNAVAILABLE" or "DNS_FAILURE" or "TLS_FAILURE" or "OPERATION_TIMEOUT" or "SERVICE_UNAVAILABLE" or "HTTP_TRANSPORT_FAILURE" => CloudAvailability.Unavailable,
            _ => CloudAvailability.Unknown
        };
        return new(availability, auth, DateTimeOffset.UtcNow, issue);
    }

    private void Report(Guid id, CloudOperation operation, CloudOperationPhase phase, int attempt, long start, CloudIssue? issue = null)
    {
        // Host callback failure cannot change an operation result. Callbacks must not synchronously re-enter this connection.
        try { _services.OperationEvents?.Invoke(new(ConnectionId, id, Provider, operation, phase, attempt, Stopwatch.GetElapsedTime(start), issue)); }
        catch (Exception) { }
    }

    private CloudOperationTrace NewTrace(CloudOperation operation, string[]? codes = null)
        => new(ConnectionId, Provider, operation, _metrics, _services.OperationUpdates, codes);

    private async Task<T> ExecuteAsync<T>(CloudOperation operation, bool retryRead, bool mutation,
        Func<ICloudTransport, CancellationToken, Task<T>> work, CancellationToken ct, CloudOperationTrace? trace = null)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _closed) != 0, this);
        trace ??= NewTrace(operation);
        var id = trace.Id;
        var start = trace.Start;
        Interlocked.Increment(ref _operations);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(operation == CloudOperation.Login ? _policy.AuthenticationTimeout : _policy.OperationTimeout ?? _options.Timeout);
        var token = deadline.Token;
        var acquired = false;
        var dispatched = false;
        FileStream? protonSession = null;
        var attempt = 0;
        long? executionStart = null;
        trace.Phase(CloudOperationPhase.Queued, attempt);
        Report(id, operation, CloudOperationPhase.Queued, attempt, start);
        try
        {
            await _gate.WaitAsync(token).ConfigureAwait(false);
            acquired = true;
            trace.Acquired();
            _metrics.ActiveTrace = trace;
            Interlocked.Add(ref _queueTicks, Stopwatch.GetElapsedTime(start).Ticks);
            executionStart = Stopwatch.GetTimestamp();
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _closed) != 0, this);
            if (Provider == CloudProvider.ProtonDrive && _services.Cli is null)
            {
                if (!_options.ProtonAllowSharedSession)
                {
                    trace.Activity(CloudOperationStage.Configuration);
                    trace.Step("CONFIGURATION", CloudDiagnosticState.Running);
                    throw new CloudOperationException(CloudIssues.SharedProtonSession());
                }
                trace.BeginSessionWait();
                protonSession = await ProtonCliRuntime.AcquireSessionAsync(token).ConfigureAwait(false);
                trace.EndSessionWait();
            }
            while (true)
            {
                token.ThrowIfCancellationRequested();
                attempt++;
                Interlocked.Increment(ref _attempts);
                trace.Phase(CloudOperationPhase.Running, attempt);
                Report(id, operation, CloudOperationPhase.Running, attempt, start);
                try
                {
                    trace.Activity(CloudOperationStage.Configuration);
                    trace.Step("CONFIGURATION", CloudDiagnosticState.Running);
                    var transport = GetProvider();
                    trace.Step("CONFIGURATION", CloudDiagnosticState.Passed);
                    trace.Activity(operation == CloudOperation.Login ? CloudOperationStage.Authentication : CloudOperationStage.ProviderWork);
                    token.ThrowIfCancellationRequested();
                    dispatched = true;
                    var before = _metrics.Snapshot();
                    var result = await work(transport, token).ConfigureAwait(false);
                    // A confirmed successful write is never converted to an ambiguous failure merely
                    // because the cancellation token raced with the provider acknowledgement.
                    // An empty batch or virtual S3 directory operation may do no remote I/O.
                    var after = _metrics.Snapshot();
                    if (after.HttpRequests > before.HttpRequests || after.CliInvocations > before.CliInvocations)
                        Observe(Available());
                    trace.Finish(CloudOperationPhase.Completed, attempt);
                    Report(id, operation, CloudOperationPhase.Completed, attempt, start);
                    return result;
                }
                catch (Exception e) when (!(e is OperationCanceledException && token.IsCancellationRequested))
                {
                    var issue = CloudIssues.For(e);
                    if (retryRead && issue.Retryable && attempt < _policy.MaxReadAttempts && !token.IsCancellationRequested)
                    {
                        var backoff = TimeSpan.FromTicks(Math.Min(_policy.MaximumRetryDelay.Ticks,
                            _policy.InitialRetryDelay.Ticks * (1L << (attempt - 1))));
                        if (issue.RetryAfter is { } serverDelay && serverDelay > _policy.MaximumRetryDelay)
                            throw new CloudOperationException(issue);
                        if (issue.RetryAfter is { } delay && delay > backoff) backoff = delay;
                        Interlocked.Increment(ref _retries);
                        trace.Phase(CloudOperationPhase.Retrying, attempt, issue, backoff);
                        Report(id, operation, CloudOperationPhase.Retrying, attempt, start, issue);
                        await Task.Delay(backoff, token).ConfigureAwait(false);
                        continue;
                    }
                    throw new CloudOperationException(issue);
                }
            }
        }
        catch (ObjectDisposedException) when (!dispatched && Volatile.Read(ref _closed) != 0)
        {
            trace.Finish(CloudOperationPhase.Failed, attempt, new("CONNECTION_CLOSED", CloudFailureKind.Configuration,
                CloudRecoveryAction.None, "The connection was closed before the operation started."));
            throw;
        }
        catch (Exception e)
        {
            var cancelled = ct.IsCancellationRequested && (e is OperationCanceledException || deadline.IsCancellationRequested);
            var waitingForResource = trace.Stage is CloudOperationStage.ConnectionQueue or CloudOperationStage.ProtonSession;
            var issue = cancelled ? CloudIssues.Cancelled() : deadline.IsCancellationRequested
                ? waitingForResource
                    ? new CloudIssue("RESOURCE_WAIT_TIMEOUT", CloudFailureKind.Transient, CloudRecoveryAction.Wait,
                        "The operation deadline expired while waiting for a shared resource.", Retryable: true)
                    : CloudIssues.Timeout()
                : CloudIssues.For(e);
            if (mutation && dispatched && (cancelled || issue.Kind is CloudFailureKind.Transient or CloudFailureKind.Unknown or CloudFailureKind.Safety ||
                operation == CloudOperation.EnsureDirectory || (operation == CloudOperation.Upload && !Capabilities.AtomicServerCompareAndSwap)))
                issue = CloudIssues.AfterMutation(issue);
            if (cancelled) Interlocked.Increment(ref _cancellations); else Interlocked.Increment(ref _failures);
            if (acquired && !waitingForResource && (!cancelled || issue.WriteOutcomeUnknown || operation == CloudOperation.Login)) Observe(Failed(issue));
            trace.Finish(cancelled ? CloudOperationPhase.Cancelled : CloudOperationPhase.Failed, attempt, issue);
            Report(id, operation, cancelled ? CloudOperationPhase.Cancelled : CloudOperationPhase.Failed, attempt, start, issue);
            if (cancelled && !issue.WriteOutcomeUnknown) throw new OperationCanceledException(ct);
            throw new CloudOperationException(issue);
        }
        finally
        {
            protonSession?.Dispose();
            if (executionStart is long tick) Interlocked.Add(ref _executionTicks, Stopwatch.GetElapsedTime(tick).Ticks);
            if (acquired)
            {
                _metrics.ActiveTrace = null;
                _gate.Release();
            }
            else Interlocked.Add(ref _queueTicks, Stopwatch.GetElapsedTime(start).Ticks);
        }
    }

    public async Task<CloudConnectionStatus> CheckAsync(CancellationToken ct = default)
    {
        try
        {
            return await ExecuteAsync(CloudOperation.Check, true, false, async (p, token) =>
            {
                _metrics.Logical();
                if (!await p.CheckConnectionAsync(token).ConfigureAwait(false)) throw new CloudOperationException(CloudIssues.Auth());
                return Available();
            }, ct).ConfigureAwait(false);
        }
        catch (CloudOperationException e) { return Failed(e.Issue); }
    }

    public async Task<CloudConnectionStatus> LoginAsync(CancellationToken ct = default)
    {
        try
        {
            return await ExecuteAsync(CloudOperation.Login, false, false, async (p, token) =>
            {
                if (p is not ICloudAuthentication authentication) throw new CloudOperationException(CloudIssues.Unsupported());
                Observe(new(CloudAvailability.Unknown, CloudAuthenticationState.Authenticating, DateTimeOffset.UtcNow));
                _metrics.Logical();
                if (!await authentication.LoginAsync(token).ConfigureAwait(false)) throw new CloudOperationException(CloudIssues.Auth());
                return Available();
            }, ct).ConfigureAwait(false);
        }
        catch (CloudOperationException e) { return Failed(e.Issue); }
    }

    /// <summary>Read-only diagnostic. Extended mode verifies the selected remote prefix, not just the account probe.
    /// Retains the original cancellation contract (throws OperationCanceledException).</summary>
    public Task<CloudDiagnosticReport> DiagnoseAsync(bool extended = false, CancellationToken ct = default)
        => DiagnoseCoreAsync(extended, returnOnCancellation: false, ct);

    /// <summary>Read-only diagnostic that returns completed and interrupted steps on user cancellation.
    /// Live updates are delivered through CloudTransportServices.OperationUpdates.</summary>
    public Task<CloudDiagnosticReport> DiagnoseDetailedAsync(bool extended = false, CancellationToken ct = default)
        => DiagnoseCoreAsync(extended, returnOnCancellation: true, ct);

    private async Task<CloudDiagnosticReport> DiagnoseCoreAsync(bool extended, bool returnOnCancellation, CancellationToken ct)
    {
        var trace = NewTrace(CloudOperation.Check, ["CONFIGURATION", "CONNECTION_AND_AUTHENTICATION", "REMOTE_ROOT_LIST"]);
        CloudConnectionStatus status;
        var cancelled = false;
        try
        {
            status = await ExecuteAsync(CloudOperation.Check, false, false, async (p, token) =>
            {
                trace.Activity(CloudOperationStage.ConnectionProbe);
                trace.Step("CONNECTION_AND_AUTHENTICATION", CloudDiagnosticState.Running);
                _metrics.Logical();
                if (!await p.CheckConnectionAsync(token).ConfigureAwait(false)) throw new CloudOperationException(CloudIssues.Auth());
                trace.Step("CONNECTION_AND_AUTHENTICATION", CloudDiagnosticState.Passed);
                if (extended)
                {
                    trace.Activity(CloudOperationStage.RemoteRoot);
                    trace.Step("REMOTE_ROOT_LIST", CloudDiagnosticState.Running);
                    token.ThrowIfCancellationRequested();
                    using var scope = new CloudReadScope(p, _readCache, _metrics);
                    if (p is ICloudRootProbe root && !await root.RootExistsAsync(token).ConfigureAwait(false))
                        throw new CloudOperationException(CloudIssues.RootMissing());
                    _ = await scope.ListAsync("", token).ConfigureAwait(false);
                    trace.Step("REMOTE_ROOT_LIST", CloudDiagnosticState.Passed);
                }
                return Available();
            }, ct, trace).ConfigureAwait(false);
        }
        catch (CloudOperationException e) { status = Failed(e.Issue); }
        catch (OperationCanceledException) when (returnOnCancellation && ct.IsCancellationRequested)
        {
            cancelled = true;
            status = Failed(CloudIssues.Cancelled());
        }
        return new(ConnectionId, Provider, status, trace.Steps, Metrics)
        {
            OperationId = trace.Id, WasCancelled = cancelled, FinalStage = trace.Stage, OperationStatistics = trace.Statistics
        };
    }

    /// <summary>Explicit, destructive-to-the-probe-only diagnostic. Use a dedicated test prefix.
    /// Never performs cleanup of an unverified remote object. The report includes the generated name for manual recovery.</summary>
    public async Task<CloudWriteDiagnosticReport> DiagnoseWriteAsync(CancellationToken ct = default)
    {
        if (string.IsNullOrEmpty(_options.RemotePrefix))
            throw new CloudSafetyException("Write diagnostics require an explicitly configured nonempty test prefix");
        var path = "cloudtransport-probe-" + Guid.NewGuid().ToString("N") + ".bin";
        var steps = new List<CloudDiagnosticStep>();
        var folder = Path.Combine(Path.GetTempPath(), "cloudtransport-diagnostic-" + Guid.NewGuid().ToString("N"));
        var source = Path.Combine(folder, "source.bin");
        var destination = Path.Combine(folder, "download.bin");
        var payload = System.Security.Cryptography.RandomNumberGenerator.GetBytes(64);
        var remoteVerified = false;
        var mutationAttempted = false;
        var cleanupConfirmed = false;
        string[] codes = ["CHECK_ABSENCE", "UPLOAD_PROBE", "DOWNLOAD_AND_COMPARE", "DELETE_PROBE", "VERIFY_ABSENCE"];
        try
        {
            Directory.CreateDirectory(folder);
            await File.WriteAllBytesAsync(source, payload, ct).ConfigureAwait(false);
            await ExecuteAsync(CloudOperation.WriteDiagnostic, false, true, async (p, token) =>
            {
                _metrics.Logical();
                if (await p.GetInfoAsync(path, token).ConfigureAwait(false) is not null)
                    throw new CloudSafetyException("Diagnostic object unexpectedly exists");
                steps.Add(new(codes[0], CloudDiagnosticState.Passed));
                mutationAttempted = true;
                if (p is IConditionalCloudTransport conditional && p.Capabilities.ConditionalCreate)
                    await conditional.UploadConditionalAsync(source, path, null, token).ConfigureAwait(false);
                else await p.UploadAsync(source, path, CloudWriteMode.CreateNew, token).ConfigureAwait(false);
                steps.Add(new(codes[1], CloudDiagnosticState.Passed));
                if (!await p.DownloadAsync(path, destination, token).ConfigureAwait(false) ||
                    new FileInfo(destination).Length != payload.Length)
                    throw new CloudSafetyException("Diagnostic readback differs from the uploaded payload");
                var downloaded = await File.ReadAllBytesAsync(destination, token).ConfigureAwait(false);
                if (!payload.AsSpan().SequenceEqual(downloaded))
                    throw new CloudSafetyException("Diagnostic readback differs from the uploaded payload");
                remoteVerified = true;
                steps.Add(new(codes[2], CloudDiagnosticState.Passed));
                await p.DeleteAsync(path, token).ConfigureAwait(false);
                steps.Add(new(codes[3], CloudDiagnosticState.Passed));
                if (await p.GetInfoAsync(path, token).ConfigureAwait(false) is not null)
                    throw new CloudSafetyException("Diagnostic object still exists after deletion");
                cleanupConfirmed = true;
                steps.Add(new(codes[4], CloudDiagnosticState.Passed));
                return true;
            }, ct).ConfigureAwait(false);
            return new(ConnectionId, Provider, path, steps.AsReadOnly(), true, false, null, true);
        }
        catch (CloudOperationException e)
        {
            if (steps.Count < codes.Length) steps.Add(new(codes[steps.Count], CloudDiagnosticState.Failed, e.Issue));
            while (steps.Count < codes.Length) steps.Add(new(codes[steps.Count], CloudDiagnosticState.NotRun));
            // On any uncertain outcome, report the probe name. Never blindly retry deletion or upload.
            return new(ConnectionId, Provider, path, steps.AsReadOnly(), cleanupConfirmed,
                mutationAttempted && !cleanupConfirmed, e.Issue, remoteVerified);
        }
        finally
        {
            try { Directory.Delete(folder, true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
    }

    private Task<T> ReadAsync<T>(CloudOperation operation, Func<ICloudTransport, CancellationToken, Task<T>> action, CancellationToken ct)
        => ExecuteAsync(operation, true, false, (p, token) => { _metrics.Logical(); return action(p, token); }, ct);
    private Task WriteAsync(CloudOperation operation, Func<ICloudTransport, CancellationToken, Task> action, CancellationToken ct)
        => ExecuteAsync(operation, false, true, async (p, token) => { _metrics.Logical(); await action(p, token).ConfigureAwait(false); return true; }, ct);

    public Task<IReadOnlyList<CloudObjectInfo>> ListAsync(string directory, CancellationToken ct = default)
        => ExecuteAsync(CloudOperation.List, true, false, async (p, token) =>
        {
            using var scope = new CloudReadScope(p, _readCache, _metrics);
            return await scope.ListAsync(directory, token).ConfigureAwait(false);
        }, ct);
    public Task<CloudObjectInfo?> GetInfoAsync(string path, CancellationToken ct = default)
        => ReadAsync(CloudOperation.Metadata, (p, token) => p.GetInfoAsync(CloudPath.Normalize(path), token), ct);
    public Task<IReadOnlyDictionary<string, CloudObjectInfo?>> GetInfosAsync(IEnumerable<string> paths, CancellationToken ct = default)
    {
        var requested = paths.ToArray();
        return ExecuteAsync(CloudOperation.MetadataMany, true, false, async (p, token) =>
        {
            using var scope = new CloudReadScope(p, _readCache, _metrics);
            return await scope.GetInfosAsync(requested, token).ConfigureAwait(false);
        }, ct);
    }
    public Task<bool> DownloadAsync(string path, string destination, CancellationToken ct = default)
    {
        path = CloudPath.Normalize(path);
        destination = Path.GetFullPath(destination);
        return ReadAsync(CloudOperation.Download, async (p, token) =>
        {
            using var stage = new DownloadStage(destination);
            var found = await p.DownloadAsync(path, stage.Payload, token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            if (found) stage.Publish();
            return found;
        }, ct);
    }
    public Task<IReadOnlyList<CloudDownloadResult>> DownloadManyAsync(IReadOnlyList<CloudDownloadRequest> requests, CancellationToken ct = default)
    {
        var batch = requests.Select(r => new CloudDownloadRequest(CloudPath.Normalize(r.Path), Path.GetFullPath(r.Destination))).ToArray();
        if (batch.Select(r => r.Path).Distinct(StringComparer.Ordinal).Count() != batch.Length ||
            batch.Select(r => r.Destination).Distinct(StringComparer.OrdinalIgnoreCase).Count() != batch.Length)
            throw new CloudSafetyException("Batch requires distinct paths and destinations");
        return ExecuteAsync(CloudOperation.DownloadMany, true, false, async (p, token) =>
        {
            var stages = new List<DownloadStage>();
            try
            {
                foreach (var request in batch) stages.Add(new DownloadStage(request.Destination));
                using var scope = new CloudReadScope(p, _readCache, _metrics);
                var result = await scope.DownloadManyAsync(batch.Select((r, i) => new CloudDownloadRequest(r.Path, stages[i].Payload)).ToArray(), token).ConfigureAwait(false);
                if (result.Count != batch.Length || result.Where((r, i) => r.Path != batch[i].Path).Any())
                    throw new CloudSafetyException("Unexpected batch result");
                token.ThrowIfCancellationRequested();
                for (var i = 0; i < result.Count; i++) if (result[i].Found) stages[i].Publish();
                return result;
            }
            catch
            {
                foreach (var stage in stages) stage.Rollback();
                throw;
            }
            finally { foreach (var stage in stages) stage.Dispose(); }
        }, ct);
    }
    public Task EnsureDirectoryAsync(string directory, CancellationToken ct = default)
    {
        directory = CloudPath.Normalize(directory, true);
        return WriteAsync(CloudOperation.EnsureDirectory, (p, token) => p.EnsureDirectoryAsync(directory, token), ct);
    }
    public Task UploadAsync(string source, string path, CloudWriteMode mode, CancellationToken ct = default)
    {
        path = CloudPath.Normalize(path);
        source = Path.GetFullPath(source);
        if (!Enum.IsDefined(mode)) throw new ArgumentOutOfRangeException(nameof(mode));
        if (!File.Exists(source)) throw new FileNotFoundException("Local upload source does not exist");
        return WriteAsync(CloudOperation.Upload, (p, token) => p.UploadAsync(source, path, mode, token), ct);
    }
    /// <summary>Delete a regular file, or succeed when a validated provider lookup confirms it is absent.
    /// A failed or ambiguous mutation is not replayed or silently accepted.</summary>
    public Task DeleteAsync(string path, CancellationToken ct = default)
    {
        path = CloudPath.Normalize(path);
        return WriteAsync(CloudOperation.Delete, (p, token) => p.DeleteAsync(path, token), ct);
    }
    public Task<string?> ReadRevisionAsync(string path, CancellationToken ct = default)
        => ReadAsync(CloudOperation.Revision, (p, token) => Conditional(p).ReadRevisionAsync(CloudPath.Normalize(path), token), ct);
    public Task UploadConditionalAsync(string source, string path, string? observedRevision, CancellationToken ct = default)
    {
        path = CloudPath.Normalize(path);
        source = Path.GetFullPath(source);
        if (!File.Exists(source)) throw new FileNotFoundException("Local upload source does not exist");
        if (!Capabilities.AtomicServerCompareAndSwap) throw new CloudOperationException(CloudIssues.Unsupported());
        if (observedRevision is not null && !IsStrongRevision(observedRevision))
            throw new CloudSafetyException("Conditional writes require a strong revision token");
        return WriteAsync(CloudOperation.ConditionalUpload, (p, token) => Conditional(p).UploadConditionalAsync(source, path, observedRevision, token), ct);
    }
    public bool IsStrongRevision(string? revision) => CloudReadScope.IsStrongRevision(Provider, revision);
    private static IConditionalCloudTransport Conditional(ICloudTransport transport)
        => transport as IConditionalCloudTransport ?? throw new CloudOperationException(CloudIssues.Unsupported());

    public ValueTask DisposeAsync()
    {
        lock (_closeGate) return new ValueTask(_closeTask ??= CloseAsync());
    }
    private async Task CloseAsync()
    {
        Volatile.Write(ref _closed, 1);
        await _gate.WaitAsync().ConfigureAwait(false);
        try { _provider?.Dispose(); _provider = null; }
        finally { _gate.Release(); }
    }

    // The caller owns the destination directory exclusively for the duration of the operation.
    // Stage beside the destination so publication is a same-volume, no-overwrite rename.
    private sealed class DownloadStage : IDisposable
    {
        private readonly string _destination, _folder;
        private bool _published;
        internal string Payload { get; }
        internal DownloadStage(string destination)
        {
            _destination = destination;
            if (File.Exists(destination) || Directory.Exists(destination)) throw new IOException("Download destination already exists");
            var parent = Path.GetDirectoryName(destination) ?? throw new IOException("Invalid download destination");
            _folder = Path.Combine(parent, ".cloudtransport-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(_folder);
            Payload = Path.Combine(_folder, "payload");
        }
        internal void Publish() { File.Move(Payload, _destination, overwrite: false); _published = true; }
        internal void Rollback() { if (_published) TryDelete(() => File.Delete(_destination)); }
        public void Dispose() => TryDelete(() => Directory.Delete(_folder, true));
        private static void TryDelete(Action action)
        {
            try { action(); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
    }
}
