using Microsoft.Extensions.Logging;
using TradingScanner.Api.Dtos;
using TradingScanner.Domain.Entities;
using TradingScanner.Domain.MarketData;
using TradingScanner.Domain.MarketScanning.Abstractions;
using TradingScanner.Domain.MarketScanning.Configuration;
using TradingScanner.Domain.MarketScanning.Models;
using TradingScanner.Domain.TrendDetection.Abstractions;
using TradingScanner.Domain.TrendDetection.Configuration;
using TradingScanner.Domain.TrendDetection.RollingSlope;
using TradingScanner.Domain.TrendDetection.RollingSlope.Models;
using TradingScanner.Infrastructure.MarketScanning.Monitoring;

namespace TradingScanner.Api.Services;

public sealed class MarketDataQueryService
{
    private readonly IMarketUniverseManager _universeManager;
    private readonly IMarketMonitoringStateRepository _monitoringStateRepository;
    private readonly IMarketDataProvider _marketDataProvider;
    private readonly ITrendStateRepository _trendStateRepository;
    private readonly MarketCandleBuffer _candleBuffer;
    private readonly RollingSlopeOptions _rollingSlopeOptions;
    private readonly AtrCalculator _atrCalculator;
    private readonly ChannelBoundaryCalculator _channelCalculator;
    private readonly MarketUniverseOptions _universeOptions;
    private readonly MarketInitializationOptions _initOptions;
    private readonly MarketMonitoringOptions _monitoringOptions;
    private readonly TelegramNotificationOptions _telegramOptions;
    private readonly ScannerRuntimeTracker _runtimeTracker;
    private readonly IMarketDataStream? _dataStream;
    private readonly ILogger<MarketDataQueryService> _logger;

    public MarketDataQueryService(
        IMarketUniverseManager universeManager,
        IMarketMonitoringStateRepository monitoringStateRepository,
        IMarketDataProvider marketDataProvider,
        ITrendStateRepository trendStateRepository,
        MarketCandleBuffer candleBuffer,
        RollingSlopeOptions rollingSlopeOptions,
        AtrCalculator atrCalculator,
        ChannelBoundaryCalculator channelCalculator,
        MarketUniverseOptions universeOptions,
        MarketInitializationOptions initOptions,
        MarketMonitoringOptions monitoringOptions,
        TelegramNotificationOptions telegramOptions,
        ScannerRuntimeTracker runtimeTracker,
        ILogger<MarketDataQueryService> logger,
        IMarketDataStream? dataStream = null)
    {
        _universeManager = universeManager;
        _monitoringStateRepository = monitoringStateRepository;
        _marketDataProvider = marketDataProvider;
        _trendStateRepository = trendStateRepository;
        _candleBuffer = candleBuffer;
        _rollingSlopeOptions = rollingSlopeOptions;
        _atrCalculator = atrCalculator;
        _channelCalculator = channelCalculator;
        _universeOptions = universeOptions;
        _initOptions = initOptions;
        _monitoringOptions = monitoringOptions;
        _telegramOptions = telegramOptions;
        _runtimeTracker = runtimeTracker;
        _dataStream = dataStream;
        _logger = logger;
    }

