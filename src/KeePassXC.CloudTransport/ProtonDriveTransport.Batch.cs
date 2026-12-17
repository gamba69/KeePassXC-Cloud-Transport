using System.Text.Json;

namespace KeePassXC.CloudTransport;

internal sealed partial class ProtonDriveTransport
{
    // Official CLI download accepts multiple explicitly named remote paths followed
    // by a local folder. Never download the entire versions folder (it also contains KDBX).
    // Bound command size on Windows and avoid basename collisions in the staging folder.
    internal async Task<IReadOnlyList<CloudDownloadResult>> DownloadManyScopedAsync(
        IReadOnlyList<CloudDownloadRequest> requests, CancellationToken ct)
    {
        var results = new List<CloudDownloadResult>(requests.Count);
        foreach (var group in requests.GroupBy(r => CloudReadScope.Parent(r.Path)))
        {
            var existing = new List<CloudDownloadRequest>();
            foreach (var request in group)
            {
                ct.ThrowIfCancellationRequested();
                if (await ExistsAsync(PathFor(request.Path), false, ct).ConfigureAwait(false)) existing.Add(request);
                else results.Add(new(request.Path, false));
            }
            // Case-sensitive remote names may collide on Windows. Read such names individually.
            if (existing.Select(r => r.Path.Split('/')[^1]).Distinct(StringComparer.OrdinalIgnoreCase).Count() != existing.Count)
            {
                foreach (var request in existing)
                    results.Add(new(request.Path, await DownloadAsync(request.Path, request.Destination, ct).ConfigureAwait(false)));
                continue;
            }
            var batch = new List<CloudDownloadRequest>();
            var chars = 0;
            foreach (var request in existing)
            {
                var cost = PathFor(request.Path).Length + 3;
                if (batch.Count == 24 || chars + cost > 20000)
                {
                    await DownloadBatchCoreAsync(batch, ct).ConfigureAwait(false);
                    results.AddRange(batch.Select(r => new CloudDownloadResult(r.Path, true)));
                    batch.Clear(); chars = 0;
                }
                batch.Add(request); chars += cost;
            }
            if (batch.Count != 0)
            {
                await DownloadBatchCoreAsync(batch, ct).ConfigureAwait(false);
                results.AddRange(batch.Select(r => new CloudDownloadResult(r.Path, true)));
            }
        }
        var byPath = results.ToDictionary(r => r.Path, StringComparer.Ordinal);
        return requests.Select(r => byPath[r.Path]).ToArray();
    }

    private async Task DownloadBatchCoreAsync(IReadOnlyList<CloudDownloadRequest> batch, CancellationToken ct)
    {
        if (batch.Count == 1)
        {
            if (!await DownloadAsync(batch[0].Path, batch[0].Destination, ct).ConfigureAwait(false))
                throw new CloudSafetyException("Proton listed file disappeared during batch download");
            return;
        }
        var names = batch.Select(r => r.Path.Split('/')[^1]).ToArray();
        // Restrict the native batch to safe local basenames. Existing single-file API
        // retains its behavior; unusual names must not escape the staging directory.
        if (names.Any(n => n.IndexOfAny(System.IO.Path.GetInvalidFileNameChars()) >= 0 ||
            n.EndsWith('.') || n.EndsWith(' ') || n.Contains('\\') || n.Contains('/')))
            throw new CloudSafetyException("Proton filename cannot be staged safely");
        var folder = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "cloudtransport-proton-batch-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        var meters = batch.Select(_ => new TransferMeter(Provider, CloudTransferDirection.Download, _progress, live: false)).ToArray();
        try
        {
            foreach (var meter in meters) meter.Begin(null);
            _events?.Invoke(new("Download", "Proton Drive batch download started"));
            var args = new[] { "filesystem", "download" }.Concat(batch.Select(r => PathFor(r.Path)))
                .Concat(new[] { folder, "--json", "--file-conflict-strategy", "skip" }).ToArray();
            var output = await RunAsync(ct, args).ConfigureAwait(false);
            using var report = JsonDocument.Parse(output);
            var root = report.RootElement;
            if (root.ValueKind != JsonValueKind.Object ||
                !root.TryGetProperty("failedItems", out var failed) || failed.GetInt32() != 0 ||
                !root.TryGetProperty("transferredItems", out var count) || count.GetInt32() != batch.Count)
                throw new CloudSafetyException("Proton CLI did not confirm every batch item");
            var actual = Directory.EnumerateFileSystemEntries(folder).ToArray();
            if (actual.Length != batch.Count || actual.Any(p =>
                (File.GetAttributes(p) & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0) ||
                !actual.Select(p => System.IO.Path.GetFileName(p)).ToHashSet(StringComparer.Ordinal).SetEquals(names))
                throw new CloudSafetyException("Proton batch output differs from requested files");
            ct.ThrowIfCancellationRequested();
            for (var i = 0; i < batch.Count; i++)
            {
                var source = System.IO.Path.Combine(folder, names[i]);
                var length = new FileInfo(source).Length;
                File.Move(source, batch[i].Destination);
                meters[i].CompleteFromCli(length);
            }
            _events?.Invoke(new("Download", "Proton Drive batch download finished"));
        }
        finally { try { Directory.Delete(folder, true); } catch (IOException) { } catch (UnauthorizedAccessException) { } }
    }
}
