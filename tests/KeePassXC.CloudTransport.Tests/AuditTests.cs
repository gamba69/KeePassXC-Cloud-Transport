using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using KeePassXC.CloudTransport;

internal static class AuditTests
{
    private static void Check(bool condition, string name)
    {
        if (!condition) throw new Exception(name);
        Console.WriteLine("[PASS] AuditTests / " + name);
    }

    private static async Task<CloudIssue> Failure(Func<Task> work)
    {
        try { await work().ConfigureAwait(false); }
        catch (CloudOperationException e) { return e.Issue; }
        throw new Exception("Unsafe response was accepted");
    }

    private static HttpResponseMessage Reply(HttpStatusCode status, string body)
        => new(status) { Content = new StringContent(body) };

    internal static HttpResponseMessage DavCollectionReply(HttpRequestMessage request)
        => Reply((HttpStatusCode)207, "<d:multistatus xmlns:d=\"DAV:\"><d:response><d:href>" +
            System.Security.SecurityElement.Escape(request.RequestUri!.AbsolutePath) +
            "</d:href><d:propstat><d:prop><d:resourcetype><d:collection/></d:resourcetype></d:prop><d:status>HTTP/1.1 200 OK</d:status></d:propstat></d:response></d:multistatus>");

    internal static async Task RunAsync()
    {
        var secrets = new MemorySecrets();
        secrets.Write("s3", "TESTACCESSKEY", "test-only-secret");
        secrets.Write("dav", "test", "test-only");
        secrets.Write("google", "test-client", "test-refresh");
        var folder = Path.Combine(Path.GetTempPath(), "cloudtransport-audit-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        try
        {
            foreach (var provider in new[] { CloudProvider.S3, CloudProvider.CloudflareR2 })
            {
                using var handler = new Handler();
                await using var connection = CloudTransportFactory.Create(new CloudConnectionOptions
                {
                    Provider = provider, Endpoint = provider == CloudProvider.S3 ? "https://s3.invalid/" : "https://test.r2.cloudflarestorage.com/",
                    Bucket = "test-bucket", S3Region = provider == CloudProvider.S3 ? "us-east-1" : "auto", CredentialTarget = "s3"
                }, new CloudTransportServices { Secrets = secrets, HttpHandler = handler });
                await connection.EnsureDirectoryAsync("virtual").ConfigureAwait(false);
                Check(handler.Calls == 0 && connection.LastStatus.Availability == CloudAvailability.Unknown, provider + " virtual directory is not a successful network probe");
                handler.Next = (_, _) => Task.FromResult(Reply(HttpStatusCode.OK, "<Error><Code>AccessDenied</Code></Error>"));
                Check((await connection.CheckAsync().ConfigureAwait(false)).Availability != CloudAvailability.Available, provider + " error XML is not a successful empty listing");
                handler.Next = (_, _) => Task.FromResult(Reply(HttpStatusCode.OK, "<ListBucketResult/>"));
                _ = await Failure(() => connection.ListAsync("")).ConfigureAwait(false);
                Check(true, provider + " missing truncation flag rejected");
                handler.Next = (_, _) => Task.FromResult(Reply(HttpStatusCode.OK, "<ListBucketResult><IsTruncated>true</IsTruncated><NextContinuationToken>same</NextContinuationToken></ListBucketResult>"));
                var before = handler.Calls;
                _ = await Failure(() => connection.ListAsync("")).ConfigureAwait(false);
                Check(handler.Calls == before + 2, provider + " repeated pagination token stops immediately");
                handler.Next = (_, _) => Task.FromResult(Reply(HttpStatusCode.OK, "<ListBucketResult><IsTruncated>false</IsTruncated></ListBucketResult>"));
                Check((await connection.ListAsync("").ConfigureAwait(false)).Count == 0, provider + " valid empty inventory accepted");
                var source = Path.Combine(folder, "source.bin");
                var payload = new byte[] { 1, 2, 3, 4 };
                await File.WriteAllBytesAsync(source, payload).ConfigureAwait(false);
                handler.Next = async (request, token) =>
                {
                    var actual = await request.Content!.ReadAsByteArrayAsync(token).ConfigureAwait(false);
                    var declared = request.Headers.GetValues("x-amz-content-sha256").Single();
                    Check(actual.SequenceEqual(payload) && declared == Convert.ToHexStringLower(SHA256.HashData(actual)), provider + " signed digest matches the transferred bytes");
                    return new HttpResponseMessage(HttpStatusCode.OK);
                };
                await connection.UploadAsync(source, "source.bin", CloudWriteMode.Replace).ConfigureAwait(false);
            }
            using (var handler = new Handler())
            {
                handler.Next = (request, _) => Task.FromResult(request.RequestUri!.Host == "oauth2.googleapis.com"
                    ? Reply(HttpStatusCode.OK, "{\"access_token\":\"test-access\",\"expires_in\":3600}")
                    : request.RequestUri!.AbsolutePath.EndsWith("/about", StringComparison.Ordinal)
                    ? Reply(HttpStatusCode.OK, "{\"user\":{\"emailAddress\":\"test@example.invalid\"}}")
                    : Reply(HttpStatusCode.OK, "{\"incompleteSearch\":true,\"files\":[]}"));
                await using var google = CloudTransportFactory.Create(new CloudConnectionOptions
                {
                    Provider = CloudProvider.GoogleDrive, GoogleClientId = "test-client", GoogleRefreshTokenTarget = "google", GoogleExpectedAccount = "test@example.invalid"
                }, new CloudTransportServices { Secrets = secrets, HttpHandler = handler });
                _ = await Failure(() => google.ListAsync("")).ConfigureAwait(false);
                Check(true, "Google incomplete search is not empty inventory");
                handler.Next = (_, _) => Task.FromResult(Reply(HttpStatusCode.OK, "{\"files\":[{\"id\":\"folder-id\",\"name\":\"folder\",\"mimeType\":\"application/vnd.google-apps.folder\"}]}"));
                var before = handler.Calls;
                _ = await Failure(() => google.DeleteAsync("folder")).ConfigureAwait(false);
                Check(handler.Calls == before + 1, "Google file deletion never dispatches deletion of a folder");
                handler.Next = (request, _) => Task.FromResult(request.Method == HttpMethod.Get
                    ? Reply(HttpStatusCode.OK, "{\"files\":[]}")
                    : throw new InvalidOperationException("Unexpected delete request"));
                before = handler.Calls;
                await google.DeleteAsync("absent.bin").ConfigureAwait(false);
                Check(handler.Calls == before + 1, "Google confirmed absence does not dispatch DELETE");
                handler.Next = (_, _) => Task.FromResult(Reply(HttpStatusCode.OK, "{\"incompleteSearch\":true,\"files\":[]}"));
                _ = await Failure(() => google.DeleteAsync("absent.bin")).ConfigureAwait(false);
                Check(true, "Google incomplete inventory cannot confirm deletion");
                handler.Next = (request, _) => Task.FromResult(request.RequestUri!.Host == "oauth2.googleapis.com"
                    ? Reply(HttpStatusCode.OK, "{\"access_token\":\"test-access\",\"expires_in\":3600}")
                    : request.RequestUri!.AbsolutePath.EndsWith("/about", StringComparison.Ordinal)
                    ? Reply(HttpStatusCode.OK, "{\"user\":{\"emailAddress\":\"test@example.invalid\"}}")
                    : Reply(HttpStatusCode.OK, "{\"files\":[]}"));
                await using var missingRoot = CloudTransportFactory.Create(new CloudConnectionOptions
                {
                    Provider = CloudProvider.GoogleDrive, RemotePrefix = "missing", GoogleClientId = "test-client",
                    GoogleRefreshTokenTarget = "google", GoogleExpectedAccount = "test@example.invalid"
                }, new CloudTransportServices { Secrets = secrets, HttpHandler = handler });
                var report = await missingRoot.DiagnoseAsync(extended: true).ConfigureAwait(false);
                Check(report.Status.Issue?.Code == "REMOTE_ROOT_MISSING" && report.Steps[2].State == CloudDiagnosticState.Failed,
                    "Google absent configured root fails extended diagnostics");
            }
            var fakeCli = Path.Combine(folder, "fake-cli.exe");
            await File.WriteAllTextAsync(fakeCli, "fixture only").ConfigureAwait(false);
            var cli = new InventoryCli();
            await using (var proton = CloudTransportFactory.Create(new CloudConnectionOptions
            {
                Provider = CloudProvider.ProtonDrive, RemotePrefix = "missing", ProtonCliExecutable = fakeCli
            }, new CloudTransportServices { Secrets = secrets, Cli = cli }))
            {
                var report = await proton.DiagnoseAsync(extended: true).ConfigureAwait(false);
                Check(report.Status.Issue?.Code == "REMOTE_ROOT_MISSING" && report.Steps[2].State == CloudDiagnosticState.Failed,
                    "Proton absent configured root fails extended diagnostics");
                var calls = cli.TrashCalls;
                await proton.DeleteAsync("absent.bin").ConfigureAwait(false);
                Check(cli.TrashCalls == calls, "Proton confirmed absence does not dispatch trash");
                cli.Inventory = "[{\"name\":\"file\",\"type\":\"unexpected\"}]";
                Check((await proton.CheckAsync().ConfigureAwait(false)).Availability != CloudAvailability.Available,
                    "Proton unknown object type is not silently ignored");
            }
            using (var handler = new Handler())
            {
                await using var dav = CloudTransportFactory.Create(new CloudConnectionOptions
                {
                    Provider = CloudProvider.WebDav, Endpoint = "https://dav.invalid/", CredentialTarget = "dav"
                }, new CloudTransportServices { Secrets = secrets, HttpHandler = handler });
                handler.Next = (_, _) => Task.FromResult(Reply((HttpStatusCode)207, "<not-a-multistatus/>"));
                _ = await Failure(() => dav.ListAsync("")).ConfigureAwait(false);
                Check(true, "DAV invalid inventory root rejected");
                Check((await dav.CheckAsync().ConfigureAwait(false)).Availability != CloudAvailability.Available,
                    "DAV HTTP 207 alone cannot establish availability");
                handler.Next = (_, _) => Task.FromResult(Reply((HttpStatusCode)207, "<d:multistatus xmlns:d=\"DAV:\"/>"));
                _ = await Failure(() => dav.ListAsync("")).ConfigureAwait(false);
                Check(true, "DAV empty multistatus rejected");
                handler.Next = (_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.PartialContent) { Content = new ByteArrayContent([1, 2]) });
                var destination = Path.Combine(folder, "partial.bin");
                _ = await Failure(() => dav.DownloadAsync("file.bin", destination)).ConfigureAwait(false);
                Check(!File.Exists(destination), "HTTP partial content is never published as a complete file");
                handler.Next = (_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Headers = { ETag = EntityTagHeaderValue.Any } });
                _ = await Failure(() => dav.ReadRevisionAsync("file.bin")).ConfigureAwait(false);
                Check(true, "DAV wildcard ETag cannot be used as a strong revision");
                handler.Next = (_, _) => Task.FromResult(Reply((HttpStatusCode)207, "<d:multistatus xmlns:d=\"DAV:\"><d:response><d:href>/folder</d:href><d:propstat><d:prop><d:resourcetype><d:collection/></d:resourcetype></d:prop><d:status>HTTP/1.1 200 OK</d:status></d:propstat></d:response></d:multistatus>"));
                var before = handler.Calls;
                _ = await Failure(() => dav.DeleteAsync("folder")).ConfigureAwait(false);
                Check(handler.Calls == before + 1, "DAV never dispatches a recursive collection delete through file API");
                handler.Next = (request, _) => Task.FromResult(request.Method.Method == "PROPFIND"
                    ? Reply(HttpStatusCode.NotFound, "") : throw new InvalidOperationException("Unexpected DELETE"));
                before = handler.Calls;
                await dav.DeleteAsync("absent.bin").ConfigureAwait(false);
                Check(handler.Calls == before + 1, "DAV confirmed 404 does not dispatch DELETE");
                handler.Next = (_, _) => Task.FromResult(Reply(HttpStatusCode.Forbidden, ""));
                before = handler.Calls;
                _ = await Failure(() => dav.DeleteAsync("absent.bin")).ConfigureAwait(false);
                Check(handler.Calls == before + 1, "DAV access denial is not confirmed absence");
            }
            const string envKey = "CT_AUDIT_PRIVATE_SECRET";
            var saved = Environment.GetEnvironmentVariable(envKey);
            try
            {
                Environment.SetEnvironmentVariable(envKey, "do-not-inherit");
                var start = new ProcessCloudCliRunner(folder).StartInfo(Path.Combine(folder, "proton-drive.exe"), ["version"]);
                Check(!start.Environment.ContainsKey(envKey) && start.Environment["PROTON_DRIVE_CREDENTIALS_STORE"] == "keychain", "Proton child environment does not inherit arbitrary host secrets");
            }
            finally { Environment.SetEnvironmentVariable(envKey, saved); }
        }
        finally { Directory.Delete(folder, true); }
    }

    private sealed class InventoryCli : ICloudCliRunner
    {
        internal string Inventory = "[]";
        internal int TrashCalls;
        public Task<string> RunAsync(string executable, TimeSpan timeout, CancellationToken ct, params string[] args)
        {
            ct.ThrowIfCancellationRequested();
            if (args.Length > 1 && args[0] == "filesystem" && args[1] == "trash") TrashCalls++;
            return Task.FromResult(Inventory);
        }
    }

    private sealed class Handler : HttpMessageHandler
    {
        internal int Calls;
        internal Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> Next = (_, _) => throw new InvalidOperationException("Unexpected request");
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Calls++;
            return Next(request, cancellationToken);
        }
    }
}
