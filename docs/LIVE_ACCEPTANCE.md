# Opt-in live provider acceptance

The existing example executable runs an offline NativeAOT smoke by default. Its explicit
`--live` mode executes a read-only connection/root check, then a unique random-byte
write, readback, deletion and verified absence, through the same public API for every
provider. It exits nonzero on failure and prints only fixed diagnostic codes and the
random probe name if manual cleanup may be required. It does not publish anything.

Create a dedicated, existing test directory or object prefix with a dedicated test
account or restricted credentials, never a production vault or application root.
Set the following environment variables in a private test process, not a repository,
workflow file, terminal history, shared script, or CI artifact. Clear them afterwards.
The harness uses an ephemeral in-memory secret store. For production integrations use
an OS-backed credential store. Google refresh-token rotation is not persisted by this
example; reconfigure a fresh approved token when necessary.

| Variable (prefix `CT_LIVE_`) | Value |
| --- | --- |
| `CONFIRM` | `DEDICATED_TEST_PREFIX` (required) |
| `PROVIDER` | `GoogleDrive`, `ProtonDrive`, `S3`, `CloudflareR2`, or `WebDav` |
| `PREFIX` | Nonempty dedicated remote test prefix |
| `ENDPOINT` | HTTPS WebDAV or S3-compatible endpoint |
| `BUCKET`, `REGION` | S3/R2 bucket and region; R2 uses `auto` |
| `USER`, `SECRET` | WebDAV username/password or S3 access key/secret |
| `GOOGLE_CLIENT_ID`, `GOOGLE_REFRESH_TOKEN` | Existing test OAuth client and token |
| `GOOGLE_CLIENT_SECRET`, `GOOGLE_EXPECTED_ACCOUNT` | Optional Google client secret and expected identity |
| `PROTON_CLI`, `PROTON_DATA_DIRECTORY` | Optional approved external CLI and private data path |
| `PROTON_SHARED_SESSION` | `YES` only after accepting the documented shared-session limitation |

Run from the repository root after a successful build:

```text
dotnet run --project examples/KeePassXC.CloudTransport.Example -c Release -- --live
```

Run once for each provider. Proton must already be authenticated using the same OS-user
keychain; interactive authorization and approved install/rollback are separate checks.
No live secrets are required for regular CI. These basic live probes do not certify CAS,
concurrent writers, multiple accounts, provider-specific failure modes, credential store
behavior, or automatic updates. See `TESTING.md` for the remaining acceptance matrix.

Applications may also explicitly call `CloudConnection.DiagnoseWriteAsync(ct)` with a
nonempty dedicated test prefix. It returns individual steps and cleanup state. If a
mutation may have happened and cleanup is not confirmed, inspect the named object in
that prefix; do not blindly retry or delete an unverified remote object. Ordinary
`DiagnoseAsync()` remains read-only. The probe is not a multi-device transaction; a
restricted, exclusive test prefix is essential, especially on non-CAS transports.
