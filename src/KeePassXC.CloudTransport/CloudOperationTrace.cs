using System.Diagnostics;

namespace KeePassXC.CloudTransport;

/// <summary>The last observed activity, not a claim that an independent network test was performed.</summary>
public enum CloudOperationStage
{
    ConnectionQueue, ProtonSession, Configuration, ProviderWork, ConnectionProbe,
    Authentication, RemoteRoot, HttpExchange, CliInvocation, Transfer, RetryDelay
}

/// <summary>Statistics for one logical operation, including all attempts. Transport time can overlap.</summary>
public sealed record CloudOperationStatistics(TimeSpan Elapsed, TimeSpan QueueTime,
    TimeSpan ProtonSessionWait, TimeSpan ExecutionTime, int Attempts, int Retries,
    CloudMetricsSnapshot TransportMetrics);

/// <summary>Redacted, ordered updates within an operation. ActivityEnded does not indicate success.
/// Only a terminal operation phase confirms the logical outcome.</summary>
public sealed record CloudOperationUpdate(Guid ConnectionId, Guid OperationId, CloudProvider Provider,
    CloudOperation Operation, CloudOperationPhase Phase, CloudOperationStage Stage, long Sequence,
    CloudOperationStatistics Statistics, CloudIssue? Issue = null, CloudDiagnosticStep? DiagnosticStep = null,
    CloudTransferProgress? Transfer = null, TimeSpan? RetryDelay = null, bool ActivityEnded = false);

internal sealed class CloudOperationTrace
{
    private static readonly CloudMetricsSnapshot Empty = new(0, 0, 0, 0, 0, 0, 0, TimeSpan.Zero, TimeSpan.Zero);
    private readonly object _sync = new();
    private readonly Guid _connectionId;
    private readonly CloudProvider _provider;
    private readonly CloudOperation _operation;
    private readonly CloudTransportMetrics _metrics;
    private readonly Action<CloudOperationUpdate>? _sink;
    private readonly CloudDiagnosticStep[] _steps;
    private readonly long _start = Stopwatch.GetTimestamp();
    private long? _acquired, _sessionStart, _sessionEnd, _finished;
    private CloudMetricsSnapshot? _baseline, _finalMetrics;
    private long _sequence;
    private int _attempt, _retries;
    private CloudOperationPhase _phase = CloudOperationPhase.Queued;
    private CloudOperationStage _stage = CloudOperationStage.ConnectionQueue;
    internal Guid Id { get; } = Guid.NewGuid();
    internal long Start => _start;
    internal CloudOperationStage Stage { get { lock (_sync) return _stage; } }
    internal CloudOperationStatistics Statistics { get { lock (_sync) return Snapshot(); } }
    internal IReadOnlyList<CloudDiagnosticStep> Steps { get { lock (_sync) return Array.AsReadOnly(_steps.ToArray()); } }

    internal CloudOperationTrace(Guid connectionId, CloudProvider provider, CloudOperation operation,
        CloudTransportMetrics metrics, Action<CloudOperationUpdate>? sink, string[]? codes = null)
    {
        _connectionId = connectionId;
        _provider = provider;
        _operation = operation;
        _metrics = metrics;
        _sink = sink;
        _steps = (codes ?? []).Select(code => new CloudDiagnosticStep(code, CloudDiagnosticState.NotRun)).ToArray();
    }