    public async Task<MarketOverviewDto> GetDashboardOverviewAsync(CancellationToken cancellationToken = default)
    {
        var universe = _universeManager.CurrentUniverse;
        var allMarkets = universe.Markets;
        var monitoringStates = await _monitoringStateRepository.GetAllAsync(
            _marketDataProvider.ProviderName, cancellationToken);

        var initializedCount = monitoringStates.Count(s => s.IsInitialized);
        var monitoringCount = monitoringStates.Count(s => s.IsActive);
        var failedCount = monitoringStates.Count(s => !string.IsNullOrWhiteSpace(s.LastError));

        var bullishCount = monitoringStates.Count(s => s.TrendDirection == TrendDirection.Bullish);
        var bearishCount = monitoringStates.Count(s => s.TrendDirection == TrendDirection.Bearish);
        var neutralCount = monitoringStates.Count(s => s.TrendDirection == TrendDirection.Neutral);

        var developingCount = monitoringStates.Count(s => s.TrendCondition == TrendCondition.Developing);
        var establishedCount = monitoringStates.Count(s => s.TrendCondition == TrendCondition.Established);
        var acceleratingCount = monitoringStates.Count(s => s.TrendCondition == TrendCondition.Accelerating);
        var matureCount = monitoringStates.Count(s => s.TrendCondition == TrendCondition.Mature);
        var potentialReversalCount = monitoringStates.Count(s => s.TrendCondition == TrendCondition.PotentialReversal);
        var noValidTrendCount = monitoringStates.Count(s => s.TrendCondition == TrendCondition.NoValidTrend);

        var stateBySymbol = monitoringStates
            .ToDictionary(s => s.CanonicalSymbol, StringComparer.OrdinalIgnoreCase);

        var initializingCount = allMarkets.Count(m =>
            m.IsEligible &&
            (!stateBySymbol.TryGetValue(m.CanonicalSymbol, out var s) ||
             (!s.IsInitialized && string.IsNullOrWhiteSpace(s.LastError))));

        var lastUpdate = monitoringStates
            .Where(s => s.LastReceivedDataTime.HasValue)
            .MaxBy(s => s.LastReceivedDataTime!.Value)?
            .LastReceivedDataTime;

        return new MarketOverviewDto
        {
            TotalDiscoveredMarkets = allMarkets.Count,
            TotalInitializedMarkets = initializedCount,
            TotalActivelyMonitoredMarkets = monitoringCount,
            BullishMarketCount = bullishCount,
            BearishMarketCount = bearishCount,
            NeutralMarketCount = neutralCount,
            DevelopingTrendCount = developingCount,
            EstablishedTrendCount = establishedCount,
            AcceleratingTrendCount = acceleratingCount,
            MatureTrendCount = matureCount,
            PotentialReversalCount = potentialReversalCount,
            NoValidTrendCount = noValidTrendCount,
            InitializingMarketCount = initializingCount,
            FailedOrUnavailableMarketCount = failedCount,
            CurrentTimeframe = _initOptions.Timeframe,
            ActiveExchangeProvider = _marketDataProvider.ProviderName,
            ScannerStatus = "Running",
            LastSuccessfulMarketDataUpdate = lastUpdate,
            ScannerStartTime = _runtimeTracker.StartTime,
            ScannerUptime = _runtimeTracker.Uptime,
            GeneratedAt = DateTimeOffset.UtcNow
        };
    }

