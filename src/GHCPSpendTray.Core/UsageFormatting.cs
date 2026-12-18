using System.Globalization;

namespace GHCPSpendTray.Core;

public enum MonthlyUsageUnit { Usd, Credits }

public static class UsageFormatting
{
    private static readonly NumberFormatInfo CreditNumberFormat = new()
    {
        PercentSymbol = " credits"
    };

    public static string Credits(decimal usd) => FormatCredits(usd, "#,0.############################%");

    public static string EstimatedCredits(decimal usd) => usd > 0 && usd < 1 / CreditPolicy.CreditsPerUsd
        ? "<1 credit" : "~" + FormatCredits(usd, "#,0%");

    // Let the percent formatter do the final x100 so large USD targets remain representable.
    private static string FormatCredits(decimal usd, string format) =>
        (usd * (CreditPolicy.CreditsPerUsd / 100m)).ToString(format, CreditNumberFormat);

    public static string Percentage(decimal value) =>
        decimal.Round(value, 0, MidpointRounding.AwayFromZero).ToString("0", CultureInfo.InvariantCulture) + "%";

    public static string Percentage(double value) =>
        Math.Round(value, MidpointRounding.AwayFromZero).ToString("0", CultureInfo.InvariantCulture) + "%";

    public static string BudgetMoney(decimal value) =>
        "$" + value.ToString(value == decimal.Truncate(value) ? "N0" : "N2", CultureInfo.GetCultureInfo("en-US"));
}
