using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading.Tasks;

namespace RMS.Domain.Entities.Oracle.DeviceModel
{
    public class FilterValue
    {
        public string? DimValue { get; set; }
    }

    public class DeviceAllFilters
    {
        public List<string> BankNames { get; set; } = new();
        public List<string> RegionNames { get; set; } = new();
        public List<string> MccNames { get; set; } = new();
        public List<string> RetailCategories { get; set; } = new();
    }
}
