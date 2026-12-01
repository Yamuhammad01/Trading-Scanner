using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json.Serialization;
using TradingScanner.Domain.MarketStructure.Models;
using TradingScanner.Domain.SwingDetection.Models;
using RollingSlopeTrendDirection = TradingScanner.Domain.TrendDetection.RollingSlope.Models.TrendDirection;
using RollingSlopeTrendResult = TradingScanner.Domain.TrendDetection.RollingSlope.Models.TrendResult;

namespace TradingScanner.Domain.Notifications;

public sealed class TelegramNotificationService
{
    private static readonly ConcurrentDictionary<string, SendGate> BotGates = new(StringComparer.Ordinal);

    private readonly HttpClient _httpClient;
    private readonly TelegramOptions _options;
    private readonly Func<TimeSpan, CancellationToken, Task> _delayAsync;
    private readonly SendGate _gate;

    public TelegramNotificationService(
        HttpClient httpClient,
        TelegramOptions options,
        Func<TimeSpan, CancellationToken, Task>? delayAsync = null)
    {
        _httpClient = httpClient ?? throw new ArgumentNullException(nameof(httpClient));
        _options = options ?? throw new ArgumentNullException(nameof(options));
        _delayAsync = delayAsync ?? ((delay, ct) => Task.Delay(delay, ct));
        _gate = delayAsync is null
            ? BotGates.GetOrAdd(options.BotToken, _ => new SendGate())
            : new SendGate();
    }

    public async Task SendMessageAsync(
        string message,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(message);
        await SendWithRateLimitAndBackoffAsync(message, cancellationToken);
    }

    public async Task SendTrendAlertAsync(
        TrendResult trend,
        string dataProviderName,
        CancellationToken cancellationToken = default)
    {
        if (trend.Direction == TrendDirection.Neutral)
            return;

        var message = BuildMessage(trend, dataProviderName);
        await SendWithRateLimitAndBackoffAsync(message, cancellationToken);
    }

    public async Task SendTrendAlertAsync(
        RollingSlopeTrendResult trend,
        CancellationToken cancellationToken = default)
    {
        if (trend.Direction == RollingSlopeTrendDirection.Neutral)
            return;

        var message = BuildRollingSlopeMessage(trend);
        await SendWithRateLimitAndBackoffAsync(message, cancellationToken);
    }

    private async Task SendWithRateLimitAndBackoffAsync(
        string message,
        CancellationToken cancellationToken)
    {
        var url = $"https://api.telegram.org/bot{_options.BotToken}/sendMessage";
        var payload = new TelegramMessageRequest
        {
            ChatId = _options.ChatId,
            Text = message
        };

        var maxRetries = Math.Max(0, _options.MaxRetryAttempts);
        var minInterval = TimeSpan.FromMilliseconds(Math.Max(0, _options.MinIntervalBetweenMessagesMs));
        var initialDelayMs = Math.Max(100, _options.InitialRetryDelayMs);
        var maxDelayMs = Math.Max(initialDelayMs, _options.MaxRetryDelayMs);

        await _gate.Lock.WaitAsync(cancellationToken);
        try
        {
            for (var attempt = 0; attempt <= maxRetries; attempt++)
            {
                var now = DateTimeOffset.UtcNow;
                if (_gate.NextAllowedSendAt > now)
                {
                    await _delayAsync(_gate.NextAllowedSendAt - now, cancellationToken);
                }

                HttpResponseMessage? response = null;
                try
                {
                    response = await _httpClient.PostAsJsonAsync(url, payload, cancellationToken);

                    if (response.IsSuccessStatusCode)
                    {
                        var result = await response.Content
                            .ReadFromJsonAsync<TelegramApiResponse>(cancellationToken: cancellationToken);

                        if (result?.Ok != true)
                        {
                            throw new InvalidOperationException(
                                $"Telegram rejected the notification: {result?.Description ?? "unknown error"}");
                        }

                        _gate.NextAllowedSendAt = DateTimeOffset.UtcNow + minInterval;
                        return;
                    }

                    var errorBody = await ReadErrorBodyAsync(response, cancellationToken);
                    var isRateLimited = response.StatusCode == HttpStatusCode.TooManyRequests;
                    var isTransientServer = (int)response.StatusCode >= 500 ||
                                            response.StatusCode == HttpStatusCode.RequestTimeout;

                    if ((isRateLimited || isTransientServer) && attempt < maxRetries)
                    {
                        var delay = ComputeBackoffDelay(
                            attempt,
                            initialDelayMs,
                            maxDelayMs,
                            isRateLimited ? ExtractRetryAfter(response, errorBody) : null);

                        _gate.NextAllowedSendAt = DateTimeOffset.UtcNow + delay;
                        await _delayAsync(delay, cancellationToken);
                        continue;
                    }

                    throw new HttpRequestException(
                        $"Telegram API returned {(int)response.StatusCode} ({response.StatusCode}): {errorBody?.Description ?? "Request failed"}",
                        null,
                        response.StatusCode);
                }
                catch (HttpRequestException) when (attempt < maxRetries && response is null)
                {
                    // Transient network failure before receiving an HTTP response.
                    var delay = ComputeBackoffDelay(attempt, initialDelayMs, maxDelayMs, retryAfterSeconds: null);
                    _gate.NextAllowedSendAt = DateTimeOffset.UtcNow + delay;
                    await _delayAsync(delay, cancellationToken);
                }
                finally
                {
                    response?.Dispose();
                }
            }
        }
        finally
        {
            _gate.Lock.Release();
        }
    }

