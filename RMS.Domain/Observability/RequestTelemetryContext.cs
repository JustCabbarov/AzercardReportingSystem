using System.Threading;

namespace RMS.Domain.Observability
{
    public sealed class RequestTelemetryContext
    {
        private static readonly AsyncLocal<RequestTelemetryContext?> _current = new();

        private long _sqlTotalMs;
        private int _sqlCallCount;
        private int _sqlRetryCount;

        private RequestTelemetryContext(string requestId, string endpoint)
        {
            RequestId = requestId;
            Endpoint = endpoint;
        }

        public static RequestTelemetryContext? Current => _current.Value;

        public string RequestId { get; }
        public string Endpoint { get; }

        public long SqlTotalMs => Interlocked.Read(ref _sqlTotalMs);
        public int SqlCallCount => Volatile.Read(ref _sqlCallCount);
        public int SqlRetryCount => Volatile.Read(ref _sqlRetryCount);

        public static IDisposable Begin(string requestId, string endpoint)
        {
            var prior = _current.Value;
            _current.Value = new RequestTelemetryContext(requestId, endpoint);
            return new Scope(prior);
        }

        public void RecordSql(long elapsedMs, bool isRetry)
        {
            Interlocked.Add(ref _sqlTotalMs, elapsedMs);
            Interlocked.Increment(ref _sqlCallCount);
            if (isRetry)
                Interlocked.Increment(ref _sqlRetryCount);
        }

        private sealed class Scope : IDisposable
        {
            private readonly RequestTelemetryContext? _prior;

            public Scope(RequestTelemetryContext? prior)
            {
                _prior = prior;
            }

            public void Dispose()
            {
                _current.Value = _prior;
            }
        }
    }
}
