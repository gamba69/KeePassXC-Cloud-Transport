using System.Diagnostics;
using System.Text;

namespace KeePassXC.CloudTransport;

/// <summary>Non-shell runner; the child always uses the OS keychain, never plaintext session storage.</summary>
public sealed class ProcessCloudCliRunner : ICloudCliRunner
{
    private readonly string _dataDirectory;
    public ProcessCloudCliRunner() : this(ProtonCliRuntime.DefaultDataDirectory) { }
    public ProcessCloudCliRunner(string dataDirectory)
    {
        if (!Path.IsPathFullyQualified(dataDirectory)) throw new ArgumentException("An absolute Proton data directory is required", nameof(dataDirectory));
        _dataDirectory = Path.GetFullPath(dataDirectory);
    }
    internal ProcessStartInfo StartInfo(string executable, string[] args)
    {
        var start = new ProcessStartInfo(executable)
        {
            UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true,
            RedirectStandardInput = true, CreateNoWindow = true, StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8,
            WorkingDirectory = _dataDirectory
        };
        // Do not inherit arbitrary host credentials, runtime injection variables or test secrets.
        // Retain only the OS, desktop/keychain and runtime locations needed to launch the CLI.
        foreach (var key in start.Environment.Keys.Where(k => !KeepEnvironment(k)).ToArray())
            start.Environment.Remove(key);
        start.Environment["PROTON_DRIVE_CACHE_DIR"] = _dataDirectory;
        start.Environment["PROTON_DRIVE_CREDENTIALS_STORE"] = "keychain";
        start.Environment["PROTON_DRIVE_LOG_LEVEL"] = "INFO";
        foreach (var arg in args) start.ArgumentList.Add(arg);
        return start;
    }
    private static bool KeepEnvironment(string key)
    {
        return key.ToUpperInvariant() is "PATH" or "SYSTEMROOT" or "WINDIR" or "SYSTEMDRIVE" or "COMSPEC" or "PATHEXT" or
            "USERPROFILE" or "USERNAME" or "USERDOMAIN" or "HOMEDRIVE" or "HOMEPATH" or "APPDATA" or "LOCALAPPDATA" or
            "PROGRAMDATA" or "PROGRAMFILES" or "PROGRAMFILES(X86)" or "PROGRAMW6432" or "TEMP" or "TMP" or "TMPDIR" or
            "HOME" or "USER" or "LOGNAME" or "SHELL" or "LANG" or "LANGUAGE" or "DISPLAY" or "WAYLAND_DISPLAY" or
            "XAUTHORITY" or "DBUS_SESSION_BUS_ADDRESS" or "XDG_RUNTIME_DIR" or "XDG_CONFIG_HOME" or "XDG_DATA_HOME" or
            "XDG_CACHE_HOME" or "XDG_CURRENT_DESKTOP" or "XDG_SESSION_TYPE" or "DOTNET_ROOT" or "DOTNET_ROOT_X64" or
            "DOTNET_ROOT_ARM64" or "DOTNET_ROOT(X86)" || key.StartsWith("LC_", StringComparison.Ordinal);
    }
    private static async Task<string> ReadLimitedAsync(StreamReader input, int maxChars, CancellationToken ct)
    {
        var result = new StringBuilder();
        var block = new char[4096];
        int n;
        while ((n = await input.ReadAsync(block.AsMemory(), ct).ConfigureAwait(false)) != 0)
        {
            if (result.Length + n > maxChars) throw new CloudSafetyException("Proton CLI output exceeds safety limit");
            result.Append(block, 0, n);
        }
        return result.ToString();
    }
    public async Task<string> RunAsync(string executable, TimeSpan timeout, CancellationToken ct, params string[] args)
    {
        if (!Path.IsPathFullyQualified(executable) || !File.Exists(executable))
            throw new CloudTransportException("PROTON_CLI_MISSING", CloudFailureKind.Configuration, "Official Proton CLI executable not found");
        if (timeout <= TimeSpan.Zero || timeout > TimeSpan.FromHours(1)) throw new ArgumentOutOfRangeException(nameof(timeout));
        ct.ThrowIfCancellationRequested();
        Directory.CreateDirectory(_dataDirectory);
        var log = Path.Combine(_dataDirectory, "proton-drive.log");
        var before = LogLength(log);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(timeout);
        using var process = new Process { StartInfo = StartInfo(executable, args) };
        try
        {
            if (!process.Start()) throw new CloudTransportException("CLI_START", CloudFailureKind.Configuration, "Proton CLI could not start");
        }
        catch (System.ComponentModel.Win32Exception) { throw new CloudTransportException("CLI_START", CloudFailureKind.Configuration, "Proton CLI could not start"); }
        try
        {
            process.StandardInput.Close();
            var stdout = ReadLimitedAsync(process.StandardOutput, 12_000_000, deadline.Token);
            var stderr = ReadLimitedAsync(process.StandardError, 1_000_000, deadline.Token);
            var exit = process.WaitForExitAsync(deadline.Token);
            var pending = new List<Task> { stdout, stderr, exit };
            while (pending.Count != 0)
            {
                var done = await Task.WhenAny(pending).WaitAsync(deadline.Token).ConfigureAwait(false);
                await done.ConfigureAwait(false); // Fail immediately on pipe overflow, not just on process exit.
                pending.Remove(done);
            }
            if (process.ExitCode != 0)
                throw ProtonCliDiagnostics.Classify(await stderr.ConfigureAwait(false), ReadNewLog(log, before));
            return await stdout.ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            await StopAsync(process).ConfigureAwait(false);
            throw new CloudTransportException("CLI_TIMEOUT", CloudFailureKind.Transient, "Proton CLI operation timed out");
        }
        catch
        {
            await StopAsync(process).ConfigureAwait(false);
            throw;
        }
        finally { await deadline.CancelAsync().ConfigureAwait(false); }
    }
    private static async Task StopAsync(Process process)
    {
        try { if (!process.HasExited) process.Kill(entireProcessTree: true); }
        catch (InvalidOperationException) { }
        catch (System.ComponentModel.Win32Exception) { }
        using var grace = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        try { await process.WaitForExitAsync(grace.Token).ConfigureAwait(false); }
        catch (OperationCanceledException) { }
        catch (InvalidOperationException) { }
    }
    private static long LogLength(string path)
    {
        try { return File.Exists(path) ? new FileInfo(path).Length : 0; }
        catch (IOException) { return -1; }
        catch (UnauthorizedAccessException) { return -1; }
    }
    private static string ReadNewLog(string path, long before)
    {
        if (before < 0) return "";
        try
        {
            using var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            var end = input.Length;
            if (end <= before) return ""; // Do not reuse old or truncated log data.
            input.Position = Math.Max(before, end - 128 * 1024);
            var buffer = new byte[(int)(end - input.Position)];
            var read = input.ReadAtLeast(buffer, buffer.Length, false);
            return Encoding.UTF8.GetString(buffer, 0, read);
        }
        catch (IOException) { return ""; }
        catch (UnauthorizedAccessException) { return ""; }
    }
}

