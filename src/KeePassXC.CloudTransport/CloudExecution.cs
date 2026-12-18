using System.Net;
using System.Text.Json;

namespace KeePassXC.CloudTransport;

public enum CloudOperation { Check, Login, List, Metadata, Download, DownloadMany, MetadataMany, Upload, ConditionalUpload, Revision, EnsureDirectory, Delete, WriteDiagnostic }
public enum CloudAuthenticationState { Unknown, NotConfigured, Authenticated, AuthenticationRequired, AccessDenied, Authenticating }
public enum CloudAvailability { Unknown, Available, Unavailable }
public enum CloudRecoveryAction { None, Retry, CheckNetwork, CheckConfiguration, Authenticate, CheckPermissions, Wait, FreeStorage, ResolveConflict, VerifyWriteOutcome, InspectDiagnostics, UpdateDependency }
public enum CloudOperationPhase { Queued, Running, Retrying, Completed, Failed, Cancelled }
public enum CloudDiagnosticState { Passed, Failed, NotRun, Running, Cancelled }

/// <summary>Bounded policy for a logical operation, including queue wait and all retries.</summary>
public sealed record CloudExecutionPolicy
{
    public TimeSpan? OperationTimeout { get; init; }
    public TimeSpan AuthenticationTimeout { get; init; } = TimeSpan.FromMinutes(5);
    public int MaxReadAttempts { get; init; } = 2;
    public TimeSpan InitialRetryDelay { get; init; } = TimeSpan.FromMilliseconds(300);
    public TimeSpan MaximumRetryDelay { get; init; } = TimeSpan.FromSeconds(5);

    internal void Validate(TimeSpan fallback)
    {
        static bool Valid(TimeSpan t) => t >= TimeSpan.FromMilliseconds(1) && t <= TimeSpan.FromHours(1);
        if (!Valid(OperationTimeout ?? fallback) || !Valid(AuthenticationTimeout) ||
            MaxReadAttempts is < 1 or > 5 || InitialRetryDelay < TimeSpan.Zero ||
            MaximumRetryDelay < InitialRetryDelay || MaximumRetryDelay > TimeSpan.FromMinutes(1))
            throw new ArgumentOutOfRangeException(nameof(CloudExecutionPolicy), "Invalid execution policy");
    }
}

/// <summary>Safe, stable diagnostic data. Codes can be localized by a consuming application.</summary>
public sealed record CloudIssue(string Code, CloudFailureKind Kind, CloudRecoveryAction Action,
    string Message, bool Retryable = false, bool WriteOutcomeUnknown = false, TimeSpan? RetryAfter = null,
    string? CauseCode = null);
public sealed record CloudConnectionStatus(CloudAvailability Availability, CloudAuthenticationState Authentication,
    DateTimeOffset ObservedUtc, CloudIssue? Issue = null);
public sealed record CloudOperationEvent(Guid ConnectionId, Guid OperationId, CloudProvider Provider,
    CloudOperation Operation, CloudOperationPhase Phase, int Attempt, TimeSpan Elapsed, CloudIssue? Issue = null);
public sealed record CloudDiagnosticStep(string Code, CloudDiagnosticState State, CloudIssue? Issue = null);
public sealed record CloudDiagnosticReport(Guid ConnectionId, CloudProvider Provider, CloudConnectionStatus Status,
    IReadOnlyList<CloudDiagnosticStep> Steps, CloudMetricsSnapshot TransportMetrics)
{
    public Guid OperationId { get; init; }
    public bool WasCancelled { get; init; }
    public CloudOperationStage? FinalStage { get; init; }
    public CloudOperationStatistics? OperationStatistics { get; init; }
}
public sealed record CloudWriteDiagnosticReport(Guid ConnectionId, CloudProvider Provider, string ProbePath,
    IReadOnlyList<CloudDiagnosticStep> Steps, bool CleanupConfirmed, bool CleanupMayBeRequired, CloudIssue? Issue, bool PayloadVerified = false);
public sealed record CloudExecutionSnapshot(long Operations, long Attempts, long Retries, long Failures,
    long Cancellations, TimeSpan QueueTime, TimeSpan ExecutionTime);

/// <summary>No raw provider response, command line, credential or remote path is exposed.</summary>
public sealed class CloudOperationException(CloudIssue issue) : Exception(issue.Message)
{
    public CloudIssue Issue { get; } = issue;
}