    internal void Acquired()
    {
        lock (_sync)
        {
            _acquired = Stopwatch.GetTimestamp();
            _baseline = _metrics.Snapshot();
        }
    }
    internal void BeginSessionWait()
    {
        lock (_sync)
        {
            _sessionStart = Stopwatch.GetTimestamp();
            _stage = CloudOperationStage.ProtonSession;
            Emit();
        }
    }
    internal void EndSessionWait()
    {
        lock (_sync) { _sessionEnd = Stopwatch.GetTimestamp(); }
    }
    internal void Activity(CloudOperationStage stage, CloudTransferProgress? transfer = null, bool activityEnded = false)
    {
        lock (_sync)
        {
            if (_finished.HasValue) return;
            _stage = stage;
            Emit(transfer: transfer, activityEnded: activityEnded);
        }
    }
    internal void Phase(CloudOperationPhase phase, int attempt, CloudIssue? issue = null, TimeSpan? retryDelay = null)
    {
        lock (_sync)
        {
            _phase = phase;
            _attempt = attempt;
            if (phase == CloudOperationPhase.Running) _stage = CloudOperationStage.Configuration;
            if (phase == CloudOperationPhase.Retrying)
            {
                _retries++;
                _stage = CloudOperationStage.RetryDelay;
            }
            Emit(issue, retryDelay: retryDelay);
        }
    }
    internal void Step(string code, CloudDiagnosticState state, CloudIssue? issue = null)
    {
        lock (_sync)
        {
            var index = Array.FindIndex(_steps, step => step.Code == code);
            if (index < 0) return;
            _steps[index] = new(code, state, issue);
            Emit(issue, step: _steps[index]);
        }
    }
    internal void Finish(CloudOperationPhase phase, int attempt, CloudIssue? issue = null)
    {
        lock (_sync)
        {
            if (_finished.HasValue) return;
            _finished = Stopwatch.GetTimestamp();
            _finalMetrics = Delta();
            var previousPhase = _phase;
            _phase = phase;
            _attempt = attempt;
            // Publish all final diagnostic states before the single terminal operation event.
            for (var i = 0; i < _steps.Length; i++)
            {
                if (_steps[i].State == CloudDiagnosticState.Running)
                    _steps[i] = _steps[i] with
                    {
                        State = phase == CloudOperationPhase.Cancelled ? CloudDiagnosticState.Cancelled : CloudDiagnosticState.Failed,
                        Issue = issue
                    };
                else if (_steps[i].State != CloudDiagnosticState.NotRun) continue;
                Emit(_steps[i].Issue, step: _steps[i], phaseOverride: previousPhase);
            }
            Emit(issue);
        }
    }
    private CloudMetricsSnapshot Delta()
    {
        if (_baseline is not { } b) return Empty;
        var a = _metrics.Snapshot();
        return new(a.LogicalOperations - b.LogicalOperations, a.HttpRequests - b.HttpRequests,
            a.CliInvocations - b.CliInvocations, a.CacheHits - b.CacheHits, a.CacheMisses - b.CacheMisses,
            a.DownloadedPayloadBytes - b.DownloadedPayloadBytes, a.UploadedPayloadBytes - b.UploadedPayloadBytes,
            a.HttpElapsed - b.HttpElapsed, a.CliElapsed - b.CliElapsed);
    }
    private CloudOperationStatistics Snapshot()
    {
        var end = _finished ?? Stopwatch.GetTimestamp();
        var elapsed = Stopwatch.GetElapsedTime(_start, end);
        var queue = Stopwatch.GetElapsedTime(_start, _acquired ?? end);
        var session = _sessionStart is long start ? Stopwatch.GetElapsedTime(start, _sessionEnd ?? end) : TimeSpan.Zero;
        var execution = elapsed - queue - session;
        return new(elapsed, queue, session, execution < TimeSpan.Zero ? TimeSpan.Zero : execution,
            _attempt, _retries, _finalMetrics ?? Delta());
    }
    private void Emit(CloudIssue? issue = null, CloudDiagnosticStep? step = null,
        CloudTransferProgress? transfer = null, TimeSpan? retryDelay = null, bool activityEnded = false,
        CloudOperationPhase? phaseOverride = null)
    {
        if (_sink is null) return;
        // The observer is isolated from provider outcomes; it must not block or synchronously re-enter.
        try
        {
            _sink(new(_connectionId, Id, _provider, _operation, phaseOverride ?? _phase, _stage, ++_sequence,
                Snapshot(), issue, step, transfer, retryDelay, activityEnded));
        }
        catch (Exception) { }
    }
}
