using RMS.Domain.Entities.Oracle.CardPortfolio.RMS.Domain.Entities.Oracle;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading.Tasks;

namespace RMS.Domain.Repositories.Oracle
{
    public interface ICardPortfolioRepository
    {
        Task<FilterOptionsResponse> GetFilterOptionsAsync(CancellationToken ct = default);
        Task<DateTime> GetLatestReportMonthAsync(CancellationToken ct = default);
        Task<IEnumerable<TopSchemeCardDto>> GetTopCardsAsync(
      CardPortfolioFilter f,
      string? dimension,
      CancellationToken ct = default);
        Task<CrossTableResponse> GetCrossTableAsync(CrossTableRequest request, CancellationToken ct = default);
        Task<PayChartResponse> GetPayChartAsync(PayChartRequest request, CancellationToken ct = default);
        Task<TrendChartResponse> GetTrendAsync(TrendChartRequest request, CancellationToken ct = default);
        Task<XyChartResponse> GetXyChartAsync(XyChartRequest request, CancellationToken ct = default);
    }
}
