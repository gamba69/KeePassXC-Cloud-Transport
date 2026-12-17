using KeePassXC.CloudTransport;

// Opt-in tool. No credentials in arguments, output, source, or artifacts.
internal static class LiveAcceptance
{
    private static string? Env(string name) => Environment.GetEnvironmentVariable("CT_LIVE_" + name);
    private static string Required(string name) => Env(name) is { Length: > 0 } value ? value : throw new InvalidOperationException("Missing live-test configuration: " + name);
    internal static async Task<int> RunAsync()
    {
        try
        {
            if (Env("CONFIRM") != "DEDICATED_TEST_PREFIX") throw new InvalidOperationException("Explicit test-prefix confirmation required");
            if (!Enum.TryParse<CloudProvider>(Required("PROVIDER"), true, out var provider) || !Enum.IsDefined(provider))
                throw new InvalidOperationException("Unknown test provider");
            var prefix = CloudPath.Normalize(Required("PREFIX"));
            var options = new CloudConnectionOptions
            {
                Provider = provider, RemotePrefix = prefix, Endpoint = Env("ENDPOINT"), Bucket = Env("BUCKET"),
                S3Region = Env("REGION") ?? "auto", CredentialTarget = "live", GoogleClientId = Env("GOOGLE_CLIENT_ID"),
                GoogleClientSecret = Env("GOOGLE_CLIENT_SECRET"), GoogleRefreshTokenTarget = "google-live",
                GoogleExpectedAccount = Env("GOOGLE_EXPECTED_ACCOUNT"), ProtonCliExecutable = Env("PROTON_CLI"),
                ProtonDataDirectory = Env("PROTON_DATA_DIRECTORY"), ProtonAllowSharedSession = Env("PROTON_SHARED_SESSION") == "YES"
            };
            var secrets = new LiveSecrets();
            if (provider == CloudProvider.GoogleDrive)
                secrets.Write("google-live", Required("GOOGLE_CLIENT_ID"), Required("GOOGLE_REFRESH_TOKEN"));
            else if (provider != CloudProvider.ProtonDrive)
                secrets.Write("live", Required("USER"), Required("SECRET"));
            await using var connection = CloudTransportFactory.Create(options, new CloudTransportServices { Secrets = secrets },
                new CloudExecutionPolicy { OperationTimeout = TimeSpan.FromMinutes(3) });
            using var deadline = new CancellationTokenSource(TimeSpan.FromMinutes(10));
            var read = await connection.DiagnoseAsync(true, deadline.Token).ConfigureAwait(false);
            foreach (var step in read.Steps) Console.WriteLine($"{step.State}: {step.Code} {step.Issue?.Code}");
            if (read.Status.Availability != CloudAvailability.Available) return 1;
            var write = await connection.DiagnoseWriteAsync(deadline.Token).ConfigureAwait(false);
            foreach (var step in write.Steps) Console.WriteLine($"{step.State}: {step.Code} {step.Issue?.Code}");
            if (write.CleanupMayBeRequired) Console.WriteLine("Inspect generated probe: " + write.ProbePath);
            Console.WriteLine(write.CleanupConfirmed && write.PayloadVerified ? "[PASS] Live provider read/write/delete" : "[FAIL] Live provider read/write/delete");
            return write.CleanupConfirmed && write.PayloadVerified ? 0 : 1;
        }
        catch (CloudOperationException e) { Console.Error.WriteLine("[FAIL] " + e.Issue.Code); return 1; }
        catch (Exception) { Console.Error.WriteLine("[FAIL] Live test configuration, cancellation or local I/O"); return 1; }
    }
    private sealed class LiveSecrets : ICloudSecretStore
    {
        private readonly Dictionary<string, (string, string)> _values = new(StringComparer.Ordinal);
        public (string User, string Password) Read(string target) => _values.GetValueOrDefault(target, ("", ""));
        public void Write(string target, string user, string secret) => _values[target] = (user, secret);
    }
}
