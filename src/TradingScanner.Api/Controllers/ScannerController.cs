using Microsoft.AspNetCore.Mvc;
using TradingScanner.Api.Dtos;
using TradingScanner.Api.Services;

namespace TradingScanner.Api.Controllers;

[ApiController]
[Route("api/v1/scanner")]
[Produces("application/json")]
public sealed class ScannerController : ControllerBase
{
    private readonly MarketDataQueryService _queryService;

    public ScannerController(MarketDataQueryService queryService)
    {
        _queryService = queryService;
    }

    [HttpGet("status")]
    [ProducesResponseType(typeof(ScannerStatusDto), 200)]
    public async Task<IActionResult> GetStatus(CancellationToken cancellationToken)
    {
        var status = await _queryService.GetScannerStatusAsync(cancellationToken);
        return Ok(status);
    }

    [HttpGet("settings")]
    [ProducesResponseType(typeof(ScannerSettingsDto), 200)]
    public IActionResult GetSettings()
    {
        var settings = _queryService.GetScannerSettings();
        return Ok(settings);
    }
}