    private static TimeSpan ComputeBackoffDelay(
        int attempt,
        int initialDelayMs,
        int maxDelayMs,
        int? retryAfterSeconds)
    {
        var expMs = initialDelayMs * Math.Pow(2, Math.Min(attempt, 10));
        var clampedExpMs = Math.Min(maxDelayMs, expMs);

        if (retryAfterSeconds.HasValue && retryAfterSeconds.Value > 0)
        {
            // Honor Telegram's retry_after plus a small safety cushion, bounded by maxDelayMs only if retryAfter is smaller.
            var retryAfterMs = (retryAfterSeconds.Value * 1000.0) + 250.0;
            return TimeSpan.FromMilliseconds(Math.Max(retryAfterMs, clampedExpMs));
        }

        return TimeSpan.FromMilliseconds(clampedExpMs);
    }

    private static async Task<TelegramApiResponse?> ReadErrorBodyAsync(
        HttpResponseMessage response,
        CancellationToken cancellationToken)
    {
        try
        {
            return await response.Content.ReadFromJsonAsync<TelegramApiResponse>(
                cancellationToken: cancellationToken);
        }
        catch
        {
            return null;
        }
    }

    private static int? ExtractRetryAfter(HttpResponseMessage response, TelegramApiResponse? body)
    {
        if (body?.Parameters?.RetryAfter is > 0)
            return body.Parameters.RetryAfter;

        if (response.Headers.RetryAfter?.Delta is { TotalSeconds: > 0 } delta)
            return (int)Math.Ceiling(delta.TotalSeconds);

        return null;
    }

    private static string BuildRollingSlopeMessage(RollingSlopeTrendResult trend)
    {
        var bullish = trend.Direction == RollingSlopeTrendDirection.Bullish;
        var title = bullish
            ? "🟢 BULLISH TREND DETECTED (Rolling Slope)"
            : "🔴 BEARISH TREND DETECTED (Rolling Slope)";

        return $"""
        {title}

        Symbol: {trend.Symbol}
        Exchange: {trend.Provider}
        Timeframe: {trend.Timeframe}
        Condition: {trend.Condition}

        Upper Norm Slope: {trend.UpperNormalizedSlope:N4} ATR/candle
        Lower Norm Slope: {trend.LowerNormalizedSlope:N4} ATR/candle
        Upper Boundary: {trend.UpperBoundaryPrice:N2}
        Lower Boundary: {trend.LowerBoundaryPrice:N2}
        ATR(14): {trend.Atr:N2}
        Retests: {trend.BoundaryRetestCount}

        Trend: {trend.Direction.ToString().ToUpperInvariant()}
        Established: {trend.EstablishedAt:yyyy-MM-dd HH:mm} UTC
        """;
    }

    private static string BuildMessage(TrendResult trend, string dataProviderName)
    {
        var bullish = trend.Direction == TrendDirection.Bullish;

        var title = bullish
            ? "🟢 BULLISH TREND DETECTED"
            : "🔴 BEARISH TREND DETECTED";

        var highLabel = bullish ? "HH" : "LH";
        var lowLabel = bullish ? "HL" : "LL";

        var recentPoints = trend.StructurePoints;

        var highs = recentPoints
            .Where(x => x.Type == SwingPointType.SwingHigh)
            .Select(x => x.Price)
            .ToArray();

        var lows = recentPoints
            .Where(x => x.Type == SwingPointType.SwingLow)
            .Select(x => x.Price)
            .ToArray();

        return $$"""
        {title}

        Symbol: {trend.Symbol}
        Exchange: {dataProviderName}
        Timeframe: {trend.Timeframe}

        Market Structure:
        • {trend.HigherHighTransitions + trend.LowerHighTransitions} consecutive {highLabel} transitions
        • {trend.HigherLowTransitions + trend.LowerLowTransitions} consecutive {lowLabel} transitions

        Swing Highs: {string.Join(" → ", highs)}
        Swing Lows: {string.Join(" → ", lows)}

        Trend: {trend.Direction.ToString().ToUpperInvariant()}
        Confirmed: {trend.EstablishedAt:yyyy-MM-dd HH:mm} UTC
        """;
    }

    private sealed class SendGate
    {
        public SemaphoreSlim Lock { get; } = new(1, 1);
        public DateTimeOffset NextAllowedSendAt { get; set; } = DateTimeOffset.MinValue;
    }

    private sealed class TelegramMessageRequest
    {
        [JsonPropertyName("chat_id")]
        public required string ChatId { get; init; }

        [JsonPropertyName("text")]
        public required string Text { get; init; }
    }

    private sealed class TelegramApiResponse
    {
        [JsonPropertyName("ok")]
        public bool Ok { get; init; }

        [JsonPropertyName("description")]
        public string? Description { get; init; }

        [JsonPropertyName("parameters")]
        public TelegramResponseParameters? Parameters { get; init; }
    }

    private sealed class TelegramResponseParameters
    {
        [JsonPropertyName("retry_after")]
        public int? RetryAfter { get; init; }
    }
}