    public async Task<(IReadOnlyList<MarketListItemDto> Items, int Total)> GetMarketsAsync(
        int page, int pageSize, string? search, string? direction, string? condition, string? status,
        string? sortBy, string? sortDirection, CancellationToken cancellationToken = default)
    {
        var universe = _universeManager.CurrentUniverse;
        var monitoringStates = await _monitoringStateRepository.GetAllAsync(
            _marketDataProvider.ProviderName, cancellationToken);

        var stateBySymbol = monitoringStates
            .ToDictionary(s => s.CanonicalSymbol, StringComparer.OrdinalIgnoreCase);

        var timeframe = _initOptions.Timeframe.ToUpperInvariant();
        var trendStates = new Dictionary<string, TrendState?>(StringComparer.OrdinalIgnoreCase);

        foreach (var market in universe.Markets)
        {
            var ts = await _trendStateRepository.GetAsync(
                market.Provider,
                market.CanonicalSymbol,
                timeframe,
                _rollingSlopeOptions.ConfigurationId,
                cancellationToken);
            trendStates[market.CanonicalSymbol] = ts;
        }

        var query = universe.Markets.Select(m =>
        {
            stateBySymbol.TryGetValue(m.CanonicalSymbol, out var state);
            trendStates.TryGetValue(m.CanonicalSymbol, out var trendState);

            var initStatus = ResolveInitializationStatus(m, state);
            var monitoringStatus = ResolveMonitoringStatus(state);

            return new MarketListItemDto
            {
                Symbol = m.CanonicalSymbol,
                ExchangeSymbol = m.NativeSymbol,
                Provider = m.Provider,
                MarketType = "USDTPerpetual",
                Timeframe = timeframe,
                InitializationStatus = initStatus,
                MonitoringStatus = monitoringStatus,
                TrendDirection = state?.TrendDirection.ToString(),
                TrendCondition = state?.TrendCondition.ToString(),
                LastEvaluatedCandle = state?.LastProcessedCandleTime,
                LastMarketDataUpdate = state?.LastReceivedDataTime ?? m.LastTickerUpdate,
                CurrentPrice = m.LastPrice > 0 ? m.LastPrice : null,
                Rank = m.Rank,
                QuoteVolume24h = m.QuoteVolume24h > 0 ? m.QuoteVolume24h : null,
                UpperSlope = trendState?.LastUpperSlope,
                LowerSlope = trendState?.LastLowerSlope,
                Atr = trendState?.LastAtr,
                BoundaryStatus = ResolveBoundaryStatus(state, trendState),
                BoundaryRetestCount = trendState?.BoundaryRetestCount ?? state?.ConfirmedRetestCount ?? 0,
                LastError = state?.LastError
            };
        });

        if (!string.IsNullOrWhiteSpace(search))
        {
            var s = search.Trim();
            query = query.Where(m =>
                m.Symbol.Contains(s, StringComparison.OrdinalIgnoreCase) ||
                m.ExchangeSymbol.Contains(s, StringComparison.OrdinalIgnoreCase));
        }

        if (!string.IsNullOrWhiteSpace(direction))
        {
            query = query.Where(m =>
                m.TrendDirection?.Equals(direction, StringComparison.OrdinalIgnoreCase) == true);
        }

        if (!string.IsNullOrWhiteSpace(condition))
        {
            query = query.Where(m =>
                m.TrendCondition?.Equals(condition, StringComparison.OrdinalIgnoreCase) == true);
        }

        if (!string.IsNullOrWhiteSpace(status))
        {
            query = query.Where(m =>
                m.MonitoringStatus.Equals(status, StringComparison.OrdinalIgnoreCase) ||
                m.InitializationStatus.Equals(status, StringComparison.OrdinalIgnoreCase));
        }

        var filtered = query.ToList();
        var total = filtered.Count;

        var desc = string.Equals(sortDirection, "desc", StringComparison.OrdinalIgnoreCase);
        IEnumerable<MarketListItemDto> sorted = sortBy?.ToLowerInvariant() switch
        {
            "symbol" => desc
                ? filtered.OrderByDescending(m => m.Symbol, StringComparer.OrdinalIgnoreCase)
                : filtered.OrderBy(m => m.Symbol, StringComparer.OrdinalIgnoreCase),
            "price" => desc
                ? filtered.OrderByDescending(m => m.CurrentPrice ?? decimal.MinValue)
                : filtered.OrderBy(m => m.CurrentPrice ?? decimal.MaxValue),
            "rank" => desc
                ? filtered.OrderByDescending(m => m.Rank ?? int.MinValue)
                : filtered.OrderBy(m => m.Rank ?? int.MaxValue),
            "volume" => desc
                ? filtered.OrderByDescending(m => m.QuoteVolume24h ?? decimal.MinValue)
                : filtered.OrderBy(m => m.QuoteVolume24h ?? decimal.MaxValue),
            "direction" => desc
                ? filtered.OrderByDescending(m => m.TrendDirection ?? string.Empty, StringComparer.OrdinalIgnoreCase)
                : filtered.OrderBy(m => m.TrendDirection ?? string.Empty, StringComparer.OrdinalIgnoreCase),
            "condition" => desc
                ? filtered.OrderByDescending(m => m.TrendCondition ?? string.Empty, StringComparer.OrdinalIgnoreCase)
                : filtered.OrderBy(m => m.TrendCondition ?? string.Empty, StringComparer.OrdinalIgnoreCase),
            "upperslope" => desc
                ? filtered.OrderByDescending(m => m.UpperSlope ?? decimal.MinValue)
                : filtered.OrderBy(m => m.UpperSlope ?? decimal.MaxValue),
            "lowerslope" => desc
                ? filtered.OrderByDescending(m => m.LowerSlope ?? decimal.MinValue)
                : filtered.OrderBy(m => m.LowerSlope ?? decimal.MaxValue),
            "atr" => desc
                ? filtered.OrderByDescending(m => m.Atr ?? decimal.MinValue)
                : filtered.OrderBy(m => m.Atr ?? decimal.MaxValue),
            "lastevaluated" => desc
                ? filtered.OrderByDescending(m => m.LastEvaluatedCandle ?? DateTimeOffset.MinValue)
                : filtered.OrderBy(m => m.LastEvaluatedCandle ?? DateTimeOffset.MinValue),
            _ => filtered.OrderBy(m => m.Rank ?? int.MaxValue).ThenBy(m => m.Symbol, StringComparer.OrdinalIgnoreCase)
        };

        var items = sorted.Skip((page - 1) * pageSize).Take(pageSize).ToList();
        return (items, total);
    }

