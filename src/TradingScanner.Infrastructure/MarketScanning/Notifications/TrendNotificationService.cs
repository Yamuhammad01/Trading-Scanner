using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using TradingScanner.Domain.MarketScanning.Configuration;
using TradingScanner.Domain.MarketScanning.Events;
using TradingScanner.Domain.Notifications;
using TradingScanner.Domain.TrendDetection.RollingSlope.Models;

namespace TradingScanner.Infrastructure.MarketScanning.Notifications;

public sealed class TrendNotificationService
{
    private readonly TelegramNotificationService? _telegram;
    private readonly AlertDeduplicationService? _deduplication;
    private readonly TelegramNotificationOptions _options;
    private readonly ILogger<TrendNotificationService> _logger;

    public TrendNotificationService(
        TelegramNotificationOptions options,
        TelegramNotificationService? telegram = null,
        AlertDeduplicationService? deduplication = null,
        ILogger<TrendNotificationService>? logger = null)
    {
        _options = options ?? throw new ArgumentNullException(nameof(options));
        _telegram = telegram;
        _deduplication = deduplication;
        _logger = logger ?? NullLogger<TrendNotificationService>.Instance;
    }

    public async Task ProcessTrendUpdateAsync(
        TrendUpdatedEvent evt,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(evt);

        if (!_options.Enabled)
        {
            return;
        }

        if (_telegram is null || _deduplication is null)
        {
            _logger.LogWarning(
                "Telegram notifications are enabled in configuration, but BotToken/ChatId credentials are not configured. Skipping notification for {Symbol}.",
                evt.CanonicalSymbol);
            return;
        }

        var eventType = ClassifyEvent(evt);
        if (eventType is null || !ShouldNotify(eventType))
        {
            return;
        }

        var timestampKey = eventType == "Invalidated"
            ? evt.TrendResult.LastProcessedCandleTime.ToUniversalTime().ToString("O")
            : (evt.TrendResult.EstablishedAt ?? evt.TrendResult.LastProcessedCandleTime)
                .ToUniversalTime().ToString("O");

        var eventKey = $"{evt.Provider}|{evt.CanonicalSymbol}|{evt.Timeframe}|{eventType}|{evt.Direction}|{timestampKey}";

        var alreadySent = await _deduplication.HasBeenSentAsync(eventKey, cancellationToken);
        if (alreadySent)
        {
            _logger.LogDebug(
                "Duplicate notification skipped: {Symbol} {Direction} {EventType}",
                evt.CanonicalSymbol, evt.Direction, eventType);
            return;
        }

        try
        {
            var message = BuildNotificationMessage(evt, eventType);
            await _telegram.SendMessageAsync(message, cancellationToken);
            await _deduplication.MarkAsSentAsync(eventKey, cancellationToken);

            _logger.LogInformation(
                "Telegram trend notification sent: {Symbol} {Timeframe} {Direction}/{Condition} ({EventType})",
                evt.CanonicalSymbol, evt.Timeframe, evt.Direction, evt.Condition, eventType);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogError(
                ex,
                "Failed to send Telegram notification for {Symbol} {EventType}. Monitoring continues.",
                evt.CanonicalSymbol, eventType);
        }
    }

    private static string? ClassifyEvent(TrendUpdatedEvent evt)
    {
        // Invalidation: was directional, now Neutral/PotentialReversal.
        if (evt.PreviousDirection != TrendDirection.Neutral &&
            evt.Direction == TrendDirection.Neutral &&
            evt.Condition == TrendCondition.PotentialReversal)
        {
            return "Invalidated";
        }

        // Ignore Neutral/NoValidTrend states.
        if (evt.Direction is not (TrendDirection.Bullish or TrendDirection.Bearish))
        {
            return null;
        }

        // Acceleration transition.
        if (evt.Condition == TrendCondition.Accelerating &&
            evt.PreviousCondition != TrendCondition.Accelerating)
        {
            return "Acceleration";
        }

        // Maturity transition.
        if (evt.Condition == TrendCondition.Mature &&
            evt.PreviousCondition != TrendCondition.Mature)
        {
            return "Mature";
        }

        // Notify for any Bullish or Bearish symbol (Developing, Established, or initial detection),
        // deduplicated per direction + establishment timestamp.
        return "TrendEstablished";
    }

    private bool ShouldNotify(string eventType) => eventType switch
    {
        "TrendEstablished" => _options.NotifyTrendEstablished,
        "Mature" => _options.NotifyTrendMature,
        "Acceleration" => _options.NotifyAcceleration,
        "Invalidated" => _options.NotifyInvalidation,
        _ => false
    };

    private static string BuildNotificationMessage(TrendUpdatedEvent evt, string eventType)
    {
        var trend = evt.TrendResult;
        var emoji = evt.Direction switch
        {
            TrendDirection.Bullish => "🟢",
            TrendDirection.Bearish => "🔴",
            _ => "⚪"
        };

        var upperSlope = trend.UpperNormalizedSlope.HasValue
            ? $"{trend.UpperNormalizedSlope.Value:N4} ATR/candle"
            : "—";
        var lowerSlope = trend.LowerNormalizedSlope.HasValue
            ? $"{trend.LowerNormalizedSlope.Value:N4} ATR/candle"
            : "—";
        var upperBoundary = trend.UpperBoundaryPrice.HasValue
            ? $"{trend.UpperBoundaryPrice.Value:N4}"
            : "—";
        var lowerBoundary = trend.LowerBoundaryPrice.HasValue
            ? $"{trend.LowerBoundaryPrice.Value:N4}"
            : "—";
        var atr = trend.Atr.HasValue
            ? $"{trend.Atr.Value:N4}"
            : "—";
        var established = trend.EstablishedAt.HasValue
            ? $"{trend.EstablishedAt.Value:yyyy-MM-dd HH:mm} UTC"
            : "—";

        return $"""
        {emoji} {evt.Provider.ToUpperInvariant()} TREND UPDATE

        Event: {eventType.ToUpperInvariant()}
        Symbol: {evt.CanonicalSymbol}
        Timeframe: {evt.Timeframe}
        Direction: {evt.Direction}
        Condition: {evt.Condition}

        Upper Norm Slope: {upperSlope}
        Lower Norm Slope: {lowerSlope}
        Upper Boundary: {upperBoundary}
        Lower Boundary: {lowerBoundary}
        ATR(14): {atr}
        Retests: {trend.BoundaryRetestCount}
        Trend Established: {established}
        Last Closed Candle: {trend.LastProcessedCandleTime:yyyy-MM-dd HH:mm} UTC

        This is a trend-monitoring update, not a trade-entry signal.
        """;
    }
}
