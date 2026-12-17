using RMS.Domain.Entities.Oracle.AcquiringTransaction;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading.Tasks;

namespace RMS.Domain.Repositories.Oracle
{
    public interface IAcquiringDeviceRepository
    {
        Task<AcquiringFilterOptionsResponse> GetFilterOptionsAsync(CancellationToken ct = default);
        Task<DateTime> GetLatestReportDateAsync(CancellationToken ct = default);
        Task<List<DeviceSummaryRow>> GetDeviceSummaryAsync(AcquiringDeviceFilter f, CancellationToken ct = default);
        Task<List<AcqPieItem>> GetPieChartAsync(AcquiringDeviceFilter f, CancellationToken ct = default);
        Task<List<TransGroupItem>> GetTransGroupChartAsync(AcquiringDeviceFilter f, CancellationToken ct = default);
        Task<List<PaymentSystemItem>> GetPaymentSystemChartAsync(AcquiringDeviceFilter f, CancellationToken ct = default);
        Task<AcqTrendResponse> GetTrendAsync(AcquiringTrendRequest r, CancellationToken ct = default);
        Task<(AcqTrendResponse Trend, AcqTrendResponse History)> GetTrendWithHistoryAsync(AcquiringTrendRequest r, DateTime historyStart, DateTime historyEnd, CancellationToken ct = default);
        Task<List<BankItem>> GetSourceBankChartAsync(AcquiringDeviceFilter f, CancellationToken ct = default);
        Task<List<BankItem>> GetTargetBankChartAsync(AcquiringDeviceFilter f, CancellationToken ct = default);
        Task<AcquiringDashboardResponse> GetDashboardAsync(AcquiringDeviceFilter f, CancellationToken ct = default);
        Task<List<AcquiringDashboardRawRow>> GetDeviceSummaryRawAsync(AcquiringDeviceFilter f, CancellationToken ct = default);
        Task<List<AcquiringDashboardRawRow>> GetDashboardRawRowsAsync(AcquiringDeviceFilter f, CancellationToken ct = default);
        Task<List<AcquiringMonthlyTrendRawRow>> GetMonthlyTrendRawAsync(
            AcquiringTrendRequest r,
            DateTime? effectiveFromDate,
            DateTime? effectiveToDate,
            CancellationToken ct = default);
    }
}
