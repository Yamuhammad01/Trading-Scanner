namespace TradingScanner.Api.Dtos;

public sealed record ScannerSettingsDto
{
    public string ActiveProvider { get; init; } = string.Empty;
    public string Timeframe { get; init; } = string.Empty;
    public IReadOnlyList<string> MonitoredTimeframes { get; init; } = [];
    public bool ClosedCandlesOnly { get; init; }
    public bool DiscoveryEnabled { get; init; }
    public int DiscoveryRefreshIntervalMinutes { get; init; }
    public string SelectionMode { get; init; } = string.Empty;
    public int MaxActiveMarkets { get; init; }
    public decimal Minimum24HourQuoteVolume { get; init; }
    public int HistoricalLookbackCandles { get; init; }
    public int MaxRetainedCandlesPerMarket { get; init; }
    public bool WebSocketEnabled { get; init; }
    public bool RestReconciliationEnabled { get; init; }
    public int RestReconciliationIntervalMinutes { get; init; }
    public int DetectorLookbackCandles { get; init; }
    public int AtrPeriod { get; init; }
    public decimal? MinimumSlopeAtrPerCandle { get; init; }
    public decimal TouchToleranceAtr { get; init; }
    public decimal? UpperBreakoutThresholdAtr { get; init; }
    public bool MaturityEnabled { get; init; }
    public int MinimumDurationDays { get; init; }
    public int MinimumConfirmedBoundaryRetests { get; init; }
    public bool TelegramEnabled { get; init; }
    public bool NotifyTrendEstablished { get; init; }
    public bool NotifyTrendMature { get; init; }
    public bool NotifyAcceleration { get; init; }
    public bool NotifyInvalidation { get; init; }
}
