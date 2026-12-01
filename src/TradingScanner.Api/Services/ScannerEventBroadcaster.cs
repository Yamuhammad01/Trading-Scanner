using System.Threading.Channels;
using Microsoft.AspNetCore.SignalR;
using TradingScanner.Api.Dtos;
using TradingScanner.Api.Hubs;
using TradingScanner.Domain.MarketScanning.Events;
using TradingScanner.Domain.TrendDetection.RollingSlope.Models;

namespace TradingScanner.Api.Services;

public sealed class ScannerEventBroadcaster : BackgroundService
{
    private readonly IHubContext<ScannerHub> _hubContext;
    private readonly ILogger<ScannerEventBroadcaster> _logger;
    private readonly ScannerRuntimeTracker _runtimeTracker;
    private readonly Channel<TrendUpdatedEvent> _eventChannel;

    public ScannerEventBroadcaster(
        IHubContext<ScannerHub> hubContext,
        ILogger<ScannerEventBroadcaster> logger,
        ScannerRuntimeTracker runtimeTracker)
    {
        _hubContext = hubContext;
        _logger = logger;
        _runtimeTracker = runtimeTracker;
        _eventChannel = Channel.CreateBounded<TrendUpdatedEvent>(
            new BoundedChannelOptions(1000) { FullMode = BoundedChannelFullMode.DropOldest });
    }

    public ChannelWriter<TrendUpdatedEvent> Writer => _eventChannel.Writer;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        _runtimeTracker.RecordEvent(new ScannerEventDto
        {
            Id = Guid.NewGuid().ToString("N")[..12],
            EventType = "ScannerStatusChanged",
            Category = "System",
            Timestamp = _runtimeTracker.StartTime,
            Severity = "Information",
            Description = "Trading Scanner API host and event broadcaster started."
        });

        await foreach (var evt in _eventChannel.Reader.ReadAllAsync(stoppingToken))
        {
            try
            {
                await BroadcastTrendUpdateAsync(evt, stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Failed to broadcast trend update for {Symbol}.", evt.CanonicalSymbol);
            }
        }
    }

    private async Task BroadcastTrendUpdateAsync(TrendUpdatedEvent evt, CancellationToken cancellationToken)
    {
        var eventType = ResolveTrendEventType(evt);
        var severity = evt.Condition == TrendCondition.PotentialReversal ? "Warning" : "Information";

        var dto = new ScannerEventDto
        {
            Id = Guid.NewGuid().ToString("N")[..12],
            EventType = eventType,
            Category = "TrendDetection",
            Symbol = evt.CanonicalSymbol,
            Provider = evt.Provider,
            Timeframe = evt.Timeframe,
            Timestamp = evt.Timestamp,
            Severity = severity,
            Description = BuildTrendDescription(evt, eventType),
            Details = new
            {
                PreviousDirection = evt.PreviousDirection.ToString(),
                PreviousCondition = evt.PreviousCondition.ToString(),
                NewDirection = evt.Direction.ToString(),
                NewCondition = evt.Condition.ToString(),
                UpperSlope = evt.TrendResult.UpperSlope,
                LowerSlope = evt.TrendResult.LowerSlope,
                UpperBoundaryPrice = evt.TrendResult.UpperBoundaryPrice,
                LowerBoundaryPrice = evt.TrendResult.LowerBoundaryPrice,
                Atr = evt.TrendResult.Atr,
                BoundaryRetestCount = evt.TrendResult.BoundaryRetestCount,
                TrendAge = evt.TrendResult.TrendAge?.TotalSeconds,
                DiagnosticReason = evt.TrendResult.DiagnosticReason
            }
        };

        _runtimeTracker.RecordEvent(dto);

        await _hubContext.Clients.All.SendAsync("TrendUpdated", dto, cancellationToken);
        if (!string.Equals(eventType, "TrendUpdated", StringComparison.Ordinal))
        {
            await _hubContext.Clients.All.SendAsync(eventType, dto, cancellationToken);
        }

        if (!string.IsNullOrWhiteSpace(evt.CanonicalSymbol))
        {
            await _hubContext.Clients.Group($"market:{evt.CanonicalSymbol}")
                .SendAsync("MarketTrendUpdated", dto, cancellationToken);
        }

        _logger.LogDebug("Broadcasted {EventType} event for {Symbol} {Direction}/{Condition}",
            eventType, evt.CanonicalSymbol, evt.Direction, evt.Condition);
    }

