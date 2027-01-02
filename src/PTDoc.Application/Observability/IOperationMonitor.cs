namespace PTDoc.Application.Observability;

/// <summary>Only bounded operation codes and counts may cross this boundary.</summary>
public interface IOperationMonitor
{
    void Record(OperationArea area, OperationSignal signal, int count = 1);
}

public enum OperationArea
{
    SyncRetry,
    SessionCleanup,
    AppointmentCommunication,
    IntegrationOutbox,
    CommunicationRetention,
    Sync,
    Blazor,
    Authentication,
    AI
}

public enum OperationSignal
{
    Heartbeat,
    Blocked,
    Disabled,
    Failed,
    Retry,
    DeadLetter,
    Recovered,
    AuditFailed,
    ClientError,
    Conflict,
    TransportFailed,
    StatusUnavailable,
    Disconnected,
    Reconnected,
    ClosedWhileDisconnected,
    Locked,
    SessionRejected,
    TokenRejected,
    ExternalFailed,
    Throttled,
    TimedOut,
    ProviderRejected,
    ProviderUnavailable,
    InvalidResponse,
    ConfigurationMissing
}
