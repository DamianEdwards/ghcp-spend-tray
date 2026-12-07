using GHCPSpendTray.Core;

namespace GHCPSpendTray.Shared;

public sealed class AppOperationException(string message) : Exception(message);
public class PlatformOperationException(string message) : Exception(message);
public sealed record AccountDiagnostics(decimal? CreditsUsed, decimal? ObservedConsumptionUsd,
    decimal? ObservedAllocationUsd, decimal? ObservedPercentConsumed, bool Unlimited, DateTimeOffset? SourceTimestampUtc,
    DateTimeOffset? ResetAtUtc, DateTimeOffset? NextRefreshUtc, string? PeriodId,
    bool IsCurrentPeriod, string? Message);
public sealed record AccountView(string Key, string Name, string Login, string Host, AccountDiagnostics Details,
    decimal? Percent,
    decimal? ConsumptionUsd = null, decimal? AllocationUsd = null, string Freshness = "", DateTimeOffset? UpdatedAt = null,
    string? AvatarUrl = null, PeriodEstimate? PeriodEstimate = null, EnterpriseConsumptionView? EnterpriseConsumption = null,
    decimal? CustomBudgetUsd = null, SpendPace? Pace = null)
{
    public UsagePosition? ActualUsage => Percent is null ? null :
        UsagePosition.Create(ConsumptionUsd, CustomBudgetUsd ?? AllocationUsd);
    public UsageForecast? Forecast => Percent is null ? null :
        UsageForecast.Create(ConsumptionUsd, CustomBudgetUsd ?? AllocationUsd, PeriodEstimate);
}
public sealed record DashboardView(string Total, string Status, string Tooltip, IReadOnlyList<AccountView> Accounts,
    decimal? ConsumptionUsd = null, bool IsComplete = false, bool IsLastKnown = false,
    TrayPresentation? Tray = null, IReadOnlyList<AccountState>? TrayStates = null);
public sealed record SettingsView(int PollMinutes, string Thresholds, bool Notifications, bool Startup,
    decimal? SpendIncrementUsd = null, bool CanChangeStartup = false,
    string StartupDescription = "Unavailable in isolated portable mode.",
    TrayIconStyle TrayStyle = TrayIconStyle.Pie, TrayDisplayMode TrayMode = TrayDisplayMode.RollUp,
    string[]? ExcludedTrayAccounts = null, bool TrackedTelemetryEnabled = true,
    bool ShowPace = true, int PaceTolerancePercent = SpendPace.DefaultTolerancePercent,
    bool ExpandPopupCards = false, bool ShowUnderPaceBadge = false);
public sealed record NotificationView(string? AccountKey, string Title, string Message,
    decimal? PercentConsumed = null, decimal? SpendMilestoneUsd = null);
public sealed record DevicePrompt(string Code, Uri VerificationUri, DateTimeOffset Expires)
{
    public override string ToString() => "DevicePrompt [redacted]";
}

public interface IStartupRegistration
{
    bool Enabled { get; }
    bool CanChange { get; }
    string Description { get; }
    Task SetEnabledAsync(bool enabled);
}

public interface IApplicationController : IDisposable
{
    string DataDirectory { get; }
    bool Portable { get; }
    event Action<DashboardView>? Changed;
    SettingsView Settings { get; }
    Task InitializeAsync();
    Task RefreshAsync(string? accountKey = null);
    Task RefreshAccountAsync(string accountKey);
    Task ConnectConsumptionAsync(string accountKey, bool confirm = false) =>
        Task.FromException(new AppOperationException("Corporate consumption is unavailable in this controller."));
    Task SaveSettingsAsync(SettingsView settings);
    Task SaveAccountAsync(string key, string displayName, string thresholds, decimal? spendIncrementUsd = null,
        bool? showPeriodEstimate = null, decimal? customBudgetUsd = null, bool updateCustomBudget = false);
    (string DisplayName, string Thresholds, decimal? SpendIncrementUsd, bool ShowPeriodEstimate) AccountSettings(string key);
    Task RemoveAsync(string key);
    Task AddAsync(string host, bool offlineAccess, string? reconnectKey,
        Action<DevicePrompt> prompt, Action authorized, CancellationToken cancellationToken,
        string? clientId = null);
    string? AccountClientId(string key);
    string ResolveHostDescription(string host);
    Task ResumeAsync();
    void SetNotificationHandler(Func<NotificationView, Task<bool>> handler);
}
