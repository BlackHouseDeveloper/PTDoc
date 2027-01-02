using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using PTDoc.Application.Observability;
using PTDoc.Application.Integrations;

namespace PTDoc.Infrastructure.Integrations;

/// <summary>
/// Drains provider work from the transactional integration outbox. Each pass uses
/// a fresh scope so EF contexts and provider tokens cannot leak across clinics.
/// </summary>
public sealed class IntegrationOutboxHostedService : BackgroundService
{
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly IntegrationWorkerOptions _options;
    private readonly ILogger<IntegrationOutboxHostedService> _logger;
    private readonly IOperationMonitor? _monitor;

    public IntegrationOutboxHostedService(
        IServiceScopeFactory scopeFactory,
        IOptions<IntegrationWorkerOptions> options,
        ILogger<IntegrationOutboxHostedService> logger,
        IOperationMonitor? monitor = null)
    {
        _scopeFactory = scopeFactory;
        _options = options.Value;
        _logger = logger;
        _monitor = monitor;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!_options.Enabled)
        {
            _monitor?.Record(OperationArea.IntegrationOutbox, OperationSignal.Disabled);
            _logger.LogInformation("Integration outbox worker is disabled.");
            return;
        }

        using var timer = new PeriodicTimer(NormalizeInterval(_options.PollInterval));
        var recurringDueAt = DateTime.MinValue;
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await using var scope = _scopeFactory.CreateAsyncScope();
                var processor = scope.ServiceProvider.GetRequiredService<IIntegrationJobProcessor>();
                if (DateTime.UtcNow >= recurringDueAt)
                {
                    await processor.EnqueueRecurringWorkAsync(stoppingToken);
                    recurringDueAt = DateTime.UtcNow.AddMinutes(1);
                }
                await processor.ProcessAvailableAsync(Math.Clamp(_options.BatchSize, 1, 50), stoppingToken);
                _monitor?.Record(OperationArea.IntegrationOutbox, OperationSignal.Heartbeat);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception exception)
            {
                _monitor?.Record(OperationArea.IntegrationOutbox, OperationSignal.Failed);
                _logger.LogError("Integration outbox worker pass failed. ExceptionType={ExceptionType}", exception.GetType().Name);
            }

            try
            {
                if (!await timer.WaitForNextTickAsync(stoppingToken))
                {
                    break;
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
        }
    }

    private static TimeSpan NormalizeInterval(TimeSpan value) =>
        value < TimeSpan.FromSeconds(1) ? TimeSpan.FromSeconds(1) : value;
}