internal static class CloudIssues
{
    internal static CloudIssue For(Exception error)
    {
        if (error is CloudOperationException operation) return operation.Issue;
        if (error is CloudTransportException typed)
        {
            if (typed.Code == "PROTON_CLI_MISSING") return Make("CLI_MISSING", typed.Kind, CloudRecoveryAction.UpdateDependency, "The required cloud CLI is missing.");
            if (typed.Code == "DNS_FAILURE") return Make("DNS_FAILURE", typed.Kind, CloudRecoveryAction.CheckNetwork, "Proton endpoint name resolution failed. Check DNS and internet access.", true);
            if (typed.Code == "NETWORK_UNAVAILABLE") return Make("NETWORK_UNAVAILABLE", typed.Kind, CloudRecoveryAction.CheckNetwork, "Proton network connection failed.", true);
            if (typed.Code == "TLS_FAILURE") return Make("TLS_FAILURE", typed.Kind, CloudRecoveryAction.CheckConfiguration, "Proton TLS verification failed. Check the certificate and system clock.");
            if (typed.Code == "CLI_INCOMPATIBLE") return Make("CLI_INCOMPATIBLE", typed.Kind, CloudRecoveryAction.UpdateDependency, "The CLI version is unsupported or unrecognized.");
            if (typed.Code == "CLI_UPDATING") return Make("CLI_UPDATING", typed.Kind, CloudRecoveryAction.Wait, "Close active Proton connections before updating, or retry when the update has finished.", true);
            if (typed.Code == "AUTH_REFRESH_FAILED") return Make("AUTH_REFRESH_FAILED", typed.Kind, CloudRecoveryAction.InspectDiagnostics, "Proton session refresh failed; reauthentication is not yet confirmed necessary.");
            if (typed.Code == "PROTON_VOLUME_FAILED") return Make("PROTON_VOLUME_FAILED", typed.Kind, CloudRecoveryAction.InspectDiagnostics, "Proton could not obtain the active volume; check service and session diagnostics.");
            if (typed.Code == "CLI_TIMEOUT") return Make("OPERATION_TIMEOUT", typed.Kind, CloudRecoveryAction.Retry, "The cloud CLI exceeded its deadline.", true);
            if (typed.Code == "OPERATION_TIMEOUT") return Timeout();
            if (typed.Code is "CLI_FAILED" or "CLI_START") return Make(typed.Code, typed.Kind, CloudRecoveryAction.InspectDiagnostics, "The cloud CLI could not complete the operation.");
            if (typed.Code is "ACCESS_DENIED" or "OAUTH_ACCESS_DENIED" || typed.Kind == CloudFailureKind.AccessDenied) return Denied();
            if (typed.Code == "QUOTA_EXCEEDED" || typed.Kind == CloudFailureKind.Quota) return Quota();
            if (typed.Kind == CloudFailureKind.RateLimited) return Rate(typed.RetryAfter);
            return typed.Kind switch
            {
                CloudFailureKind.Authentication => Auth(),
                CloudFailureKind.Configuration => Configuration(),
                CloudFailureKind.ConcurrentWrite => Conflict(),
                CloudFailureKind.Safety => Safety(),
                CloudFailureKind.Transient => Make("SERVICE_UNAVAILABLE", typed.Kind, CloudRecoveryAction.Retry, "The cloud service is temporarily unavailable.", true),
                _ => Unknown()
            };
        }
        if (error is HttpRequestException http)
        {
            if (http.StatusCode is { } status)
            {
                return status switch
                {
                    HttpStatusCode.Unauthorized => Auth(),
                    HttpStatusCode.Forbidden => Denied(),
                    HttpStatusCode.TooManyRequests => Rate(null),
                    HttpStatusCode.Conflict or HttpStatusCode.PreconditionFailed or HttpStatusCode.Locked => Conflict(),
                    HttpStatusCode.InsufficientStorage => Quota(),
                    HttpStatusCode.RequestTimeout or HttpStatusCode.GatewayTimeout => Timeout(),
                    _ when (int)status >= 500 => Make("SERVICE_UNAVAILABLE", CloudFailureKind.Transient, CloudRecoveryAction.Retry, "The cloud service is temporarily unavailable.", true),
                    _ => Make("HTTP_REJECTED", CloudFailureKind.Unknown, CloudRecoveryAction.InspectDiagnostics, "The server rejected the request.")
                };
            }
            return http.HttpRequestError switch
            {
                HttpRequestError.NameResolutionError => Make("DNS_FAILURE", CloudFailureKind.Transient, CloudRecoveryAction.CheckNetwork, "The server name could not be resolved. Check DNS and network access.", true),
                HttpRequestError.ConnectionError => Make("NETWORK_UNAVAILABLE", CloudFailureKind.Transient, CloudRecoveryAction.CheckNetwork, "The server connection failed. Check network access.", true),
                HttpRequestError.SecureConnectionError => Make("TLS_FAILURE", CloudFailureKind.Safety, CloudRecoveryAction.CheckConfiguration, "The secure connection failed. Check the certificate and system clock."),
                _ => Make("HTTP_TRANSPORT_FAILURE", CloudFailureKind.Transient, CloudRecoveryAction.CheckNetwork, "The HTTP exchange failed.", true)
            };
        }
        return error switch
        {
            OperationCanceledException or TimeoutException => Timeout(),
            CloudSafetyException => Safety(),
            JsonException or System.Xml.XmlException => Make("INVALID_RESPONSE", CloudFailureKind.Safety, CloudRecoveryAction.InspectDiagnostics, "The provider returned an invalid response."),
            ArgumentException => Configuration(),
            UnauthorizedAccessException or IOException => Make("LOCAL_IO_FAILURE", CloudFailureKind.Unknown, CloudRecoveryAction.InspectDiagnostics, "Local file access or transfer I/O failed."),
            _ => Unknown()
        };
    }

