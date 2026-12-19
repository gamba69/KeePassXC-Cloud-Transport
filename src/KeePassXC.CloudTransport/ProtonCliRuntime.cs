using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.RegularExpressions;

namespace KeePassXC.CloudTransport;

/// <summary>Explicitly managed official CLI for the current operating-system user. No background updates.</summary>
public static class ProtonCliRuntime
{
    private const long MaxBinaryBytes = 256L * 1024 * 1024;
    internal static string UserRoot
    {
        get
        {
            var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            if (!Path.IsPathFullyQualified(local)) throw new CloudTransportException("CONFIGURATION", CloudFailureKind.Configuration, "User data directory is unavailable");
            return Path.Combine(local, "KeePassXC.CloudTransport", "Proton");
        }
    }
    public static string ManagedExecutable => Path.Combine(UserRoot, "bin", OperatingSystem.IsWindows() ? "proton-drive.exe" : "proton-drive");
    internal static string DefaultDataDirectory => Path.Combine(UserRoot, "data");
    internal static string DataDirectoryFor(string prefix)
    {
        var id = Convert.ToHexString(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(prefix)));
        return Path.Combine(DefaultDataDirectory, id);
    }
    public static bool IsInstalled => File.Exists(ManagedExecutable);

    // Same lock for all participating applications of this OS user, regardless of their cache or binary.
    // An external CLI is not required to honor this lock. Never delete the lock file.
    internal static Task<FileStream> AcquireSessionAsync(CancellationToken ct)
        => AcquireAsync(Path.Combine(UserRoot, "session.lock"), ct);

    internal static async Task<FileStream> AcquireAsync(string path, CancellationToken ct)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            try { return new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None); }
            catch (IOException e) when (IsLockConflict(e)) { await Task.Delay(100, ct).ConfigureAwait(false); }
        }
    }

    // Windows sharing/lock violation and Unix EAGAIN/EWOULDBLOCK from .NET file sharing.
    private static bool IsLockConflict(IOException e) => (e.HResult & 0xffff) is 32 or 33 or 11 or 13 or 35;

    /// <summary>Query installed version and the official CLI's own update check; no raw output escapes.</summary>
    public static async Task<ProtonCliVersionInfo> InspectAsync(string? executable = null, CancellationToken ct = default)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(30));
        using var session = await AcquireSessionAsync(deadline.Token).ConfigureAwait(false);
        using var lease = ProtonCliLease.BeginUse();
        return await InspectCoreAsync(executable ?? ManagedExecutable, deadline.Token).ConfigureAwait(false);
    }

    internal static async Task<ProtonCliVersionInfo> InspectCoreAsync(string executable, CancellationToken ct)
    {
        var output = await new ProcessCloudCliRunner().RunAsync(executable, TimeSpan.FromSeconds(20), ct, "version").ConfigureAwait(false);
        return ParseVersion(output);
    }

    internal static ProtonCliVersionInfo ParseVersion(string output)
    {
        // Accept the official 0.9.x banner ("Proton Drive CLI cli-drive@...")
        // and legacy CLI version labels. Never match the adjacent SDK banner
        // or a version mentioned in an unrelated status/log line.
        var m = Regex.Match(output, @"(?im)^[ \t]*(?:Proton[ \t]+Drive[ \t]+CLI[ \t]+cli-drive@|CLI(?:[ \t]+version)?[ \t]*[:=][ \t]*(?:cli-drive@)?|cli-drive@)v?(?<v>[0-9]+\.[0-9]+\.[0-9]+)(?:[+\-][^\r\n \t]+)?[ \t]*\r?$", RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(200));
        if (!m.Success || !Version.TryParse(m.Groups["v"].Value, out var version))
            throw new CloudTransportException("CLI_INCOMPATIBLE", CloudFailureKind.Configuration, "CLI version output was not recognized");
        var latest = output.Contains("You are running the latest version.", StringComparison.OrdinalIgnoreCase);
        var newer = output.Contains("newer version", StringComparison.OrdinalIgnoreCase) || output.Contains("update available", StringComparison.OrdinalIgnoreCase);
        return new(version.ToString(), latest ? ProtonCliUpdateState.Current : newer ? ProtonCliUpdateState.UpdateAvailable : ProtonCliUpdateState.Unknown,
            version.Major == 0 && version.Minor == 9);
    }

    /// <summary>Download an explicitly approved release from Proton. SHA-512 must come from a trusted vendor release record.</summary>
    public static async Task<ProtonCliVersionInfo> InstallAsync(string version, string expectedSha512, CancellationToken ct = default)
    {
        if (!Version.TryParse(version, out var requested) || requested.Build < 0 || requested.Revision != -1 || requested.ToString() != version)
            throw new ArgumentException("Use an exact three-component release version", nameof(version));
        if (requested.Major != 0 || requested.Minor != 9)
            throw new CloudTransportException("CLI_INCOMPATIBLE", CloudFailureKind.Configuration, "CLI release is outside the supported version family");
        var digest = ParseDigest(expectedSha512);
        var platform = (OperatingSystem.IsWindows(), OperatingSystem.IsLinux(), OperatingSystem.IsMacOS(), RuntimeInformation.ProcessArchitecture) switch
        {
            (true, _, _, Architecture.X64) => "windows-x64/proton-drive.exe",
            (_, true, _, Architecture.X64) => "linux-x64/proton-drive",
            (_, true, _, Architecture.Arm64) => "linux-arm64/proton-drive",
            (_, _, true, Architecture.X64) => "darwin-x64/proton-drive",
            (_, _, true, Architecture.Arm64) => "darwin-arm64/proton-drive",
            _ => throw new PlatformNotSupportedException("No supported Proton CLI release for this platform")
        };
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromMinutes(5));
        var token = deadline.Token;
        using var session = await AcquireSessionAsync(token).ConfigureAwait(false);
        using var lease = ProtonCliLease.TryBeginUpdate() ?? throw new CloudTransportException("CLI_UPDATING", CloudFailureKind.Transient, "Close active Proton connections before updating the CLI");
        var target = ManagedExecutable;
        Directory.CreateDirectory(Path.GetDirectoryName(target)!);
        var staging = target + "." + Guid.NewGuid().ToString("N") + ".tmp" + (OperatingSystem.IsWindows() ? ".exe" : "");
        try
        {
            using var handler = new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false };
            using var client = new HttpClient(handler);
            using var response = await client.GetAsync(new Uri("https://proton.me/download/drive/cli/" + version + "/" + platform), HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false);
            response.EnsureSuccessStatusCode();
            if (response.Content.Headers.ContentLength is > MaxBinaryBytes) throw new CloudSafetyException("CLI binary exceeds size limit");
            await using (var input = await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false))
            await using (var output = new FileStream(staging, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                var buffer = new byte[65536];
                int n;
                long total = 0;
                while ((n = await input.ReadAsync(buffer.AsMemory(), token).ConfigureAwait(false)) != 0)
                {
                    total += n;
                    if (total > MaxBinaryBytes) throw new CloudSafetyException("CLI binary exceeds size limit");
                    await output.WriteAsync(buffer.AsMemory(0, n), token).ConfigureAwait(false);
                }
                await output.FlushAsync(token).ConfigureAwait(false);
            }
            await VerifyDigestAsync(staging, digest, token).ConfigureAwait(false);
            if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(staging, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            var info = await InspectCoreAsync(staging, token).ConfigureAwait(false);
            if (info.Version != version || !info.Compatible) throw new CloudSafetyException("CLI release version differs from the approved version");
            token.ThrowIfCancellationRequested();
            // Keep the previous verified working binary. File.Replace is atomic on the same volume.
            if (File.Exists(target)) File.Replace(staging, target, target + ".previous", ignoreMetadataErrors: false);
            else File.Move(staging, target);
            return info;
        }
        finally { TryDelete(staging); }
    }

    /// <summary>Restore the previous binary, after verifying its independently approved digest.</summary>
    public static async Task<ProtonCliVersionInfo> RollbackAsync(string expectedSha512, CancellationToken ct = default)
    {
        var digest = ParseDigest(expectedSha512);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(30));
        var token = deadline.Token;
        using var session = await AcquireSessionAsync(token).ConfigureAwait(false);
        using var lease = ProtonCliLease.TryBeginUpdate() ?? throw new CloudTransportException("CLI_UPDATING", CloudFailureKind.Transient, "Close active Proton connections before restoring the CLI");
        var target = ManagedExecutable;
        var previous = target + ".previous";
        var staging = target + "." + Guid.NewGuid().ToString("N") + ".tmp" + (OperatingSystem.IsWindows() ? ".exe" : "");
        try
        {
            File.Copy(previous, staging, false);
            await VerifyDigestAsync(staging, digest, token).ConfigureAwait(false);
            if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(staging, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            var info = await InspectCoreAsync(staging, token).ConfigureAwait(false);
            if (!info.Compatible) throw new CloudSafetyException("Previous CLI version is not compatible");
            token.ThrowIfCancellationRequested();
            if (File.Exists(target)) File.Replace(staging, target, previous, ignoreMetadataErrors: false);
            else File.Move(staging, target);
            return info;
        }
        finally { TryDelete(staging); }
    }

    internal static byte[] ParseDigest(string value)
    {
        if (value.Length != 128 || !value.All(Uri.IsHexDigit)) throw new ArgumentException("An approved SHA-512 digest is required", nameof(value));
        return Convert.FromHexString(value);
    }
    internal static async Task VerifyDigestAsync(string path, byte[] expected, CancellationToken ct)
    {
        await using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (file.Length is <= 0 or > MaxBinaryBytes || !CryptographicOperations.FixedTimeEquals(await SHA512.HashDataAsync(file, ct).ConfigureAwait(false), expected))
            throw new CloudSafetyException("CLI binary digest verification failed");
    }
    private static void TryDelete(string path) { try { File.Delete(path); } catch (IOException) { } catch (UnauthorizedAccessException) { } }
}

public enum ProtonCliUpdateState { Unknown, Current, UpdateAvailable }
public sealed record ProtonCliVersionInfo(string Version, ProtonCliUpdateState UpdateState, bool Compatible);
