# Proton CLI runtime

The library uses the official CLI, not a private Proton API. The supported managed
release family is 0.9.x; other versions require explicit qualification. Install and
updates are opt-in; no binary is shipped in the NuGet package and there is no updater
service. The official distribution and checksums are described at
https://developer.proton.me/drive-cli/guides/get-started .

## Installation and update

`ProtonCliRuntime.ManagedExecutable` is the per-OS-user managed path. `IsInstalled`
checks only file existence. `InspectAsync()` runs the installed CLI's official `version`
command, returning a sanitized version, compatibility flag and update state. The official
`Proton Drive CLI cli-drive@0.9.0+75612299` banner and legacy CLI version labels
are recognized; the SDK version is never used as the CLI version. The CLI's
update check can be unavailable offline; `Unknown` is not a claim of current version.

`InstallAsync(version, expectedSha512, ct)` downloads only the exact approved official
release from Proton's HTTPS origin, rejects redirects, bounds the transfer, verifies the
independently obtained SHA-512 digest, runs the staged verified binary's version command
and atomically replaces the managed executable. The previous binary is retained next to
it as `.previous`. `RollbackAsync(expectedSha512, ct)` verifies an independently approved
previous digest before restoring it. Do not take a digest from an untrusted caller or
use a checksum computed from the same unverified file as approval. The library does
not independently authenticate an arbitrary digest supplied by the host. Select the
version and platform checksum from Proton's official download page; no manifest schema
is assumed. Close live Proton connections before installation or rollback. Existing
Windows file leases can reject replacement while another process has a live connection.

An external CLI path is allowed for installations managed elsewhere. Its provenance and
version are the caller's responsibility; use `InspectAsync(executable)` to verify the
reported version before opening a connection. The inspection does not authenticate the
external binary. The application must not choose an executable from an untrusted path.

## Login and isolation

Set `ProtonAllowSharedSession = true` explicitly to accept the single OS-user keychain
session. `SupportsIndependentAuthenticationProfiles` remains false. Do not configure
multiple independent Proton accounts under the same OS user. The official CLI uses a
fixed keychain entry, and separate caches do not imply independent login. Neither the
library nor a lock can prevent a third-party CLI process from changing that entry.
The default runner forces `keychain`, never `unsafe_file`, and runs `auth login` in the
same child environment, waiting for browser login completion before verifying `/my-files`.
No sign-in URL or raw command output is published. Headless login and non-keychain stores
are not supported by the default runner. The optional legacy host launcher or custom
runner is a trusted integration/test escape hatch and must preserve the same guarantees;
custom runners bypass managed coordination. Do not supply these for normal use.

The default data root is per OS user and partitioned by remote-prefix hash. Use an explicit
absolute `ProtonDataDirectory` for each application/connection if those roots overlap.
This contains CLI app data, cache and logs, not the keychain session. The host must keep
these directories private. The child working directory and `PROTON_DRIVE_CACHE_DIR` are
set without modifying the parent environment. Only an OS/runtime/desktop allowlist is
inherited; arbitrary environment variables, including host credential settings, are not
forwarded. Custom enterprise networking or desktop setups require live qualification.
The library serializes participating
connections for the entire logical operation, including login, and explicit managed
installation/rollback via one OS-user lock. An unrelated CLI process need not honor it.
The lock file is deliberately retained; its file handle, not its existence, is the lease.

## Diagnostics

The process runner bounds stdout/stderr, observes cancellation and attempts to terminate
the child process tree before releasing its operation. On command failure it examines
bounded stderr and only newly appended bytes of `proton-drive.log` where available.
A DNS/network/TLS cause is preferred over downstream token symptoms. An ambiguous refresh
failure does not establish that credentials are lost. Only stable error codes and fixed
messages leave the runner; raw logs can contain sensitive data and must stay private.
Log rotation or an external CLI can limit causal attribution. Unknown responses fail closed.

The official CLI expands glob patterns: literal object paths containing wildcard syntax
are rejected, as are unsafe local staging names. Replace and create operations must both
confirm exactly one transferred item. Batch reads continue to use the 1.1 native grouping
and bounded observation cache without recursive downloads.