internal static class ProtonCliDiagnostics
{
    internal static CloudTransportException Classify(string stderr, string recentLog)
    {
        // Only fixed categories escape. Raw text may contain access tokens, account IDs and paths.
        var text = (stderr + "\n" + recentLog).ToLowerInvariant();
        bool Has(params string[] patterns) => patterns.Any(p => text.Contains(p, StringComparison.Ordinal));
        if (Has("enotfound", "eai_again", "getaddrinfo", "name resolution", "could not resolve host"))
            return new("DNS_FAILURE", CloudFailureKind.Transient, "Proton endpoint name resolution failed");
        if (Has("certificate verify failed", "self signed certificate", "unable to verify the first certificate", "cert_has_expired"))
            return new("TLS_FAILURE", CloudFailureKind.Safety, "Proton TLS verification failed");
        if (Has("econnrefused", "econnreset", "enetunreach", "network is unreachable", "connection refused"))
            return new("NETWORK_UNAVAILABLE", CloudFailureKind.Transient, "Proton network connection failed");
        if (Has("etimedout", "connection timed out", "request timed out"))
            return new("CLI_TIMEOUT", CloudFailureKind.Transient, "Proton network request timed out");
        if (Has("too many requests", "rate limit exceeded", "http 429"))
            return new("RATE_LIMIT", CloudFailureKind.RateLimited, "Proton request was rate limited");
        if (Has("quota exceeded", "storage quota", "insufficient storage"))
            return new("QUOTA_EXCEEDED", CloudFailureKind.Quota, "Proton storage quota exceeded");
        if (Has("not logged in", "not authenticated", "authentication required", "login required", "session expired"))
            return new("NEEDS_AUTH", CloudFailureKind.Authentication, "Proton requires authorization");
        if (Has("failed to refresh session", "invalid access token"))
            return new("AUTH_REFRESH_FAILED", CloudFailureKind.Unknown, "Proton session refresh failed; the cause is not confirmed");
        if (Has("active volume")) return new("PROTON_VOLUME_FAILED", CloudFailureKind.Unknown, "Proton could not obtain the active volume");
        if (Has("permission denied", "access denied", "http 403")) return new("ACCESS_DENIED", CloudFailureKind.AccessDenied, "Proton denied access");
        return new("CLI_FAILED", CloudFailureKind.Unknown, "Proton CLI command failed");
    }
}
