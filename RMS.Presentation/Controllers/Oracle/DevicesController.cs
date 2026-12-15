using Microsoft.AspNetCore.Mvc;
using RMS.Contract.Services.Oracle;
using RMS.Domain.Entities.Oracle.DeviceModel;

namespace RMS.Presentation.Controllers.Oracle
{
    [ApiController]
    [Route("api/devices")]
    public class DevicesController : ControllerBase
    {
        private readonly IDevicesService _service;

        public DevicesController(IDevicesService service)
        {
            _service = service;
        }

        // GET api/devices/filters
        [HttpGet("filters")]
        public async Task<IActionResult> GetAllFilters(CancellationToken ct = default)
        {
            var result = await _service.GetAllFiltersAsync(ct);
            return Ok(result);
        }

        // GET api/devices/summary?dateFrom=2003-01-01&dateTo=2004-01-01&bankNames=ABC&bankNames=XYZ
        [HttpGet("summary")]
        public async Task<IActionResult> GetSummary(
            [FromQuery] DateTime? dateFrom,
            [FromQuery] DateTime? dateTo,
            [FromQuery] List<string>? bankNames,
            [FromQuery] List<string>? regionNames,
            [FromQuery] List<string>? mccNames,
            [FromQuery] List<string>? retailCategories,
            CancellationToken ct = default)
        {
            var result = await _service.GetSummaryAsync(
                dateFrom, dateTo, bankNames, regionNames, mccNames, retailCategories, ct);
            return Ok(result);
        }

        // GET api/devices/share?dateFrom=2003-01-01&dateTo=2004-01-01&dimension=bank_name&bankNames=ABB&bankNames=Kapital
        [HttpGet("share")]
        public async Task<IActionResult> GetShare(
      [FromQuery] DateTime? dateFrom,
      [FromQuery] DateTime? dateTo,
      [FromQuery] string? dimension,
      [FromQuery] List<string>? bankNames,
      [FromQuery] List<string>? regionNames,
      [FromQuery] List<string>? mccNames,
      [FromQuery] List<string>? retailCategories,
      CancellationToken ct = default)
        {
            
                var result = await _service.GetShareAsync(
                    dateFrom, dateTo, dimension,
                    bankNames, regionNames, mccNames, retailCategories, ct);
                return Ok(result);
            
           
        }

        // GET api/devices/mom-comparison?dateFrom=2003-01-01&dateTo=2004-01-01&bankNames=ABC&bankNames=XYZ
        [HttpGet("mom-comparison")]
        public async Task<IActionResult> GetMomComparison(
            [FromQuery] DateTime? dateFrom,
            [FromQuery] DateTime? dateTo,
            [FromQuery] List<string>? bankNames,
            [FromQuery] List<string>? regionNames,
            [FromQuery] List<string>? mccNames,
            [FromQuery] List<string>? retailCategories,
            CancellationToken ct = default)
        {
            var result = await _service.GetMomComparisonAsync(
                dateFrom, dateTo, bankNames, regionNames, mccNames, retailCategories, ct);
            return Ok(result);
        }

        // GET api/devices/trend?dateFrom=2003-01-01&dateTo=2004-01-01&dimension=bank_name&dimensionValues=ABB&dimensionValues=Kapital
        [HttpGet("trend")]
        public async Task<IActionResult> GetTrend(
            [FromQuery] DateTime? dateFrom,
            [FromQuery] DateTime? dateTo,
            [FromQuery] string? dimension,
            [FromQuery] List<string>? dimensionValues,
            [FromQuery] List<string>? bankNames,
            [FromQuery] List<string>? regionNames,
            [FromQuery] List<string>? mccNames,
            [FromQuery] List<string>? retailCategories,
            CancellationToken ct = default)
        {
            var result = await _service.GetTrendAsync(new DeviceTrendRequest
            {
                DateFrom = dateFrom,
                DateTo = dateTo,
                Dimension = dimension,
                DimensionValues = dimensionValues,
                BankNames = bankNames,
                RegionNames = regionNames,
                MccNames = mccNames,
                RetailCategories = retailCategories
            }, ct);
            return Ok(result);
        }

        // GET api/devices/xy-analysis?dateFrom=2003-01-01&dateTo=2004-01-01&xDimension=bank_name&yDimension=region_name
        [HttpGet("xy-analysis")]
        public async Task<IActionResult> GetXyAnalysis(
            [FromQuery] DateTime? dateFrom,
            [FromQuery] DateTime? dateTo,
            [FromQuery] string xDimension,
            [FromQuery] string yDimension,
            [FromQuery] List<string>? bankNames,
            [FromQuery] List<string>? regionNames,
            [FromQuery] List<string>? mccNames,
            [FromQuery] List<string>? retailCategories,
            CancellationToken ct = default)
        {
            var result = await _service.GetXyAnalysisAsync(
                dateFrom, dateTo, xDimension, yDimension,
                bankNames, regionNames, mccNames, retailCategories, ct);
            return Ok(result);
        }

        // GET api/devices/latest-month
        [HttpGet("latest-month")]
        public async Task<IActionResult> GetLatestMonth(CancellationToken ct = default)
        {
            var result = await _service.GetLatestReportMonthAsync(ct);
            return Ok(new { reportMonth = result });
        }

        // GET api/devices/total?dateFrom=2003-01-01&dateTo=2004-01-01&bankNames=ABC&bankNames=XYZ
        [HttpGet("total")]
        public async Task<IActionResult> GetTotal(
            [FromQuery] DateTime? dateFrom,
            [FromQuery] DateTime? dateTo,
            [FromQuery] List<string>? bankNames,
            [FromQuery] List<string>? regionNames,
            [FromQuery] List<string>? mccNames,
            [FromQuery] List<string>? retailCategories,
            CancellationToken ct = default)
        {
            var result = await _service.GetTotalDevicesAsync(
                dateFrom, dateTo, bankNames, regionNames, mccNames, retailCategories, ct);
            return Ok(result);
        }
    }
}