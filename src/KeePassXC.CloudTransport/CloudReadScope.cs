using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net.Http.Headers;

namespace KeePassXC.CloudTransport;

/// <summary>Counts transport calls, not provider-internal API requests, encryption or wire overhead.</summary>
public sealed record CloudMetricsSnapshot(long LogicalOperations, long HttpRequests, long CliInvocations,
    long CacheHits, long CacheMisses, long DownloadedPayloadBytes, long UploadedPayloadBytes,
    TimeSpan HttpElapsed, TimeSpan CliElapsed);

/// <summary>Thread-safe, optional, per-connection or per-operation counters. No paths or credentials.</summary>
public sealed class CloudTransportMetrics
{
    private long _logical, _http, _cli, _hits, _misses, _download, _upload, _httpTicks, _cliTicks;
    private CloudOperationTrace? _activeTrace;
    // The managed connection owns this slot only while holding its operation gate.
    internal CloudOperationTrace? ActiveTrace
    {
        get => Volatile.Read(ref _activeTrace);
        set => Volatile.Write(ref _activeTrace, value);
    }
    internal void Logical(long count = 1) => Interlocked.Add(ref _logical, count);
    internal void Hit() => Interlocked.Increment(ref _hits);
    internal void Miss() => Interlocked.Increment(ref _misses);
    internal long BeginHttp()
    {
        Interlocked.Increment(ref _http);
        ActiveTrace?.Activity(CloudOperationStage.HttpExchange);
        return Stopwatch.GetTimestamp();
    }
    internal long BeginCli()
    {
        Interlocked.Increment(ref _cli);
        ActiveTrace?.Activity(CloudOperationStage.CliInvocation);
        return Stopwatch.GetTimestamp();
    }
    internal void EndHttp(long started)
    {
        Interlocked.Add(ref _httpTicks, Stopwatch.GetElapsedTime(started).Ticks);
        ActiveTrace?.Activity(CloudOperationStage.HttpExchange, activityEnded: true);
    }
    internal void EndCli(long started)
    {
        Interlocked.Add(ref _cliTicks, Stopwatch.GetElapsedTime(started).Ticks);
        ActiveTrace?.Activity(CloudOperationStage.CliInvocation, activityEnded: true);
    }
    internal void Transfer(CloudTransferProgress p)
    {
        if (p.Phase == CloudTransferPhase.Completed)
        {
            if (p.Direction == CloudTransferDirection.Download) Interlocked.Add(ref _download, p.TransferredBytes);
            else Interlocked.Add(ref _upload, p.TransferredBytes);
        }
        ActiveTrace?.Activity(CloudOperationStage.Transfer, p);
    }
    public CloudMetricsSnapshot Snapshot() => new(Interlocked.Read(ref _logical), Interlocked.Read(ref _http),
        Interlocked.Read(ref _cli), Interlocked.Read(ref _hits), Interlocked.Read(ref _misses),
        Interlocked.Read(ref _download), Interlocked.Read(ref _upload),
        TimeSpan.FromTicks(Interlocked.Read(ref _httpTicks)), TimeSpan.FromTicks(Interlocked.Read(ref _cliTicks)));

    internal sealed class ProgressSink(CloudTransportMetrics metrics, IProgress<CloudTransferProgress>? next)
        : IProgress<CloudTransferProgress>
    {
        public void Report(CloudTransferProgress value) { metrics.Transfer(value); next?.Report(value); }
    }
}

