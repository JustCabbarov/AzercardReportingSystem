using System.Diagnostics;
using Microsoft.AspNetCore.Diagnostics;
using Oracle.ManagedDataAccess.Client;

namespace RMS.Presentation.ExceptionHandler
{
    public class GlobalExceptionHandler : IExceptionHandler
    {
        public const string RequestStartTimestampItemKey = "RequestStartTimestamp";

        private readonly ILogger<GlobalExceptionHandler> _logger;

        public GlobalExceptionHandler(ILogger<GlobalExceptionHandler> logger)
        {
            _logger = logger;
        }

        public async ValueTask<bool> TryHandleAsync(HttpContext httpContext, Exception exception, CancellationToken cancellationToken)
        {
            var endpoint = httpContext.Request.Path.Value ?? "/";
            var requestId = httpContext.TraceIdentifier;
            double? elapsedMs = httpContext.Items.TryGetValue(RequestStartTimestampItemKey, out var rawTs) && rawTs is long startTs
                ? Math.Round(Stopwatch.GetElapsedTime(startTs).TotalMilliseconds, 1)
                : null;

            if (exception is OperationCanceledException &&
                (httpContext.RequestAborted.IsCancellationRequested || cancellationToken.IsCancellationRequested))
            {
                _logger.LogInformation(
                    "Client or upstream canceled request: Endpoint={Endpoint}, ElapsedMs={ElapsedMs}, RequestId={RequestId}",
                    endpoint, elapsedMs, requestId);
                return true;
            }

            var oracleEx = FindOracleException(exception);
            if (oracleEx is not null)
            {
                _logger.LogError(
                    exception,
                    "Oracle request failed: OracleError=ORA-{OraNumber:D5}, Endpoint={Endpoint}, ElapsedMs={ElapsedMs}, RequestId={RequestId}, Message={Message}",
                    oracleEx.Number, endpoint, elapsedMs, requestId, oracleEx.Message);
            }
            else
            {
                _logger.LogError(
                    exception,
                    "Unhandled exception: Endpoint={Endpoint}, ElapsedMs={ElapsedMs}, RequestId={RequestId}, Message={Message}",
                    endpoint, elapsedMs, requestId, exception.Message);
            }

            if (httpContext.Response.HasStarted ||
                cancellationToken.IsCancellationRequested ||
                httpContext.RequestAborted.IsCancellationRequested)
            {
                return true;
            }

            httpContext.Response.StatusCode = StatusCodes.Status500InternalServerError;

            try
            {
                await httpContext.Response.WriteAsJsonAsync(new
                {
                    StatusCode = 500,
                    Message = exception.Message,
                    RequestId = requestId
                }, CancellationToken.None);
            }
            catch (OperationCanceledException)
            {
                // Client disconnected while writing error body; suppress secondary exception.
            }

            return true;
        }

        private static OracleException? FindOracleException(Exception? ex)
        {
            while (ex is not null)
            {
                if (ex is OracleException oex)
                    return oex;
                ex = ex.InnerException;
            }
            return null;
        }
    }
}
