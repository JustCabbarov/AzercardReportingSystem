using RMS.Application.Caching;
using RMS.Contract.Services.Oracle;

using RMS.Domain.Entities.Oracle;
using RMS.Domain.Repositories.Oracle;

namespace RMS.Application.Services.Oracle
{
    public class MarketBenchmarkService : IMarketBenchmarkService
    {
        private static readonly TimeSpan DataTtl = TimeSpan.FromMinutes(30);
        private readonly IMarketBenchmarkRepository _repo;
        private readonly IInMemoryCacheService? _cache;

        public MarketBenchmarkService(IMarketBenchmarkRepository repo, IInMemoryCacheService? cache = null)
        {
            _repo = repo;
            _cache = cache;
        }

        public Task<PagedResult<MarketBenchmark>> GetAllAsync(
            PageRequest pageReq, CancellationToken ct = default)
            => _cache is null
                ? _repo.GetAllAsync(pageReq, ct)
                : _cache.GetOrCreateAsync(
                    CacheKeyBuilder.Build("oracle:data:benchmark:all", pageReq),
                    token => _repo.GetAllAsync(pageReq, token),
                    DataTtl,
                    ct);

        public Task<PagedResult<MarketBenchmark>> GetByBankAsync(
            string bankName, PageRequest pageReq, CancellationToken ct = default)
            => _cache is null
                ? _repo.GetByBankAsync(bankName, pageReq, ct)
                : _cache.GetOrCreateAsync(
                    CacheKeyBuilder.Build("oracle:data:benchmark:bank", pageReq, ("Bank", bankName)),
                    token => _repo.GetByBankAsync(bankName, pageReq, token),
                    DataTtl,
                    ct);

        public Task<IEnumerable<MarketBenchmarkTrend>> GetTrendAsync(
            string bankName, CancellationToken ct = default)
            => _cache is null
                ? _repo.GetTrendAsync(bankName, ct)
                : _cache.GetOrCreateAsync(
                    CacheKeyBuilder.Build("oracle:data:benchmark:trend", null, ("Bank", bankName)),
                    async token => (IEnumerable<MarketBenchmarkTrend>)(await _repo.GetTrendAsync(bankName, token)).ToList(),
                    DataTtl,
                    ct);

        public Task<PagedResult<MarketBenchmark>> GetByMonthAsync(
            DateTime month, PageRequest pageReq, CancellationToken ct = default)
            => _cache is null
                ? _repo.GetByMonthAsync(month, pageReq, ct)
                : _cache.GetOrCreateAsync(
                    CacheKeyBuilder.Build("oracle:data:benchmark:month", pageReq, ("Month", new DateTime(month.Year, month.Month, 1))),
                    token => _repo.GetByMonthAsync(month, pageReq, token),
                    DataTtl,
                    ct);

        public Task<PagedResult<MarketBenchmark>> GetRankedAsync(
            DateTime month, PageRequest pageReq, string? regionNameClean = null, CancellationToken ct = default)
            => _cache is null
                ? _repo.GetRankedByMonthAsync(month, pageReq, regionNameClean, ct)
                : _cache.GetOrCreateAsync(
                    CacheKeyBuilder.Build("oracle:data:benchmark:ranked", pageReq, ("Month", new DateTime(month.Year, month.Month, 1)), ("Region", regionNameClean)),
                    token => _repo.GetRankedByMonthAsync(month, pageReq, regionNameClean, token),
                    DataTtl,
                    ct);

        public Task<PagedResult<MarketBenchmark>> FilterAsync(
            MarketBenchmark f, PageRequest? pageReq = null, CancellationToken ct = default)
            => _cache is null
                ? _repo.FilterAsync(f, pageReq, ct)
                : _cache.GetOrCreateAsync(
                    CacheKeyBuilder.Build("oracle:data:benchmark:filter", f, ("Page", pageReq?.Page), ("PageSize", pageReq?.PageSize)),
                    token => _repo.FilterAsync(f, pageReq, token),
                    DataTtl,
                    ct);
    }
}