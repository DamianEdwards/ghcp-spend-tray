namespace GHCPSpendTray.Core;

public enum PaceStatus { Under, OnPace, Over }

// Compares period-to-date usage with an even spread of the target across the UTC billing month.
public sealed record SpendPace(PaceStatus Status, double ExpectedFraction, decimal ExpectedUsd, decimal DifferenceUsd,
    DateTimeOffset ObservedAtUtc, DateTimeOffset ResetAtUtc, DateTimeOffset? TargetReachedAtUtc = null,
    bool TargetReached = false)
{
    public const int DefaultTolerancePercent = 5;
    public static IReadOnlyList<int> TolerancePercentChoices { get; } = [5, 10, 15, 20];

    public static void ValidateTolerance(int percent)
    {
        if (!TolerancePercentChoices.Contains(percent))
            throw new ArgumentException("On-pace tolerance must be 5, 10, 15, or 20 percent.");
    }

    public static SpendPace? Create(AccountState state, DateTimeOffset now, TimeSpan freshness,
        int tolerancePercent = DefaultTolerancePercent)
    {
        var window = PeriodEstimates.Window(state, now, freshness);
        if (window.UnavailableReason is not null ||
            UsageBudget.Allocation(state.Account, state.Snapshot!) is not { } target) return null;
        return Create(state.Snapshot!.ConsumptionUsd, target,
            window.PeriodStartUtc!.Value, window.ResetAtUtc!.Value, window.ObservedAtUtc!.Value, tolerancePercent);
    }

    public static SpendPace? Create(decimal used, decimal target, DateTimeOffset periodStart, DateTimeOffset reset,
        DateTimeOffset observed, int tolerancePercent = DefaultTolerancePercent)
    {
        ValidateTolerance(tolerancePercent);
        if (used < 0 || target <= 0 || reset <= periodStart || observed < periodStart || observed > reset) return null;
        long elapsed = (observed - periodStart).Ticks, period = (reset - periodStart).Ticks;
        // A few hours of usage say little about the month's pace.
        if (elapsed < TimeSpan.TicksPerDay) return null;
        try
        {
            decimal fraction = (decimal)elapsed / period;
            decimal expected = target * fraction, tolerance = tolerancePercent / 100m;
            var status = used > expected * (1 + tolerance) ? PaceStatus.Over
                : used < expected * (1 - tolerance) ? PaceStatus.Under : PaceStatus.OnPace;
            DateTimeOffset? reached = null;
            if (used > 0 && used < target)
            {
                decimal ticks = elapsed * (target / used);
                if (ticks < period) reached = periodStart.AddTicks((long)ticks);
            }
            return new(status, (double)fraction, expected, used - expected, observed, reset, reached, used >= target);
        }
        catch (OverflowException) { return null; }
    }
}
