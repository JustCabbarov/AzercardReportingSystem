using Microsoft.Extensions.Logging;
using RMS.Application.Caching;
using RMS.Contract.DTOs;
using RMS.Contract.Services.Oracle;
using RMS.Domain.Entities.Oracle;
using RMS.Domain.Observability;
using RMS.Domain.Repositories.Oracle;
using System.Diagnostics;

namespace RMS.Application.Services.Oracle
{
    public class WorldMapService : IWorldMapService
    {
        private static readonly TimeSpan LookupTtl = TimeSpan.FromHours(20);
        private static readonly TimeSpan DataTtl = TimeSpan.FromMinutes(30);

        private readonly IWorldMapRepository _repo;
        private readonly IInMemoryCacheService? _cache;
        private readonly ILogger<WorldMapService>? _logger;

        public WorldMapService(
            IWorldMapRepository repo,
            IInMemoryCacheService? cache = null,
            ILogger<WorldMapService>? logger = null)
        {
            _repo = repo;
            _cache = cache;
            _logger = logger;
        }

        public Task<PagedResult<WorldMapTransaction>> FilterAsync(
            WorldMapTransaction f,
            PageRequest? pageReq = null,
            CancellationToken ct = default)
        {
            if (_cache is null)
                return FetchFilteredAsync(f, pageReq, ct);

            var key = CacheKeyBuilder.Build(
                "oracle:data:worldmap:filter",
                f,
                ("Page", pageReq?.Page),
                ("PageSize", pageReq?.PageSize));
            return _cache.GetOrCreateAsync(key, token => FetchFilteredAsync(f, pageReq, token), DataTtl, ct);
        }

        private async Task<PagedResult<WorldMapTransaction>> FetchFilteredAsync(
            WorldMapTransaction f, PageRequest? pageReq, CancellationToken ct)
        {
            var telemetry = RequestTelemetryContext.Current;
            var sw = Stopwatch.StartNew();
            var result = await _repo.FilterAsync(f, pageReq, ct);
            sw.Stop();

            _logger?.LogInformation(
                "WorldMap FilterAsync tamamlandı: TotalCount={TotalCount}, RepoFetchMs={RepoFetchMs}, Endpoint={Endpoint}, RequestId={RequestId}",
                result.TotalCount, sw.ElapsedMilliseconds, telemetry?.Endpoint ?? "none", telemetry?.RequestId ?? "none");

            return result;
        }

        public Task<WorldMapFilterOptionsDto> GetFilterOptionsAsync(CancellationToken ct = default)
            => _cache is null
                ? ComputeFilterOptionsAsync(ct)
                : _cache.GetOrCreateAsync("oracle:lookup:worldmap:filter-options", ComputeFilterOptionsAsync, LookupTtl, ct);

        private async Task<WorldMapFilterOptionsDto> ComputeFilterOptionsAsync(CancellationToken ct)
        {
            var telemetry = RequestTelemetryContext.Current;
            var sqlSw = Stopwatch.StartNew();
            var cols = await _repo.GetFilterOptionsColumnsAsync(ct);
            sqlSw.Stop();

            var mapSw = Stopwatch.StartNew();

            List<string> Pick(string col) =>
                cols.TryGetValue(col, out var list) ? list : new List<string>();

            var sourceBankNames = Pick("SOURCE_BANK_NAME");
            if (sourceBankNames.Count == 0)
                sourceBankNames = Pick("BANK_NAME");

            var dto = new WorldMapFilterOptionsDto
            {
                IsIssuingCategories = Pick("IS_ISSUING_CATEGORY"),
                CardProductTypeCategories = Pick("CARD_PRODUCT_TYPE_CATEGORY"),
                PaymentSystems = Pick("PAYMENT_SYSTEM"),
                CardAccountCurrencies = Pick("CARD_ACCOUNT_CURRENCY"),
                SourceBankNames = sourceBankNames,
                AcquiringDeviceTypes = Pick("ACQUIRING_DEVICE_TYPE"),
                TransGroups = Pick("TRANS_GROUP"),
                OperationTypes = Pick("OPERATION_TYPE"),
                TokenStatuses = Pick("TOKEN_STATUS"),
            };
            mapSw.Stop();

            _logger?.LogInformation(
                "WorldMap ComputeFilterOptions tamamlandı: SqlFetchMs={SqlMs}, MappingMs={MappingMs}, Endpoint={Endpoint}, RequestId={RequestId}",
                sqlSw.ElapsedMilliseconds, mapSw.ElapsedMilliseconds, telemetry?.Endpoint ?? "none", telemetry?.RequestId ?? "none");

            return dto;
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