using RMS.Application.Caching;
using RMS.Contract.DTOs;
using RMS.Contract.Services.Oracle;
using RMS.Domain.Entities.Oracle;
using RMS.Domain.Repositories.Oracle;

namespace RMS.Application.Services.Oracle
{
    public class WorldMapService : IWorldMapService
    {
        private static readonly TimeSpan LookupTtl = TimeSpan.FromHours(20);
        private static readonly TimeSpan DataTtl = TimeSpan.FromMinutes(30);

        private readonly IWorldMapRepository _repo;
        private readonly IInMemoryCacheService? _cache;

        public WorldMapService(IWorldMapRepository repo, IInMemoryCacheService? cache = null)
        {
            _repo = repo;
            _cache = cache;
        }

        public Task<PagedResult<WorldMapTransaction>> FilterAsync(
            WorldMapTransaction f,
            PageRequest? pageReq = null,
            CancellationToken ct = default)
        {
            if (_cache is null)
                return _repo.FilterAsync(f, pageReq, ct);

            var key = CacheKeyBuilder.Build(
                "oracle:data:worldmap:filter",
                f,
                ("Page", pageReq?.Page),
                ("PageSize", pageReq?.PageSize));
            return _cache.GetOrCreateAsync(key, token => _repo.FilterAsync(f, pageReq, token), DataTtl, ct);
        }

        public Task<WorldMapFilterOptionsDto> GetFilterOptionsAsync(CancellationToken ct = default)
            => _cache is null
                ? ComputeFilterOptionsAsync(ct)
                : _cache.GetOrCreateAsync("oracle:lookup:worldmap:filter-options", ComputeFilterOptionsAsync, LookupTtl, ct);

        private async Task<WorldMapFilterOptionsDto> ComputeFilterOptionsAsync(CancellationToken ct)
        {
            // Trigger single-pass GROUPING SETS cache warm via first call, then resolve all in parallel
            var isIssuingCategories = (await _repo.GetDistinctColumnValuesAsync("IS_ISSUING_CATEGORY", ct)).ToList();

            var cardProductTypesTask = _repo.GetDistinctColumnValuesAsync("CARD_PRODUCT_TYPE_CATEGORY", ct);
            var paymentSystemsTask = _repo.GetDistinctColumnValuesAsync("PAYMENT_SYSTEM", ct);
            var cardCurrenciesTask = _repo.GetDistinctColumnValuesAsync("CARD_ACCOUNT_CURRENCY", ct);
            var sourceBanksTask = _repo.GetDistinctColumnValuesAsync("SOURCE_BANK_NAME", ct);
            var acquiringDevicesTask = _repo.GetDistinctColumnValuesAsync("ACQUIRING_DEVICE_TYPE", ct);
            var transGroupsTask = _repo.GetDistinctColumnValuesAsync("TRANS_GROUP", ct);
            var operationTypesTask = _repo.GetDistinctColumnValuesAsync("OPERATION_TYPE", ct);
            var tokenStatusesTask = _repo.GetDistinctColumnValuesAsync("TOKEN_STATUS", ct);

            await Task.WhenAll(
                cardProductTypesTask, paymentSystemsTask, cardCurrenciesTask, sourceBanksTask,
                acquiringDevicesTask, transGroupsTask, operationTypesTask, tokenStatusesTask);

            var sourceBankNames = (await sourceBanksTask).ToList();
            if (sourceBankNames.Count == 0)
                sourceBankNames = (await _repo.GetDistinctColumnValuesAsync("BANK_NAME", ct)).ToList();

            return new WorldMapFilterOptionsDto
            {
                IsIssuingCategories = isIssuingCategories,
                CardProductTypeCategories = (await cardProductTypesTask).ToList(),
                PaymentSystems = (await paymentSystemsTask).ToList(),
                CardAccountCurrencies = (await cardCurrenciesTask).ToList(),
                SourceBankNames = sourceBankNames,
                AcquiringDeviceTypes = (await acquiringDevicesTask).ToList(),
                TransGroups = (await transGroupsTask).ToList(),
                OperationTypes = (await operationTypesTask).ToList(),
                TokenStatuses = (await tokenStatusesTask).ToList(),
            };
        }

