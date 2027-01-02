using Microsoft.Extensions.Logging;
using PTDoc.Application.Observability;

namespace PTDoc.Infrastructure.Observability;

/// <summary>One dedicated log category for the PTDoc Azure Monitor queries.</summary>
public sealed class OperationMonitor(ILogger<OperationMonitor> logger, TimeProvider clock) : IOperationMonitor
{
    private static readonly EventId SignalEvent = new(6300, "PTDocOps");
    private readonly Dictionary<OperationArea, long> _lastHeartbeat = new();

    public void Record(OperationArea area, OperationSignal signal, int count = 1)
    {
        if (count <= 0 || !Enum.IsDefined(area) || !Enum.IsDefined(signal))
        {
            return;
        }

        try
        {
            if (signal == OperationSignal.Heartbeat && !ShouldReportHeartbeat(area))
            {
                return;
            }

            var level = signal switch
            {
                OperationSignal.Heartbeat or OperationSignal.Disabled or OperationSignal.Recovered
                    or OperationSignal.Conflict or OperationSignal.Disconnected or OperationSignal.Reconnected
                    or OperationSignal.ClosedWhileDisconnected => LogLevel.Information,
                OperationSignal.Failed or OperationSignal.DeadLetter or OperationSignal.AuditFailed => LogLevel.Error,
                _ => LogLevel.Warning
            };
            logger.Log(level, SignalEvent, "PTDocOps {Area} {Signal} {Count}", area, signal, count);
        }
        catch (Exception)
        {
            // Monitoring must never retry a delivery, reject a login or change a clinical result.
        }
    }

    private bool ShouldReportHeartbeat(OperationArea area)
    {
        lock (_lastHeartbeat)
        {
            var now = clock.GetTimestamp();
            if (_lastHeartbeat.TryGetValue(area, out var previous)
                && clock.GetElapsedTime(previous, now) < TimeSpan.FromMinutes(5))
            {
                return false;
            }

            _lastHeartbeat[area] = now;
            return true;
        }
    }
}
