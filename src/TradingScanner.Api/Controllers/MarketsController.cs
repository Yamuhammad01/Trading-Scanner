using Microsoft.AspNetCore.Mvc;
using TradingScanner.Api.Dtos;
using TradingScanner.Api.Services;

namespace TradingScanner.Api.Controllers;

[ApiController]
[Route("api/v1/markets")]
[Produces("application/json")]
public sealed class MarketsController : ControllerBase
{
    private readonly MarketDataQueryService _queryService;

    public MarketsController(MarketDataQueryService queryService)
    {
        _queryService = queryService;
    }

    [HttpGet]
    [ProducesResponseType(typeof(object), 200)]
    public async Task<IActionResult> GetMarkets(
        [FromQuery] int page = 1,
        [FromQuery] int pageSize = 50,
        [FromQuery] string? search = null,
        [FromQuery] string? direction = null,
        [FromQuery] string? condition = null,
        [FromQuery] string? status = null,
        [FromQuery] string? sortBy = null,
        [FromQuery] string? sortDirection = null,
        CancellationToken cancellationToken = default)
    {
        if (page < 1) page = 1;
        if (pageSize < 1 || pageSize > 100) pageSize = 50;

        var (items, total) = await _queryService.GetMarketsAsync(
            page, pageSize, search, direction, condition, status, sortBy, sortDirection, cancellationToken);
        var totalPages = total == 0 ? 0 : (int)Math.Ceiling((double)total / pageSize);

        return Ok(new
        {
            Items = items,
            Page = page,
            PageSize = pageSize,
            Total = total,
            TotalPages = totalPages
        });
    }

    [HttpGet("{symbol}")]
    [ProducesResponseType(typeof(MarketDetailDto), 200)]
    [ProducesResponseType(404)]
    public async Task<IActionResult> GetMarket(string symbol, CancellationToken cancellationToken = default)
    {
        var market = await _queryService.GetMarketDetailAsync(symbol, cancellationToken);
        if (market is null)
            return NotFound(new { error = $"Market '{symbol}' not found." });

        return Ok(market);
    }

    [HttpGet("{symbol}/candles")]
    [ProducesResponseType(typeof(IEnumerable<CandleDto>), 200)]
    public async Task<IActionResult> GetCandles(
        string symbol,
        [FromQuery] string timeframe = "4H",
        [FromQuery] DateTimeOffset? startTime = null,
        [FromQuery] DateTimeOffset? endTime = null,
        [FromQuery] int? limit = null,
        CancellationToken cancellationToken = default)
    {
        if (limit is null or < 1 or > 500) limit = 150;

        var candles = await _queryService.GetCandlesAsync(symbol, timeframe, startTime, endTime, limit, cancellationToken);
        return Ok(candles);
    }

    [HttpGet("{symbol}/boundaries")]
    [ProducesResponseType(typeof(IEnumerable<RegressionBoundaryPointDto>), 200)]
    public async Task<IActionResult> GetBoundaries(
        string symbol,
        [FromQuery] string timeframe = "4H",
        [FromQuery] DateTimeOffset? startTime = null,
        [FromQuery] DateTimeOffset? endTime = null,
        [FromQuery] int? limit = null,
        CancellationToken cancellationToken = default)
    {
        if (limit is null or < 1 or > 500) limit = 150;

        var boundaries = await _queryService.GetRegressionBoundariesAsync(
            symbol, timeframe, startTime, endTime, limit, cancellationToken);
        return Ok(boundaries);
    }

    [HttpGet("{symbol}/trends")]
    [ProducesResponseType(typeof(IEnumerable<TrendHistoryItemDto>), 200)]
    public async Task<IActionResult> GetTrendHistory(string symbol, CancellationToken cancellationToken = default)
    {
        var history = await _queryService.GetTrendHistoryAsync(symbol, cancellationToken);
        return Ok(history);
    }
}