        public Task<IEnumerable<WorldMapTransaction>> GetByBankAsync(
            string bankName, CancellationToken ct = default)
            => _repo.GetByBankAsync(bankName, ct);

        public Task<IEnumerable<WorldMapTransaction>> GetByMonthAsync(
            DateTime month, CancellationToken ct = default)
            => _repo.GetByMonthAsync(month, ct);

        public Task<IEnumerable<WorldMapTransaction>> GetBySourceCountryAsync(
            string country, CancellationToken ct = default)
            => _repo.GetBySourceCountryAsync(country, ct);

        public Task<IEnumerable<WorldMapTransaction>> GetIssuingAsync(
            string bankName, CancellationToken ct = default)
            => _repo.GetIssuingAsync(bankName, ct);

        public Task<IEnumerable<WorldMapTransaction>> GetAcquiringAsync(
            string bankName, CancellationToken ct = default)
            => _repo.GetAcquiringAsync(bankName, ct);

        public Task<IEnumerable<CountryAmountDto>> GetAmountByCountryAsync(
            string? bankName,
            DateTime? month,
            CancellationToken ct = default)
        {
            if (_cache is null)
                return ComputeAmountByCountryAsync(bankName, month, ct);

            var key = CacheKeyBuilder.Build(
                "oracle:data:worldmap:heatmap",
                null,
                ("BankName", bankName),
                ("Month", month));
            return _cache.GetOrCreateAsync(
                key,
                token => ComputeAmountByCountryAsync(bankName, month, token),
                DataTtl,
                ct);
        }

        private async Task<IEnumerable<CountryAmountDto>> ComputeAmountByCountryAsync(
            string? bankName,
            DateTime? month,
            CancellationToken ct)
        {
            IEnumerable<WorldMapTransaction> data;
            bool hasBank = !string.IsNullOrWhiteSpace(bankName);

            if (hasBank && month is not null)
                data = await _repo.GetByBankAndMonthAsync(bankName!.Trim(), month.Value, ct);
            else if (hasBank)
                data = await _repo.GetByBankAsync(bankName!.Trim(), ct);
            else if (month is not null)
                data = await _repo.GetByMonthAsync(month.Value, ct);
            else
                data = await _repo.GetAllAsync(ct);

            return data
                .Select(x =>
                {
                    bool useSource = !string.IsNullOrWhiteSpace(x.SourceCountry)
                        && !string.Equals(x.SourceCountry, "Azerbaijan", StringComparison.OrdinalIgnoreCase)
                        && x.SourceLatitude.HasValue && x.SourceLongitude.HasValue;

                    if (useSource)
                    {
                        return new
                        {
                            Country = x.SourceCountry!,
                            x.TotalAmount,
                            Latitude = x.SourceLatitude,
                            Longitude = x.SourceLongitude
                        };
                    }

                    if (!string.IsNullOrWhiteSpace(x.TargetCountry)
                        && x.TargetLatitude.HasValue && x.TargetLongitude.HasValue)
                    {
                        return new
                        {
                            Country = x.TargetCountry!,
                            x.TotalAmount,
                            Latitude = x.TargetLatitude,
                            Longitude = x.TargetLongitude
                        };
                    }

                    return null;
                })
                .Where(x => x is not null)
                .GroupBy(x => x!.Country)
                .Select(g => new CountryAmountDto
                {
                    Country = g.Key,
                    TotalAmount = g.Sum(x => x!.TotalAmount),
                    Latitude = g.First()!.Latitude,
                    Longitude = g.First()!.Longitude
                })
                .ToList();
        }
    }
}