    public async Task<MarketDetailDto?> GetMarketDetailAsync(string symbol, CancellationToken cancellationToken = default)
    {
        var universe = _universeManager.CurrentUniverse;
        var entry = universe.Markets.FirstOrDefault(m =>
            string.Equals(m.CanonicalSymbol, symbol, StringComparison.OrdinalIgnoreCase));

        if (entry is null)
            return null;

        var monitoringStates = await _monitoringStateRepository.GetAllAsync(
            _marketDataProvider.ProviderName, cancellationToken);

        var state = monitoringStates.FirstOrDefault(s =>
            string.Equals(s.CanonicalSymbol, symbol, StringComparison.OrdinalIgnoreCase));

        var timeframe = state?.Timeframe ?? _initOptions.Timeframe.ToUpperInvariant();
        var trendState = await _trendStateRepository.GetAsync(
            entry.Provider,
            entry.CanonicalSymbol,
            timeframe,
            _rollingSlopeOptions.ConfigurationId,
            cancellationToken);

        var lastProcessed = state?.LastProcessedCandleTime ?? trendState?.LastProcessedCandleTime;
        var establishedAt = state?.TrendEstablishedAt ?? trendState?.EstablishedAt;
        TimeSpan? trendAge = establishedAt.HasValue && lastProcessed.HasValue && lastProcessed.Value >= establishedAt.Value
            ? lastProcessed.Value - establishedAt.Value
            : null;

        var direction = state?.TrendDirection ?? trendState?.Direction;
        var condition = state?.TrendCondition ?? trendState?.Condition;
        var breakoutAtLast = trendState?.LastSignificantBreakout is not null &&
                             lastProcessed.HasValue &&
                             trendState.LastSignificantBreakout.OccurredAt == lastProcessed.Value;

        var upperBroken =
            (direction == TrendDirection.Bullish && condition == TrendCondition.Accelerating) ||
            (breakoutAtLast && trendState!.LastSignificantBreakout!.InvalidatedDirection == TrendDirection.Bearish);

        var lowerBroken =
            (direction == TrendDirection.Bearish && condition == TrendCondition.Accelerating) ||
            (breakoutAtLast && trendState!.LastSignificantBreakout!.InvalidatedDirection == TrendDirection.Bullish);

        return new MarketDetailDto
        {
            Symbol = entry.CanonicalSymbol,
            ExchangeSymbol = entry.NativeSymbol,
            Provider = entry.Provider,
            MarketType = "USDTPerpetual",
            Timeframe = timeframe,
            InitializationStatus = ResolveInitializationStatus(entry, state),
            MonitoringStatus = ResolveMonitoringStatus(state),
            IsInitialized = state?.IsInitialized ?? false,
            IsActive = entry.IsActive,
            Rank = entry.Rank,
            QuoteVolume24h = entry.QuoteVolume24h > 0 ? entry.QuoteVolume24h : null,
            LastPrice = entry.LastPrice > 0 ? entry.LastPrice : null,
            ContractStatus = string.IsNullOrWhiteSpace(entry.ContractStatus) ? null : entry.ContractStatus,
            DiscoveredAt = entry.DiscoveredAt,
            LastTickerUpdate = entry.LastTickerUpdate,
            LastProcessedCandleTime = lastProcessed,
            LastEvaluationTime = state?.LastEvaluationTime,
            LastReceivedDataTime = state?.LastReceivedDataTime,
            TrendDirection = direction?.ToString(),
            TrendCondition = condition?.ToString(),
            TrendEstablishedAt = establishedAt,
            ConfirmedRetestCount = state?.ConfirmedRetestCount ?? trendState?.BoundaryRetestCount ?? 0,
            UpperSlope = trendState?.LastUpperSlope,
            LowerSlope = trendState?.LastLowerSlope,
            UpperNormalizedSlope = trendState?.LastUpperNormalizedSlope,
            LowerNormalizedSlope = trendState?.LastLowerNormalizedSlope,
            UpperBoundaryPrice = trendState?.LastUpperBoundaryPrice,
            LowerBoundaryPrice = trendState?.LastLowerBoundaryPrice,
            Atr = trendState?.LastAtr,
            TrendAge = trendAge,
            BoundaryRetestCount = trendState?.BoundaryRetestCount ?? state?.ConfirmedRetestCount ?? 0,
            UpperBoundaryBroken = upperBroken,
            LowerBoundaryBroken = lowerBroken,
            IsChannelValid = trendState?.IsChannelValid ?? false,
            IsInRetestInteraction = trendState?.IsInRetestInteraction ?? false,
            BoundaryStatus = ResolveBoundaryStatus(state, trendState),
            TouchToleranceAtr = _rollingSlopeOptions.TouchToleranceAtr,
            UpperBreakoutThresholdAtr = _rollingSlopeOptions.UpperBreakoutThresholdAtr,
            MinimumSlopeAtrPerCandle = _rollingSlopeOptions.MinimumSlopeAtrPerCandle,
            LookbackCandles = _rollingSlopeOptions.LookbackCandles,
            AtrPeriod = _rollingSlopeOptions.AtrPeriod,
            LastError = state?.LastError,
            ConsecutiveErrors = state?.ConsecutiveErrors ?? 0,
            LastEvaluatedCandle = lastProcessed
        };
    }

