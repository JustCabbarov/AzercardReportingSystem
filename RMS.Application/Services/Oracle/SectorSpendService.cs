using RMS.Application.Caching;
using RMS.Contract.DTOs;
using RMS.Contract.Services.Oracle;
using RMS.Domain.Entities.Oracle;
using RMS.Domain.Repositories.Oracle;

namespace RMS.Application.Services.Oracle
{
    public class SectorSpendService : ISectorSpendService
    {
        private static readonly TimeSpan LookupTtl = TimeSpan.FromHours(20);
        private static readonly TimeSpan DataTtl = TimeSpan.FromMinutes(30);
        private readonly ISectorSpendRepository _repo;
        private readonly IInMemoryCacheService? _cache;

        public SectorSpendService(ISectorSpendRepository repo, IInMemoryCacheService? cache = null)
        {
            _repo = repo;
            _cache = cache;
        }

        public Task<PagedResult<SectorSpend>> GetAllAsync(
            PageRequest pageReq, CancellationToken ct = default)
            => _cache is null
                ? _repo.GetAllAsync(pageReq, ct)
                : _cache.GetOrCreateAsync(
                    CacheKeyBuilder.Build("oracle:data:sectorspend:all", pageReq),
                    token => _repo.GetAllAsync(pageReq, token),
                    DataTtl,
                    ct);
        // SectorSpendService-ə əlavə et
        public async Task<IEnumerable<BankDto>> GetDistinctBanksAsync(CancellationToken ct = default)
        {
            if (_cache is null)
            {
                var raw = await _repo.GetDistinctBanksAsync(ct);
                return raw.Select(x => new BankDto { Id = x.Hash, BankName = x.Name }).ToList();
            }

            return await _cache.GetOrCreateAsync("oracle:lookup:banks", async token =>
            {
                var data = await _repo.GetDistinctBanksAsync(token);
                return data.Select(x => new BankDto { Id = x.Hash, BankName = x.Name }).ToList();
            }, LookupTtl, ct);
        }

        public async Task<IEnumerable<MccGroupDto>> GetDistinctMccGroupsAsync(CancellationToken ct = default)
        {
            if (_cache is null)
            {
                var raw = await _repo.GetDistinctMccGroupsAsync(ct);
                return raw.Select(x => new MccGroupDto { Id = x.Hash, MccName = x.Name }).ToList();
            }

            return await _cache.GetOrCreateAsync("oracle:lookup:mcc-groups", async token =>
            {
                var data = await _repo.GetDistinctMccGroupsAsync(token);
                return data.Select(x => new MccGroupDto { Id = x.Hash, MccName = x.Name }).ToList();
            }, LookupTtl, ct);
        }
        public Task<PagedResult<SectorSpend>> GetByBankAsync(
            string bankName, PageRequest pageReq, CancellationToken ct = default)
            => _cache is null
                ? _repo.GetByBankAsync(bankName, pageReq, ct)
                : _cache.GetOrCreateAsync(
                    CacheKeyBuilder.Build("oracle:data:sectorspend:bank", pageReq, ("Bank", bankName)),
                    token => _repo.GetByBankAsync(bankName, pageReq, token),
                    DataTtl,
                    ct);

        public Task<PagedResult<SectorSpend>> GetByBankAndMonthAsync(
            string bankName, DateTime month, PageRequest pageReq, CancellationToken ct = default)
            => _cache is null
                ? _repo.GetByBankAndMonthAsync(bankName, month, pageReq, ct)
                : _cache.GetOrCreateAsync(
                    CacheKeyBuilder.Build("oracle:data:sectorspend:bank-month", pageReq, ("Bank", bankName), ("Month", new DateTime(month.Year, month.Month, 1))),
                    token => _repo.GetByBankAndMonthAsync(bankName, month, pageReq, token),
                    DataTtl,
                    ct);

        public Task<PagedResult<SectorSpend>> GetByMccGroupAsync(
            string mccGroup, PageRequest pageReq, CancellationToken ct = default)
            => _cache is null
                ? _repo.GetByMccGroupAsync(mccGroup, pageReq, ct)
                : _cache.GetOrCreateAsync(
                    CacheKeyBuilder.Build("oracle:data:sectorspend:mcc", pageReq, ("MccGroup", mccGroup)),
                    token => _repo.GetByMccGroupAsync(mccGroup, pageReq, token),
                    DataTtl,
                    ct);

        public Task<PagedResult<SectorSpend>> FilterAsync(
            SectorSpend f, PageRequest? pageReq = null, CancellationToken ct = default)
            => _cache is null
                ? _repo.FilterAsync(f, pageReq, ct)
                : _cache.GetOrCreateAsync(
                    CacheKeyBuilder.Build("oracle:data:sectorspend:filter", f, ("Page", pageReq?.Page), ("PageSize", pageReq?.PageSize)),
                    token => _repo.FilterAsync(f, pageReq, token),
                    DataTtl,
                    ct);

        public Task<IEnumerable<SectorSpendTrend>> GetTrendAsync(
            string bankName, string mccGroup, CancellationToken ct = default)
            => _cache is null
                ? _repo.GetTrendAsync(bankName, mccGroup, ct)
                : _cache.GetOrCreateAsync(
                    CacheKeyBuilder.Build("oracle:data:sectorspend:trend", null, ("Bank", bankName), ("MccGroup", mccGroup)),
                    async token => (IEnumerable<SectorSpendTrend>)(await _repo.GetTrendAsync(bankName, mccGroup, token)).ToList(),
                    DataTtl,
                    ct);

        private Task<PagedResult<SectorSpend>> GetBankMonthSharedAsync(
            string bankName, DateTime month, CancellationToken ct)
            => GetByBankAndMonthAsync(bankName, month, new PageRequest { Page = 1, PageSize = 1000 }, ct);

        /// <summary>
        /// Bank + ay üzrə ən yüksək xərcli top N MCC qrupunu qaytarır.
        /// </summary>
        public async Task<IEnumerable<SectorSpend>> GetTopMccGroupsAsync(
            string bankName, DateTime month, int topN = 10, CancellationToken ct = default)
        {
            var result = await GetBankMonthSharedAsync(bankName, month, ct);

            return result.Items
                .OrderByDescending(x => x.TotalAmount)
                .Take(topN);
        }

        /// <summary>
        /// Onlayn vs oflayn kanal paylanması — hər kanalın ümumi xərcdəki faizi.
        /// </summary>
        public async Task<Dictionary<string, decimal>> GetChannelDistributionAsync(
            string bankName, DateTime month, CancellationToken ct = default)
        {
            var result = await GetBankMonthSharedAsync(bankName, month, ct);

            var data = result.Items
                .Where(x => !string.IsNullOrWhiteSpace(x.SourceChannel))
                .ToList();

            var totalAmount = data.Sum(x => x.TotalAmount);
            if (totalAmount == 0) return [];

            return data
                .GroupBy(x => x.SourceChannel!)
                .ToDictionary(
                    g => g.Key,
                    g => Math.Round(g.Sum(x => x.TotalAmount) / totalAmount * 100, 2));
        }
    }
}