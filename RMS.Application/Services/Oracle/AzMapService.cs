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
    public class AzMapService : IAzMapService
    {
        private static readonly TimeSpan LookupTtl = TimeSpan.FromHours(20);
        private static readonly TimeSpan DataTtl = TimeSpan.FromMinutes(30);

        private readonly IAzMapRepository _repo;
        private readonly IInMemoryCacheService? _cache;
        private readonly ILogger<AzMapService>? _logger;

        public AzMapService(
            IAzMapRepository repo,
            IInMemoryCacheService? cache = null,
            ILogger<AzMapService>? logger = null)
        {
            _repo = repo;
            _cache = cache;
            _logger = logger;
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
                return FetchFilteredAsync(transaction, pageReq, ct);

            var key = CacheKeyBuilder.Build(
                "oracle:data:azmap:filter",
                f,
                ("Page", pageReq?.Page),
                ("PageSize", pageReq?.PageSize));
            return _cache.GetOrCreateAsync(key, token => FetchFilteredAsync(transaction, pageReq, token), DataTtl, ct);
        }

        private async Task<PagedResult<AzMapTransaction>> FetchFilteredAsync(
            AzMapTransaction transaction, PageRequest? pageReq, CancellationToken ct)
        {
            var telemetry = RequestTelemetryContext.Current;
            var sw = Stopwatch.StartNew();
            var result = await _repo.FilterAsync(transaction, pageReq, ct);
            sw.Stop();

            _logger?.LogInformation(
                "AzMap FilterAsync tamamlandı: TotalCount={TotalCount}, RepoFetchMs={RepoFetchMs}, Endpoint={Endpoint}, RequestId={RequestId}",
                result.TotalCount, sw.ElapsedMilliseconds, telemetry?.Endpoint ?? "none", telemetry?.RequestId ?? "none");

            return result;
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
            var cols = await _repo.GetFilterOptionsColumnsAsync(ct);

            List<string> Pick(string col) =>
                cols.TryGetValue(col, out var list) ? list : new List<string>();

            var targetCityList = Pick("TARGET_CITY");
            if (targetCityList.Count == 0)
                targetCityList = (await GetDistinctCitiesAsync(ct)).ToList();

            var sourceBankList = Pick("SOURCE_BANK_NAME");
            if (sourceBankList.Count == 0)
                sourceBankList = (await GetDistinctBanksAsync(ct)).ToList();

            return new AzMapFilterOptionsDto
            {
                AcquiringDeviceTypes = Pick("ACQUIRING_DEVICE_TYPE"),
                TransGroups = Pick("TRANS_GROUP"),
                OperationTypes = Pick("OPERATION_TYPE"),
                TokenStatuses = Pick("TOKEN_STATUS"),
                Mccs = Pick("MCC"),
                IsAcquiringCategories = Pick("IS_ACQUIRING_CATEGORY"),
                TargetBankNames = Pick("TARGET_BANK_NAME"),
                SourceBankNames = sourceBankList,
                TargetCities = targetCityList,
                PaymentSystems = Pick("PAYMENT_SYSTEM"),
            };
        }
    }
}