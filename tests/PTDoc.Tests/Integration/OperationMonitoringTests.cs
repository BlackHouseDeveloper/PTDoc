using System.Text.Encodings.Web;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using PTDoc.Api.Auth;
using PTDoc.Application.Identity;
using PTDoc.Application.Observability;
using PTDoc.Infrastructure.Observability;
using PTDoc.Web.Auth;
using Xunit;

namespace PTDoc.Tests.Integration;

[Trait("Category", "CoreCi")]
public sealed class OperationMonitoringTests
{
    [Fact]
    public void HeartbeatsAreLimitedPerWorkerAndDoNotHideFailures()
    {
        var clock = new TestClock();
        var log = new SignalLogger();
        var monitor = new OperationMonitor(log, clock);
        monitor.Record(OperationArea.IntegrationOutbox, OperationSignal.Heartbeat);
        monitor.Record(OperationArea.IntegrationOutbox, OperationSignal.Heartbeat);
        monitor.Record(OperationArea.SyncRetry, OperationSignal.Heartbeat);
        monitor.Record(OperationArea.IntegrationOutbox, OperationSignal.DeadLetter, 3);
        monitor.Record(OperationArea.Sync, OperationSignal.Retry, 0);
        monitor.Record((OperationArea)999, OperationSignal.Failed);
        clock.Now = TimeSpan.FromMinutes(5).Ticks;
        monitor.Record(OperationArea.IntegrationOutbox, OperationSignal.Heartbeat);

        Assert.Equal(new[]
        {
            "PTDocOps IntegrationOutbox Heartbeat 1",
            "PTDocOps SyncRetry Heartbeat 1",
            "PTDocOps IntegrationOutbox DeadLetter 3",
            "PTDocOps IntegrationOutbox Heartbeat 1"
        }, log.Messages);
    }

    [Fact]
    public async Task ReconnectRequiresAPrecedingDisconnectAndRepeatedCallbacksDoNotInflateCounts()
    {
        var log = new SignalLogger();
        using var handler = new WebSessionCircuitHandler(
            Mock.Of<AuthenticationStateProvider>(), new WebCircuitSessionState(),
            new OperationMonitor(log, TimeProvider.System));

        await handler.OnConnectionUpAsync(null!, default);
        await handler.OnConnectionDownAsync(null!, default);
        await handler.OnConnectionDownAsync(null!, default);
        await handler.OnConnectionUpAsync(null!, default);
        await handler.OnConnectionUpAsync(null!, default);
        await handler.OnConnectionDownAsync(null!, default);
        await handler.OnCircuitClosedAsync(null!, default);

        Assert.Equal(new[]
        {
            "PTDocOps Blazor Disconnected 1",
            "PTDocOps Blazor Reconnected 1",
            "PTDocOps Blazor Disconnected 1",
            "PTDocOps Blazor ClosedWhileDisconnected 1"
        }, log.Messages);
    }

    [Fact]
    public async Task RejectedSessionReportsOnlyTheCategoryAndCount()
    {
        var log = new SignalLogger();
        var options = new Mock<IOptionsMonitor<AuthenticationSchemeOptions>>();
        options.Setup(x => x.Get(It.IsAny<string>())).Returns(new AuthenticationSchemeOptions());
        var handler = new SessionTokenAuthHandler(options.Object, NullLoggerFactory.Instance,
            UrlEncoder.Default, Mock.Of<IAuthService>(), new OperationMonitor(log, TimeProvider.System));
        var context = new DefaultHttpContext();
        context.Request.Headers.Authorization = "Bearer synthetic-session-not-for-logs";
        await handler.InitializeAsync(
            new AuthenticationScheme(SessionTokenAuthHandler.SchemeName, null, typeof(SessionTokenAuthHandler)), context);

        var result = await handler.AuthenticateAsync();

        Assert.False(result.Succeeded);
        Assert.Equal("PTDocOps Authentication SessionRejected 1", Assert.Single(log.Messages));
    }

    [Fact]
    public void LoggingFailureCannotInterruptApplicationWork()
    {
        var monitor = new OperationMonitor(new SignalLogger { Throw = true }, TimeProvider.System);
        monitor.Record(OperationArea.Authentication, OperationSignal.TokenRejected);
    }

    private sealed class TestClock : TimeProvider
    {
        public long Now { get; set; }
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => Now;
    }

    private sealed class SignalLogger : ILogger<OperationMonitor>
    {
        public bool Throw { get; init; }
        public List<string> Messages { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state,
            Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (Throw) throw new InvalidOperationException();
            Messages.Add(formatter(state, exception));
        }
    }
}
