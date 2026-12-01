namespace TradingScanner.Domain.Notifications;

public sealed class TelegramOptions
{
    public required string BotToken { get; init; }

    public required string ChatId { get; init; }

    public int MinIntervalBetweenMessagesMs { get; init; } = 1100;

    public int MaxRetryAttempts { get; init; } = 5;

    public int InitialRetryDelayMs { get; init; } = 1000;

    public int MaxRetryDelayMs { get; init; } = 60_000;
}
