using RMS.Application.Caching;
using RMS.Contract.Services.Oracle;
using RMS.Domain.Entities.Oracle;
using RMS.Domain.Repositories.Oracle;

namespace RMS.Application.Services.Oracle
{
    public class NewCardService : INewCardService
    {
        private static readonly TimeSpan DataTtl = TimeSpan.FromMinutes(30);
        private readonly INewCardRepository _repo;
        private readonly IInMemoryCacheService? _cache;

        public NewCardService(INewCardRepository repo, IInMemoryCacheService? cache = null)
        {
            _repo = repo;
            _cache = cache;
        }

        public Task<PagedResult<NewCardActivation>> GetAllAsync(
            PageRequest pageReq, CancellationToken ct = default)
            => _cache is null
                ? _repo.GetAllAsync(pageReq, ct)
                : _cache.GetOrCreateAsync(
                    CacheKeyBuilder.Build("oracle:data:newcard:all", pageReq),
                    token => _repo.GetAllAsync(pageReq, token),
                    DataTtl,
                    ct);

        public Task<PagedResult<NewCardActivation>> GetByBankAsync(
            string bankName, PageRequest pageReq, CancellationToken ct = default)
            => _cache is null
                ? _repo.GetByBankAsync(bankName, pageReq, ct)
                : _cache.GetOrCreateAsync(
                    CacheKeyBuilder.Build("oracle:data:newcard:bank", pageReq, ("Bank", bankName)),
                    token => _repo.GetByBankAsync(bankName, pageReq, token),
                    DataTtl,
                    ct);

        public Task<PagedResult<NewCardActivation>> GetByFirstMonthAsync(
            DateTime firstMonth, PageRequest pageReq, CancellationToken ct = default)
            => _cache is null
                ? _repo.GetByFirstMonthAsync(firstMonth, pageReq, ct)
                : _cache.GetOrCreateAsync(
                    CacheKeyBuilder.Build("oracle:data:newcard:firstmonth", pageReq, ("Month", new DateTime(firstMonth.Year, firstMonth.Month, 1))),
                    token => _repo.GetByFirstMonthAsync(firstMonth, pageReq, token),
                    DataTtl,
                    ct);

        public Task<PagedResult<NewCardActivation>> GetBySegmentAsync(
            string bankName, string segment, PageRequest pageReq, CancellationToken ct = default)
            => _cache is null
                ? _repo.GetBySegmentAsync(bankName, segment, pageReq, ct)
                : _cache.GetOrCreateAsync(
                    CacheKeyBuilder.Build("oracle:data:newcard:segment", pageReq, ("Bank", bankName), ("Segment", segment)),
                    token => _repo.GetBySegmentAsync(bankName, segment, pageReq, token),
                    DataTtl,
                    ct);

        public Task<PagedResult<NewCardActivation>> GetInactiveCardsAsync(
            string bankName, PageRequest pageReq, CancellationToken ct = default)
            => _cache is null
                ? _repo.GetInactiveCardsAsync(bankName, pageReq, ct)
                : _cache.GetOrCreateAsync(
                    CacheKeyBuilder.Build("oracle:data:newcard:inactive", pageReq, ("Bank", bankName)),
                    token => _repo.GetInactiveCardsAsync(bankName, pageReq, token),
                    DataTtl,
                    ct);

        public Task<PagedResult<NewCardActivation>> FilterAsync(
            NewCardActivation f, PageRequest pageReq, CancellationToken ct = default)
            => _cache is null
                ? _repo.FilterAsync(f, pageReq, ct)
                : _cache.GetOrCreateAsync(
                    CacheKeyBuilder.Build("oracle:data:newcard:filter", f, ("Page", pageReq.Page), ("PageSize", pageReq.PageSize)),
                    token => _repo.FilterAsync(f, pageReq, token),
                    DataTtl,
                    ct);

        public Task<IEnumerable<NewCardActivation>> GetTrendAsync(
            string bankName, CancellationToken ct = default)
            => _cache is null
                ? _repo.GetTrendAsync(bankName, ct)
                : _cache.GetOrCreateAsync(
                    CacheKeyBuilder.Build("oracle:data:newcard:trend", null, ("Bank", bankName)),
                    async token => (IEnumerable<NewCardActivation>)(await _repo.GetTrendAsync(bankName, token)).ToList(),
                    DataTtl,
                    ct);

        /// <summary>
        /// Bank üzrə bütün kartların ortalama 3 aylıq aktivasiya faizini qaytarır.
        /// Avg3MActiveRate entity-də bool əsaslı hesablanır, biz sadəcə ortalama alırıq.
        /// </summary>
        public async Task<decimal> GetAvgActivationRateAsync(
            string bankName, CancellationToken ct = default)
        {
            var data = (await GetTrendAsync(bankName, ct)).ToList();

            if (!data.Any()) return 0;

            // M1Cards > 0 olan sətirlər üzərində Avg3MActiveRate ortalaması
            var valid = data.Where(x => x.M1Cards > 0).ToList();

            if (!valid.Any()) return 0;

            return Math.Round(valid.Average(x => x.Avg3MActiveRate), 2);
        }

        /// <summary>
        /// ActivationSegment entity property-sindən istifadə edir —
        /// hər sətrin öz segmenti var, biz sadəcə qruplayıb M1Cards-ı toplayırıq.
        /// </summary>
        public async Task<Dictionary<string, decimal>> GetSegmentDistributionAsync(
            string bankName, CancellationToken ct = default)
        {
            var data = (await GetTrendAsync(bankName, ct)).ToList();

            var total = data.Sum(x => x.M1Cards);
            if (total == 0) return new Dictionary<string, decimal>();

            var segments = new[] { "EarlyActive", "DelayedActive", "SlowActive", "Inactive" };

            return segments.ToDictionary(
                seg => seg,
                seg => Math.Round(
                    (decimal)data
                        .Where(x => x.ActivationSegment == seg)
                        .Sum(x => x.M1Cards) / total * 100,
                    2));
        }
    }
}