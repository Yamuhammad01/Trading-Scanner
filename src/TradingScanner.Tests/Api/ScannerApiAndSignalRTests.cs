using System.Collections.Concurrent;
using System.Text.Json;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.Logging.Abstractions;
using TradingScanner.Api.Controllers;
using TradingScanner.Api.Dtos;
using TradingScanner.Api.Hubs;
using TradingScanner.Api.Services;
using TradingScanner.Domain.Entities;
using TradingScanner.Domain.MarketData;
using TradingScanner.Domain.MarketScanning.Abstractions;
using TradingScanner.Domain.MarketScanning.Configuration;
using TradingScanner.Domain.MarketScanning.Events;
using TradingScanner.Domain.MarketScanning.Models;
using TradingScanner.Domain.TrendDetection.Abstractions;
using TradingScanner.Domain.TrendDetection.Configuration;
using TradingScanner.Domain.TrendDetection.RollingSlope;
using TradingScanner.Domain.TrendDetection.RollingSlope.Models;
using TradingScanner.Infrastructure.MarketScanning.Monitoring;

namespace TradingScanner.Tests.Api;

public sealed class ScannerApiAndSignalRTests
{
    private static readonly JsonSerializerOptions CamelCaseJson = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

    [Fact]
    public async Task QueryService_OverviewAndMarkets_ReflectActualStateWithoutDoubleCounting()
    {
        var queryService = CreateQueryService(out _, out _, out _);

        var overview = await queryService.GetDashboardOverviewAsync();
        Assert.Equal(2, overview.TotalDiscoveredMarkets);
        Assert.Equal(2, overview.TotalInitializedMarkets);
        Assert.Equal(2, overview.TotalActivelyMonitoredMarkets);
        Assert.Equal(1, overview.BullishMarketCount);
        Assert.Equal(1, overview.BearishMarketCount);
        Assert.Equal(0, overview.NeutralMarketCount);
        Assert.Equal(1, overview.MatureTrendCount);
        Assert.Equal(1, overview.AcceleratingTrendCount);
        Assert.Equal("GateIo", overview.ActiveExchangeProvider);
        Assert.Equal("4H", overview.CurrentTimeframe);

        var (filtered, total) = await queryService.GetMarketsAsync(
            page: 1, pageSize: 25, search: "BTC", direction: "Bullish",
            condition: null, status: null, sortBy: "symbol", sortDirection: "asc");

        Assert.Equal(1, total);
        var btc = Assert.Single(filtered);
        Assert.Equal("BTCUSDT", btc.Symbol);
        Assert.Equal(15.25m, btc.UpperSlope);
        Assert.Equal(14.10m, btc.LowerSlope);
        Assert.Equal(420.5m, btc.Atr);
        Assert.Equal("Within Channel", btc.BoundaryStatus);
    }

    [Fact]
    public async Task QueryService_MarketDetailAndBoundaries_ExposeActualDetectorMetrics()
    {
        var queryService = CreateQueryService(out _, out _, out _);

        var detail = await queryService.GetMarketDetailAsync("BTCUSDT");
        Assert.NotNull(detail);
        Assert.Equal(15.25m, detail!.UpperSlope);
        Assert.Equal(14.10m, detail.LowerSlope);
        Assert.Equal(96500m, detail.UpperBoundaryPrice);
        Assert.Equal(94100m, detail.LowerBoundaryPrice);
        Assert.Equal(420.5m, detail.Atr);
        Assert.Equal(84, detail.LookbackCandles);
        Assert.Equal(0.3m, detail.TouchToleranceAtr);
        Assert.Equal(1.0m, detail.UpperBreakoutThresholdAtr);

        var boundaries = await queryService.GetRegressionBoundariesAsync("BTCUSDT", "4H", null, null, 150);
        Assert.NotEmpty(boundaries);
        Assert.All(boundaries, b => Assert.True(b.UpperBoundaryPrice > 0m && b.LowerBoundaryPrice > 0m));
    }

