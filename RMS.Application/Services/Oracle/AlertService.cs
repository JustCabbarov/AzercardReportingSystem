using RMS.Application.Caching;
using RMS.Contract.Services.Oracle;
using RMS.Domain.Entities.Oracle;
using RMS.Domain.Repositories.Oracle;

namespace RMS.Application.Services.Oracle
{
    public class AlertService : IAlertService
    {
        private static readonly TimeSpan DataTtl = TimeSpan.FromMinutes(30);
        private readonly IAlertRepository _repo;
        private readonly IInMemoryCacheService? _cache;

        public AlertService(IAlertRepository repo, IInMemoryCacheService? cache = null)
        {
            _repo = repo;
            _cache = cache;
        }

        public Task<IEnumerable<AlertSignal>> GetAllAsync(CancellationToken ct = default)
            => _cache is null
                ? _repo.GetAllAsync(ct)
                : _cache.GetOrCreateAsync(
                    "oracle:data:alerts:all",
                    async token => (IEnumerable<AlertSignal>)(await _repo.GetAllAsync(token)).ToList(),
                    DataTtl,
                    ct);

        public Task<IEnumerable<AlertSignal>> GetByBankAsync(
            string bankName, CancellationToken ct = default)
            => _cache is null
                ? _repo.GetByBankAsync(bankName, ct)
                : _cache.GetOrCreateAsync(
                    CacheKeyBuilder.Build("oracle:data:alerts:bank", null, ("Bank", bankName)),
                    async token => (IEnumerable<AlertSignal>)(await _repo.GetByBankAsync(bankName, token)).ToList(),
                    DataTtl,
                    ct);

        public Task<IEnumerable<AlertSignal>> GetActiveAlertsAsync(
            string? bankName = null, CancellationToken ct = default)
            => _cache is null
                ? _repo.GetAlertsOnlyAsync(bankName, ct)
                : _cache.GetOrCreateAsync(
                    CacheKeyBuilder.Build("oracle:data:alerts:active", null, ("Bank", bankName)),
                    async token => (IEnumerable<AlertSignal>)(await _repo.GetAlertsOnlyAsync(bankName, token)).ToList(),
                    DataTtl,
                    ct);

        public Task<IEnumerable<AlertSignal>> GetByMonthAsync(
            DateTime month, CancellationToken ct = default)
            => _cache is null
                ? _repo.GetByMonthAsync(month, ct)
                : _cache.GetOrCreateAsync(
                    CacheKeyBuilder.Build("oracle:data:alerts:month", null, ("Month", new DateTime(month.Year, month.Month, 1))),
                    async token => (IEnumerable<AlertSignal>)(await _repo.GetByMonthAsync(month, token)).ToList(),
                    DataTtl,
                    ct);

        public Task<IEnumerable<AlertSignal>> GetBySeverityAsync(
            string severity, CancellationToken ct = default)
            => _cache is null
                ? _repo.GetBySeverityAsync(severity, ct)
                : _cache.GetOrCreateAsync(
                    CacheKeyBuilder.Build("oracle:data:alerts:severity", null, ("Severity", severity)),
                    async token => (IEnumerable<AlertSignal>)(await _repo.GetBySeverityAsync(severity, token)).ToList(),
                    DataTtl,
                    ct);

        /// <summary>
        /// SignalType == "Spike" — yəni əvvəlki aya nisbətən artım olan siqnallar.
        /// </summary>
        public async Task<IEnumerable<AlertSignal>> GetSpikesAsync(
            string? bankName = null, CancellationToken ct = default)
        {
            var alerts = await GetActiveAlertsAsync(bankName, ct);
            return alerts.Where(a => a.SignalType == "Spike");
        }

        /// <summary>
        /// SignalType == "Drop" — yəni əvvəlki aya nisbətən azalma olan siqnallar.
        /// </summary>
        public async Task<IEnumerable<AlertSignal>> GetDropsAsync(
            string? bankName = null, CancellationToken ct = default)
        {
            var alerts = await GetActiveAlertsAsync(bankName, ct);
            return alerts.Where(a => a.SignalType == "Drop");
        }
    }

}
