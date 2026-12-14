using System.Text.Json.Serialization;

namespace GHCPSpendTray.Core;

public sealed record AlertLedger
{
    [JsonRequired] public int Version { get; init; } = 1;
    [JsonRequired] public Dictionary<string, AlertLedgerEntry> Accounts { get; init; } = new(StringComparer.Ordinal);
    public Dictionary<string, ResetObservation> Resets { get; set; } = new(StringComparer.Ordinal);
    public void Validate()
    {
        if (Version != 1 || Accounts is null || Resets is null) throw new ArgumentException("Invalid alert ledger.");
        foreach ((string key, AlertLedgerEntry entry) in Accounts)
        {
            if (string.IsNullOrWhiteSpace(key) || entry is null ||
                string.IsNullOrWhiteSpace(entry.PeriodId) || entry.LastSubmittedUtc == default)
                throw new ArgumentException("Invalid alert ledger entry.");
            AppSettings.ValidateThresholds(entry.SubmittedThresholds);
            UsageBudget.Validate(entry.CustomBudgetUsd);
            if (entry.SubmittedSpendUsd < 0) throw new ArgumentException("Invalid spend notification ledger.");
        }
        foreach ((string key, ResetObservation reset) in Resets)
        {
            if (string.IsNullOrWhiteSpace(key) || reset is null || reset.ObservedAtUtc == default ||
                reset.NextResetUtc <= reset.ObservedAtUtc ||
                reset.SourceAtUtc > reset.ObservedAtUtc ||
                reset.PendingResetUtc is { } pending && (pending == default || pending > reset.ObservedAtUtc))
                throw new ArgumentException("Invalid reset notification ledger.");
        }
    }
}

public sealed record AlertLedgerEntry
{
    [JsonRequired] public string PeriodId { get; init; } = "";
    [JsonRequired] public decimal[] SubmittedThresholds { get; init; } = [];
    [JsonRequired] public DateTimeOffset LastSubmittedUtc { get; init; }
    public decimal SubmittedSpendUsd { get; init; }
    public decimal? CustomBudgetUsd { get; init; }
}

public sealed record ResetObservation(DateTimeOffset ObservedAtUtc, DateTimeOffset NextResetUtc,
    DateTimeOffset? SourceAtUtc, DateTimeOffset? PendingResetUtc = null);

public sealed record UsageAlert(Account Account, UsageSnapshot Snapshot, decimal HighestThreshold,
    decimal[] ReachedThresholds, decimal? SpendMilestoneUsd = null)
{
    public bool UsageReset { get; init; }
}

public interface INotificationSink
{
    /// <returns>True only when the platform accepts submission, not when user delivery is proven.</returns>
    Task<bool> SubmitAsync(UsageAlert alert, CancellationToken cancellationToken = default);
}

public sealed class AlertService(JsonStore store, INotificationSink notificationSink)
{
    private readonly SemaphoreSlim _gate = new(1, 1);
    private AlertLedger? _ledger;
    private AlertLedger? _pendingLedger;
    private readonly Dictionary<string, SubmissionRetry> _retries = new(StringComparer.Ordinal);
    public event Action<string>? DiagnosticReported;