    [Fact]
    public void DtoCamelCaseSerialization_MatchesFrontendContracts()
    {
        var dto = new MarketDetailDto
        {
            Symbol = "ETHUSDT",
            ExchangeSymbol = "ETH_USDT",
            Provider = "GateIo",
            Timeframe = "4H",
            TrendDirection = "Bearish",
            TrendCondition = "Accelerating",
            UpperSlope = -4.2m,
            LowerSlope = -4.8m,
            Atr = 42.1m,
            TouchToleranceAtr = 0.3m,
            UpperBreakoutThresholdAtr = 1.0m
        };

        var json = JsonSerializer.Serialize(dto, CamelCaseJson);
        using var doc = JsonDocument.Parse(json);
        Assert.Equal("ETHUSDT", doc.RootElement.GetProperty("symbol").GetString());
        Assert.Equal("ETH_USDT", doc.RootElement.GetProperty("exchangeSymbol").GetString());
        Assert.Equal(-4.2m, doc.RootElement.GetProperty("upperSlope").GetDecimal());
        Assert.Equal(42.1m, doc.RootElement.GetProperty("atr").GetDecimal());
    }

    [Fact]
    public async Task Broadcaster_PublishesConcurrentTrendEvents_WithoutBlockingAndRecordsHistory()
    {
        var hubContext = new StubHubContext();
        var tracker = new ScannerRuntimeTracker();
        var broadcaster = new ScannerEventBroadcaster(
            hubContext,
            NullLogger<ScannerEventBroadcaster>.Instance,
            tracker);

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        await broadcaster.StartAsync(cts.Token);

        await Parallel.ForEachAsync(Enumerable.Range(0, 20), cts.Token, async (i, ct) =>
        {
            var symbol = $"SYM{i}USDT";
            var result = new TrendResult
            {
                Provider = "GateIo",
                Symbol = symbol,
                Timeframe = "4H",
                Direction = TrendDirection.Bullish,
                Condition = TrendCondition.Accelerating,
                UpperSlope = 1.5m,
                LowerSlope = 1.2m,
                UpperBoundaryPrice = 105m,
                LowerBoundaryPrice = 95m,
                Atr = 2.5m,
                EvaluatedAt = DateTimeOffset.UtcNow,
                LastProcessedCandleTime = DateTimeOffset.UtcNow.AddHours(-4)
            };

            var evt = new TrendUpdatedEvent(
                "GateIo",
                symbol,
                "4H",
                TrendDirection.Bullish,
                TrendCondition.Accelerating,
                TrendDirection.Bullish,
                TrendCondition.Developing,
                result,
                DateTimeOffset.UtcNow);

            await broadcaster.Writer.WriteAsync(evt, ct);
        });

        var deadline = DateTimeOffset.UtcNow.AddSeconds(3);
        while (tracker.GetEvents(category: "TrendDetection").Count < 20 && DateTimeOffset.UtcNow < deadline)
        {
            await Task.Delay(25, cts.Token);
        }

        await broadcaster.StopAsync(CancellationToken.None);

        var recorded = tracker.GetEvents(category: "TrendDetection");
        Assert.Equal(20, recorded.Count);
        Assert.True(hubContext.AllClientProxy.SentMessages.Count >= 20);

        var eventsController = new EventsController(tracker);
        var okResult = Assert.IsType<OkObjectResult>(eventsController.GetEvents(page: 1, pageSize: 10, category: "TrendDetection"));
        var serialized = JsonSerializer.SerializeToElement(okResult.Value, CamelCaseJson);
        Assert.Equal(20, serialized.GetProperty("total").GetInt32());
        Assert.Equal(10, serialized.GetProperty("items").GetArrayLength());
    }

    [Fact]
    public async Task ScannerController_ExposesStatusAndSafeSettingsWithoutSecrets()
    {
        var queryService = CreateQueryService(out _, out _, out _);
        var controller = new ScannerController(queryService);

        var statusResult = Assert.IsType<OkObjectResult>(await controller.GetStatus(CancellationToken.None));
        var status = Assert.IsType<ScannerStatusDto>(statusResult.Value);
        Assert.Equal("Running", status.OverallState);
        Assert.Equal(2, status.MonitoredMarketCount);

        var settingsResult = Assert.IsType<OkObjectResult>(controller.GetSettings());
        var settings = Assert.IsType<ScannerSettingsDto>(settingsResult.Value);
        Assert.Equal("GateIo", settings.ActiveProvider);
        Assert.Equal(84, settings.DetectorLookbackCandles);
        Assert.Equal(14, settings.AtrPeriod);
    }

