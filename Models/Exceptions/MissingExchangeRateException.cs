namespace ExpenseTracker.Models.Exceptions;

public sealed class MissingExchangeRateException : InvalidOperationException
{
    public string SourceCurrency { get; }

    public string TargetCurrency { get; }

    public DateTime RequiredDate { get; }

    public MissingExchangeRateException(string sourceCurrency, string targetCurrency, DateTime requiredDate)
        : base(CreateTechnicalMessage(sourceCurrency, targetCurrency, requiredDate))
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sourceCurrency);
        ArgumentException.ThrowIfNullOrWhiteSpace(targetCurrency);

        SourceCurrency = sourceCurrency.Trim().ToUpperInvariant();
        TargetCurrency = targetCurrency.Trim().ToUpperInvariant();
        RequiredDate = requiredDate.Date;
    }

    private static string CreateTechnicalMessage(string sourceCurrency, string targetCurrency, DateTime requiredDate)
    {
        return $"Missing exchange rate {sourceCurrency?.Trim().ToUpperInvariant()} -> {targetCurrency?.Trim().ToUpperInvariant()} on or before {requiredDate.Date:yyyy-MM-dd}.";
    }
}
