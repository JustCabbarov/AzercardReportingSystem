using RMS.Application.Caching;
using RMS.Contract.DTOs;
using RMS.Contract.Services.Oracle;
using RMS.Domain.Entities.Oracle;
using RMS.Domain.Repositories.Oracle;

namespace RMS.Application.Services.Oracle
{
    public class AzMapService : IAzMapService
    {
        private static readonly TimeSpan LookupTtl = TimeSpan.FromHours(20);
        private static readonly TimeSpan DataTtl = TimeSpan.FromMinutes(30);

        private readonly IAzMapRepository _repo;
        private readonly IInMemoryCacheService? _cache;

        public AzMapService(IAzMapRepository repo, IInMemoryCacheService? cache = null)
        {
            _repo = repo;
            _cache = cache;
        }

        public Task<PagedResult<AzMapTransaction>> FilterAsync(
            AzMapFilterRequest f, PageRequest? pageReq = null, CancellationToken ct = default)
        {
            var transaction = new AzMapTransaction
            {
                BankName = f.BankName,
                SourceCity = f.SourceCity,
                SourceCityClean = f.SourceCityClean,
                SourceCityCategory = f.SourceCityCategory,
                AcquiringDeviceType = f.AcquiringDeviceType,
                TransGroup = f.TransGroup,
                OperationType = f.OperationType,
                TokenStatus = f.TokenStatus,
                Mcc = f.Mcc,
                IsAcquiringCategory = f.IsAcquiringCategory,
                TargetBankName = f.TargetBankName,
                SourceBankName = f.SourceBankName,
                TargetCity = f.TargetCity,
                PaymentSystem = f.PaymentSystem,
                ReportMonth = f.ReportMonth ?? default,
                StartDate = f.StartDate,
                EndDate = f.EndDate
            };

            if (_cache is null)
                return _repo.FilterAsync(transaction, pageReq, ct);

            var key = CacheKeyBuilder.Build(
                "oracle:data:azmap:filter",
                f,
                ("Page", pageReq?.Page),
                ("PageSize", pageReq?.PageSize));
            return _cache.GetOrCreateAsync(key, token => _repo.FilterAsync(transaction, pageReq, token), DataTtl, ct);
        }

        public Task<IEnumerable<CityAmountDto>> GetHeatmapDataAsync(
            string? bankName, string? sourceCity, DateTime? month, CancellationToken ct = default)
        {
            if (_cache is null)
                return ComputeHeatmapDataAsync(bankName, sourceCity, month, ct);

            var key = CacheKeyBuilder.Build(
                "oracle:data:azmap:heatmap",
                null,
                ("BankName", bankName),
                ("SourceCity", sourceCity),
                ("Month", month));
            return _cache.GetOrCreateAsync(
                key,
                token => ComputeHeatmapDataAsync(bankName, sourceCity, month, token),
                DataTtl,
                ct);
        }

        private async Task<IEnumerable<CityAmountDto>> ComputeHeatmapDataAsync(
            string? bankName, string? sourceCity, DateTime? month, CancellationToken ct)
        {
            var data = await _repo.GetHeatmapDataAsync(bankName, sourceCity, month, ct);

            return data
                .Where(x => x.Latitude.HasValue && x.Longitude.HasValue)
                .GroupBy(x => x.SourceCityClean ?? x.SourceCity ?? "")
                .Select(g => new CityAmountDto
                {
                    City = g.Key,
                    TotalAmount = g.Sum(x => x.TotalAmount),
                    TotalCount = g.Sum(x => x.TotalCount),
                    Latitude = g.First().Latitude!.Value,
                    Longitude = g.First().Longitude!.Value
                })
                .ToList();
        }

        public Task<IEnumerable<string>> GetDistinctCitiesAsync(CancellationToken ct = default)
            => _cache is null
                ? _repo.GetDistinctCitiesAsync(ct)
                : _cache.GetOrCreateAsync("oracle:lookup:azmap:cities", token => _repo.GetDistinctCitiesAsync(token), LookupTtl, ct);