    private static MarketDataQueryService CreateQueryService(
        out StubMonitoringStateRepository monitoringRepo,
        out StubTrendStateRepository trendRepo,
        out MarketCandleBuffer candleBuffer)
    {
        var now = new DateTimeOffset(2026, 12, 1, 12, 0, 0, TimeSpan.Zero);
        var universe = new MarketUniverse
        {
            Provider = "GateIo",
            UpdatedAt = now,
            TotalDiscoveredContracts = 2,
            TotalEligibleContracts = 2,
            Markets =
            [
                new MarketUniverseEntry
                {
                    Provider = "GateIo",
                    CanonicalSymbol = "BTCUSDT",
                    NativeSymbol = "BTC_USDT",
                    SettlementCurrency = "usdt",
                    ContractStatus = "in_use",
                    IsEligible = true,
                    IsActive = true,
                    Rank = 1,
                    QuoteVolume24h = 1_500_000_000m,
                    LastPrice = 95500m,
                    DiscoveredAt = now.AddDays(-5),
                    LastTickerUpdate = now
                },
                new MarketUniverseEntry
                {
                    Provider = "GateIo",
                    CanonicalSymbol = "ETHUSDT",
                    NativeSymbol = "ETH_USDT",
                    SettlementCurrency = "usdt",
                    ContractStatus = "in_use",
                    IsEligible = true,
                    IsActive = true,
                    Rank = 2,
                    QuoteVolume24h = 800_000_000m,
                    LastPrice = 3200m,
                    DiscoveredAt = now.AddDays(-5),
                    LastTickerUpdate = now
                }
            ]
        };

        monitoringRepo = new StubMonitoringStateRepository(
        [
            new MarketMonitoringState
            {
                Provider = "GateIo",
                CanonicalSymbol = "BTCUSDT",
                NativeSymbol = "BTC_USDT",
                Timeframe = "4H",
                IsInitialized = true,
                IsActive = true,
                LastProcessedCandleTime = now.AddHours(-4),
                LastEvaluationTime = now,
                LastReceivedDataTime = now,
                TrendDirection = TrendDirection.Bullish,
                TrendCondition = TrendCondition.Mature,
                TrendEstablishedAt = now.AddDays(-4),
                ConfirmedRetestCount = 2
            },
            new MarketMonitoringState
            {
                Provider = "GateIo",
                CanonicalSymbol = "ETHUSDT",
                NativeSymbol = "ETH_USDT",
                Timeframe = "4H",
                IsInitialized = true,
                IsActive = true,
                LastProcessedCandleTime = now.AddHours(-4),
                LastEvaluationTime = now,
                LastReceivedDataTime = now,
                TrendDirection = TrendDirection.Bearish,
                TrendCondition = TrendCondition.Accelerating,
                TrendEstablishedAt = now.AddDays(-2),
                ConfirmedRetestCount = 1
            }
        ]);

        var options = new RollingSlopeOptions
        {
            Name = "rolling_slope_trend_detector",
            Enabled = true,
            Timeframe = "4H",
            LookbackCandles = 84,
            AtrPeriod = 14,
            MinimumSlopeAtrPerCandle = 0.02m,
            TouchToleranceAtr = 0.3m,
            UpperBreakoutThresholdAtr = 1.0m,
            MaturityEnabled = true,
            MinimumDurationDays = 3,
            MinimumConfirmedBoundaryRetests = 1
        };

        trendRepo = new StubTrendStateRepository();
        trendRepo.Seed(new TrendState
        {
            Provider = "GateIo",
            Symbol = "BTCUSDT",
            Timeframe = "4H",
            ConfigurationId = options.ConfigurationId,
            Direction = TrendDirection.Bullish,
            Condition = TrendCondition.Mature,
            EstablishedAt = now.AddDays(-4),
            BoundaryRetestCount = 2,
            LastProcessedCandleTime = now.AddHours(-4),
            IsChannelValid = true,
            LastUpperSlope = 15.25m,
            LastLowerSlope = 14.10m,
            LastUpperBoundaryPrice = 96500m,
            LastLowerBoundaryPrice = 94100m,
            LastAtr = 420.5m
        });

        candleBuffer = new MarketCandleBuffer(250);
        var candles = Enumerable.Range(0, 120).Select(i =>
        {
            var t = now.AddHours(-4 * (120 - i));
            var basePrice = 90000m + i * 45m;
            return new Candle("BTCUSDT", t, basePrice, basePrice + 150m, basePrice - 120m, basePrice + 40m, 1000m, 90_000_000m);
        }).ToList();
        candleBuffer.Initialize("GateIo", "BTCUSDT", "4H", candles);

        return new MarketDataQueryService(
            new StubUniverseManager(universe),
            monitoringRepo,
            new StubMarketDataProvider(),
            trendRepo,
            candleBuffer,
            options,
            new AtrCalculator(),
            new ChannelBoundaryCalculator(new RegressionCalculator()),
            new MarketUniverseOptions(),
            new MarketInitializationOptions { Timeframe = "4H" },
            new MarketMonitoringOptions(),
            new TelegramNotificationOptions(),
            new ScannerRuntimeTracker(),
            NullLogger<MarketDataQueryService>.Instance);
    }

