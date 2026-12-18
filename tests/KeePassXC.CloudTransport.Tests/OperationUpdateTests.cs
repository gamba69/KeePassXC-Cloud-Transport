using System.Collections.Concurrent;
using System.Net;
using KeePassXC.CloudTransport;

internal static class OperationUpdateTests
{
    private static void Check(bool value, string name)
    {
        if (!value) throw new Exception(name);
        Console.WriteLine("[PASS] OperationUpdateTests / " + name);
    }
    private static bool Terminal(CloudOperationUpdate e) => e.Phase is CloudOperationPhase.Completed
        or CloudOperationPhase.Failed or CloudOperationPhase.Cancelled;

    internal static async Task RunAsync()
    {
        var events = new ConcurrentQueue<CloudOperationUpdate>();
        var legacy = new ConcurrentQueue<CloudOperationEvent>();
        var secrets = new MemorySecrets();
        secrets.Write("dav", "test", "TEST_ONLY_SECRET");
        var options = new CloudConnectionOptions
        {
            Provider = CloudProvider.WebDav, Endpoint = "https://example.test/", CredentialTarget = "dav"
        };
        var policy = new CloudExecutionPolicy { OperationTimeout = TimeSpan.FromSeconds(10), MaxReadAttempts = 1 };
        using var handler = new Handler();
        using var otherHandler = new Handler();
        await using var connection = CloudTransportFactory.Create(options, new CloudTransportServices
        {
            Secrets = secrets, HttpHandler = handler, OperationUpdates = events.Enqueue, OperationEvents = legacy.Enqueue
        }, policy);
        await using var other = CloudTransportFactory.Create(options, new CloudTransportServices
        {
            Secrets = secrets, HttpHandler = otherHandler, OperationUpdates = events.Enqueue
        }, policy);
        _ = await connection.CheckAsync(); // Nonzero cumulative counters before diagnostics.
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        handler.Next = async (request, token) =>
        {
            if (request.Headers.TryGetValues("Depth", out var depths) && depths.Contains("1"))
            {
                entered.TrySetResult();
                await Task.Delay(Timeout.InfiniteTimeSpan, token);
            }
            return AuditTests.DavCollectionReply(request);
        };
        using var cancellation = new CancellationTokenSource();
        var running = connection.DiagnoseDetailedAsync(extended: true, ct: cancellation.Token);
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Check(events.Any(e => e.ConnectionId == connection.ConnectionId &&
                e.DiagnosticStep is { Code: "CONNECTION_AND_AUTHENTICATION", State: CloudDiagnosticState.Passed }),
                "completed diagnostic step delivered before remote inventory returns");
            Check(events.Any(e => e.ConnectionId == connection.ConnectionId &&
                e.DiagnosticStep is { Code: "REMOTE_ROOT_LIST", State: CloudDiagnosticState.Running }),
                "remote inventory is reported as running");
            using var queuedCancellation = new CancellationTokenSource();
            var queued = connection.DiagnoseDetailedAsync(ct: queuedCancellation.Token);
            queuedCancellation.Cancel();
            var queuedReport = await queued;
            Check(queuedReport.WasCancelled && queuedReport.Steps.All(s => s.State == CloudDiagnosticState.NotRun) &&
                queuedReport.OperationStatistics is { Attempts: 0, TransportMetrics.HttpRequests: 0 },
                "queued diagnostic cancellation has no foreign counters or executed steps");
            var independent = await other.DiagnoseDetailedAsync();
            Check(independent.Status.Availability == CloudAvailability.Available && !running.IsCompleted &&
                independent.OperationStatistics is { TransportMetrics.HttpRequests: 1 },
                "independent connection completes during blocked diagnostic");
        }
        finally { cancellation.Cancel(); }
        var report = await running;
        Check(report.WasCancelled && report.Status.Issue?.Code == "CANCELLED" &&
            report.Steps[0].State == CloudDiagnosticState.Passed && report.Steps[1].State == CloudDiagnosticState.Passed &&
            report.Steps[2].State == CloudDiagnosticState.Cancelled, "partial diagnostic preserves passed steps");
        var updates = events.Where(e => e.OperationId == report.OperationId).ToArray();
        Check(updates.Length > 3 && updates.All(e => e.ConnectionId == connection.ConnectionId) &&
            updates.Select(e => e.Sequence).SequenceEqual(Enumerable.Range(1, updates.Length).Select(i => (long)i)) &&
            updates.Count(Terminal) == 1 && updates[^1].Phase == CloudOperationPhase.Cancelled,
            "operation updates are ordered, correlated and end once");
        Check(legacy.Any(e => e.OperationId == report.OperationId && e.Phase == CloudOperationPhase.Cancelled),
            "legacy events retain the same operation identifier");
        Check(report.OperationStatistics is { TransportMetrics.HttpRequests: 2 } &&
            report.OperationStatistics == updates[^1].Statistics && report.TransportMetrics.HttpRequests >= 3,
            "operation metrics exclude earlier and concurrent operations");
        try
        {
            _ = await connection.DiagnoseAsync(ct: cancellation.Token);
            throw new Exception("Legacy diagnostics must throw on cancellation");
        }
        catch (OperationCanceledException) { }