    private static string ResolveTrendEventType(TrendUpdatedEvent evt)
    {
        if (evt.PreviousDirection != TrendDirection.Neutral &&
            evt.Condition == TrendCondition.PotentialReversal)
        {
            return "TrendInvalidated";
        }

        if (evt.PreviousCondition != evt.Condition)
        {
            if (evt.Condition == TrendCondition.Accelerating)
                return "TrendAccelerated";
            if (evt.Condition == TrendCondition.Mature)
                return "TrendMatured";
            if (evt.Condition == TrendCondition.Established ||
                (evt.PreviousDirection == TrendDirection.Neutral && evt.Direction != TrendDirection.Neutral))
                return "TrendEstablished";
        }

        return "TrendUpdated";
    }

    private static string BuildTrendDescription(TrendUpdatedEvent evt, string eventType) =>
        eventType switch
        {
            "TrendInvalidated" => $"Trend invalidated for {evt.CanonicalSymbol}: {evt.PreviousDirection} -> {evt.Direction}/{evt.Condition}",
            "TrendAccelerated" => $"Trend accelerated for {evt.CanonicalSymbol}: {evt.Direction}/{evt.Condition}",
            "TrendMatured" => $"Trend matured for {evt.CanonicalSymbol}: {evt.Direction}/{evt.Condition}",
            "TrendEstablished" => $"Trend established for {evt.CanonicalSymbol}: {evt.Direction}/{evt.Condition}",
            _ => $"Trend updated for {evt.CanonicalSymbol}: {evt.Direction}/{evt.Condition}"
        };

    public async Task BroadcastScannerStatusChangedAsync(string status, CancellationToken cancellationToken = default)
    {
        var dto = new ScannerEventDto
        {
            Id = Guid.NewGuid().ToString("N")[..12],
            EventType = "ScannerStatusChanged",
            Category = "System",
            Timestamp = DateTimeOffset.UtcNow,
            Severity = "Information",
            Description = $"Scanner status changed: {status}"
        };

        _runtimeTracker.RecordEvent(dto);
        await _hubContext.Clients.All.SendAsync("ScannerStatusChanged", dto, cancellationToken);
    }

    public async Task BroadcastMarketDiscoveredAsync(
        string symbol, string nativeSymbol, int rank, decimal quoteVolume24h,
        CancellationToken cancellationToken = default)
    {
        var dto = new ScannerEventDto
        {
            Id = Guid.NewGuid().ToString("N")[..12],
            EventType = "MarketDiscovered",
            Category = "MarketDiscovery",
            Symbol = symbol,
            Timestamp = DateTimeOffset.UtcNow,
            Severity = "Information",
            Description = $"Market discovered: {symbol}",
            Details = new { NativeSymbol = nativeSymbol, Rank = rank, QuoteVolume24h = quoteVolume24h }
        };

        _runtimeTracker.RecordEvent(dto);
        await _hubContext.Clients.All.SendAsync("MarketDiscovered", dto, cancellationToken);
    }

    public async Task BroadcastMarketInitializedAsync(
        string symbol, string nativeSymbol, int loadedCandles,
        CancellationToken cancellationToken = default)
    {
        var dto = new ScannerEventDto
        {
            Id = Guid.NewGuid().ToString("N")[..12],
            EventType = "MarketInitialized",
            Category = "MarketInitialization",
            Symbol = symbol,
            Timestamp = DateTimeOffset.UtcNow,
            Severity = "Information",
            Description = $"Market initialized: {symbol} ({loadedCandles} candles)",
            Details = new { NativeSymbol = nativeSymbol, LoadedCandles = loadedCandles }
        };

        _runtimeTracker.RecordEvent(dto);
        await _hubContext.Clients.All.SendAsync("MarketInitialized", dto, cancellationToken);
    }
}
