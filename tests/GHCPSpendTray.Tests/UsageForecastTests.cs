using GHCPSpendTray.Core;

namespace GHCPSpendTray.Tests;

internal static partial class Program
{
    private static async Task UsageForecastTests()
    {
        foreach (var (amount, band) in new[]
        {
            (0m, ForecastBand.Under), (94.999m, ForecastBand.Under),
            (95m, ForecastBand.Near), (99.999m, ForecastBand.Near),
            (100m, ForecastBand.Over), (125m, ForecastBand.Over)
        })
            await Test($"forecast track classifies exact thresholds at {amount}", () =>
            {
                var forecast = UsageForecast.Create(0, 100, new(EstimatedConsumptionUsd: amount))!;
                Equal(band, forecast.Band);
                Equal(amount, forecast.Percent);
                Equal((double)(Math.Min(100, amount) / 100), forecast.ForecastFraction);
                Equal(0d, forecast.ActualFraction);
                var actual = UsagePosition.Create(amount, 100)!;
                Equal(band, actual.Band);
                Equal(forecast.ForecastFraction, actual.Fraction);
                Equal(amount, actual.Percent);
            });
        await Test("forecast extension abuts actual usage and clamps both markers", () =>
        {
            var forecast = UsageForecast.Create(63.34m, 100, new(EstimatedConsumptionUsd: 78.4m))!;
            Equal(0.6334d, forecast.ActualFraction);
            Equal(0.784d, forecast.ForecastFraction);
            var exceeded = UsageForecast.Create(120, 100, new(EstimatedConsumptionUsd: 150))!;
            Equal(1d, exceeded.ActualFraction);
            Equal(1d, exceeded.ForecastFraction);
            Equal(150m, exceeded.Percent);
            True(UsageForecast.Create(0, 0.01m, new(EstimatedConsumptionUsd: decimal.MaxValue))!.Percent == decimal.MaxValue);
        });
        await Test("forecast line falls back for missing target, unavailable estimate, or inconsistent data", () =>
        {
            Equal(null, UsageForecast.Create(10, null, new(EstimatedConsumptionUsd: 20)));
            Equal(null, UsageForecast.Create(10, 0, new(EstimatedConsumptionUsd: 20)));
            Equal(null, UsageForecast.Create(null, 100, new(EstimatedConsumptionUsd: 20)));
            Equal(null, UsageForecast.Create(10, 100, null));
            Equal(null, UsageForecast.Create(10, 100, new(EstimatedConsumptionUsd: 9)));
            Equal(null, UsageForecast.Create(10, 100, new(EstimatedConsumptionUsd: 20, UnavailableReason: "stale")));
            Equal(null, UsagePosition.Create(null, 100));
            Equal(null, UsagePosition.Create(10, null));
            Equal(null, UsagePosition.Create(10, 0));
            Equal(null, UsagePosition.Create(-1, 100));
        });
        var start = new DateTimeOffset(2026, 9, 1, 0, 0, 0, TimeSpan.Zero);
        var reset = start.AddMonths(1);
        var halfway = start.AddDays(15);
        foreach (var (used, status) in new[]
        {
            (0m, PaceStatus.Under), (47.49m, PaceStatus.Under), (47.5m, PaceStatus.OnPace),
            (52.5m, PaceStatus.OnPace), (52.51m, PaceStatus.Over)
        })
            await Test($"spend pace classifies {used} against an even halfway target", () =>
            {
                var pace = SpendPace.Create(used, 100, start, reset, halfway)!;
                Equal(status, pace.Status);
                Equal(0.5d, pace.ExpectedFraction);
                Equal(50m, pace.ExpectedUsd);
                Equal(used - 50m, pace.DifferenceUsd);
            });
        await Test("spend pace projects when the target is reached at the month-to-date rate", () =>
        {
            Equal(start.AddDays(25), SpendPace.Create(60, 100, start, reset, halfway)!.TargetReachedAtUtc);
            Equal(null, SpendPace.Create(40, 100, start, reset, halfway)!.TargetReachedAtUtc);
            Equal(null, SpendPace.Create(0, 100, start, reset, halfway)!.TargetReachedAtUtc);
            var reached = SpendPace.Create(100, 100, start, reset, halfway)!;
            True(reached.TargetReached);
            Equal(PaceStatus.Over, reached.Status);
            Equal(null, reached.TargetReachedAtUtc);
        });
        await Test("spend pace honors the configured on-pace tolerance", () =>
        {
            Equal(PaceStatus.OnPace, SpendPace.Create(54.99m, 100, start, reset, halfway, tolerancePercent: 10)!.Status);
            Equal(PaceStatus.Over, SpendPace.Create(55.01m, 100, start, reset, halfway, tolerancePercent: 10)!.Status);
            Equal(PaceStatus.OnPace, SpendPace.Create(40m, 100, start, reset, halfway, tolerancePercent: 20)!.Status);
            Equal(PaceStatus.Under, SpendPace.Create(39.99m, 100, start, reset, halfway, tolerancePercent: 20)!.Status);
            foreach (int invalid in new[] { 0, 7, 25, -5 })
                Throws<ArgumentException>(() => SpendPace.Create(50, 100, start, reset, halfway, invalid));
        });
        await Test("pace display settings default for legacy files and reject unsupported tolerances", () =>
        {
            var legacy = System.Text.Json.JsonSerializer.Deserialize("""{"version":1}""", CoreJsonContext.Default.AppSettings)!;
            True(legacy.ShowPace && legacy.PaceTolerancePercent == 5 && !legacy.ExpandPopupCards && !legacy.ShowUnderPaceBadge);
            legacy.Validate();
            Throws<ArgumentException>(() => (legacy with { PaceTolerancePercent = 7 }).Validate());
        });
        await Test("spend pace is unavailable early, without a target, or for unusable account data", () =>
        {
            Equal(null, SpendPace.Create(10, 100, start, reset, start.AddHours(23)));
            Equal(null, SpendPace.Create(10, 0, start, reset, halfway));
            Equal(null, SpendPace.Create(-1, 100, start, reset, halfway));
            var freshness = TimeSpan.FromHours(1);
            AccountState State(bool unlimited = false, AccountStatus status = AccountStatus.Fresh) => new()
            {
                Account = Account, Status = status, Snapshot = Sample(5000m, 10000m, Now, Account, unlimited)
            };
            var pace = SpendPace.Create(State(), Now, freshness)!;
            Equal(PaceStatus.Under, pace.Status);
            Equal(55m, pace.ExpectedUsd);
            Equal(null, SpendPace.Create(State(unlimited: true), Now, freshness));
            Equal(null, SpendPace.Create(State(status: AccountStatus.Stale), Now, freshness));
            Equal(null, SpendPace.Create(State(), Now.AddHours(2), freshness));
        });
    }
}
