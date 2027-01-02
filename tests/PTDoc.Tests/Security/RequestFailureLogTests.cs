using Microsoft.AspNetCore.Diagnostics;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.Routing.Patterns;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using PTDoc.Api.Diagnostics;
using PTDoc.Api.RequestParsing;

namespace PTDoc.Tests.Security;

[Trait("Category", "CoreCi")]
public sealed class RequestFailureLogTests
{
    [Theory]
    [InlineData("Beta")]
    [InlineData("Production")]
    public void ApiLogFilters_SuppressCommandsAndDuplicateExceptions_KeepSafeWarnings(string environment)
    {
        var directory = Path.Combine(ConfigurationValidationTests.FindRepoRoot(), "src", "PTDoc.Api");
        var configuration = new ConfigurationBuilder()
            .AddJsonFile(Path.Combine(directory, "appsettings.json"))
            .AddJsonFile(Path.Combine(directory, $"appsettings.{environment}.json"))
            .Build();
        var sink = new RecordingProvider();
        using var factory = LoggerFactory.Create(builder => builder
            .AddConfiguration(configuration.GetSection("Logging"))
            .AddProvider(sink));

        factory.CreateLogger("Microsoft.EntityFrameworkCore.Database.Command").LogError("private-sql");
        factory.CreateLogger("Microsoft.AspNetCore.Diagnostics.ExceptionHandlerMiddleware")
            .LogError(new Exception("private-exception"), "raw failure");
        factory.CreateLogger("System.Net.Http.HttpClient.External.LogicalHandler").LogInformation("private-url");
        factory.CreateLogger("PTDoc.Api.AnonymousRequestBody").LogWarning("safe warning");

        Assert.Equal("safe warning", Assert.Single(sink.Entries).Message);
    }

    [Theory]
    [InlineData(true, 500, LogLevel.Error, "GET", "/hep/launch/{launchToken}")]
    [InlineData(false, 400, LogLevel.Warning, "OTHER", "unmatched")]
    public void Failure_UsesOnlyServerRouteAndSafeDiagnostics(
        bool matched, int status, LogLevel level, string method, string route)
    {
        var sink = new RecordingProvider();
        using var services = new ServiceCollection().AddLogging(builder => builder.AddProvider(sink)).BuildServiceProvider();
        var context = CreateContext(services);
        context.Request.Method = matched ? "GET" : "private-method";
        context.Response.StatusCode = status;
        var failure = new ExceptionHandlerFeature
        {
            Error = new InvalidOperationException("private-exception"),
            Path = context.Request.Path.Value!,
            Endpoint = matched
                ? new RouteEndpoint(_ => Task.CompletedTask, RoutePatternFactory.Parse("/hep/launch/{launchToken}"),
                    0, null, "private-display-name")
                : null
        };

        RequestFailureLog.Write(context, failure);

        var entry = Assert.Single(sink.Entries);
        Assert.Equal(level, entry.Level);
        Assert.Null(entry.Error);
        Assert.Contains($"{method} {route}", entry.Message);
        Assert.Contains($"StatusCode={status}", entry.Message);
        Assert.Contains("InvalidOperationException", entry.Message);
        Assert.Contains("support-id", entry.Message);
        Assert.DoesNotContain("private-", entry.Message);
    }

    [Fact]
    public async Task RejectedBody_DoesNotIncludeRawPathContentTypeOrPayload()
    {
        var sink = new RecordingProvider();
        using var services = new ServiceCollection().AddLogging(builder => builder.AddProvider(sink)).BuildServiceProvider();
        var context = CreateContext(services);
        context.Request.ContentType = "application/json; boundary=private-header";
        using var body = new MemoryStream("private-body"u8.ToArray());
        context.Request.Body = body;

        using var result = await SafeAnonymousJsonBodyReader.TryReadObjectAsync(
            context, "ValidateIntakeInvite", CancellationToken.None);

        Assert.Null(result);
        var entry = Assert.Single(sink.Entries);
        Assert.Null(entry.Error);
        Assert.Contains("ValidateIntakeInvite", entry.Message);
        Assert.Contains("malformed_json", entry.Message);
        Assert.Contains("support-id", entry.Message);
        Assert.DoesNotContain("private-", entry.Message);
    }

    private static DefaultHttpContext CreateContext(IServiceProvider services)
    {
        var context = new DefaultHttpContext { RequestServices = services, TraceIdentifier = "support-id" };
        context.Request.Path = "/hep/launch/private-value";
        context.Request.QueryString = new QueryString("?token=private-query");
        return context;
    }

    private sealed class RecordingProvider : ILoggerProvider, ILogger
    {
        public List<(LogLevel Level, string Message, Exception? Error)> Entries { get; } = [];

        public ILogger CreateLogger(string categoryName) => this;
        public bool IsEnabled(LogLevel logLevel) => true;
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public void Dispose() { }

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
            => Entries.Add((logLevel, formatter(state, exception), exception));
    }
}