        handler.Next = (request, _) => Task.FromResult(AuditTests.DavCollectionReply(request));
        var successful = await connection.DiagnoseDetailedAsync();
        Check(!successful.WasCancelled && successful.Steps[2].State == CloudDiagnosticState.NotRun &&
            successful.OperationStatistics is { Attempts: 1, TransportMetrics.HttpRequests: 1 },
            "connection recovers and operation counters restart");
        await using var throwingObserver = CloudTransportFactory.Create(options, new CloudTransportServices
        {
            Secrets = secrets, HttpHandler = otherHandler, OperationUpdates = _ => throw new InvalidOperationException("observer")
        }, policy);
        Check((await throwingObserver.CheckAsync()).Availability == CloudAvailability.Available,
            "observer failure is isolated from provider outcome");

        var transferPath = Path.Combine(Path.GetTempPath(), "ct-operation-" + Guid.NewGuid().ToString("N"));
        try
        {
            handler.Next = (_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                { Content = new ByteArrayContent([1, 2, 3]) });
            Check(await connection.DownloadAsync("file.bin", transferPath), "transfer succeeds");
            var transferEnd = events.Last(e => e.ConnectionId == connection.ConnectionId &&
                e.Operation == CloudOperation.Download && Terminal(e));
            Check(transferEnd.Statistics.TransportMetrics.DownloadedPayloadBytes == 3 &&
                events.Any(e => e.OperationId == transferEnd.OperationId &&
                    e.Transfer is { Phase: CloudTransferPhase.Completed, TransferredBytes: 3 }),
                "transfer and confirmed bytes belong to the correct logical operation");
        }
        finally { File.Delete(transferPath); }

        using var retryHandler = new Handler();
        var calls = 0;
        retryHandler.Next = (request, _) => Task.FromResult(Interlocked.Increment(ref calls) == 1
            ? new HttpResponseMessage(HttpStatusCode.ServiceUnavailable) : AuditTests.DavCollectionReply(request));
        await using var retrying = CloudTransportFactory.Create(options, new CloudTransportServices
        {
            Secrets = secrets, HttpHandler = retryHandler, OperationUpdates = events.Enqueue
        }, policy with { MaxReadAttempts = 2, InitialRetryDelay = TimeSpan.Zero, MaximumRetryDelay = TimeSpan.Zero });
        Check((await retrying.CheckAsync()).Availability == CloudAvailability.Available, "retry recovers");
        var retryEnd = events.Last(e => e.ConnectionId == retrying.ConnectionId && Terminal(e));
        Check(retryEnd.Statistics is { Attempts: 2, Retries: 1, TransportMetrics.HttpRequests: 2 } &&
            events.Any(e => e.OperationId == retryEnd.OperationId && e.Phase == CloudOperationPhase.Retrying &&
                e.Stage == CloudOperationStage.RetryDelay && e.RetryDelay == TimeSpan.Zero),
            "retry delay and cumulative attempts are correlated");

        // A deliberately non-cooperative handler holds the gate after the active deadline.
        // The queued call must still expire independently; release it in finally.
        using var blockedHandler = new Handler();
        var blocked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        blockedHandler.Next = async (request, _) =>
        {
            blocked.TrySetResult();
            await release.Task;
            return AuditTests.DavCollectionReply(request);
        };
        await using var timed = CloudTransportFactory.Create(options, new CloudTransportServices
        {
            Secrets = secrets, HttpHandler = blockedHandler, OperationUpdates = events.Enqueue
        }, policy with { OperationTimeout = TimeSpan.FromMilliseconds(500) });
        var active = timed.CheckAsync();
        try
        {
            await blocked.Task.WaitAsync(TimeSpan.FromSeconds(5));
            var timeout = await timed.DiagnoseDetailedAsync().WaitAsync(TimeSpan.FromSeconds(5));
            Check(timeout.Status.Issue?.Code == "RESOURCE_WAIT_TIMEOUT" &&
                timeout.Status.Availability == CloudAvailability.Unknown &&
                timeout.OperationStatistics is { Attempts: 0, TransportMetrics.HttpRequests: 0 } &&
                events.Any(e => e.OperationId == timeout.OperationId && e.Phase == CloudOperationPhase.Failed &&
                    e.Stage == CloudOperationStage.ConnectionQueue), "queue deadline is not a cloud outage");
        }
        finally { release.TrySetResult(); _ = await active; }
    }

    private sealed class Handler : HttpMessageHandler
    {
        public Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> Next { get; set; } =
            (request, _) => Task.FromResult(AuditTests.DavCollectionReply(request));
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
            => Next(request, ct);
    }
}
