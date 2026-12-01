namespace TradingScanner.Api.Dtos;

public sealed record RegressionBoundaryPointDto
{
    public DateTimeOffset Time { get; init; }
    public decimal UpperBoundaryPrice { get; init; }
    public decimal LowerBoundaryPrice { get; init; }
    public string Direction { get; init; } = string.Empty;
    public bool IsChannelValid { get; init; }
}
