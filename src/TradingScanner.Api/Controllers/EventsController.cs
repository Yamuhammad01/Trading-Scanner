using Microsoft.AspNetCore.Mvc;
using TradingScanner.Api.Dtos;
using TradingScanner.Api.Services;

namespace TradingScanner.Api.Controllers;

[ApiController]
[Route("api/v1/events")]
[Produces("application/json")]
public sealed class EventsController : ControllerBase
{
    private readonly ScannerRuntimeTracker _runtimeTracker;

    public EventsController(ScannerRuntimeTracker runtimeTracker)
    {
        _runtimeTracker = runtimeTracker;
    }

    [HttpGet]
    [ProducesResponseType(typeof(object), 200)]
    public IActionResult GetEvents(
        [FromQuery] int page = 1,
        [FromQuery] int pageSize = 50,
        [FromQuery] string? eventType = null,
        [FromQuery] string? category = null,
        [FromQuery] string? symbol = null,
        [FromQuery] string? severity = null,
        [FromQuery] DateTimeOffset? startDate = null,
        [FromQuery] DateTimeOffset? endDate = null)
    {
        if (page < 1) page = 1;
        if (pageSize < 1 || pageSize > 100) pageSize = 50;

        var allFiltered = _runtimeTracker.GetEvents(eventType, category, symbol, severity, startDate, endDate);
        var total = allFiltered.Count;
        var totalPages = total == 0 ? 0 : (int)Math.Ceiling((double)total / pageSize);
        var items = allFiltered.Skip((page - 1) * pageSize).Take(pageSize).ToList();

        return Ok(new
        {
            Items = items,
            Page = page,
            PageSize = pageSize,
            Total = total,
            TotalPages = totalPages
        });
    }
}
