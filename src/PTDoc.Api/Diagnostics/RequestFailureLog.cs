using Microsoft.AspNetCore.Diagnostics;

namespace PTDoc.Api.Diagnostics;

internal static class RequestFailureLog
{
    internal static void Write(HttpContext context, IExceptionHandlerFeature failure)
    {
        // The exception pipeline clears the current endpoint. Only the original
        // route template is safe here, never the request path or route values.
        var route = (failure.Endpoint as RouteEndpoint)?.RoutePattern.RawText ?? "unmatched";
        var method = context.Request.Method switch
        {
            "GET" => "GET",
            "POST" => "POST",
            "PUT" => "PUT",
            "PATCH" => "PATCH",
            "DELETE" => "DELETE",
            "HEAD" => "HEAD",
            "OPTIONS" => "OPTIONS",
            _ => "OTHER"
        };
        var status = context.Response.StatusCode;
        var level = status == StatusCodes.Status500InternalServerError ? LogLevel.Error : LogLevel.Warning;

        context.RequestServices.GetRequiredService<ILogger<Program>>().Log(
            level,
            "Request failed on {Method} {Route}. StatusCode={StatusCode} ExceptionType={ExceptionType} CorrelationId={CorrelationId}",
            method, route, status, failure.Error.GetType().Name, context.TraceIdentifier);
    }
}