// All callers in an observation share a cancellation lifetime. Never persist failed
// requests, and never abandon a provider call while its transport is being disposed.
internal sealed class CloudReadCache(CloudTransportMetrics metrics)
{
    private readonly ConcurrentDictionary<(string Kind, string Key), Lazy<Task<object?>>> _entries = new();
    internal bool Enabled { get; set; } = true;
    internal async Task<T> GetAsync<T>(string kind, string key, Func<Task<T>> load, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (!Enabled) return await load().ConfigureAwait(false);
        var k = (kind, key);
        var candidate = new Lazy<Task<object?>>(async () => await load().ConfigureAwait(false));
        var entry = _entries.GetOrAdd(k, candidate);
        if (ReferenceEquals(entry, candidate)) metrics.Miss(); else metrics.Hit();
        try
        {
            var value = await entry.Value.ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            return (T)value!;
        }
        catch
        {
            // Conditional removal avoids evicting a newer observation of the same key.
            _entries.TryRemove(new KeyValuePair<(string Kind, string Key), Lazy<Task<object?>>>(k, entry));
            throw;
        }
    }
    internal void Clear() => _entries.Clear();
}

public sealed record CloudDownloadRequest(string Path, string Destination);
public sealed record CloudDownloadResult(string Path, bool Found);

/// <summary>
/// A read-only, explicitly bounded observation of a single connection. Cached absence
/// is an observation, not a guarantee. Refresh between safety checks, and after any
/// external write. Refresh and disposal require all outstanding reads to have finished.
/// No write or CAS operation is exposed by this type.
/// </summary>
internal sealed class CloudReadScope : IDisposable
{
    private readonly ICloudTransport _transport;
    private readonly CloudReadCache _cache;
    private readonly CloudTransportMetrics _metrics;
    private readonly bool _ownsTransport;
    private bool _disposed;

    internal CloudReadScope(CloudConnectionOptions options, CloudTransportServices services)
    {
        _ownsTransport = true;
        _metrics = services.Metrics ?? new CloudTransportMetrics();
        _cache = new CloudReadCache(_metrics);
        // No independently expiring Google path-ID cache may survive a refresh.
        _transport = CloudTransportFactory.CreateProvider(options with { GoogleFolderCacheSeconds = 0 },
            services with { Metrics = _metrics, ReadCache = _cache });
    }

    // The managed connection holds its queue lease throughout this observation.
    internal CloudReadScope(ICloudTransport transport, CloudReadCache cache, CloudTransportMetrics metrics)
    {
        _transport = transport;
        _cache = cache;
        _metrics = metrics;
        _cache.Clear();
        _cache.Enabled = true;
    }

    public CloudProvider Provider => _transport.Provider;
    public CloudMetricsSnapshot Metrics => _metrics.Snapshot();
    private void Check() => ObjectDisposedException.ThrowIf(_disposed, this);

    /// <summary>Drop positive and negative metadata observations before a fresh scan.</summary>
    public void Refresh() { Check(); _cache.Clear(); }

    /// <summary>One directory inventory, shared by all readers in this observation.</summary>
    public Task<IReadOnlyList<CloudObjectInfo>> ListAsync(string directory, CancellationToken ct)
    {
        Check(); _metrics.Logical();
        directory = CloudPath.Normalize(directory, true);
        return _cache.GetAsync("inventory", directory, async () =>
        {
            var files = (await _transport.ListAsync(directory, ct).ConfigureAwait(false)).ToArray();
            var prefix = directory.Length == 0 ? "" : directory + "/";
            if (files.Any(f => !f.Path.StartsWith(prefix, StringComparison.Ordinal) ||
                f.Path.Length <= prefix.Length || f.Path[prefix.Length..].Contains('/')) ||
                files.Select(f => f.Path).Distinct(StringComparer.Ordinal).Count() != files.Length)
                throw new CloudSafetyException("Ambiguous or out-of-scope directory inventory");
            return (IReadOnlyList<CloudObjectInfo>)Array.AsReadOnly(files);
        }, ct);
    }

    /// <summary>Exact metadata; null means absence was verified by the provider in this observation.</summary>
    public Task<CloudObjectInfo?> GetInfoAsync(string path, CancellationToken ct)
    {
        Check(); _metrics.Logical(); path = CloudPath.Normalize(path);
        return _cache.GetAsync("object", path, () => _transport.GetInfoAsync(path, ct), ct);
    }

