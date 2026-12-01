using System.Collections.Concurrent;
using TradingScanner.Api.Dtos;

namespace TradingScanner.Api.Services;

public sealed class ScannerRuntimeTracker
{
    private const int MaxStoredEvents = 500;
    private readonly ConcurrentQueue<ScannerEventDto> _events = new();

    public DateTimeOffset StartTime { get; } = DateTimeOffset.UtcNow;

    public TimeSpan Uptime => DateTimeOffset.UtcNow - StartTime;

    public void RecordEvent(ScannerEventDto evt)
    {
        ArgumentNullException.ThrowIfNull(evt);
        _events.Enqueue(evt);

        while (_events.Count > MaxStoredEvents && _events.TryDequeue(out _))
        {
        }
    }

    public IReadOnlyList<ScannerEventDto> GetEvents(
        string? eventType = null,
        string? category = null,
        string? symbol = null,
        string? severity = null,
        DateTimeOffset? startDate = null,
        DateTimeOffset? endDate = null)
    {
        IEnumerable<ScannerEventDto> query = _events.ToArray().Reverse();

        if (!string.IsNullOrWhiteSpace(eventType))
        {
            query = query.Where(e => e.EventType.Equals(eventType, StringComparison.OrdinalIgnoreCase));
        }

        if (!string.IsNullOrWhiteSpace(category))
        {
            query = query.Where(e => e.Category.Equals(category, StringComparison.OrdinalIgnoreCase));
        }

        if (!string.IsNullOrWhiteSpace(symbol))
        {
            query = query.Where(e =>
                !string.IsNullOrWhiteSpace(e.Symbol) &&
                e.Symbol.Contains(symbol.Trim(), StringComparison.OrdinalIgnoreCase));
        }

        if (!string.IsNullOrWhiteSpace(severity))
        {
            query = query.Where(e => e.Severity.Equals(severity, StringComparison.OrdinalIgnoreCase));
        }

        if (startDate.HasValue)
        {
            query = query.Where(e => e.Timestamp >= startDate.Value);
        }

        if (endDate.HasValue)
        {
            query = query.Where(e => e.Timestamp <= endDate.Value);
        }

        return query.ToList();
    }
}
