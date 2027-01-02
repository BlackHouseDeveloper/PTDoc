using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using PTDoc.Application.Observability;
using PTDoc.Application.BackgroundJobs;
using PTDoc.Application.Sync;
using PTDoc.Core.Models;
using PTDoc.Infrastructure.Data;
using PTDoc.Infrastructure.Sync;

namespace PTDoc.Infrastructure.BackgroundJobs;

/// <summary>
/// Hosted service that periodically retries failed sync queue items.
/// Runs on the API side to process items that failed during a previous sync cycle.
/// Uses a DI scope per execution cycle to safely access scoped services (DbContext, ISyncEngine).
/// </summary>
public sealed class SyncRetryBackgroundService : BackgroundService, IBackgroundJobService
{
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly ILogger<SyncRetryBackgroundService> _logger;
    private readonly IOperationMonitor? _monitor;
    private readonly SyncRetryOptions _options;
    private readonly ISyncRuntimeStateStore _runtimeStateStore;
    private bool _schemaNotReadyLogged;

    public SyncRetryBackgroundService(
        IServiceScopeFactory scopeFactory,
        ILogger<SyncRetryBackgroundService> logger,
        IOptions<SyncRetryOptions> options,
        ISyncRuntimeStateStore runtimeStateStore,
        IOperationMonitor? monitor = null)
    {
        _scopeFactory = scopeFactory;
        _logger = logger;
        _monitor = monitor;
        _options = options.Value;
        _runtimeStateStore = runtimeStateStore;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        _logger.LogInformation(
            "SyncRetryBackgroundService started. Interval: {Interval}s, MinRetryDelay: {MinRetryDelay}s",
            _options.Interval.TotalSeconds,
            _options.MinRetryDelay.TotalSeconds);

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await ExecuteJobAsync(stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                // Normal shutdown — do not log as error
                break;
            }
            catch (Exception ex)
            {
                // Log and continue — a single cycle failure must not kill the service
                _monitor?.Record(OperationArea.SyncRetry, OperationSignal.Failed);
                _logger.LogError("SyncRetryBackgroundService cycle failed. ExceptionType={ExceptionType}", ex.GetType().Name);
            }

            try
            {
                // Delay always runs so an execution failure never causes a tight retry loop
                await Task.Delay(_options.Interval, stoppingToken);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }

        _logger.LogInformation("SyncRetryBackgroundService stopped.");
    }

    /// <summary>
    /// Selects eligible failed sync items and re-queues them for processing.
    /// An item is eligible if: Status == Failed AND RetryCount &lt; MaxRetries
    /// AND LastAttemptAt is older than MinRetryDelay.
    /// </summary>
    public async Task ExecuteJobAsync(CancellationToken cancellationToken)
    {
        using var scope = _scopeFactory.CreateScope();
        var context = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        var schemaStatus = await BackgroundJobDatabaseGuard.GetSchemaStatusAsync(context, cancellationToken);
        if (!schemaStatus.IsReady)
        {
            _monitor?.Record(OperationArea.SyncRetry, OperationSignal.Blocked);
            LogSchemaNotReady(schemaStatus);
            return;
        }

        if (_schemaNotReadyLogged)
        {
            _logger.LogInformation(
                "SyncRetryBackgroundService: database schema is current again; resuming retries.");
            _schemaNotReadyLogged = false;
        }

        var syncEngine = scope.ServiceProvider.GetRequiredService<ISyncEngine>();

        // Skip recovery when a sync cycle is currently active. Items in Processing
        // state may be legitimately held by the running cycle; promoting them to Failed
        // mid-run would corrupt the pipeline state.
        if (_runtimeStateStore.Snapshot().IsRunning)
        {
            _logger.LogDebug(
                "SyncRetryBackgroundService: skipping interrupted-item recovery because a sync run is already active");
        }
        else
        {
            var recoveredCount = await syncEngine.RecoverInterruptedQueueItemsAsync(cancellationToken);
            if (recoveredCount > 0)
            {
                _monitor?.Record(OperationArea.Sync, OperationSignal.Recovered, recoveredCount);
                _logger.LogWarning(
                    "SyncRetryBackgroundService: recovered {Count} interrupted sync item(s) before processing",
                    recoveredCount);
            }
        }

        var result = await syncEngine.PushAsync(cancellationToken);
        if (result.Skipped)
        {
            _logger.LogDebug("SyncRetryBackgroundService: skipped cycle because another sync run is already active");
            return;
        }

        _monitor?.Record(OperationArea.SyncRetry, OperationSignal.Heartbeat);
        _logger.LogInformation(
            "SyncRetryBackgroundService: push cycle complete. Success={Success}, Failures={Failures}, Conflicts={Conflicts}, DeadLetters={DeadLetters}, Batches={Batches}",
            result.SuccessCount,
            result.FailureCount,
            result.ConflictCount,
            result.DeadLetterCount,
            result.BatchCount);
    }

    private void LogSchemaNotReady(DatabaseSchemaStatus schemaStatus)
    {
        if (!_schemaNotReadyLogged)
        {
            _logger.LogWarning(
                "SyncRetryBackgroundService: skipping execution because {PendingCount} database migration(s) are pending: {PendingMigrations}",
                schemaStatus.PendingMigrations.Count,
                string.Join(", ", schemaStatus.PendingMigrations));
            _schemaNotReadyLogged = true;
            return;
        }

        _logger.LogDebug(
            "SyncRetryBackgroundService: database migrations are still pending; skipping this cycle.");
    }
}