    /// <summary>Group metadata reads by parent directory. Exact probes confirm misses.</summary>
    public async Task<IReadOnlyDictionary<string, CloudObjectInfo?>> GetInfosAsync(
        IEnumerable<string> paths, CancellationToken ct)
    {
        Check();
        var result = new Dictionary<string, CloudObjectInfo?>(StringComparer.Ordinal);
        foreach (var group in paths.Select(p => CloudPath.Normalize(p)).Distinct(StringComparer.Ordinal).GroupBy(Parent))
        {
            var listing = (await ListAsync(group.Key, ct).ConfigureAwait(false)).ToDictionary(f => f.Path, StringComparer.Ordinal);
            foreach (var path in group)
                result.Add(path, listing.TryGetValue(path, out var info) ? info : await GetInfoAsync(path, ct).ConfigureAwait(false));
        }
        return result;
    }

    /// <summary>Only a syntactically strong server ETag may qualify for content reuse.
    /// Never interpret a timestamp, size, weak ETag or wildcard as a strong revision.</summary>
    public static bool IsStrongRevision(CloudProvider provider, string? revision)
        => provider is (CloudProvider.S3 or CloudProvider.CloudflareR2 or CloudProvider.WebDav) &&
            EntityTagHeaderValue.TryParse(revision, out var tag) && tag is { IsWeak: false } && tag.Tag != "*";

    public Task<bool> DownloadAsync(string path, string destination, CancellationToken ct)
    {
        Check(); _metrics.Logical();
        return _transport.DownloadAsync(CloudPath.Normalize(path), destination, ct);
    }

    /// <summary>Download explicit files only. Proton can transfer a group in a single CLI invocation;
    /// other transports use their native single-file GET with shared metadata observations.
    /// Destinations must be distinct, unused and owned by the caller. If a group fails,
    /// discard all outputs from the call; no partial result is returned.</summary>
    public async Task<IReadOnlyList<CloudDownloadResult>> DownloadManyAsync(
        IReadOnlyList<CloudDownloadRequest> requests, CancellationToken ct)
    {
        Check(); ct.ThrowIfCancellationRequested();
        var batch = requests.Select(r => new CloudDownloadRequest(CloudPath.Normalize(r.Path),
            Path.GetFullPath(r.Destination))).ToArray();
        if (batch.Select(r => r.Path).Distinct(StringComparer.Ordinal).Count() != batch.Length ||
            batch.Select(r => r.Destination).Distinct(StringComparer.OrdinalIgnoreCase).Count() != batch.Length ||
            batch.Any(r => File.Exists(r.Destination) || Directory.Exists(r.Destination)))
            throw new CloudSafetyException("Batch download requires unique unused destinations and object paths");
        _metrics.Logical(batch.Length);
        if (_transport is ProtonDriveTransport proton)
            return await proton.DownloadManyScopedAsync(batch, ct).ConfigureAwait(false);
        var result = new List<CloudDownloadResult>(batch.Length);
        foreach (var request in batch)
        {
            ct.ThrowIfCancellationRequested();
            result.Add(new(request.Path, await _transport.DownloadAsync(request.Path, request.Destination, ct).ConfigureAwait(false)));
        }
        return result;
    }

    internal static string Parent(string path) => path.Contains('/') ? path[..path.LastIndexOf('/')] : "";

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _cache.Clear();
        _cache.Enabled = false;
        if (_ownsTransport) _transport.Dispose();
    }
}

// Count actual application-level sends (including OAuth). Preserve ownership of an
// injected test handler; the wrapper itself is always owned by HttpClient.
internal sealed class CountingHttpHandler(HttpMessageHandler inner, bool own, CloudTransportMetrics metrics) : HttpMessageHandler
{
    private readonly HttpMessageInvoker _invoker = new(inner, own);
    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var started = metrics.BeginHttp();
        try { return await _invoker.SendAsync(request, cancellationToken).ConfigureAwait(false); }
        finally { metrics.EndHttp(started); }
    }
    protected override void Dispose(bool disposing)
    {
        if (disposing) _invoker.Dispose();
        base.Dispose(disposing);
    }
}
