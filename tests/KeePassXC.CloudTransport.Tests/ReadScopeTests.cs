using System.Net;
using KeePassXC.CloudTransport;

internal static class ReadScopeTests
{
    private static void Check(bool condition, string name)
    {
        if (!condition) throw new Exception(name);
        Console.WriteLine("[PASS] ReadScopeTests / " + name);
    }
    private static async Task Throws<T>(Func<Task> action) where T : Exception
    {
        try { await action(); }
        catch (T) { return; }
        throw new Exception("Expected " + typeof(T).Name);
    }
    internal static async Task RunAsync()
    {
        var dir = Path.Combine(Path.GetTempPath(), "cloudscope-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var secrets = new MemorySecrets();
            secrets.Write("s3", "AKIDEXAMPLE", "TEST_ONLY_SECRET");
            secrets.Write("dav", "demo", "example_password");
            secrets.Write("google-refresh", "demo-client", "test-refresh");
            var executable = Path.Combine(dir, "cli.exe");
            await File.WriteAllTextAsync(executable, "test fixture only");
            var cli = new BatchCli();
            using (var scope = CloudTransportFactory.OpenReadScope(new CloudConnectionOptions
            {
                Provider = CloudProvider.ProtonDrive, ProtonCliExecutable = executable
            }, new CloudTransportServices { Secrets = secrets, Cli = cli }))
            {
                var first = await Task.WhenAll(scope.ListAsync("vault/versions", default), scope.ListAsync("vault/versions", default));
                Check(first.All(x => x.Count == 30) && cli.Lists == 3, "Proton concurrent inventory coalesces three path listings");
                var paths = first[0].Select((x, i) => new CloudDownloadRequest(x.Path, Path.Combine(dir, "out-" + i))).ToArray();
                var results = await scope.DownloadManyAsync(paths, default);
                Check(results.All(x => x.Found) && cli.Lists == 3 && cli.Downloads == 2,
                    "30 Proton metadata files use two download commands without repeated traversal");
                Check(paths.All(x => File.ReadAllText(x.Destination) == "json"), "every explicit destination receives its file");
                Check(scope.Metrics.CliInvocations == 5 && scope.Metrics.DownloadedPayloadBytes == 120 && scope.Metrics.CacheHits > 0,
                    "CLI calls, payload bytes and cache hits are measured");
                scope.Refresh();
                cli.AddFile = true;
                Check((await scope.ListAsync("vault/versions", default)).Count == 31 && cli.Lists == 6,
                    "refresh sees newly created object");
                cli.BadBatch = true;
                await Throws<CloudSafetyException>(() => scope.DownloadManyAsync(new[]
                {
                    new CloudDownloadRequest(paths[0].Path, Path.Combine(dir, "bad-1")),
                    new CloudDownloadRequest(paths[1].Path, Path.Combine(dir, "bad-2"))
                }, default));
                Check(!File.Exists(Path.Combine(dir, "bad-1")) && !File.Exists(Path.Combine(dir, "bad-2")),
                    "incomplete native batch is rejected before publishing destinations");
                scope.Refresh(); cli.FailList = true;
                await Throws<CloudTransportException>(() => scope.ListAsync("vault/versions", default));
                cli.FailList = false;
                Check((await scope.ListAsync("vault/versions", default)).Count == 31, "failed listing is never cached as absence");
            }
            foreach (var provider in new[] { CloudProvider.S3, CloudProvider.CloudflareR2, CloudProvider.WebDav })
            {
                var handler = new InventoryHandler(provider);
                var options = new CloudConnectionOptions { Provider = provider,
                    Endpoint = provider == CloudProvider.CloudflareR2 ? "https://abc.r2.cloudflarestorage.com" : "https://cloud.example.test/",
                    Bucket = "test-bucket", S3Region = provider == CloudProvider.CloudflareR2 ? "auto" : "us-east-1",
                    CredentialTarget = provider == CloudProvider.WebDav ? "dav" : "s3" };
                using var scope = CloudTransportFactory.OpenReadScope(options, new CloudTransportServices { Secrets = secrets, HttpHandler = handler });
                var metadata = await scope.GetInfosAsync(new[] { "items/a.json", "items/b.json" }, default);
                Check(metadata.Count == 2 && metadata.Values.All(x => x?.Revision == "\"v1\"") && scope.Metrics.HttpRequests == 1,
                    provider + " groups metadata into one listing");
                _ = await scope.GetInfosAsync(new[] { "items/a.json", "items/b.json" }, default);
                Check(scope.Metrics.HttpRequests == 1, provider + " reuses scoped inventory");
                scope.Refresh(); handler.Revision = "v2";
                Check((await scope.GetInfosAsync(new[] { "items/a.json" }, default))["items/a.json"]?.Revision == "\"v2\"" &&
                    scope.Metrics.HttpRequests == 2, provider + " refresh uses new revision");
                await using var connection = CloudTransportFactory.Create(options, new CloudTransportServices { Secrets = secrets, HttpHandler = handler });
                var managed = await connection.GetInfosAsync(new[] { "items/a.json", "items/b.json" });
                Check(managed.Count == 2 && connection.Metrics.HttpRequests == 1, provider + " facade groups metadata");
                handler.Revision = "v3";
                Check((await connection.GetInfosAsync(new[] { "items/a.json" }))["items/a.json"]?.Revision == "\"v3\"" &&
                    connection.Metrics.HttpRequests == 2, provider + " facade does not reuse stale observations");
            }
            var googleHandler = new GoogleHandler();
            using (var scope = CloudTransportFactory.OpenReadScope(new CloudConnectionOptions
            {
                Provider = CloudProvider.GoogleDrive, GoogleClientId = "demo-client", GoogleRefreshTokenTarget = "google-refresh",
                GoogleExpectedAccount = "demo@example.test"
            }, new CloudTransportServices { Secrets = secrets, HttpHandler = googleHandler }))
            {
                _ = await scope.ListAsync("vault", default);
                var count = scope.Metrics.HttpRequests;
                _ = await scope.GetInfoAsync("vault/a.json", default);
                _ = await scope.GetInfoAsync("vault/b.json", default);
                Check(scope.Metrics.HttpRequests == count, "Google path and children listing reused by exact lookup");
                scope.Refresh();
                _ = await scope.ListAsync("vault", default);
                Check(scope.Metrics.HttpRequests == count + 2, "Google refresh invalidates path and child listing together");
            }
            await using (var connection = CloudTransportFactory.Create(new CloudConnectionOptions
            {
                Provider = CloudProvider.GoogleDrive, GoogleClientId = "demo-client", GoogleRefreshTokenTarget = "google-refresh",
                GoogleExpectedAccount = "demo@example.test"
            }, new CloudTransportServices { Secrets = secrets, HttpHandler = googleHandler }))
            {
                var first = await connection.GetInfosAsync(new[] { "vault/a.json", "vault/b.json" });
                var calls = connection.Metrics.HttpRequests;
                var next = await connection.GetInfosAsync(new[] { "vault/a.json", "vault/b.json" });
                Check(first.Values.All(x => x is not null) && next.Values.All(x => x is not null) &&
                    calls == 4 && connection.Metrics.HttpRequests == calls + 2, "Google facade reuses verified token but refreshes inventory");
            }
            var managedCli = new BatchCli();
            await using (var connection = CloudTransportFactory.Create(new CloudConnectionOptions
            {
                Provider = CloudProvider.ProtonDrive, ProtonCliExecutable = executable
            }, new CloudTransportServices { Secrets = secrets, Cli = managedCli }))
            {
                var requests = Enumerable.Range(0, 30).Select(i => new CloudDownloadRequest(
                    "vault/versions/" + i + ".json", Path.Combine(dir, "managed-" + i))).ToArray();
                Check((await connection.DownloadManyAsync(requests)).All(x => x.Found) && managedCli.Lists == 3 &&
                    managedCli.Downloads == 2 && !connection.SupportsIndependentAuthenticationProfiles,
                    "Proton facade retains native batching and discloses shared-session limitation");
            }
            Check(CloudReadScope.IsStrongRevision(CloudProvider.S3, "\"abc\"") &&
                !CloudReadScope.IsStrongRevision(CloudProvider.ProtonDrive, "\"abc\"") &&
                !CloudReadScope.IsStrongRevision(CloudProvider.GoogleDrive, "\"abc\"") &&
                !CloudReadScope.IsStrongRevision(CloudProvider.WebDav, "W/\"abc\"") &&
                !CloudReadScope.IsStrongRevision(CloudProvider.S3, "*") &&
                !CloudReadScope.IsStrongRevision(CloudProvider.S3, "123"), "only strong provider ETags qualify for content reuse");
        }
        finally { Directory.Delete(dir, true); }
    }

