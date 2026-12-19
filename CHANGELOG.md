# Changelog

## [2.1.1] - 2026-12-19

- Recognize the official Proton Drive CLI version banner with its cli-drive@ prefix and build metadata, independently of the SDK version.
- Retain legacy version formats, compatibility checks and update-state handling. Add regression fixtures for the observed Windows CLI output (CRLF and LF), unsupported versions and malformed or SDK-only output.

## [2.1.0] - 2026-12-18

- Add correlated operation updates with queue/session waits, provider activity, diagnostic steps, transfers, retry delays and terminal per-operation metrics.
- Add cancellable read-only diagnostics that retain completed steps, mark interrupted steps and report independent operation counters. Preserve the original diagnostic cancellation contract.
- Distinguish resource-wait deadlines from provider deadlines; preserve independent connection concurrency and the shared Proton session lock.
- Add isolated regression coverage for live diagnostic steps, cancellation, resource deadlines, metrics and connection isolation. No additional cloud requests, dependencies or release shortcuts.

## [2.0.5] - 2026-12-17

- Make single-file deletion idempotent when a provider's pre-delete observation confirms absence. Preserve type, ambiguity, authorization and uncertain mutation checks; never blindly replay a failed delete.
- Add isolated regression coverage for missing files, invalid inventories and rejected probes.

## [2.0.4] - 2026-12-17

- Fix CS0103 in the Proton CLI environment filter by using the lambda parameter instead of the enclosing foreach variable. Preserve the environment allowlist and mandatory audit tests.

## [2.0.3] - 2026-12-17

- Harden incomplete and malformed provider inventories, pagination, regular-file boundaries, strong revisions and complete HTTP download semantics.
- Bound OAuth error reads and retain a single open S3 upload source across signing and transfer. Do not mark purely local operations as successful cloud probes.
- Restrict Proton child environment to OS/runtime settings and explicit CLI settings; improve process failure and final progress handling.
- Remove reduced build modes; every normal build runs all mandatory isolated checks, NativeAOT and package verification. Add audit regression tests and qualification notes.

## [2.0.2] - 2026-12-17

- Fix CS4007 in write diagnostics by awaiting the readback before constructing a span for the payload comparison. Retain the length and content checks before deleting the probe.
- Fix CS1739 in Proton log reading by passing the optional end-of-stream behavior positionally to Stream.ReadAtLeast. Retain non-throwing short-read handling.
- Build-fix release only. The comprehensive library audit moves to 2.0.3; publication remains subject to CI and live-provider qualification.

## [2.0.1] - 2026-12-17

- Add explicit Proton CLI lifecycle management with an OS-user managed location, version/update inspection, SHA-512-approved installation and rollback, and cooperative cross-process exclusion.
- Isolate CLI child working data, cache and logs, force OS keychain storage, require explicit shared-session acknowledgement and manage browser login inside the default runner. Independent Proton identities are not supported by the official CLI keychain contract.
- Classify known CLI/network errors using bounded stderr and newly appended logs without exposing raw secrets. Harden literal paths, process cancellation and transfer confirmation.
- Add opt-in write/readback/delete diagnostics and a credential-configured live-provider acceptance command. Retain read-only diagnostics by default and never blindly replay ambiguous writes.
- Add deterministic runtime, digest, lock, error and write-diagnostic regression tests. Full security and contract audit remains 2.0.2; real provider and official CLI qualification remain mandatory before publication.

## [2.0.0] - 2026-12-17

- Introduce a provider-neutral, asynchronously disposable connection API with private provider implementations, per-connection execution state, serialized queues, operation deadlines and read-only retry policies.
- Add structured connection status, normalized issues and recovery actions, read-only diagnostic reports, operation events and execution metrics. Distinguish HTTP permission failures from lost authentication and preserve retry hints.
- Reuse one provider instance for grouped metadata and native batch downloads; scope cached observations to the logical read operation. Stage downloads before publishing new local destinations. Never automatically replay writes with uncertain outcomes.
- Add managed-connection regression scenarios and extend the credential-free NativeAOT smoke to exercise the new facade.
- Breaking API: use `CloudTransportFactory.Create` and `CloudConnection`; provider implementations and low-level read scopes are no longer application API. See `docs/CONNECTION_API.md`.
- Qualification: Proton CLI installation/update, independent CLI authentication profiles, detailed CLI log diagnostics and live-provider acceptance remain stage 2. Do not publish this intermediate architecture to NuGet before qualification.