    public async Task<IReadOnlyList<CandleDto>> GetCandlesAsync(
        string symbol, string timeframe, DateTimeOffset? startTime, DateTimeOffset? endTime, int? limit,
        CancellationToken cancellationToken = default)
    {
        var candles = await LoadCandlesInternalAsync(symbol, timeframe, startTime, endTime, limit, cancellationToken);

        return candles.Select(c => new CandleDto
        {
            Symbol = c.Symbol,
            StartTime = c.StartTime,
            Open = c.Open,
            High = c.High,
            Low = c.Low,
            Close = c.Close,
            Volume = c.Volume,
            Turnover = c.Turnover
        }).ToList();
    }

    public async Task<IReadOnlyList<RegressionBoundaryPointDto>> GetRegressionBoundariesAsync(
        string symbol, string timeframe, DateTimeOffset? startTime, DateTimeOffset? endTime, int? limit,
        CancellationToken cancellationToken = default)
    {
        if (!_rollingSlopeOptions.MinimumSlopeAtrPerCandle.HasValue ||
            _rollingSlopeOptions.MinimumSlopeAtrPerCandle.Value <= 0m)
        {
            return [];
        }

        // Load enough candles to include the lookback window before the requested slice.
        var tf = Timeframe.Parse(timeframe ?? _initOptions.Timeframe);
        var tfUpper = tf.Name.ToUpperInvariant();
        var bufferCandles = _candleBuffer.GetSnapshot(_marketDataProvider.ProviderName, symbol, tfUpper);

        IReadOnlyList<Candle> ordered;
        if (bufferCandles.Count >= _rollingSlopeOptions.LookbackCandles + 1)
        {
            ordered = bufferCandles.OrderBy(c => c.StartTime).ToList();
        }
        else
        {
            var effectiveLimit = Math.Min(500, (limit ?? 150) + _rollingSlopeOptions.LookbackCandles + 10);
            var now = DateTimeOffset.UtcNow;
            var latestClosed = GetLatestClosedCandleStart(now, tf.Interval);
            var oldest = latestClosed - TimeSpan.FromTicks(tf.Interval.Ticks * effectiveLimit);

            var request = MarketDataRequest.ForHistoricalWindow(
                symbol,
                tf,
                oldest,
                endTime ?? latestClosed,
                effectiveLimit);

            var fetched = await _marketDataProvider.GetCandlesAsync(request, cancellationToken);
            ordered = fetched.OrderBy(c => c.StartTime).ToList();
        }

        if (ordered.Count <= _rollingSlopeOptions.LookbackCandles)
        {
            return [];
        }

        var minSlope = _rollingSlopeOptions.MinimumSlopeAtrPerCandle.Value;
        var points = new List<RegressionBoundaryPointDto>(ordered.Count - _rollingSlopeOptions.LookbackCandles);

        for (var i = _rollingSlopeOptions.LookbackCandles; i < ordered.Count; i++)
        {
            var candle = ordered[i];
            if (startTime.HasValue && candle.StartTime < startTime.Value)
                continue;
            if (endTime.HasValue && candle.StartTime > endTime.Value)
                continue;

            var atr = _atrCalculator.CalculateWilderAtr(ordered, i, _rollingSlopeOptions.AtrPeriod);
            if (!atr.HasValue || atr.Value <= 0m)
                continue;

            var channel = _channelCalculator.Calculate(
                ordered,
                i,
                _rollingSlopeOptions.LookbackCandles,
                atr.Value,
                minSlope);

            points.Add(new RegressionBoundaryPointDto
            {
                Time = candle.StartTime,
                UpperBoundaryPrice = channel.Upper.ProjectedPrice,
                LowerBoundaryPrice = channel.Lower.ProjectedPrice,
                Direction = channel.Direction.ToString(),
                IsChannelValid = channel.IsValid
            });
        }

        if (limit.HasValue && limit.Value > 0 && points.Count > limit.Value)
        {
            return points.Skip(points.Count - limit.Value).ToList();
        }

        return points;
    }