    private sealed class BatchCli : ICloudCliRunner
    {
        public int Lists, Downloads;
        public bool AddFile, BadBatch, FailList;
        public Task<string> RunAsync(string executable, TimeSpan timeout, CancellationToken ct, params string[] args)
        {
            ct.ThrowIfCancellationRequested();
            if (args[1] == "list")
            {
                Lists++;
                if (FailList) throw new CloudTransportException("NEEDS_AUTH", CloudFailureKind.Authentication, "test rejection");
                var result = args[2] switch
                {
                    "/my-files" => "[{\"name\":\"vault\",\"type\":\"folder\"}]",
                    "/my-files/vault" => "[{\"name\":\"versions\",\"type\":\"folder\"}]",
                    "/my-files/vault/versions" => "[" + string.Join(",", Enumerable.Range(0, AddFile ? 31 : 30).Select(i =>
                        "{\"name\":\"" + i + ".json\",\"type\":\"file\",\"modificationTime\":\"2026-11-19T10:00:00Z\"}")) + "]",
                    _ => throw new Exception("Unexpected test path")
                };
                return Task.FromResult(result);
            }
            if (args[1] != "download") throw new Exception("Unexpected CLI action");
            Downloads++;
            var json = Array.IndexOf(args, "--json");
            var folder = args[json - 1];
            var remotes = args[2..(json - 1)];
            foreach (var path in remotes) File.WriteAllText(Path.Combine(folder, path.Split('/')[^1]), "json");
            return Task.FromResult("{\"failedItems\":0,\"transferredItems\":" + (BadBatch ? remotes.Length - 1 : remotes.Length) + "}");
        }
    }
    private sealed class InventoryHandler(CloudProvider provider) : HttpMessageHandler
    {
        public string Revision = "v1";
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            var content = provider == CloudProvider.WebDav
                ? "<d:multistatus xmlns:d=\"DAV:\">" + string.Join("", new[] { "a", "b" }.Select(n =>
                    $"<d:response><d:href>/items/{n}.json</d:href><d:propstat><d:prop><d:getetag>&quot;{Revision}&quot;</d:getetag><d:getcontentlength>4</d:getcontentlength></d:prop><d:status>HTTP/1.1 200 OK</d:status></d:propstat></d:response>")) + "</d:multistatus>"
                : "<ListBucketResult xmlns=\"http://s3.amazonaws.com/doc/2006-03-01/\"><IsTruncated>false</IsTruncated>" + string.Join("", new[] { "a", "b" }.Select(n =>
                    $"<Contents><Key>items/{n}.json</Key><Size>4</Size><ETag>&quot;{Revision}&quot;</ETag></Contents>")) + "</ListBucketResult>";
            if (provider == CloudProvider.WebDav && request.Method.Method != "PROPFIND" ||
                provider != CloudProvider.WebDav && !request.RequestUri!.Query.Contains("list-type=2", StringComparison.Ordinal))
                throw new Exception("Batch metadata unexpectedly used individual HEAD");
            return Task.FromResult(new HttpResponseMessage(provider == CloudProvider.WebDav ? (HttpStatusCode)207 : HttpStatusCode.OK)
                { Content = new StringContent(content) });
        }
    }
    private sealed class GoogleHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            var uri = request.RequestUri!.AbsoluteUri;
            var q = Uri.UnescapeDataString(uri);
            var body = uri.Contains("oauth2.googleapis.com/token", StringComparison.Ordinal) ? "{\"access_token\":\"test_access\",\"expires_in\":3600}" :
                uri.Contains("/about?", StringComparison.Ordinal) ? "{\"user\":{\"emailAddress\":\"demo@example.test\"}}" :
                q.Contains("'root' in parents", StringComparison.Ordinal) ? "{\"files\":[{\"id\":\"folder-id\",\"name\":\"vault\",\"mimeType\":\"application/vnd.google-apps.folder\"}]}" :
                q.Contains("'folder-id' in parents", StringComparison.Ordinal) ? "{\"files\":[{\"id\":\"a\",\"name\":\"a.json\",\"mimeType\":\"application/json\"},{\"id\":\"b\",\"name\":\"b.json\",\"mimeType\":\"application/json\"}]}" :
                throw new Exception("Unexpected Google request");
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body) });
        }
    }
}
