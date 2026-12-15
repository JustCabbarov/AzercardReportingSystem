using RMS.Domain.Entities.Oracle.AcquiringTransaction;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading.Tasks;

namespace RMS.Contract.Services.Oracle
{

    public interface IAcquiringDeviceService
    {
        Task<AcquiringFilterOptionsResponse> GetFilterOptionsAsync(CancellationToken ct = default);
        Task<AcquiringDashboardResponse> GetDashboardAsync(AcquiringDeviceFilter f, CancellationToken ct = default);
        Task<AcqTrendResponse> GetTrendAsync(AcquiringTrendRequest r, CancellationToken ct = default);
    }

}
