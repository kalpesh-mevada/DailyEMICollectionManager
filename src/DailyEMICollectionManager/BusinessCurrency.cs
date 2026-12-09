using System.Globalization;

namespace DailyEMICollectionManager;

internal sealed class BusinessCurrency(string code, string name, string symbol, string cultureName)
{
    public static IReadOnlyList<BusinessCurrency> Options { get; } = Array.AsReadOnly<BusinessCurrency>(
    [
        new("INR", "Indian rupee", "₹", "en-IN"),
        new("USD", "US dollar", "$", "en-US"),
        new("EUR", "Euro", "€", "de-DE"),
        new("GBP", "British pound", "£", "en-GB"),
        new("AED", "UAE dirham", "AED", "en-US"),
        new("AUD", "Australian dollar", "A$", "en-AU"),
        new("CAD", "Canadian dollar", "CA$", "en-CA"),
        new("CHF", "Swiss franc", "CHF", "de-CH"),
        new("NZD", "New Zealand dollar", "NZ$", "en-NZ"),
        new("PKR", "Pakistani rupee", "PKR", "en-PK"),
        new("SAR", "Saudi riyal", "SAR", "en-US"),
        new("SGD", "Singapore dollar", "S$", "en-SG")
    ]);

    public static BusinessCurrency Default => Options[0];
    public static BusinessCurrency? Find(string? code) => Options.FirstOrDefault(currency => currency.Code == code);
    public const string InvalidAmount = "Enter a positive amount with up to two decimal places.";

    private readonly CultureInfo culture = CultureInfo.GetCultureInfo(cultureName);
    private string Prefix => Symbol == Code ? Symbol + " " : Symbol;

    public string Code { get; } = code;
    public string Name { get; } = name;
    public string Symbol { get; } = symbol;
    public string ExcelFormat => $"\"{Prefix}\"#,##0.00";

    public static decimal MajorUnits(long minorUnits) => minorUnits / 100m;

    public string Format(long minorUnits)
    {
        var amount = MajorUnits(minorUnits);
        return (amount < 0 ? culture.NumberFormat.NegativeSign : "") + Prefix + Math.Abs(amount).ToString("N2", culture);
    }

    public string FormatInput(long minorUnits) => MajorUnits(minorUnits).ToString("0.00", culture);

    public long ParseInput(string input)
    {
        var value = DataStore.NormalizeDigits(input.Trim());
        var number = culture.NumberFormat;
        int separator = value.IndexOf(number.NumberDecimalSeparator, StringComparison.Ordinal);
        if (separator >= 0 && value.Length - separator - number.NumberDecimalSeparator.Length > 2)
            throw new InvalidOperationException(InvalidAmount);
        if (!decimal.TryParse(value, NumberStyles.AllowDecimalPoint | NumberStyles.AllowThousands, culture, out decimal amount)
            || amount <= 0 || amount > 999_999_999_999m)
            throw new InvalidOperationException(InvalidAmount);
        var integer = separator < 0 ? value : value[..separator];
        if (integer.Contains(number.NumberGroupSeparator, StringComparison.Ordinal)
            && integer != decimal.Truncate(amount).ToString("N0", culture))
            throw new InvalidOperationException(InvalidAmount);
        return (long)(amount * 100);
    }
}