        public Task<IEnumerable<string>> GetDistinctRegionsAsync(CancellationToken ct = default)
            => _cache is null
                ? _repo.GetDistinctRegionsAsync(ct)
                : _cache.GetOrCreateAsync("oracle:lookup:azmap:regions", token => _repo.GetDistinctRegionsAsync(token), LookupTtl, ct);

        public Task<IEnumerable<string>> GetDistinctBanksAsync(CancellationToken ct = default)
            => _cache is null
                ? _repo.GetDistinctBanksAsync(ct)
                : _cache.GetOrCreateAsync("oracle:lookup:azmap:banks", token => _repo.GetDistinctBanksAsync(token), LookupTtl, ct);

        public Task<AzMapFilterOptionsDto> GetFilterOptionsAsync(CancellationToken ct = default)
            => _cache is null
                ? ComputeFilterOptionsAsync(ct)
                : _cache.GetOrCreateAsync("oracle:lookup:azmap:filter-options", ComputeFilterOptionsAsync, LookupTtl, ct);

        private async Task<AzMapFilterOptionsDto> ComputeFilterOptionsAsync(CancellationToken ct)
        {
            // Trigger single-pass GROUPING SETS cache warm via first call, then resolve all in parallel
            var acquiringDeviceTypesTask = _repo.GetDistinctColumnValuesAsync("ACQUIRING_DEVICE_TYPE", false, ct);
            var acquiringDeviceTypes = await acquiringDeviceTypesTask;

            var transGroupsTask = _repo.GetDistinctColumnValuesAsync("TRANS_GROUP", false, ct);
            var operationTypesTask = _repo.GetDistinctColumnValuesAsync("OPERATION_TYPE", false, ct);
            var tokenStatusesTask = _repo.GetDistinctColumnValuesAsync("TOKEN_STATUS", false, ct);
            var mccsTask = _repo.GetDistinctColumnValuesAsync("MCC", false, ct);
            var isAcqCatTask = _repo.GetDistinctColumnValuesAsync("IS_ACQUIRING_CATEGORY", false, ct);
            var targetBanksTask = _repo.GetDistinctColumnValuesAsync("TARGET_BANK_NAME", false, ct);
            var sourceBanksTask = _repo.GetDistinctColumnValuesAsync("SOURCE_BANK_NAME", false, ct);
            var targetCitiesTask = _repo.GetDistinctColumnValuesAsync("TARGET_CITY", true, ct);
            var paymentSystemsTask = _repo.GetDistinctColumnValuesAsync("PAYMENT_SYSTEM", false, ct);

            await Task.WhenAll(
                transGroupsTask, operationTypesTask, tokenStatusesTask, mccsTask,
                isAcqCatTask, targetBanksTask, sourceBanksTask, targetCitiesTask, paymentSystemsTask);

            var targetCityList = (await targetCitiesTask).ToList();
            if (targetCityList.Count == 0)
                targetCityList = (await GetDistinctCitiesAsync(ct)).ToList();

            var sourceBankList = (await sourceBanksTask).ToList();
            if (sourceBankList.Count == 0)
                sourceBankList = (await GetDistinctBanksAsync(ct)).ToList();

            return new AzMapFilterOptionsDto
            {
                AcquiringDeviceTypes = acquiringDeviceTypes.ToList(),
                TransGroups = (await transGroupsTask).ToList(),
                OperationTypes = (await operationTypesTask).ToList(),
                TokenStatuses = (await tokenStatusesTask).ToList(),
                Mccs = (await mccsTask).ToList(),
                IsAcquiringCategories = (await isAcqCatTask).ToList(),
                TargetBankNames = (await targetBanksTask).ToList(),
                SourceBankNames = sourceBankList,
                TargetCities = targetCityList,
                PaymentSystems = (await paymentSystemsTask).ToList(),
            };
        }
    }
}