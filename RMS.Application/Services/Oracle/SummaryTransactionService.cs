using RMS.Application.Caching;
using RMS.Contract.Services.Oracle;
using RMS.Domain.Entities.Oracle.SummaryTransaction;
using RMS.Domain.Repositories.Oracle;

namespace RMS.Application.Services.Oracle
{
    public class SummaryTransactionService : ISummaryTransactionService
    {
        private static readonly TimeSpan DataTtl = TimeSpan.FromMinutes(30);
        private readonly ISummaryTransactionRepository _repo;
        private readonly IInMemoryCacheService? _cache;

        public SummaryTransactionService(ISummaryTransactionRepository repo, IInMemoryCacheService? cache = null)
        {
            _repo = repo;
            _cache = cache;
        }

        public Task<SummaryTransactionResponse> GetSummaryAsync(SummaryFilterRequest filter, CancellationToken ct = default)
            => _cache is null
                ? _repo.GetSummaryAsync(filter, ct)
                : _cache.GetOrCreateAsync(
                    CacheKeyBuilder.Build("oracle:data:summarytx:summary", filter),
                    token => _repo.GetSummaryAsync(filter, token),
                    DataTtl,
                    ct);
    }
}