    private sealed class StubUniverseManager(MarketUniverse universe) : IMarketUniverseManager
    {
        public MarketUniverse CurrentUniverse => universe;
        public Task<MarketUniverse> LoadPersistedAsync(CancellationToken cancellationToken = default) => Task.FromResult(universe);
        public Task<MarketUniverseDiff> RefreshAsync(CancellationToken cancellationToken = default) => Task.FromResult(new MarketUniverseDiff());
        public string? ResolveNativeSymbol(string canonicalSymbol) =>
            universe.Markets.FirstOrDefault(m => m.CanonicalSymbol.Equals(canonicalSymbol, StringComparison.OrdinalIgnoreCase))?.NativeSymbol;
    }

    private sealed class StubMonitoringStateRepository(IReadOnlyList<MarketMonitoringState> states) : IMarketMonitoringStateRepository
    {
        public Task<MarketMonitoringState?> GetAsync(string provider, string canonicalSymbol, string timeframe, CancellationToken cancellationToken = default) =>
            Task.FromResult(states.FirstOrDefault(s => s.CanonicalSymbol.Equals(canonicalSymbol, StringComparison.OrdinalIgnoreCase)));

        public Task<IReadOnlyList<MarketMonitoringState>> GetAllAsync(string provider, CancellationToken cancellationToken = default) =>
            Task.FromResult(states);

        public Task SaveAsync(MarketMonitoringState state, CancellationToken cancellationToken = default) => Task.CompletedTask;
    }

    private sealed class StubTrendStateRepository : ITrendStateRepository
    {
        private readonly ConcurrentDictionary<string, TrendState> _store = new(StringComparer.OrdinalIgnoreCase);

        public void Seed(TrendState state) => _store[$"{state.Provider}|{state.Symbol}|{state.Timeframe}|{state.ConfigurationId}"] = state;

        public Task<TrendState?> GetAsync(string provider, string symbol, string timeframe, string configurationId, CancellationToken cancellationToken = default)
        {
            _store.TryGetValue($"{provider}|{symbol}|{timeframe}|{configurationId}", out var state);
            return Task.FromResult(state);
        }

        public Task SaveAsync(TrendState state, CancellationToken cancellationToken = default)
        {
            Seed(state);
            return Task.CompletedTask;
        }
    }

    private sealed class StubMarketDataProvider : IMarketDataProvider
    {
        public string ProviderName => "GateIo";
        public Task<IReadOnlyList<Candle>> GetCandlesAsync(MarketDataRequest request, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<Candle>>([]);
    }

    private sealed class StubHubContext : IHubContext<ScannerHub>
    {
        public RecordingClientProxy AllClientProxy { get; } = new();
        public IHubClients Clients => new StubHubClients(AllClientProxy);
        public IGroupManager Groups => throw new NotSupportedException();
    }

    private sealed class StubHubClients(RecordingClientProxy proxy) : IHubClients
    {
        public IClientProxy All => proxy;
        public IClientProxy AllExcept(IReadOnlyList<string> excludedConnectionIds) => proxy;
        public IClientProxy Client(string connectionId) => proxy;
        public IClientProxy Clients(IReadOnlyList<string> connectionIds) => proxy;
        public IClientProxy Group(string groupName) => proxy;
        public IClientProxy GroupExcept(string groupName, IReadOnlyList<string> excludedConnectionIds) => proxy;
        public IClientProxy Groups(IReadOnlyList<string> groupNames) => proxy;
        public IClientProxy User(string userId) => proxy;
        public IClientProxy Users(IReadOnlyList<string> userIds) => proxy;
    }

    private sealed class RecordingClientProxy : IClientProxy
    {
        public ConcurrentQueue<(string Method, object?[] Args)> SentMessages { get; } = new();

        public Task SendCoreAsync(string method, object?[] args, CancellationToken cancellationToken = default)
        {
            SentMessages.Enqueue((method, args));
            return Task.CompletedTask;
        }
    }
}
