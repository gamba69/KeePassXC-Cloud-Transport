# Security, reliability and contract audit — 2.0.3

## Review baseline and qualification

The review targets the 2.0.2 source state: the 2.0.0 repository snapshot plus the
2.0.1 and 2.0.2 patches. The latter were not visible on the remote main branch
at review time. This is a static review and patch delivery, not a certification.
Full checkout, compilation, test execution, NativeAOT and live-provider tests
must be performed on the actual patched repository before a public release.

## Findings addressed

| Area | Finding | Correction |
| --- | --- | --- |
| Google inventory | `incompleteSearch` or repeating page token can give misleading observations | Request and check incompleteSearch, refuse repeated tokens and duplicate IDs or non-component names |
| Google writes | File API could delete a folder or try to overwrite native documents | Reject non-binary targets before dispatch |
| Google OAuth | Unbounded error body and unexpected JSON root | Read bounded error text using headers-only response completion; parse object error codes only |
| S3/R2 inventory | Arbitrary XML and missing truncation flag could be accepted as empty; repeating tokens could run until deadline | Validate root and flag, bound pages, reject repeated tokens and keys |
| S3/R2 signing | Source was reopened between hashing and sending | Use one open stream and transfer ownership to request; dispose on exceptions |
| S3/R2 and DAV revisions | Wildcard ETag could be returned as a revision | Reject wildcard and weak ETags |
| DAV inventory and connection | Invalid XML or empty multistatus could look like an empty directory or healthy connection | Validate response structure, exact requested resource and collection type on probes, inspect direct response elements on list |
| Google and Proton root diagnostics | Missing configured directory could pass an extended check | Verify existence within a fresh read observation; report `REMOTE_ROOT_MISSING` without creating anything |
| Proton inventory | Unsupported type or invalid/duplicate name could produce a misleading listing | Reject unknown types and ambiguous names before returning inventory |
| DAV deletion | DELETE on a collection can recursively remove children; 207 is not proof of complete deletion | Confirm exact resource type by Depth: 0, use strong ETag condition when available, reject ambiguous success statuses |
| HTTP downloads | 206 or unexpected Content-Range could be published as a full object | Only accept HTTP 200 without Content-Range |
| Connection status | No-op local work could mark a connection available | Update successful observation only after a provider request/CLI invocation |
| Proton execution | Arbitrary inherited environment could disclose host credentials or alter runtime | Keep a bounded OS/runtime/desktop allowlist, inject official keychain settings; do not inherit other app settings |
| Proton progress | Unknown total remained null at successful completion | Set final known total |
| Build and release | Reduced build modes and stale outputs could undermine qualification | Remove bypass flags and clean outputs before mandatory build, tests and AOT |

## Architectural review

The provider-neutral `CloudConnection` remains the application boundary. Concrete
provider implementations, bounded read observations and conditional interfaces are
internal. Host-owned credential stores, browser launchers and injected test runners
are explicit trust boundaries. Application synchronization policy, topology, backup
retention and KDBX semantics remain outside the library. No dependency on the
consumer projects is introduced.

Read operations use a per-connection queue and deadline. Mutation calls are not
replayed automatically; uncertain outcomes require verification by the caller.
Read observations are scoped to an operation rather than a persistent truth cache.
The diagnostic API is read-only unless explicitly asked to write a random probe
in a dedicated test prefix. No background update or live tests on production vaults.

## Residual limitations and release gates

- Official Proton CLI uses a shared OS-user keychain session; independent identities
  are not supported. Explicit shared-session acknowledgement and cooperative locking
  cannot prevent an unrelated external CLI from changing that session. Verify the
  intended OS account and CLI version before real use. Managed installation requires
  an independently approved digest; the binary directory is trusted local storage.
  CLI environment filtering may require qualification on non-Windows desktops,
  custom proxies, or enterprise trust stores; arbitrary host environment is not inherited.
- Provider capability flags describe the requested server mechanisms, not a proof
  that an arbitrary S3-compatible or WebDAV server honors conditional requests.
  A DAV type preflight and conditional DELETE mitigate collection deletion, but
  there is no guarantee against a concurrent change on servers ignoring conditions.
  The caller owns remote namespace policy. Google/Proton CreateNew is not atomic CAS.
- HTTP 404 may be used by some services to conceal a forbidden resource. A successful
  inventory cannot prove authorization to all resources; require the configured
  account/root to be validated by live acceptance. Google/Proton ordinary missing
  directory listings remain empty by the established contract, but extended diagnostics
  now verify root existence separately. A successful probe is not proof of write access.
- Download staging/rollback is best effort and assumes exclusive caller ownership
  of local destination paths and directories. Upload sources must remain immutable
  during an operation; one open handle does not prevent in-place changes by every
  operating system or unrelated process. The caller validates application-level hashes.
- CLI stderr/log classification is best effort; raw output is not returned. Forced
  process termination and cleanup depend on OS permissions; an external process may
  ignore cooperation. Live official CLI behavior and browser/keychain interaction
  require an actual user environment.
- The normal build must run all isolated regression suites, including `AuditTests`,
  NativeAOT smoke and package verification. A local successful build is not evidence
  of live-provider behavior. Run [live acceptance](LIVE_ACCEPTANCE.md) against each
  of Google Drive, Proton Drive, S3, R2 and WebDAV and independently verify provider
  CAS semantics, including stale writes, where advertised. Only publish after these
  checks and review of the actual package. Dependent applications are not in scope.