    public async Task<bool> EvaluateAsync(Account account, UsageSnapshot snapshot, AppSettings settings,
        CancellationToken cancellationToken = default)
    {
        settings.Validate();
        snapshot.Validate();
        if (snapshot.AccountKey != account.Key) throw new ArgumentException("Snapshot belongs to a different account.");
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            _ledger ??= (await store.LoadAlertLedgerAsync(cancellationToken).ConfigureAwait(false)).Value;
            if (_pendingLedger is { } pending)
                await SaveLedgerAsync(pending, cancellationToken).ConfigureAwait(false);
            _ledger.Resets.TryGetValue(account.Key, out ResetObservation? observed);
            ResetObservation? reset = ObserveReset(observed, snapshot, settings.NotificationsEnabled);
            if (reset is not null && reset != observed)
                await SaveLedgerAsync(WithReset(_ledger, account.Key, reset), cancellationToken).ConfigureAwait(false);
            if (!settings.NotificationsEnabled) return false;
            _ledger.Accounts.TryGetValue(account.Key, out AlertLedgerEntry? previous);
            // Ignore out-of-order observations: an old sample cannot roll the durable period backwards.
            if (previous is not null && snapshot.FetchedAtUtc < previous.LastSubmittedUtc) return false;
            decimal[] submitted = previous?.PeriodId == snapshot.PeriodId &&
                previous.CustomBudgetUsd == account.CustomBudgetUsd ? previous.SubmittedThresholds : [];
            decimal? percent = UsageBudget.Percentage(account, snapshot);
            decimal[] reached = (account.ThresholdOverrides ?? settings.AlertThresholds)
                .Where(t => percent is { } value && t <= value && !submitted.Contains(t)).ToArray();
            decimal previousSpend = previous?.PeriodId == snapshot.PeriodId ? previous.SubmittedSpendUsd : 0;
            decimal? increment = account.SpendIncrementUsd ?? settings.SpendIncrementUsd;
            decimal? milestone = increment > 0
                ? decimal.Floor(snapshot.ConsumptionUsd / increment.Value) * increment.Value : null;
            if (milestone <= previousSpend) milestone = null;
            bool usageReset = reset?.PendingResetUtc is not null;
            if (!usageReset && reached.Length == 0 && milestone is null) return false;
            _retries.TryGetValue(account.Key, out SubmissionRetry? retry);
            if (retry?.PeriodId == snapshot.PeriodId && snapshot.FetchedAtUtc < retry.NotBeforeUtc) return false;
            var alert = new UsageAlert(account with { ThresholdOverrides = account.ThresholdOverrides?.ToArray() },
                snapshot, reached.Length == 0 ? 0 : reached[^1], reached.ToArray(), milestone) { UsageReset = usageReset };
            bool accepted;
            try { accepted = await notificationSink.SubmitAsync(alert, cancellationToken).ConfigureAwait(false); }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                await RecordFailureAsync(account, snapshot, retry, cancellationToken).ConfigureAwait(false);
                throw new ServiceException(AccountStatus.StorageError, "Notification submission failed; a bounded retry is deferred to a later sample.");
            }
            if (!accepted)
            {
                await RecordFailureAsync(account, snapshot, retry, cancellationToken).ConfigureAwait(false);
                return false;
            }
            _retries.Remove(account.Key);
            var updated = _ledger;
            if (reached.Length != 0 || milestone is not null)
            {
                var entries = new Dictionary<string, AlertLedgerEntry>(updated.Accounts, StringComparer.Ordinal)
                {
                    [account.Key] = new()
                    {
                        PeriodId = snapshot.PeriodId, LastSubmittedUtc = snapshot.FetchedAtUtc,
                        SubmittedThresholds = submitted.Concat(reached).Distinct().Order().ToArray(),
                        SubmittedSpendUsd = milestone ?? previousSpend,
                        CustomBudgetUsd = account.CustomBudgetUsd
                    }
                };
                updated = updated with { Accounts = entries };
            }
            if (usageReset && reset is not null)
                updated = WithReset(updated, account.Key, reset with { PendingResetUtc = null });
            await SaveLedgerAsync(updated, cancellationToken).ConfigureAwait(false);
            return true;
        }
        finally { _gate.Release(); }
    }

    public async Task RemoveAccountAsync(string accountKey, CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            _ledger ??= (await store.LoadAlertLedgerAsync(cancellationToken).ConfigureAwait(false)).Value;
            var ledger = _pendingLedger ?? _ledger;
            var entries = new Dictionary<string, AlertLedgerEntry>(ledger.Accounts, StringComparer.Ordinal);
            entries.Remove(accountKey);
            var resets = new Dictionary<string, ResetObservation>(ledger.Resets, StringComparer.Ordinal);
            resets.Remove(accountKey);
            await SaveLedgerAsync(ledger with { Accounts = entries, Resets = resets }, cancellationToken).ConfigureAwait(false);
            _retries.Remove(accountKey);
        }
        finally { _gate.Release(); }
    }

    private static ResetObservation? ObserveReset(ResetObservation? previous, UsageSnapshot snapshot, bool enabled)
    {
        DateTimeOffset fetched = snapshot.FetchedAtUtc;
        DateTimeOffset? source = snapshot.SourceTimestampUtc is { } timestamp && timestamp <= fetched ? timestamp : null;
        DateTimeOffset observed = source ?? fetched;
        bool reported = snapshot.ResetAtUtc.HasValue;
        DateTimeOffset calendarStart = BillingPeriods.CalendarStart(fetched);
        DateTimeOffset next = snapshot.ResetAtUtc ?? calendarStart.AddMonths(1);
        if (previous is null)
            return reported || observed >= calendarStart ? new(fetched, next, source) : null;

        if (fetched < previous.ObservedAtUtc) return null;
        if (!enabled && previous.PendingResetUtc is not null)
            previous = previous with { PendingResetUtc = null };

        if (fetched >= previous.NextResetUtc)
        {
            // Without a reported reset, the UTC month must independently confirm the old boundary has passed.
            if (observed < previous.NextResetUtc ||
                !reported && (calendarStart < previous.NextResetUtc || observed < calendarStart))
                return enabled ? null : previous;
            return new(fetched, next, source, enabled ? previous.NextResetUtc : null);
        }

        if (observed < previous.PendingResetUtc || source < previous.SourceAtUtc)
            return enabled ? null : previous;
        if (reported && next != previous.NextResetUtc)
            return new(fetched, next, source, previous.PendingResetUtc);
        return previous;
    }

    private static AlertLedger WithReset(AlertLedger ledger, string key, ResetObservation reset) =>
        ledger with { Resets = new(ledger.Resets, StringComparer.Ordinal) { [key] = reset } };

    private async Task SaveLedgerAsync(AlertLedger updated, CancellationToken cancellationToken)
    {
        // Keep failed writes pending in-process; a crash between platform acceptance and disk write can still duplicate.
        _pendingLedger = updated;
        await store.SaveAlertLedgerAsync(updated, cancellationToken).ConfigureAwait(false);
        _ledger = updated;
        _pendingLedger = null;
    }

    private async Task RecordFailureAsync(Account account, UsageSnapshot snapshot, SubmissionRetry? previous,
        CancellationToken cancellationToken)
    {
        int failures = previous?.PeriodId == snapshot.PeriodId ? Math.Min(previous.Failures + 1, 10) : 1;
        _retries[account.Key] = new(snapshot.PeriodId, failures,
            snapshot.FetchedAtUtc.AddSeconds(Math.Min(900, 30 * Math.Pow(2, failures - 1))));
        try { DiagnosticReported?.Invoke("The platform did not accept the notification; a bounded retry is deferred to a later sample."); }
        catch (Exception) { System.Diagnostics.Trace.TraceError("GHCPSpendTray notification diagnostic observer failed."); }
        await store.RecordDiagnosticAsync(DiagnosticCode.NotificationRejected, snapshot.FetchedAtUtc,
            account.Key, cancellationToken).ConfigureAwait(false);
    }

    private sealed record SubmissionRetry(string PeriodId, int Failures, DateTimeOffset NotBeforeUtc);
}
