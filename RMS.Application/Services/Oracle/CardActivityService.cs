using RMS.Application.Caching;
using RMS.Contract.Services.Oracle;

using RMS.Domain.Entities.Oracle;
using RMS.Domain.Repositories.Oracle;

namespace RMS.Application.Services.Oracle
{
    public class CardActivityService : ICardActivityService
    {
        private static readonly TimeSpan DataTtl = TimeSpan.FromMinutes(30);
        private readonly ICardActivityRepository _repo;
        private readonly IInMemoryCacheService? _cache;

        public CardActivityService(ICardActivityRepository repo, IInMemoryCacheService? cache = null)
        {
            _repo = repo;
            _cache = cache;
        }


        public Task<PagedResult<CardActivity>> GetByBankAsync(
            string bankName, PageRequest pageReq, CancellationToken ct = default)
            => _cache is null
                ? _repo.GetByBankAsync(bankName, pageReq, ct)
                : _cache.GetOrCreateAsync(
                    CacheKeyBuilder.Build("oracle:data:cardactivity:bank", pageReq, ("Bank", bankName)),
                    token => _repo.GetByBankAsync(bankName, pageReq, token),
                    DataTtl,
                    ct);

        public Task<PagedResult<CardActivity>> GetByMonthAsync(
            DateTime month, PageRequest pageReq, CancellationToken ct = default)
            => _cache is null
                ? _repo.GetByMonthAsync(month, pageReq, ct)
                : _cache.GetOrCreateAsync(
                    CacheKeyBuilder.Build("oracle:data:cardactivity:month", pageReq, ("Month", new DateTime(month.Year, month.Month, 1))),
                    token => _repo.GetByMonthAsync(month, pageReq, token),
                    DataTtl,
                    ct);

        public Task<PagedResult<CardActivity>> GetByProductTypeAsync(
            string productType, PageRequest pageReq, CancellationToken ct = default)
            => _cache is null
                ? _repo.GetByProductTypeAsync(productType, pageReq, ct)
                : _cache.GetOrCreateAsync(
                    CacheKeyBuilder.Build("oracle:data:cardactivity:product", pageReq, ("Product", productType)),
                    token => _repo.GetByProductTypeAsync(productType, pageReq, token),
                    DataTtl,
                    ct);

        public Task<PagedResult<CardActivity>> GetByActivitySegmentAsync(
            string bankName, string segment, PageRequest pageReq, CancellationToken ct = default)
            => _cache is null
                ? _repo.GetByActivitySegmentAsync(bankName, segment, pageReq, ct)
                : _cache.GetOrCreateAsync(
                    CacheKeyBuilder.Build("oracle:data:cardactivity:segment", pageReq, ("Bank", bankName), ("Segment", segment)),
                    token => _repo.GetByActivitySegmentAsync(bankName, segment, pageReq, token),
                    DataTtl,
                    ct);

        public Task<PagedResult<CardActivity>> FilterAsync(
            CardActivity f, PageRequest pageReq, CancellationToken ct = default)
            => _cache is null
                ? _repo.FilterAsync(f, pageReq, ct)
                : _cache.GetOrCreateAsync(
                    CacheKeyBuilder.Build("oracle:data:cardactivity:filter", f, ("Page", pageReq.Page), ("PageSize", pageReq.PageSize)),
                    token => _repo.FilterAsync(f, pageReq, token),
                    DataTtl,
                    ct);

        private Task<PagedResult<CardActivity>> GetBankMonthSharedAsync(
            string bankName, DateTime month, CancellationToken ct)
        {
            var filter = new CardActivity
            {
                BankName = bankName,
                ReportMonth = month
            };
            var pageReq = new PageRequest { Page = 1, PageSize = 10000 };
            return FilterAsync(filter, pageReq, ct);
        }

        /// <summary>
        /// Bank + ay üzrə ortalama contactless istifadə faizi.
        /// </summary>
        public async Task<decimal> GetAvgContactlessRateAsync(
            string bankName, DateTime month, CancellationToken ct = default)
        {
            var data = (await GetBankMonthSharedAsync(bankName, month, ct)).Items
                .Where(x => x.TotalTransCount > 0)
                .ToList();

            if (!data.Any()) return 0;

            var totalTrans = data.Sum(x => x.TotalTransCount);
            var totalContactless = data.Sum(x => x.ContactlessCount);

            return totalTrans > 0
                ? Math.Round((decimal)totalContactless / totalTrans * 100, 2)
                : 0;
        }

        /// <summary>
        /// Seqment payı — hər seqmentin ümumi kartlara nisbəti (%).
        /// </summary>
        public async Task<Dictionary<string, decimal>> GetSegmentDistributionAsync(
            string bankName, DateTime month, CancellationToken ct = default)
        {
            var data = (await GetBankMonthSharedAsync(bankName, month, ct)).Items.ToList();

            var totalCards = data.Sum(x => x.TotalCards);
            if (totalCards == 0) return new Dictionary<string, decimal>();

            return data
                .GroupBy(x => x.ActivitySegment)
                .ToDictionary(
                    g => g.Key,
                    g => Math.Round((decimal)g.Sum(x => x.TotalCards) / totalCards * 100, 2));
        }
    }
}