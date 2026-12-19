using System.Net;
using System.Security.Cryptography;
using KeePassXC.CloudTransport;

internal static class ProtonRuntimeTests
{
    private static void Check(bool value, string name)
    {
        if (!value) throw new Exception(name);
        Console.WriteLine("[PASS] ProtonRuntimeTests / " + name);
    }
    internal static async Task<int> RunFixtureAsync(string[] args)
    {
        if (args.Length == 2 && args[1] == "echo") { Console.Write("fixture-ok"); return 0; }
        if (args.Length == 2 && args[1] == "hang") { await Task.Delay(Timeout.InfiniteTimeSpan); return 0; }
        if (args.Length == 3 && args[1] == "lock")
        {
            using var deadline = new CancellationTokenSource(TimeSpan.FromMilliseconds(400));
            try { using var acquired = await ProtonCliRuntime.AcquireAsync(args[2], deadline.Token); Console.Write("unexpected-lock"); }
            catch (OperationCanceledException) { Console.Write("blocked"); }
            return 0;
        }
        return 2;
    }
    private static string[] FixtureArgs(string executable, params string[] args)
    {
        string[] prefix = Path.GetFileNameWithoutExtension(executable).Equals("dotnet", StringComparison.OrdinalIgnoreCase)
            ? [Path.Combine(AppContext.BaseDirectory, "KeePassXC.CloudTransport.Tests.dll"), "--runtime-fixture"] : ["--runtime-fixture"];
        return [.. prefix, .. args];
    }
    internal static async Task RunAsync()
    {
        var folder = Path.Combine(Path.GetTempPath(), "proton-runtime-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        try
        {
            var runner = new ProcessCloudCliRunner(folder);
            var start = runner.StartInfo(Path.Combine(folder, "proton-drive.exe"), ["filesystem", "list", "/my-files/a b", "--json"]);
            Check(!start.UseShellExecute && start.WorkingDirectory == folder && start.ArgumentList[2] == "/my-files/a b" &&
                start.Environment["PROTON_DRIVE_CACHE_DIR"] == folder && start.Environment["PROTON_DRIVE_CREDENTIALS_STORE"] == "keychain", "isolated process environment and literal arguments");
            var issue = CloudIssues.For(ProtonCliDiagnostics.Classify("Invalid access token; secret-marker", "ENOTFOUND drive-api.proton.me; Failed to refresh session"));
            Check(issue.Code == "DNS_FAILURE" && issue.Retryable && !issue.Message.Contains("secret-marker", StringComparison.Ordinal), "network cause takes priority and raw text is not exposed");
            Check(CloudIssues.For(ProtonCliDiagnostics.Classify("Invalid access token", "")).Code == "AUTH_REFRESH_FAILED", "ambiguous token failure is not a confirmed logout");
            Check(CloudIssues.For(ProtonCliDiagnostics.Classify("not logged in", "")).Code == "AUTH_REQUIRED", "definitive login requirement");
            var version = ProtonCliRuntime.ParseVersion("CLI version: cli-drive@0.9.0+abcd\nSDK version: js@0.21.0\nYou are running the latest version.\n");
            Check(version.Version == "0.9.0" && version.Compatible && version.UpdateState == ProtonCliUpdateState.Current, "version parsing");
            const string realBanner = "Proton Drive CLI cli-drive@0.9.0+75612299\r\n" +
                "Proton Drive SDK js@0.22.2+75612299\r\nYou are running the latest version.\r\n";
            foreach (var output in new[] { realBanner, realBanner.Replace("\r\n", "\n") })
            {
                version = ProtonCliRuntime.ParseVersion(output);
                Check(version.Version == "0.9.0" && version.Compatible &&
                    version.UpdateState == ProtonCliUpdateState.Current, "official CLI banner with SDK and build metadata");
            }
            version = ProtonCliRuntime.ParseVersion("Proton Drive SDK js@0.22.2+75612299\nProton Drive CLI cli-drive@0.9.1+abc\nA newer version is available.\n");
            Check(version.Version == "0.9.1" && version.Compatible &&
                version.UpdateState == ProtonCliUpdateState.UpdateAvailable, "select CLI version regardless of SDK line order");
            version = ProtonCliRuntime.ParseVersion("Proton Drive CLI cli-drive@0.10.0+abc");
            Check(version.Version == "0.10.0" && !version.Compatible &&
                version.UpdateState == ProtonCliUpdateState.Unknown, "recognize unsupported CLI without claiming update state");
            foreach (var output in new[] { "CLI: 0.9.2", "CLI version = v0.9.2", "cli-drive@0.9.2+abcd" })
                Check(ProtonCliRuntime.ParseVersion(output).Version == "0.9.2", "retain legacy version format");
            foreach (var output in new[]
            {
                "Proton Drive SDK js@0.22.2+75612299\nYou are running the latest version.",
                "Warning: expected cli-drive@0.9.0",
                "Proton Drive CLI js@0.22.2+75612299",
                "CLI version:\n0.9.0",
                "Proton Drive CLI cli-drive@0.9.0.1"
            })
            {
                try { _ = ProtonCliRuntime.ParseVersion(output); throw new Exception("Unrecognized CLI version accepted"); }
                catch (CloudTransportException e) when (e.Code == "CLI_INCOMPATIBLE" &&
                    e.Message == "CLI version output was not recognized")
                { Check(true, "reject unrelated or malformed CLI version text"); }
            }
            var fixture = Path.Combine(folder, "binary");
            var data = new byte[] { 1, 2, 3 };
            await File.WriteAllBytesAsync(fixture, data);
            await ProtonCliRuntime.VerifyDigestAsync(fixture, SHA512.HashData(data), default);
            try { await ProtonCliRuntime.VerifyDigestAsync(fixture, new byte[64], default); throw new Exception("bad digest accepted"); }
            catch (CloudSafetyException) { Check(true, "reject mismatched binary digest"); }
            var exe = Environment.ProcessPath ?? throw new InvalidOperationException("Test process executable not available");
            Check(await runner.RunAsync(exe, TimeSpan.FromSeconds(15), default, FixtureArgs(exe, "echo")) == "fixture-ok", "real process output is drained");
            using (var cancel = new CancellationTokenSource(TimeSpan.FromMilliseconds(400)))
            {
                try { _ = await runner.RunAsync(exe, TimeSpan.FromSeconds(15), cancel.Token, FixtureArgs(exe, "hang")); throw new Exception("process cancellation ignored"); }
                catch (OperationCanceledException) { Check(true, "real process cancellation"); }
            }
            var lockPath = Path.Combine(folder, "lock");
            using (var held = await ProtonCliRuntime.AcquireAsync(lockPath, default))
            {
                Check(await runner.RunAsync(exe, TimeSpan.FromSeconds(15), default, FixtureArgs(exe, "lock", lockPath)) == "blocked", "separate process cannot enter held session lock");
                using var cancel = new CancellationTokenSource(TimeSpan.FromMilliseconds(200));
                try { using var second = await ProtonCliRuntime.AcquireAsync(lockPath, cancel.Token); throw new Exception("lock was not exclusive"); }
                catch (OperationCanceledException) { Check(true, "lock wait honors cancellation"); }
            }
            using (var reacquired = await ProtonCliRuntime.AcquireAsync(lockPath, default)) Check(true, "lock is released");
            var secrets = new MemorySecrets();
            await using (var proton = CloudTransportFactory.Create(new CloudConnectionOptions { Provider = CloudProvider.ProtonDrive }, new CloudTransportServices { Secrets = secrets }))
            {
                var status = await proton.CheckAsync();
                Check(status.Issue?.Code == "PROTON_SHARED_SESSION" && !proton.SupportsIndependentAuthenticationProfiles, "shared account requires explicit consent");
            }
            secrets.Write("dav", "demo", "test-only");
            using var handler = new ProbeHandler();
            await using var dav = CloudTransportFactory.Create(new CloudConnectionOptions
            {
                Provider = CloudProvider.WebDav, Endpoint = "https://test.invalid/", RemotePrefix = "probe", CredentialTarget = "dav"
            }, new CloudTransportServices { Secrets = secrets, HttpHandler = handler });
            var report = await dav.DiagnoseWriteAsync();
            Check(report.CleanupConfirmed && report.PayloadVerified && report.Steps.All(x => x.State == CloudDiagnosticState.Passed) && handler.Bytes is null, "verified write, readback and cleanup");
            handler.Corrupt = true;
            report = await dav.DiagnoseWriteAsync();
            Check(report.CleanupMayBeRequired && !report.CleanupConfirmed && handler.Bytes is not null && report.Steps[2].State == CloudDiagnosticState.Failed, "readback mismatch never deletes unverified object");
        }
        finally { Directory.Delete(folder, true); }
    }
    private sealed class ProbeHandler : HttpMessageHandler
    {
        public byte[]? Bytes;
        public bool Corrupt;
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            if (request.Method == HttpMethod.Head) return new(Bytes is null ? HttpStatusCode.NotFound : HttpStatusCode.OK);
            if (request.Method == HttpMethod.Put)
            {
                if (Bytes is not null || !request.Headers.IfNoneMatch.Any()) return new(HttpStatusCode.PreconditionFailed);
                Bytes = await request.Content!.ReadAsByteArrayAsync(ct);
                return new(HttpStatusCode.Created);
            }
            if (request.Method == HttpMethod.Get)
                return Bytes is null ? new(HttpStatusCode.NotFound) : new(HttpStatusCode.OK) { Content = new ByteArrayContent(Corrupt ? new byte[64] : Bytes) };
            if (request.Method.Method == "PROPFIND")
            {
                var href = System.Security.SecurityElement.Escape(request.RequestUri!.AbsolutePath);
                return new((HttpStatusCode)207) { Content = new StringContent("<d:multistatus xmlns:d=\"DAV:\"><d:response><d:href>" + href +
                    "</d:href><d:propstat><d:prop><d:resourcetype/><d:getetag>&quot;probe&quot;</d:getetag></d:prop><d:status>HTTP/1.1 200 OK</d:status></d:propstat></d:response></d:multistatus>") };
            }
            if (request.Method == HttpMethod.Delete) { Bytes = null; return new(HttpStatusCode.NoContent); }
            throw new InvalidOperationException("Unexpected diagnostic operation");
        }
    }
}