    internal static CloudIssue RootMissing() => Make("REMOTE_ROOT_MISSING", CloudFailureKind.Configuration, CloudRecoveryAction.CheckConfiguration, "The configured remote directory does not exist. Verify the path or provision the intended directory.");
    internal static CloudIssue SharedProtonSession() => Make("PROTON_SHARED_SESSION", CloudFailureKind.Configuration, CloudRecoveryAction.CheckConfiguration, "Proton CLI shares one OS-user keychain session. Explicitly accept that limitation before use.");
    internal static CloudIssue Timeout() => Make("OPERATION_TIMEOUT", CloudFailureKind.Transient, CloudRecoveryAction.Retry, "The operation exceeded its deadline.", true);
    internal static CloudIssue Auth() => Make("AUTH_REQUIRED", CloudFailureKind.Authentication, CloudRecoveryAction.Authenticate, "The provider requires authorization.");
    internal static CloudIssue Unsupported() => Make("UNSUPPORTED_OPERATION", CloudFailureKind.Configuration, CloudRecoveryAction.None, "The provider does not support this operation.");
    internal static CloudIssue Cancelled() => Make("CANCELLED", CloudFailureKind.Unknown, CloudRecoveryAction.None, "The operation was cancelled.");
    private static CloudIssue Configuration() => Make("CONFIGURATION", CloudFailureKind.Configuration, CloudRecoveryAction.CheckConfiguration, "Check the cloud connection configuration and credential target.");
    private static CloudIssue Denied() => Make("ACCESS_DENIED", CloudFailureKind.AccessDenied, CloudRecoveryAction.CheckPermissions, "The provider denied access. Check account permissions.");
    private static CloudIssue Quota() => Make("QUOTA_EXCEEDED", CloudFailureKind.Quota, CloudRecoveryAction.FreeStorage, "The provider reported insufficient storage.");
    private static CloudIssue Rate(TimeSpan? after) => Make("RATE_LIMITED", CloudFailureKind.RateLimited, CloudRecoveryAction.Wait, "The provider rate-limited the operation.", true) with { RetryAfter = after };
    private static CloudIssue Conflict() => Make("CONCURRENT_WRITE", CloudFailureKind.ConcurrentWrite, CloudRecoveryAction.ResolveConflict, "The requested change conflicts with the current object state.");
    private static CloudIssue Safety() => Make("SAFETY_FAILURE", CloudFailureKind.Safety, CloudRecoveryAction.InspectDiagnostics, "The operation could not be verified safely.");
    private static CloudIssue Unknown() => Make("UNKNOWN", CloudFailureKind.Unknown, CloudRecoveryAction.InspectDiagnostics, "The cloud operation failed for an unclassified reason.");
    private static CloudIssue Make(string code, CloudFailureKind kind, CloudRecoveryAction action, string message, bool retry = false) => new(code, kind, action, message, retry);

    // Never replay writes, even when a provider may have accepted a request before the failure.
    internal static CloudIssue AfterMutation(CloudIssue cause) => new("WRITE_OUTCOME_UNKNOWN", cause.Kind,
        CloudRecoveryAction.VerifyWriteOutcome, "The change may have been applied. Verify the remote state before another write.",
        WriteOutcomeUnknown: true, CauseCode: cause.Code);
}
