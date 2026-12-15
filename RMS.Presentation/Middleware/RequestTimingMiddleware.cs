using System.Diagnostics;
using RMS.Domain.Observability;
using RMS.Presentation.ExceptionHandler;

namespace RMS.Presentation.Middleware
{
    public sealed class RequestTimingMiddleware
    {
        private readonly RequestDelegate _next;
        private readonly ILogger<RequestTimingMiddleware> _logger;

        public RequestTimingMiddleware(RequestDelegate next, ILogger<RequestTimingMiddleware> logger)
        {
            _next = next;
            _logger = logger;
        }

        public async Task InvokeAsync(HttpContext context)
        {
            var incomingRequestId = context.Request.Headers["X-Request-Id"].FirstOrDefault();
            if (!string.IsNullOrWhiteSpace(incomingRequestId))
                context.TraceIdentifier = incomingRequestId;

            var requestId = context.TraceIdentifier;
            var endpoint = $"{context.Request.Method} {context.Request.Path.Value ?? "/"}";

            context.Items[GlobalExceptionHandler.RequestStartTimestampItemKey] = Stopwatch.GetTimestamp();
            context.Response.OnStarting(() =>
            {
                if (!context.Response.Headers.ContainsKey("X-Request-Id"))
                    context.Response.Headers["X-Request-Id"] = requestId;
                return Task.CompletedTask;
            });

            using var _ = RequestTelemetryContext.Begin(requestId, endpoint);
            var sw = Stopwatch.StartNew();

            try
            {
                await _next(context);
            }
            finally
            {
                sw.Stop();
                var telemetry = RequestTelemetryContext.Current;
                var totalMs = sw.ElapsedMilliseconds;
                var sqlMs = telemetry?.SqlTotalMs ?? 0;
                var nonSqlMs = Math.Max(0, totalMs - sqlMs);
                var sqlCalls = telemetry?.SqlCallCount ?? 0;
                var sqlRetries = telemetry?.SqlRetryCount ?? 0;

                if (context.Request.Path.StartsWithSegments("/api", StringComparison.OrdinalIgnoreCase))
                {
                    if (totalMs >= 5000 || context.Response.StatusCode >= 500)
                    {
                        _logger.LogWarning(
                            "HTTP request timing: Endpoint={Endpoint}, StatusCode={StatusCode}, TotalMs={TotalMs}, SqlMs={SqlMs}, NonSqlMs={NonSqlMs}, SqlCalls={SqlCalls}, SqlRetries={SqlRetries}, RequestId={RequestId}",
                            endpoint, context.Response.StatusCode, totalMs, sqlMs, nonSqlMs, sqlCalls, sqlRetries, requestId);
                    }
                    else
                    {
                        _logger.LogInformation(
                            "HTTP request timing: Endpoint={Endpoint}, StatusCode={StatusCode}, TotalMs={TotalMs}, SqlMs={SqlMs}, NonSqlMs={NonSqlMs}, SqlCalls={SqlCalls}, SqlRetries={SqlRetries}, RequestId={RequestId}",
                            endpoint, context.Response.StatusCode, totalMs, sqlMs, nonSqlMs, sqlCalls, sqlRetries, requestId);
                    }
                }
            }
        }
    }
}