    public async Task<IReadOnlyList<TrendHistoryItemDto>> GetTrendHistoryAsync(
        string symbol, CancellationToken cancellationToken = default)
    {
        var monitoringStates = await _monitoringStateRepository.GetAllAsync(
            _marketDataProvider.ProviderName, cancellationToken);

        var state = monitoringStates.FirstOrDefault(s =>
            string.Equals(s.CanonicalSymbol, symbol, StringComparison.OrdinalIgnoreCase));

        if (state is null)
            return [];

        var trendState = await _trendStateRepository.GetAsync(
            _marketDataProvider.ProviderName,
            state.CanonicalSymbol,
            state.Timeframe,
            _rollingSlopeOptions.ConfigurationId,
            cancellationToken);

        var runtimeEvents = _runtimeTracker.GetEvents(category: "TrendDetection", symbol: state.CanonicalSymbol);
        if (runtimeEvents.Count > 0)
        {
            return runtimeEvents
                .Where(e => e.Details is not null)
                .Select(e =>
                {
                    var json = System.Text.Json.JsonSerializer.SerializeToElement(e.Details);
                    return new TrendHistoryItemDto
                    {
                        Symbol = state.CanonicalSymbol,
                        Timeframe = e.Timeframe ?? state.Timeframe,
                        PreviousDirection = json.TryGetProperty("PreviousDirection", out var pd) ? pd.GetString() ?? "Neutral" : "Neutral",
                        PreviousCondition = json.TryGetProperty("PreviousCondition", out var pc) ? pc.GetString() ?? "NoValidTrend" : "NoValidTrend",
                        NewDirection = json.TryGetProperty("NewDirection", out var nd) ? nd.GetString() ?? state.TrendDirection.ToString() : state.TrendDirection.ToString(),
                        NewCondition = json.TryGetProperty("NewCondition", out var nc) ? nc.GetString() ?? state.TrendCondition.ToString() : state.TrendCondition.ToString(),
                        Timestamp = e.Timestamp,
                        Reason = e.Description,
                        UpperBoundaryPrice = json.TryGetProperty("UpperBoundaryPrice", out var ub) && ub.ValueKind == System.Text.Json.JsonValueKind.Number ? ub.GetDecimal() : null,
                        LowerBoundaryPrice = json.TryGetProperty("LowerBoundaryPrice", out var lb) && lb.ValueKind == System.Text.Json.JsonValueKind.Number ? lb.GetDecimal() : null,
                        Atr = json.TryGetProperty("Atr", out var atr) && atr.ValueKind == System.Text.Json.JsonValueKind.Number ? atr.GetDecimal() : null
                    };
                })
                .ToList();
        }

        return
        [
            new TrendHistoryItemDto
            {
                Symbol = state.CanonicalSymbol,
                Timeframe = state.Timeframe,
                PreviousDirection = "Neutral",
                PreviousCondition = "NoValidTrend",
                NewDirection = state.TrendDirection.ToString(),
                NewCondition = state.TrendCondition.ToString(),
                Timestamp = state.LastEvaluationTime ?? state.LastProcessedCandleTime ?? DateTimeOffset.UtcNow,
                Reason = "Current evaluated trend state",
                UpperBoundaryPrice = trendState?.LastUpperBoundaryPrice,
                LowerBoundaryPrice = trendState?.LastLowerBoundaryPrice,
                Atr = trendState?.LastAtr
            }
        ];
    }

