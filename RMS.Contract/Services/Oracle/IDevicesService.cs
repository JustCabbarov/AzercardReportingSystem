using RMS.Domain.Entities.Oracle.DeviceModel;

namespace RMS.Contract.Services.Oracle
{
    public interface IDevicesService
    {
        Task<IEnumerable<FilterValue>> GetFiltersAsync(string dimension, CancellationToken ct = default);
        Task<DeviceAllFilters> GetAllFiltersAsync(CancellationToken ct = default);

        Task<IEnumerable<SummaryItem>> GetSummaryAsync(
            DateTime? dateFrom, DateTime? dateTo,
            List<string>? bankNames, List<string>? regionNames,
            List<string>? mccNames, List<string>? retailCategories,
            CancellationToken ct = default);

         Task<IEnumerable<ShareItem>> GetShareAsync(
     DateTime? dateFrom, DateTime? dateTo,
     string? dimension,
     List<string>? bankNames,
     List<string>? regionNames,
     List<string>? mccNames,
     List<string>? retailCategories,
     CancellationToken ct = default);
        Task<IEnumerable<MomItem>> GetMomComparisonAsync(
            DateTime? dateFrom, DateTime? dateTo,
            List<string>? bankNames, List<string>? regionNames,
            List<string>? mccNames, List<string>? retailCategories,
            CancellationToken ct = default);

        Task<DeviceTrendResponse> GetTrendAsync(DeviceTrendRequest r, CancellationToken ct = default);

        Task<IEnumerable<XyItem>> GetXyAnalysisAsync(
            DateTime? dateFrom, DateTime? dateTo,
            string xDimension, string yDimension,
            List<string>? bankNames, List<string>? regionNames,
            List<string>? mccNames, List<string>? retailCategories,
            CancellationToken ct = default);

        Task<DateTime> GetLatestReportMonthAsync(CancellationToken ct = default);

        Task<object> GetTotalDevicesAsync(
            DateTime? dateFrom, DateTime? dateTo,
            List<string>? bankNames, List<string>? regionNames,
            List<string>? mccNames, List<string>? retailCategories,
            CancellationToken ct = default);
    }
}