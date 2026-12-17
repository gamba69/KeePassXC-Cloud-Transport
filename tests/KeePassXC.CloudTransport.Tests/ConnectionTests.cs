using System.Net;
using System.Net.Http.Headers;
using KeePassXC.CloudTransport;

internal static class ConnectionTests
{
    private static void Check(bool value, string name)
    {
        if (!value) throw new Exception(name);
        Console.WriteLine("[PASS] ConnectionTests / " + name);
    }

    private static async Task<CloudIssue> Failure(Func<Task> action)
    {
        try { await action(); }
        catch (CloudOperationException e) { return e.Issue; }
        throw new Exception("Expected normalized failure");
    }

    internal static async Task RunAsync()
    {
        var secrets = new MemorySecrets();
        secrets.Write("dav", "test", "TEST_SECRET_DO_NOT_LOG");
        var options = new CloudConnectionOptions { Provider = CloudProvider.WebDav, Endpoint = "https://example.test/", CredentialTarget = "dav" };
        var policy = new CloudExecutionPolicy { MaxReadAttempts = 2, InitialRetryDelay = TimeSpan.Zero, MaximumRetryDelay = TimeSpan.Zero };
        var dir = Path.Combine(Path.GetTempPath(), "cloudconnection-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var events = new List<CloudOperationEvent>();
            using var handler = new ScriptHandler();
            await using var connection = CloudTransportFactory.Create(options,
                new CloudTransportServices { Secrets = secrets, HttpHandler = handler, OperationEvents = events.Add }, policy);
            handler.Next = (_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.Forbidden));
            var status = await connection.CheckAsync();
            Check(status.Authentication == CloudAuthenticationState.AccessDenied && status.Issue?.Code == "ACCESS_DENIED", "403 is not a lost login");
            handler.Next = (_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.Unauthorized));
            status = await connection.CheckAsync();
            Check(status.Authentication == CloudAuthenticationState.AuthenticationRequired, "401 requires authorization");
            handler.Next = (_, _) => throw new HttpRequestException(HttpRequestError.NameResolutionError, "TEST_SECRET_DO_NOT_LOG");
            var before = handler.Calls;
            status = await connection.CheckAsync();
            Check(status.Authentication == CloudAuthenticationState.Unknown && status.Issue?.Code == "DNS_FAILURE" && handler.Calls == before + 2,
                "DNS failure remains a network issue and retries are bounded");
            Check(events.All(x => !(x.Issue?.Message.Contains("TEST_SECRET_DO_NOT_LOG", StringComparison.Ordinal) ?? false)), "raw exception text never enters events");
            before = handler.Calls;
            handler.Next = (_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.TooManyRequests)
                { Headers = { RetryAfter = new RetryConditionHeaderValue(TimeSpan.FromSeconds(20)) } });
            status = await connection.CheckAsync();
            Check(status.Issue is { Code: "RATE_LIMITED", RetryAfter: not null } && handler.Calls == before + 1, "server Retry-After is not shortened");
            handler.Next = (_, _) => Task.FromResult(new HttpResponseMessage((HttpStatusCode)207));
            Check((await connection.CheckAsync()).Availability == CloudAvailability.Available, "connection recovers without rebuilding it");
            var source = Path.Combine(dir, "source");
            await File.WriteAllTextAsync(source, "test");
            handler.Next = (_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable));
            before = handler.Calls;
            var issue = await Failure(() => connection.UploadAsync(source, "file.bin", CloudWriteMode.Replace));
            Check(issue.WriteOutcomeUnknown && issue.CauseCode == "SERVICE_UNAVAILABLE" && handler.Calls == before + 1,
                "ambiguous write never replays");
            var destination = Path.Combine(dir, "download");
            handler.Next = (_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                { Content = new ByteArrayContent([1, 2, 3]) { Headers = { ContentLength = 10 } } });
            _ = await Failure(() => connection.DownloadAsync("file.bin", destination));
            Check(!File.Exists(destination) && !Directory.EnumerateDirectories(dir).Any(), "partial download is not published");
            handler.Next = (_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent([1, 2, 3]) });
            Check(await connection.DownloadAsync("file.bin", destination) && File.ReadAllBytes(destination).SequenceEqual(new byte[] { 1, 2, 3 }), "complete download publishes once");
            _ = await Failure(() => connection.DownloadAsync("file.bin", destination));
            Check(File.ReadAllBytes(destination).SequenceEqual(new byte[] { 1, 2, 3 }), "existing destination is never overwritten");
            var batch1 = Path.Combine(dir, "batch1"); var batch2 = Path.Combine(dir, "batch2");
            handler.Next = (request, _) => Task.FromResult(request.RequestUri!.AbsolutePath.EndsWith("a.bin", StringComparison.Ordinal)
                ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent([1]) }
                : new HttpResponseMessage(HttpStatusCode.Forbidden));
            _ = await Failure(() => connection.DownloadManyAsync([new("a.bin", batch1), new("b.bin", batch2)]));
            Check(!File.Exists(batch1) && !File.Exists(batch2), "failed batch publishes no destination");
            using var otherHandler = new ScriptHandler { Next = (_, _) => Task.FromResult(new HttpResponseMessage((HttpStatusCode)207)) };
            await using var other = CloudTransportFactory.Create(options, new CloudTransportServices { Secrets = secrets, HttpHandler = otherHandler }, policy);
            var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            handler.Next = async (_, token) => { entered.TrySetResult(); await release.Task.WaitAsync(token); return new HttpResponseMessage((HttpStatusCode)207); };
            var pending = connection.CheckAsync();
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            using var cancelled = new CancellationTokenSource();
            var queued = connection.CheckAsync(cancelled.Token);
            cancelled.Cancel();
            try { _ = await queued; throw new Exception("Expected cancellation"); } catch (OperationCanceledException) { }
            Check((await other.CheckAsync()).Availability == CloudAvailability.Available && other.Metrics.HttpRequests == 1 && !pending.IsCompleted,
                "queued cancellation and independent connection are isolated");
            release.TrySetResult();
            _ = await pending;
            Check(connection.ExecutionMetrics.Retries == 1 && connection.ExecutionMetrics.Cancellations == 1, "execution metrics distinguish retries and cancellation");
            using var timeoutHandler = new ScriptHandler { Next = async (_, token) => { await Task.Delay(Timeout.InfiniteTimeSpan, token); return new HttpResponseMessage(HttpStatusCode.OK); } };
            await using var timed = CloudTransportFactory.Create(options, new CloudTransportServices { Secrets = secrets, HttpHandler = timeoutHandler },
                policy with { OperationTimeout = TimeSpan.FromMilliseconds(100) });
            Check((await timed.CheckAsync()).Issue?.Code == "OPERATION_TIMEOUT", "logical operation deadline is enforced");
            await using var invalid = CloudTransportFactory.Create(options with { Endpoint = "http://invalid.test" }, new CloudTransportServices { Secrets = secrets });
            var report = await invalid.DiagnoseAsync(extended: true);
            Check(report.Steps[0].State == CloudDiagnosticState.Failed && report.Steps[1].State == CloudDiagnosticState.NotRun,
                "diagnostics distinguish configuration failure from untested network");
        }
        finally { Directory.Delete(dir, true); }
    }

    private sealed class ScriptHandler : HttpMessageHandler
    {
        public int Calls;
        public Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> Next { get; set; } =
            (_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK));
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Interlocked.Increment(ref Calls);
            return Next(request, ct);
        }
    }
}