    public async Task<ScannerStatusDto> GetScannerStatusAsync(CancellationToken cancellationToken = default)
    {
        var monitoringStates = await _monitoringStateRepository.GetAllAsync(
            _marketDataProvider.ProviderName, cancellationToken);

        var lastUpdate = monitoringStates
            .Where(s => s.LastReceivedDataTime.HasValue)
            .MaxBy(s => s.LastReceivedDataTime!.Value)?
            .LastReceivedDataTime;

        var webSocketConnected = _dataStream?.IsConnected ?? false;

        return new ScannerStatusDto
        {
            OverallState = "Running",
            BackgroundWorkerState = "Running",
            ActiveProvider = _marketDataProvider.ProviderName,
            MonitoredMarketCount = monitoringStates.Count(s => s.IsActive),
            ActiveSubscriptions = monitoringStates.Count(s => s.IsActive),
            LastSuccessfulMarketDataUpdate = lastUpdate,
            WebSocketConnected = webSocketConnected,
            ReconnectionStatus = webSocketConnected
                ? "Connected"
                : (_monitoringOptions.WebSocketEnabled ? "Disconnected" : "Disabled"),
            LastError = monitoringStates
                .Where(s => !string.IsNullOrWhiteSpace(s.LastError))
                .Select(s => s.LastError)
                .FirstOrDefault(),
            ScannerStartTime = _runtimeTracker.StartTime,
            Uptime = _runtimeTracker.Uptime
        };
    }

    public ScannerSettingsDto GetScannerSettings() => new()
    {
        ActiveProvider = _marketDataProvider.ProviderName,
        Timeframe = _initOptions.Timeframe,
        MonitoredTimeframes = _monitoringOptions.Timeframes
            .Where(t => !string.IsNullOrWhiteSpace(t))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList(),
        ClosedCandlesOnly = _monitoringOptions.ClosedCandlesOnly,
        DiscoveryEnabled = _universeOptions.DiscoveryEnabled,
        DiscoveryRefreshIntervalMinutes = _universeOptions.RefreshIntervalMinutes,
        SelectionMode = _universeOptions.SelectionMode.ToString(),
        MaxActiveMarkets = _universeOptions.MaxActiveMarkets,
        Minimum24HourQuoteVolume = _universeOptions.Minimum24HourQuoteVolume,
        HistoricalLookbackCandles = _initOptions.HistoricalLookbackCandles,
        MaxRetainedCandlesPerMarket = _initOptions.MaxRetainedCandlesPerMarket,
        WebSocketEnabled = _monitoringOptions.WebSocketEnabled,
        RestReconciliationEnabled = _monitoringOptions.RestReconciliationEnabled,
        RestReconciliationIntervalMinutes = _monitoringOptions.RestReconciliationIntervalMinutes,
        DetectorLookbackCandles = _rollingSlopeOptions.LookbackCandles,
        AtrPeriod = _rollingSlopeOptions.AtrPeriod,
        MinimumSlopeAtrPerCandle = _rollingSlopeOptions.MinimumSlopeAtrPerCandle,
        TouchToleranceAtr = _rollingSlopeOptions.TouchToleranceAtr,
        UpperBreakoutThresholdAtr = _rollingSlopeOptions.UpperBreakoutThresholdAtr,
        MaturityEnabled = _rollingSlopeOptions.MaturityEnabled,
        MinimumDurationDays = _rollingSlopeOptions.MinimumDurationDays,
        MinimumConfirmedBoundaryRetests = _rollingSlopeOptions.MinimumConfirmedBoundaryRetests,
        TelegramEnabled = _telegramOptions.Enabled,
        NotifyTrendEstablished = _telegramOptions.NotifyTrendEstablished,
        NotifyTrendMature = _telegramOptions.NotifyTrendMature,
        NotifyAcceleration = _telegramOptions.NotifyAcceleration,
        NotifyInvalidation = _telegramOptions.NotifyInvalidation
    };

