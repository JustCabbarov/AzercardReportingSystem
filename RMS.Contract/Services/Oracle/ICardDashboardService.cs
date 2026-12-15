using RMS.Domain.Entities.Oracle.CardTransaction;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading.Tasks;

namespace RMS.Contract.Services.Oracle
{
    public interface ICardDashboardService
    {
        Task<KpiSummaryResponse> GetKpiAsync(DashboardFilterRequest filter, CancellationToken ct = default);
        Task<List<TrendPoint>> GetTrendWithForecastAsync(DashboardFilterRequest filter, CancellationToken ct = default);
        Task<BreakdownResponse> GetBreakdownAsync(DashboardFilterRequest filter, BreakdownType type, CancellationToken ct = default);
        Task<DashboardResponse> GetFullDashboardAsync(DashboardFilterRequest filter, CancellationToken ct = default);
        Task<FilterLookupResponse> GetFilterLookupsAsync(CancellationToken ct = default);
    }
}
