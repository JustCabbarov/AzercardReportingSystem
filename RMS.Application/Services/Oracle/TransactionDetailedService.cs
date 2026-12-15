using RMS.Application.Caching;
using RMS.Contract.Services.Oracle;
using RMS.Domain.Entities.Oracle.TransactionDeteiled;
using RMS.Domain.Repositories;

namespace RMS.Application.Services.Oracle;

public class TransactionDetailedService : ITransactionDetailedService
{
    private static readonly TimeSpan DataTtl = TimeSpan.FromMinutes(30);
    private readonly ITransactionDetailedRepository _repo;
    private readonly IInMemoryCacheService? _cache;

    public TransactionDetailedService(ITransactionDetailedRepository repo, IInMemoryCacheService? cache = null)
    {
        _repo = repo;
        _cache = cache;
    }

    public Task<TransactionSummaryResponse> GetSummaryAsync(TransactionFilterRequest filter, CancellationToken ct = default)
        => _cache is null
            ? _repo.GetSummaryAsync(filter, ct)
            : _cache.GetOrCreateAsync(
                CacheKeyBuilder.Build("oracle:data:txdetailed:summary", filter),
                token => _repo.GetSummaryAsync(filter, token),
                DataTtl,
                ct);

    public Task<List<BankDistributionDto>> GetTargetBanksAsync(TransactionFilterRequest filter, CancellationToken ct = default)
        => _cache is null
            ? _repo.GetTargetBanksAsync(filter, ct)
            : _cache.GetOrCreateAsync(
                CacheKeyBuilder.Build("oracle:data:txdetailed:banks", filter),
                token => _repo.GetTargetBanksAsync(filter, token),
                DataTtl,
                ct);

    public Task<List<DeviceDistributionDto>> GetAcquiringDevicesAsync(TransactionFilterRequest filter, CancellationToken ct = default)
        => _cache is null
            ? _repo.GetAcquiringDevicesAsync(filter, ct)
            : _cache.GetOrCreateAsync(
                CacheKeyBuilder.Build("oracle:data:txdetailed:devices", filter),
                token => _repo.GetAcquiringDevicesAsync(filter, token),
                DataTtl,
                ct);
}