    private async Task<IReadOnlyList<Candle>> LoadCandlesInternalAsync(
        string symbol, string timeframe, DateTimeOffset? startTime, DateTimeOffset? endTime, int? limit,
        CancellationToken cancellationToken)
    {
        var tf = Timeframe.Parse(timeframe ?? _initOptions.Timeframe);
        var tfUpper = tf.Name.ToUpperInvariant();
        var buffered = _candleBuffer.GetSnapshot(_marketDataProvider.ProviderName, symbol, tfUpper);

        if (buffered.Count > 0 && !startTime.HasValue && !endTime.HasValue)
        {
            var ordered = buffered.OrderBy(c => c.StartTime).ToList();
            if (limit.HasValue && limit.Value > 0 && ordered.Count > limit.Value)
            {
                return ordered.Skip(ordered.Count - limit.Value).ToList();
            }

            return ordered;
        }

        var now = DateTimeOffset.UtcNow;
        var latestClosed = GetLatestClosedCandleStart(now, tf.Interval);
        var targetCount = limit ?? 150;
        var defaultStart = latestClosed - TimeSpan.FromTicks(tf.Interval.Ticks * targetCount);

        var request = MarketDataRequest.ForHistoricalWindow(
            symbol,
            tf,
            startTime ?? defaultStart,
            endTime ?? latestClosed,
            limit);

        return await _marketDataProvider.GetCandlesAsync(request, cancellationToken);
    }

    private static string ResolveInitializationStatus(MarketUniverseEntry entry, MarketMonitoringState? state)
    {
        if (state is not null)
        {
            if (state.IsInitialized)
                return "Initialized";
            if (!string.IsNullOrWhiteSpace(state.LastError))
                return "Failed";
        }

        if (!entry.IsEligible || !entry.IsActive)
            return "Unavailable";

        return "Discovered";
    }

    private static string ResolveMonitoringStatus(MarketMonitoringState? state)
    {
        if (state is null)
            return "NotMonitoring";
        if (!string.IsNullOrWhiteSpace(state.LastError) && state.ConsecutiveErrors > 0)
            return "Failed";
        return state.IsActive ? "Monitoring" : "NotMonitoring";
    }

    private static string? ResolveBoundaryStatus(MarketMonitoringState? state, TrendState? trendState)
    {
        if (state is null || !state.IsInitialized)
            return null;

        if (trendState?.LastSignificantBreakout is not null &&
            state.LastProcessedCandleTime.HasValue &&
            trendState.LastSignificantBreakout.OccurredAt == state.LastProcessedCandleTime.Value)
        {
            return "Opposite Breakout";
        }

        if (state.TrendCondition == TrendCondition.Accelerating)
            return "Boundary Break (Accelerating)";

        if (trendState?.IsInRetestInteraction == true)
            return "Retest Interaction";

        if (trendState?.IsChannelValid == true)
            return "Within Channel";

        return "No Active Channel";
    }

    private static DateTimeOffset GetLatestClosedCandleStart(DateTimeOffset now, TimeSpan interval)
    {
        var intervalMs = (long)interval.TotalMilliseconds;
        var alignedMs = (now.ToUnixTimeMilliseconds() / intervalMs) * intervalMs;
        return DateTimeOffset.FromUnixTimeMilliseconds(alignedMs) - interval;
    }
}