## [1.1.0] - 2026-12-13

- Add an opt-in read-only operation scope for all providers, shared directory and exact metadata observations, explicit refresh, grouped metadata and batch downloads.
- Coalesce Google and Proton path lookups within a scope. Use bounded native multi-file downloads for Proton; other providers retain individual file GETs with shared observations. No recursive backup-directory download.
- Add request, CLI, cache, payload and timing metrics; preserve the original transport and conditional-write contracts. Reject ambiguous inventories, failed batches and unsuccessful WebDAV property responses in the new read scope.
- Add deterministic operation-count, refresh, authentication failure and incomplete-batch regression tests for all supported providers.

## [1.0.4] - 2026-11-19

- Add opt-in `CloudTransportServices.TransferProgress` with transfer IDs, byte counts, known totals, phase and direction. Rate-limit live notifications without blocking streams.
- Report real payload bytes for Google Drive, WebDAV, S3 and Cloudflare R2, including conditional uploads. Count HTTP upload stream consumption and download stream writes; server acknowledgement remains a separate phase.
- Expose Proton CLI phases and confirmed final bytes without inventing live percentages; the official non-TTY `--json` protocol does not publish streaming progress.
- Preserve existing `Events` and transport methods, including Native AOT compatibility. Add deterministic HTTP progress tests and usage documentation.

## [1.0.3] - 2026-11-18

- Allow host applications to supply self-contained Google OAuth callback success and failure HTML through `CloudTransportServices.GoogleOAuthCallbackPages`.
- Restrict custom callback rendering to inline CSS/data resources; reject scripts, remote assets and oversized/empty pages before starting OAuth.
- Retain the original callback pages for existing clients and add isolated loopback callback tests.

## [1.0.2] - 2026-11-18

- Fix manual Draft Release validation: GitHub's by-tag REST endpoint only resolves published releases; enumerate authenticated releases for drafts.
- Give the read-only Draft preflight procedure a release-capable token, without granting publishing permissions to ordinary CI.
- Pin release validation tooling to the workflow-dispatch commit, independently from the immutable source tag. This permits completing the existing 1.0.1 Draft Release after deploying the 1.0.2 workflow fix.
- Retain source tag/commit checks, release identity checks, required empty assets, checksum verification and manual publication boundaries.

## [1.0.1] - 2026-11-18

- Add separate manual GitHub Release asset preparation and NuGet.org publishing workflows.
- Require tagged source, single-version consistency, immutable release attestation and exact package digests before NuGet publishing.
- Use GitHub OIDC Trusted Publishing rather than storing an API key; reject duplicate NuGet.org package versions.
- Verify package manifest and downloadable release assets; keep ordinary CI read-only.
- Publish step-by-step release documentation, repository About metadata and mandatory preflight checks.

## [0.1.0] - 2026-11-17

- Establish independent .NET 10 provider transport API for Google Drive, Proton Drive, HTTPS WebDAV and S3/Cloudflare R2.
- Add host-owned credentials, Google Desktop OAuth with PKCE, Proton CLI runner and update exclusion lease.
- Add capability-disclosed conditional server writes, path validation, normalized failure classes and isolated HTTP/CLI tests.
- Add offline build scripts, Windows NativeAOT smoke, unpublished NuGet package output and read-only CI.

**Qualification:** Initial implementation snapshot. NativeAOT compilation, Windows CI and live-provider acceptance have not been executed in the authoring environment. Do not publish to NuGet or depend on it in production until these checks pass.
