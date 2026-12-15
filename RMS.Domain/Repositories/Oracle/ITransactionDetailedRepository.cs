using RMS.Domain.Entities.Oracle.TransactionDeteiled;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading.Tasks;

namespace RMS.Domain.Repositories
{
    public interface ITransactionDetailedRepository
    {
        Task<TransactionSummaryResponse> GetSummaryAsync(TransactionFilterRequest filter, CancellationToken ct = default);
        Task<List<BankDistributionDto>> GetTargetBanksAsync(TransactionFilterRequest filter, CancellationToken ct = default);
        Task<List<DeviceDistributionDto>> GetAcquiringDevicesAsync(TransactionFilterRequest filter, CancellationToken ct = default);
    }
}
