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

    public Task<TransactionSummaryResponse> GetSummaryAsync(TransactionFilterRequest filter)
        => _cache is null
            ? _repo.GetSummaryAsync(filter)
            : _cache.GetOrCreateAsync(
                CacheKeyBuilder.Build("oracle:data:txdetailed:summary", filter),
                _ => _repo.GetSummaryAsync(filter),
                DataTtl);

    public Task<List<BankDistributionDto>> GetTargetBanksAsync(TransactionFilterRequest filter)
        => _cache is null
            ? _repo.GetTargetBanksAsync(filter)
            : _cache.GetOrCreateAsync(
                CacheKeyBuilder.Build("oracle:data:txdetailed:banks", filter),
                _ => _repo.GetTargetBanksAsync(filter),
                DataTtl);

    public Task<List<DeviceDistributionDto>> GetAcquiringDevicesAsync(TransactionFilterRequest filter)
        => _cache is null
            ? _repo.GetAcquiringDevicesAsync(filter)
            : _cache.GetOrCreateAsync(
                CacheKeyBuilder.Build("oracle:data:txdetailed:devices", filter),
                _ => _repo.GetAcquiringDevicesAsync(filter),
                DataTtl);
}