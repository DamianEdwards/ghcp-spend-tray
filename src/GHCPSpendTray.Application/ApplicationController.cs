using System.Globalization;
using System.Net.NetworkInformation;
using System.Collections.Concurrent;
using GHCPSpendTray.Core;
using Microsoft.Extensions.Logging;

namespace GHCPSpendTray.Shared;

public class ApplicationController : IApplicationController, INotificationSink
{
    private readonly JsonStore _store;
    private readonly HttpClient _http;
    private readonly ICredentialStore _credentials;
    private readonly DeviceFlowClient _auth;
    private readonly TokenManager _tokens;
    private readonly CopilotUsageProvider _usage;
    private readonly AvatarCache _avatars;
    private readonly IEnterpriseTokenProvider _enterpriseTokens;
    private readonly EnterpriseConsumptionClient _enterpriseClient;
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, SemaphoreSlim> _enterpriseGates = new();
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, EnterpriseConsumptionView> _enterpriseViews = new();
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, DateTimeOffset> _enterpriseAttempts = new();
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, (DailyConsumption Data, string Scope,
        EnterpriseIdentity Identity, DateTimeOffset FetchedAt)> _enterpriseData = new();
    private readonly AlertService _alerts;
    private IStartupRegistration? _startup;
    private readonly Func<Task<IStartupRegistration>>? _createStartup;
    private readonly Action<string> _recordDiagnostic;
    private readonly AppTelemetry? _telemetry;
    private readonly ConcurrentDictionary<string, bool?> _enterprise = new(StringComparer.Ordinal);
    private readonly SemaphoreSlim _mutations = new(1, 1);
    private readonly SemaphoreSlim _render = new(1, 1);
    private readonly CancellationTokenSource _stop = new();
    private readonly object _initializationLock = new();
    private AppSettings _settings = new();
    private MonitorService? _monitor;
    private Task? _initialization, _clock;
    private Func<NotificationView, Task<bool>>? _notify;
    private string? _storageDiagnostic;
    private string? _avatarDiagnostic;
    private bool _disposed;
    public string DataDirectory { get; }
    public bool Portable { get; }
    public event Action<DashboardView>? Changed;

    public ApplicationController(string directory, bool portable, ICredentialStore credentials,
        HttpClient? http = null, Func<Task<IStartupRegistration>>? createStartup = null,
        Action<string>? recordDiagnostic = null, TelemetryConfiguration? telemetry = null,
        IEnterpriseTokenProvider? enterpriseTokens = null, Uri? enterpriseApiBaseUri = null)
    {
        DataDirectory = directory; Portable = portable;
        _store = new JsonStore(directory);
        _store.DiagnosticReported += StoreDiagnostic;
        _http = http ?? HttpTransport.CreateClient();
        _credentials = credentials;
        _createStartup = createStartup;
        var diagnostic = recordDiagnostic ?? (message => System.Diagnostics.Trace.TraceError(message));
        if (telemetry is not null) _telemetry = new(telemetry, diagnostic);
        _recordDiagnostic = diagnostic;
        _auth = new DeviceFlowClient(_http);
        _tokens = new TokenManager(_credentials, _auth);
        _usage = new CopilotUsageProvider(_http, _tokens);
        _avatars = new AvatarCache(_http, directory);
        _enterpriseTokens = enterpriseTokens ?? new AzureCliTokenProvider();
        _enterpriseClient = new EnterpriseConsumptionClient(_http, enterpriseApiBaseUri);
        _alerts = new AlertService(_store, this);
        NetworkChange.NetworkAvailabilityChanged += NetworkAvailabilityChanged;
    }

    public SettingsView Settings => new(_settings.PollIntervalMinutes,
        FormatThresholds(_settings.AlertThresholds), _settings.NotificationsEnabled, _startup?.Enabled ?? false,
        _settings.SpendIncrementUsd, _startup?.CanChange ?? false,
        Portable ? "Unavailable in isolated portable mode." : _startup?.Description ?? "Loading login startup settings...",
        _settings.TrayStyle, _settings.TrayMode, _settings.Accounts.Where(a => a.ExcludeFromTray).Select(a => a.Key).ToArray(),
        _settings.TrackedTelemetryEnabled, _settings.MonthlyUsageUnit);

    public Task InitializeAsync()
    {
        lock (_initializationLock) return _initialization ??= InitializeCoreAsync();
    }
    private async Task InitializeCoreAsync()
    {
        try
        {
            if (!Portable && _createStartup is not null) _startup = await _createStartup();
            var result = await _store.LoadSettingsAsync(_stop.Token).ConfigureAwait(false);
            _settings = result.Value;
            if (_telemetry is not null)
            {
                if (_settings.TelemetryId is null || _settings.TelemetryId == Guid.Empty)
                {
                    _settings = _settings with { TelemetryId = Guid.NewGuid() };
                    await _store.SaveSettingsAsync(_settings, _stop.Token).ConfigureAwait(false);
                }
                _telemetry.Configure(!Portable && _settings.TrackedTelemetryEnabled, _settings.TelemetryId.Value);
                _telemetry.Started(_settings.Accounts.Length, EnterpriseAffiliation());
            }
            if (result.Diagnostics.Length > 0) _storageDiagnostic = string.Join(" ", result.Diagnostics);
            if (_settings.Accounts.Any(a => a.AvatarUrl is not null))
            {
                var migrated = _settings with
                {
                    Accounts = _settings.Accounts.Select(a => a with { AvatarUrl = null }).ToArray()
                };
                await _store.SaveSettingsAsync(migrated, _stop.Token).ConfigureAwait(false);
                // Replace the recovery copy too, so an older signed URL cannot be restored.
                await _store.SaveSettingsAsync(migrated, _stop.Token).ConfigureAwait(false);
                _settings = migrated;
            }
            _stop.Token.ThrowIfCancellationRequested();
            _monitor = new MonitorService(_usage, _store, _alerts, _settings);
            _monitor.StateChanged += StateChanged;
            _monitor.DiagnosticReported += StoreDiagnostic;
            _monitor.RefreshCompleted += RefreshCompleted;
            await PublishAsync().ConfigureAwait(false);
            await _monitor.StartAsync(_stop.Token).ConfigureAwait(false);
            _clock = Task.Run(async () =>
            {
                using var timer = new PeriodicTimer(TimeSpan.FromMinutes(1));
                try
                {
                    while (await timer.WaitForNextTickAsync(_stop.Token).ConfigureAwait(false))
                        await PublishAsync().ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (_stop.IsCancellationRequested) { }
            });
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            throw SafeError(ex);
        }
    }

    public async Task RefreshAsync(string? accountKey = null)
    {
        using var activity = AppInstrumentation.Activities.StartActivity("ui.refresh");
        await InitializeAsync().ConfigureAwait(false);
        await _monitor!.RefreshAsync(accountKey, _stop.Token).ConfigureAwait(false);
        await RefreshConsumptionAsync(accountKey).ConfigureAwait(false);
    }

    public async Task ConnectConsumptionAsync(string accountKey, bool confirm = false)
    {
        if (!_enterpriseClient.IsConfigured)
            throw new AppOperationException("Corporate consumption is not configured in this build.");
        await InitializeAsync().ConfigureAwait(false);
        var gate = _enterpriseGates.GetOrAdd(accountKey, static _ => new(1, 1));
        await gate.WaitAsync(_stop.Token).ConfigureAwait(false);
        bool refresh = false;
        try
        {
            var account = _settings.Accounts.Single(a => a.Key == accountKey);
            var state = _monitor!.States.Single(s => s.Account.Key == accountKey);
            if (state.Snapshot is null || DailyConsumptionChart.EnterpriseNames(state.Snapshot).Length == 0)
                throw new AppOperationException("Refresh this account to check enterprise eligibility.");
            var token = await _enterpriseTokens.GetAsync(true, _stop.Token).ConfigureAwait(false);
            if (!_settings.Accounts.Any(a => a.Key == accountKey))
                throw new AppOperationException("That account is no longer configured.");
            _enterpriseAttempts.TryRemove(accountKey, out _);
            bool retryConfirmedIdentity = !confirm && token.Identity.IsSameAccount(account.ConsumptionIdentity) &&
                _enterpriseViews.TryGetValue(accountKey, out var failed) &&
                failed.State is EnterpriseSetupState.Error or EnterpriseSetupState.SignInRequired or EnterpriseSetupState.CliMissing;
            if (retryConfirmedIdentity)
            {
                _enterpriseViews[accountKey] = new(true, "Reconnecting daily usage...", Connected: true,
                    State: EnterpriseSetupState.Connected, ConnectedUsername: token.Identity.Username ?? token.Identity.Alias,
                    IsLoading: true);
                refresh = true;
            }
            else if (!confirm || !_enterpriseViews.TryGetValue(accountKey, out var previous) ||
                !token.Identity.IsSameAccount(previous.PendingIdentity))
            {
                _enterpriseViews[accountKey] = new(true, "Use this work account for daily usage?",
                    token.Identity, State: EnterpriseSetupState.ConfirmIdentity);
                _enterpriseData.TryRemove(accountKey, out _);
            }
            else
            {
                await _mutations.WaitAsync(_stop.Token).ConfigureAwait(false);
                try
                {
                    if (!_settings.Accounts.Any(a => a.Key == accountKey))
                        throw new AppOperationException("That account is no longer configured.");
                    var next = _settings with
                    {
                        Accounts = _settings.Accounts.Select(a => a.Key == accountKey ? a with { ConsumptionIdentity = token.Identity } : a).ToArray()
                    };
                    await _store.SaveSettingsAsync(next, _stop.Token).ConfigureAwait(false);
                    _settings = next;
                    _monitor.UpdateSettings(next);
                    _enterpriseViews[accountKey] = new(true, "Work account connected. Loading daily usage...", Connected: true,
                        State: EnterpriseSetupState.Connected, ConnectedUsername: token.Identity.Username ?? token.Identity.Alias,
                        IsLoading: true);
                    refresh = true;
                }
                finally { _mutations.Release(); }
            }
        }
        catch (EnterpriseAccessException ex)
        {
            _enterpriseViews[accountKey] = new(true, ex.Message, State: AccessState(ex));
            _enterpriseData.TryRemove(accountKey, out _);
            _recordDiagnostic("Corporate consumption setup failed.");
        }
        catch (Exception ex) when (ex is not OperationCanceledException) { throw SafeError(ex); }
        finally { gate.Release(); }
        await PublishAsync().ConfigureAwait(false);
        if (refresh) _ = UpdateConsumptionAfterStateChangeAsync(accountKey);
    }

    private Task RefreshConsumptionAsync(string? key)
    {
        if (!_enterpriseClient.IsConfigured) return Task.CompletedTask;
        return Task.WhenAll(_monitor!.States.Where(s => key is null || s.Account.Key == key)
            .Select(s => RefreshConsumptionAccountAsync(s.Account.Key)));
    }

    private async Task RefreshConsumptionAccountAsync(string key)
    {
        var gate = _enterpriseGates.GetOrAdd(key, static _ => new(1, 1));
        await gate.WaitAsync(_stop.Token).ConfigureAwait(false);
        try
        {
            var state = _monitor!.States.SingleOrDefault(s => s.Account.Key == key);
            var account = _settings.Accounts.SingleOrDefault(a => a.Key == key);
            if (account?.ConsumptionIdentity is not { } identity || state?.Snapshot is not { } quota ||
                DailyConsumptionChart.EnterpriseNames(quota).Length == 0 ||
                _enterpriseViews.TryGetValue(key, out var pending) && pending.PendingIdentity is not null) return;
            if (state.Status != AccountStatus.Fresh || !BillingPeriods.IsCurrent(quota, DateTimeOffset.UtcNow))
            {
                if (_enterpriseViews.TryGetValue(key, out var waiting) && waiting.IsLoading)
                    _enterpriseViews[key] = waiting with
                    {
                        IsLoading = false, Message = "Work account connected. Refresh current usage to load daily reports."
                    };
                return;
            }
            try
            {
                var token = await _enterpriseTokens.GetAsync(false, _stop.Token).ConfigureAwait(false);
                if (!token.Identity.IsSameAccount(identity))
                {
                    _enterpriseData.TryRemove(key, out _);
                    _enterpriseViews[key] = new(true, "Azure CLI is using a different work account. Confirm it to reconnect.", token.Identity,
                        State: EnterpriseSetupState.ConfirmIdentity);
                    return;
                }
                if (_enterpriseData.TryGetValue(key, out var cached) &&
                    DateTimeOffset.UtcNow - cached.FetchedAt < TimeSpan.FromMinutes(15) &&
                    cached.Identity.IsSameAccount(identity) && cached.Identity.Alias == token.Identity.Alias &&
                    cached.Data.StartDate[..7] == quota.FetchedAtUtc.ToString("yyyy-MM", CultureInfo.InvariantCulture) &&
                    cached.Scope == string.Join(",", DailyConsumptionChart.EnterpriseNames(quota)))
                {
                    if (_enterpriseViews.TryGetValue(key, out var loading) && loading.IsLoading)
                        _enterpriseViews[key] = loading with { IsLoading = false, Message = "Daily usage connected" };
                    return;
                }
                if (_enterpriseAttempts.TryGetValue(key, out var attempted) &&
                    DateTimeOffset.UtcNow - attempted < TimeSpan.FromMinutes(15)) return;
                _enterpriseAttempts[key] = DateTimeOffset.UtcNow;
                _enterpriseViews[key] = new(true, "Work account connected. Loading daily usage...", Connected: true,
                    State: EnterpriseSetupState.Connected, ConnectedUsername: token.Identity.Username ?? token.Identity.Alias,
                    IsLoading: true);
                await PublishAsync().ConfigureAwait(false);
                DailyConsumption data;
                try { data = await _enterpriseClient.GetAsync(token, quota, _stop.Token).ConfigureAwait(false); }
                catch (EnterpriseAccessException ex) when (ex.AuthenticationFailed)
                {
                    token = await _enterpriseTokens.GetAsync(true, _stop.Token).ConfigureAwait(false);
                    if (!token.Identity.IsSameAccount(identity))
                        throw new EnterpriseAccessException("Azure CLI identity changed. Reconnect daily usage to confirm it.");
                    data = await _enterpriseClient.GetAsync(token, quota, _stop.Token).ConfigureAwait(false);
                }
                if (!_settings.Accounts.Any(a => a.Key == key && identity.IsSameAccount(a.ConsumptionIdentity))) return;
                _enterpriseData[key] = (data, string.Join(",", DailyConsumptionChart.EnterpriseNames(quota)), identity, DateTimeOffset.UtcNow);
                _enterpriseViews[key] = new(true, "Daily usage connected", Connected: true,
                    State: EnterpriseSetupState.Connected, ConnectedUsername: token.Identity.Username ?? token.Identity.Alias);
            }
            catch (Exception ex) when (ex is EnterpriseAccessException or HttpRequestException or TaskCanceledException && !_stop.IsCancellationRequested)
            {
                _enterpriseData.TryRemove(key, out _);
                if (_settings.Accounts.Any(a => a.Key == key))
                    _enterpriseViews[key] = new(true, ex is EnterpriseAccessException access ? access.Message :
                        "Daily usage could not refresh. Check connectivity and retry.", Connected: true,
                        State: ex is EnterpriseAccessException error ? AccessState(error) : EnterpriseSetupState.Error,
                        ConnectedUsername: identity.Username ?? identity.Alias);
                _recordDiagnostic($"Corporate consumption refresh failed ({ex.GetType().Name}).");
            }
        }
        finally
        {
            gate.Release();
            await PublishAsync().ConfigureAwait(false);
        }
    }
    public async Task RefreshAccountAsync(string accountKey)
    {
        using var activity = AppInstrumentation.Activities.StartActivity("ui.account.refresh");
        await InitializeAsync().ConfigureAwait(false);
        await _mutations.WaitAsync(_stop.Token).ConfigureAwait(false);
        try
        {
            var account = _settings.Accounts.SingleOrDefault(a => a.Key == accountKey)
                ?? throw new AppOperationException("That account is no longer configured.");
            await _monitor!.RefreshAsync(accountKey, _stop.Token).ConfigureAwait(false);
            TokenSet tokens = await _tokens.GetAsync(account, cancellationToken: _stop.Token).ConfigureAwait(false);
            GitHubIdentity identity;
            try { identity = await _auth.GetIdentityAsync(HostResolver.Resolve(account.Host), tokens, _stop.Token).ConfigureAwait(false); }
            catch (ServiceException ex) when (ex.Status == AccountStatus.SignInRequired)
            {
                tokens = await _tokens.GetAsync(account, forceRefresh: true, _stop.Token).ConfigureAwait(false);
                identity = await _auth.GetIdentityAsync(HostResolver.Resolve(account.Host), tokens, _stop.Token).ConfigureAwait(false);
            }
            if (identity.UserId != account.UserId)
                throw new AppOperationException("The account identity changed; its avatar was not updated. Reconnect this account.");
            await _avatars.UpdateAsync(account, identity.AvatarUrl, _stop.Token).ConfigureAwait(false);
            if (account.AvatarUrl is not null)
            {
                var next = _settings with
                {
                    Accounts = _settings.Accounts.Select(a => a.Key == accountKey ? a with { AvatarUrl = null } : a).ToArray()
                };
                await _store.SaveSettingsAsync(next, _stop.Token).ConfigureAwait(false);
                _settings = next;
                _monitor.UpdateSettings(next);
            }
            _avatarDiagnostic = null;
        }
        catch (Exception ex) when (ex is not OperationCanceledException) { throw SafeError(ex); }
        finally { _mutations.Release(); }
        await PublishAsync().ConfigureAwait(false);
    }
    public async Task ResumeAsync()
    {
        await InitializeAsync().ConfigureAwait(false);
        _monitor!.NotifyResume();
        await PublishAsync().ConfigureAwait(false);
    }
    public async Task SaveSettingsAsync(SettingsView settings)
    {
        using var activity = AppInstrumentation.Activities.StartActivity("ui.settings.save");
        await InitializeAsync().ConfigureAwait(false);
        await _mutations.WaitAsync(_stop.Token).ConfigureAwait(false);
        try
        {
            var next = _settings with
            {
                PollIntervalMinutes = settings.PollMinutes,
                AlertThresholds = ParseThresholds(settings.Thresholds),
                NotificationsEnabled = settings.Notifications,
                TrackedTelemetryEnabled = settings.TrackedTelemetryEnabled,
                SpendIncrementUsd = settings.SpendIncrementUsd,
                TrayStyle = settings.TrayStyle,
                TrayMode = settings.TrayMode,
                MonthlyUsageUnit = settings.MonthlyUsageUnit,
                Accounts = _settings.Accounts.Select(a => a with
                {
                    ExcludeFromTray = settings.ExcludedTrayAccounts?.Contains(a.Key, StringComparer.Ordinal) == true
                }).ToArray()
            };
            next.Validate();
            bool previousStartup = _startup?.Enabled ?? false;
            bool changedStartup = _startup is not null && settings.Startup != previousStartup;
            if (changedStartup) await _startup!.SetEnabledAsync(settings.Startup);
            try { await _store.SaveSettingsAsync(next, _stop.Token).ConfigureAwait(false); }
            catch
            {
                if (changedStartup) await _startup!.SetEnabledAsync(previousStartup);
                throw;
            }
            _settings = next;
            if (_telemetry is not null && next.TelemetryId is { } id)
                _telemetry.Configure(!Portable && next.TrackedTelemetryEnabled, id);
            _monitor!.UpdateSettings(next);
        }
        catch (Exception ex) when (ex is not OperationCanceledException) { throw SafeError(ex); }
        finally { _mutations.Release(); }
        await PublishAsync().ConfigureAwait(false);
    }
    public (string DisplayName, string Thresholds, decimal? SpendIncrementUsd, bool ShowPeriodEstimate) AccountSettings(string key)
    {
        var account = _settings.Accounts.SingleOrDefault(a => a.Key == key)
            ?? throw new AppOperationException("That account is no longer configured.");
        return (account.DisplayName ?? "", account.ThresholdOverrides is null ? "" : FormatThresholds(account.ThresholdOverrides),
            account.SpendIncrementUsd, account.ShowPeriodEstimate);
    }
    public async Task SaveAccountAsync(string key, string displayName, string thresholds, decimal? spendIncrementUsd = null,
        bool? showPeriodEstimate = null, decimal? customBudgetUsd = null, bool updateCustomBudget = false)
    {
        using var activity = AppInstrumentation.Activities.StartActivity("ui.account.save");
        await InitializeAsync().ConfigureAwait(false);
        await _mutations.WaitAsync(_stop.Token).ConfigureAwait(false);
        try
        {
            displayName = displayName.Trim();
            if (displayName.Length > 128 || displayName.Any(char.IsControl))
                throw new AppOperationException("Display names must be at most 128 characters and contain no control characters.");
            var overrides = string.IsNullOrWhiteSpace(thresholds) ? null : ParseThresholds(thresholds);
            AppSettings.ValidateSpendIncrement(spendIncrementUsd);
            UsageBudget.Validate(customBudgetUsd);
            if (!_settings.Accounts.Any(a => a.Key == key)) throw new AppOperationException("That account is no longer configured.");
            var next = _settings with
            {
                Accounts = _settings.Accounts.Select(a => a.Key == key ? a with
                    { DisplayName = displayName.Length == 0 ? null : displayName, ThresholdOverrides = overrides,
                      SpendIncrementUsd = spendIncrementUsd,
                      CustomBudgetUsd = updateCustomBudget ? customBudgetUsd : a.CustomBudgetUsd,
                      ShowPeriodEstimate = showPeriodEstimate ?? a.ShowPeriodEstimate } : a).ToArray()
            };
            await _store.SaveSettingsAsync(next, _stop.Token).ConfigureAwait(false);
            _settings = next;
            _monitor!.UpdateSettings(next);
        }
        catch (Exception ex) when (ex is not OperationCanceledException) { throw SafeError(ex); }
        finally { _mutations.Release(); }
        await PublishAsync().ConfigureAwait(false);
    }
    public async Task RemoveAsync(string key)
    {
        using var activity = AppInstrumentation.Activities.StartActivity("ui.account.remove");
        await InitializeAsync().ConfigureAwait(false);
        await _mutations.WaitAsync(_stop.Token).ConfigureAwait(false);
        try
        {
            var account = _settings.Accounts.SingleOrDefault(a => a.Key == key)
                ?? throw new AppOperationException("That account is no longer configured.");
            await _monitor!.PauseAccountAsync(key, _stop.Token).ConfigureAwait(false);
            try
            {
                // Keep configuration when credential deletion fails, so removal can be retried visibly.
                if (account.OAuthClientId is not null ||
                    HostResolver.Resolve(account.Host).Host is "github.com" or "msft.ghe.com")
                    await _credentials.DeleteAsync(account, _stop.Token).ConfigureAwait(false);
                var next = _settings with { Accounts = _settings.Accounts.Where(a => a.Key != key).ToArray() };
                await _store.SaveSettingsAsync(next, _stop.Token).ConfigureAwait(false);
                _settings = next;
                await _alerts.RemoveAccountAsync(key, _stop.Token).ConfigureAwait(false);
                _enterpriseData.TryRemove(key, out _);
                _enterpriseViews.TryRemove(key, out _);
                _enterpriseAttempts.TryRemove(key, out _);
                try { _avatars.Remove(account); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    _avatarDiagnostic = "Account removed, but its cached avatar could not be deleted. Check the local data directory.";
                    _recordDiagnostic($"Avatar cache removal failed ({ex.GetType().Name}).");
                }
            }
            finally { _monitor!.UpdateSettings(_settings); }
        }
        catch (Exception ex) when (ex is not OperationCanceledException) { throw SafeError(ex); }
        finally { _mutations.Release(); }
        await PublishAsync().ConfigureAwait(false);
    }
    public string ResolveHostDescription(string host)
    {
        try
        {
            var resolved = HostResolver.Resolve(host);
            return $"{resolved.Kind}: auth {resolved.WebBaseUri}\r\nAPI {resolved.ApiBaseUri}";
        }
        catch (ServiceException ex) { throw new AppOperationException(ex.Message); }
        catch (ArgumentException)
        {
            throw new AppOperationException("Enter an HTTPS host only, without a path, user information, query or fragment. Custom ports are GHES-only.");
        }
    }
    public string? AccountClientId(string key)
    {
        var account = _settings.Accounts.SingleOrDefault(a => a.Key == key)
            ?? throw new AppOperationException("That account is no longer configured.");
        if (account.OAuthClientId is null &&
            HostResolver.Resolve(account.Host).Host is not ("github.com" or "msft.ghe.com"))
            return null;
        return GitHubOAuth.ResolveClientId(account.Host, account.OAuthClientId);
    }
    public async Task AddAsync(string host, bool offlineAccess, string? reconnectKey,
        Action<DevicePrompt> prompt, Action authorized, CancellationToken cancellationToken,
        string? clientId = null)
    {
        using var activity = AppInstrumentation.Activities.StartActivity("ui.account.signin");
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _stop.Token);
        var token = linked.Token;
        string stage = "initialization";
        try
        {
            await InitializeAsync().ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            stage = "host validation";
            var resolved = HostResolver.Resolve(host);
            string selectedClientId = GitHubOAuth.ResolveClientId(resolved.Host, clientId);
            if (reconnectKey is not null)
            {
                var existing = _settings.Accounts.SingleOrDefault(a => a.Key == reconnectKey)
                    ?? throw new AppOperationException("That account is no longer configured.");
                string? originalClientId = AccountClientId(reconnectKey);
                if (HostResolver.Resolve(existing.Host).Host != resolved.Host ||
                    originalClientId is not null && originalClientId != selectedClientId)
                    throw new AppOperationException("Reconnect using the original host and OAuth client ID.");
            }
            stage = "device code request";
            var authorization = await _auth.BeginAsync(resolved, selectedClientId, offlineAccess, token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            prompt(new(authorization.UserCode, authorization.VerificationUri, authorization.ExpiresAtUtc));
            stage = "browser authorization";
            var tokens = await _auth.PollAsync(resolved, selectedClientId, authorization, token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            authorized();
            stage = "identity verification";
            var identity = await _auth.GetIdentityAsync(resolved, tokens, token).ConfigureAwait(false);
            var account = new Account { Host = resolved.Host, UserId = identity.UserId, Login = identity.Login,
                OAuthClientId = resolved.Kind == HostKind.GitHub ? null : clientId };
            if (reconnectKey is not null && account.Key != reconnectKey)
                throw new AppOperationException("The browser selected a different account. Nothing was saved; select the original identity and reconnect again.");
            if (reconnectKey is null && _settings.Accounts.Any(a => a.Key == account.Key))
                throw new AppOperationException("This account is already monitored. Select it in the overview and choose Reconnect instead.");
            stage = "consumption access";
            _ = await _usage.FetchWithTokenAsync(account, tokens, token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            stage = "account save";
            await _mutations.WaitAsync(token).ConfigureAwait(false);
            try
            {
                var previous = _settings.Accounts.SingleOrDefault(a => a.Key == account.Key);
                if (previous is not null && reconnectKey is null)
                    throw new AppOperationException("This identity was added in another window. Use Reconnect.");
                if (previous is null && reconnectKey is not null)
                    throw new AppOperationException("This account was removed while sign-in was in progress. Add it again.");
                if (previous is not null)
                {
                    account = account with { DisplayName = previous.DisplayName, ThresholdOverrides = previous.ThresholdOverrides,
                        SpendIncrementUsd = previous.SpendIncrementUsd,
                        ExcludeFromTray = previous.ExcludeFromTray,
                        ShowPeriodEstimate = previous.ShowPeriodEstimate,
                        ConsumptionIdentity = previous.ConsumptionIdentity,
                        CustomBudgetUsd = previous.CustomBudgetUsd,
                        OAuthClientId = previous.OAuthClientId ?? account.OAuthClientId };
                    await _monitor!.PauseAccountAsync(account.Key, token).ConfigureAwait(false);
                }
                TokenSet? oldTokens = null;
                bool wroteCredential = false;
                try
                {
                    stage = "credential read";
                    oldTokens = await _credentials.ReadAsync(account, token).ConfigureAwait(false);
                    var next = _settings with
                    {
                        Accounts = _settings.Accounts.Where(a => a.Key != account.Key).Append(account).ToArray()
                    };
                    stage = "credential save";
                    await _credentials.WriteAsync(account, tokens, token).ConfigureAwait(false);
                    wroteCredential = true;
                    stage = "settings save";
                    await _store.SaveSettingsAsync(next, token).ConfigureAwait(false);
                    _settings = next;
                }
                catch (Exception ex)
                {
                    string failedStage = stage;
                    _recordDiagnostic($"Account sign-in persistence failed during {stage} ({ex.GetType().Name}).");
                    if (wroteCredential)
                    {
                        stage = "credential rollback";
                        if (oldTokens is null) await _credentials.DeleteAsync(account, CancellationToken.None).ConfigureAwait(false);
                        else await _credentials.WriteAsync(account, oldTokens, CancellationToken.None).ConfigureAwait(false);
                    }
                    stage = failedStage;
                    throw;
                }
                finally { _monitor!.UpdateSettings(_settings); }
                try
                {
                    stage = "avatar cache";
                    using var avatarTimeout = CancellationTokenSource.CreateLinkedTokenSource(token);
                    avatarTimeout.CancelAfter(TimeSpan.FromSeconds(3));
                    await _avatars.UpdateAsync(account, identity.AvatarUrl, avatarTimeout.Token).ConfigureAwait(false);
                    _avatarDiagnostic = null;
                }
                catch (OperationCanceledException) when (!token.IsCancellationRequested)
                {
                    _avatarDiagnostic = "Avatar could not be cached. Refresh this account to retry.";
                    _recordDiagnostic("Account sign-in avatar cache timed out; using initials.");
                }
                catch (Exception ex) when (ex is HttpRequestException or InvalidDataException or IOException or UnauthorizedAccessException)
                {
                    _avatarDiagnostic = "Avatar could not be cached. Refresh this account to retry.";
                    _recordDiagnostic($"Avatar cache update failed ({ex.GetType().Name}).");
                }
            }
            finally { _mutations.Release(); }
            stage = "initial refresh";
            await _monitor!.RefreshAsync(account.Key, token).ConfigureAwait(false);
            stage = "dashboard update";
            await PublishAsync().ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            _recordDiagnostic($"Account sign-in cancelled during {stage}.");
            throw;
        }
        catch (Exception ex)
        {
            string status = ex is ServiceException service ? $", {service.Status}" : "";
            _recordDiagnostic($"Account sign-in failed during {stage} ({ex.GetType().Name}{status}).");
            throw ex switch
            {
                OperationCanceledException => new AppOperationException("Sign-in timed out. Try again."),
                HttpRequestException => new AppOperationException("Sign-in could not reach GitHub. Check connectivity and try again."),
                InvalidDataException => new AppOperationException("Sign-in received invalid data. Check the diagnostic log and try again."),
                _ => SafeError(ex)
            };
        }
    }

    public void SetNotificationHandler(Func<NotificationView, Task<bool>> handler) => _notify = handler;
    public async Task<bool> SubmitAsync(UsageAlert alert, CancellationToken cancellationToken = default)
    {
        var notify = _notify ?? throw new AppOperationException("The notification surface is not initialized.");
        string name = alert.Account.DisplayName ?? alert.Account.Login;
        string title = alert.UsageReset ? "GHCPSpendTray usage reset" : "GHCPSpendTray consumption alert";
        string message = alert.UsageReset ? $"{name}: Copilot usage has reset for a new billing period." : $"{name}:";
        if (!alert.UsageReset || alert.ReachedThresholds.Length > 0 || alert.SpendMilestoneUsd is not null)
            message += $" {Money(alert.Snapshot.ConsumptionUsd)} consumed.";
        if (alert.ReachedThresholds.Length > 0)
            message += $" {alert.HighestThreshold:0.##}% of {Money(UsageBudget.Allocation(alert.Account, alert.Snapshot)!.Value)} " +
                (alert.Account.CustomBudgetUsd is not null ? "custom budget reached." : "limit reached.");
        if (alert.SpendMilestoneUsd is { } milestone)
            message += $" Passed the {Money(milestone)} spending milestone.";
        return await notify(new(alert.Account.Key, title, message,
            UsageBudget.Percentage(alert.Account, alert.Snapshot), alert.SpendMilestoneUsd))
            .WaitAsync(cancellationToken).ConfigureAwait(false);
    }
    private void StateChanged(AccountState state)
    {
        _ = PublishAsync();
        _ = UpdateConsumptionAfterStateChangeAsync(state.Account.Key);
    }
    private async Task UpdateConsumptionAfterStateChangeAsync(string key)
    {
        try { await RefreshConsumptionAsync(key).ConfigureAwait(false); }
        catch (OperationCanceledException) when (_stop.IsCancellationRequested) { }
        catch (Exception ex) { _recordDiagnostic($"Corporate consumption update failed ({ex.GetType().Name})."); }
    }
    private void RefreshCompleted(AccountState state)
    {
        if (state.Status == AccountStatus.Fresh)
            _enterprise[state.Account.Key] = state.Snapshot?.MicrosoftEnterprise;
        string affiliation = EnterpriseAffiliation();
        _telemetry?.Refreshed(_settings.Accounts.Length, affiliation, state.Status);
        _telemetry?.Logger.LogInformation("Account refresh completed with {Status}", state.Status);
        if (state.Status != AccountStatus.Fresh)
            _telemetry?.Error(_settings.Accounts.Length, affiliation, state.Status.ToString());
    }

    private string EnterpriseAffiliation()
    {
        bool unknown = false;
        foreach (var account in _settings.Accounts)
        {
            string host = HostResolver.Resolve(account.Host).Host;
            if (host == "msft.ghe.com") return "yes";
            if (host != "github.com") continue;
            if (!_enterprise.TryGetValue(account.Key, out bool? value) || value is null) unknown = true;
            else if (value.Value) return "yes";
        }
        return unknown ? "unknown" : "no";
    }
    private void StoreDiagnostic(string message)
    {
        _storageDiagnostic = message;
        _recordDiagnostic("Local storage recovery or maintenance diagnostic; inspect the overview.");
    }
    private async void NetworkAvailabilityChanged(object? sender, NetworkAvailabilityEventArgs e)
    {
        if (!e.IsAvailable) return;
        try
        {
            await InitializeAsync().ConfigureAwait(false);
            _monitor!.NotifyNetworkRecovery();
            await PublishAsync().ConfigureAwait(false);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { _recordDiagnostic($"Network recovery failed ({ex.GetType().Name})."); }
    }
    private async Task PublishAsync()
    {
        try
        {
            await _render.WaitAsync(_stop.Token).ConfigureAwait(false);
            try
            {
                var states = _monitor?.States ?? [];
                var now = DateTimeOffset.UtcNow;
                var monthlyUsageUnit = _settings.MonthlyUsageUnit;
                var total = UsageAggregation.Total(states, now, TimeSpan.FromMinutes(_settings.PollIntervalMinutes));
                var accountViews = new List<AccountView>();
                foreach (var state in states)
                {
                    var snapshot = state.Snapshot;
                    bool current = snapshot is not null && BillingPeriods.IsCurrent(snapshot, now);
                    var visibleStatus = snapshot is not null && !current ? "Previous billing period - awaiting current data" :
                        state.Status == AccountStatus.Fresh && snapshot is not null &&
                        now - snapshot.FetchedAtUtc > TimeSpan.FromMinutes(_settings.PollIntervalMinutes)
                            ? "Stale - last-known observation" : state.Status.ToString();
                    var details = new AccountDiagnostics(snapshot?.CreditsUsed, snapshot?.ConsumptionUsd,
                        snapshot?.AllocationUsd, snapshot?.PercentConsumed, snapshot?.Unlimited ?? false, snapshot?.SourceTimestampUtc,
                        snapshot?.ResetAtUtc, state.NextRefreshUtc, snapshot?.PeriodId, current, state.Diagnostic);
                    string? avatar;
                    try { avatar = _avatars.GetPath(state.Account); }
                    catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException)
                    {
                        _avatarDiagnostic = "A cached avatar could not be read. Refresh this account to retry.";
                        _recordDiagnostic($"Avatar cache read failed ({ex.GetType().Name}).");
                        avatar = null;
                    }
                    EnterpriseConsumptionView? enterprise = null;
                    DailyConsumption? estimateReports = null;
                    if (_enterpriseClient.IsConfigured && snapshot is not null && DailyConsumptionChart.EnterpriseNames(snapshot).Length > 0)
                    {
                        enterprise = _enterpriseViews.GetValueOrDefault(state.Account.Key) ??
                            (_enterpriseTokens.IsAvailable
                                ? new(true, "See daily usage for this account.")
                                : new(true, "Azure CLI is needed to connect your work account.", State: EnterpriseSetupState.CliMissing));
                        if (_enterpriseData.TryGetValue(state.Account.Key, out var saved) &&
                            saved.Identity.IsSameAccount(_settings.Accounts.SingleOrDefault(a => a.Key == state.Account.Key)?.ConsumptionIdentity) &&
                            enterprise.PendingIdentity is null && now - saved.FetchedAt <= TimeSpan.FromMinutes(_settings.PollIntervalMinutes + 15) &&
                            saved.Scope == string.Join(",", DailyConsumptionChart.EnterpriseNames(snapshot)))
                        {
                            estimateReports = saved.Data;
                            var chart = DailyConsumptionChart.Create(saved.Data, snapshot, now, visibleStatus == "Fresh");
                            enterprise = enterprise with { Bars = chart.Bars, ChartMessage = chart.Message,
                                AxisTicks = chart.Bars.Length > 0 ? DailyChartPresentation.Ticks(chart.Bars) : null };
                        }
                    }
                    accountViews.Add(new(state.Account.Key, state.Account.DisplayName ?? state.Account.Login,
                        state.Account.Login, state.Account.Host, details,
                        current ? UsageBudget.Percentage(state.Account, snapshot!) : null,
                        current ? snapshot?.ConsumptionUsd : null,
                        current ? state.Account.CustomBudgetUsd ?? snapshot?.AllocationUsd : null,
                        visibleStatus, snapshot?.FetchedAtUtc,
                        avatar ?? AccountAvatar.Resolve(state.Account),
                        PeriodEstimates.Create(state, now, TimeSpan.FromMinutes(_settings.PollIntervalMinutes), estimateReports),
                        enterprise, state.Account.CustomBudgetUsd, monthlyUsageUnit));
                }
                var qualification = total.IsComplete ? "" : total.IsLastKnown ? "Last-known / partial " : "Partial ";
                var amount = total.IncludedAccounts == 0 ? "unavailable" :
                    monthlyUsageUnit == MonthlyUsageUnit.Credits ? UsageFormatting.Credits(total.ConsumptionUsd) :
                    Money(total.ConsumptionUsd);
                var title = $"{qualification}MTD consumption: {amount} | {total.IncludedAccounts}/{total.TotalAccounts} accounts";
                var status = _storageDiagnostic ?? _avatarDiagnostic ?? (states.Count == 0 ? "Add an account to get started. Sign-in uses the GHCPSpendTray OAuth application." :
                    $"Poll interval: {_settings.PollIntervalMinutes} minutes. Account freshness and errors are shown below.");
                var tooltip = $"GHCPSpendTray | {qualification}MTD {amount} | {total.IncludedAccounts}/{total.TotalAccounts} accounts";
                var last = states.Where(s => s.Snapshot is not null).Select(s => s.Snapshot!.FetchedAtUtc).DefaultIfEmpty().Min();
                if (last != default) tooltip += $"\nOldest update {last.ToLocalTime():HH:mm}";
                Changed?.Invoke(new(title, status, tooltip, accountViews,
                    total.IncludedAccounts == 0 ? null : total.ConsumptionUsd, total.IsComplete, total.IsLastKnown,
                    TrayUsage.Create(_settings, states, now), states, monthlyUsageUnit));
            }
            finally { _render.Release(); }
        }
        catch (OperationCanceledException) when (_stop.IsCancellationRequested) { }
        catch (Exception ex)
        {
            _recordDiagnostic($"Dashboard update failed ({ex.GetType().Name}).");
            Changed?.Invoke(new("Consumption unavailable", "Dashboard could not update. Check storage and account errors.",
                "GHCPSpendTray | Consumption unavailable", []));
        }
    }
    public static decimal[] ParseThresholds(string value)
    {
        var parts = value.Split(',', StringSplitOptions.TrimEntries);
        if (parts.Length == 0 || parts.Any(p => p.Length == 0))
            throw new AppOperationException("Enter one or more positive percentages separated by commas.");
        var result = new List<decimal>();
        foreach (var part in parts)
        {
            if (!decimal.TryParse(part, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var percentage) || percentage <= 0)
                throw new AppOperationException("Thresholds must be positive percentages. Use '.' for decimals and ',' between values.");
            result.Add(percentage);
        }
        var sorted = result.Distinct().Order().ToArray();
        AppSettings.ValidateThresholds(sorted);
        return sorted;
    }
    private static EnterpriseSetupState AccessState(EnterpriseAccessException error) =>
        error.CliMissing ? EnterpriseSetupState.CliMissing :
        error.AuthenticationFailed ? EnterpriseSetupState.SignInRequired : EnterpriseSetupState.Error;
    private static string FormatThresholds(decimal[] values) => string.Join(", ", values.Select(v => v.ToString("0.##", CultureInfo.InvariantCulture)));
    private static string Money(decimal value) => "$" + value.ToString("N2", CultureInfo.GetCultureInfo("en-US"));
    protected virtual AppOperationException SafeError(Exception ex)
    {
        _telemetry?.Error(_settings.Accounts.Length, EnterpriseAffiliation(), ex switch
        {
            ServiceException service => service.Status.ToString(),
            IOException or UnauthorizedAccessException => "StorageError",
            ArgumentException => "InvalidInput",
            _ => "ApplicationOperation"
        });
        return ex switch
        {
            AppOperationException known => known,
            PlatformOperationException platform => new(platform.Message),
            ServiceException service => new(service.Message),
            HttpRequestException or InvalidDataException => new("Avatar could not be downloaded. Check this account's access and try Refresh again."),
            ArgumentException => new("Invalid settings or host. Check the displayed values and supported ranges."),
            IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception =>
                new("Local storage or the credential store could not complete the operation. Check permissions and free space; existing configuration was preserved where possible."),
            _ => new("The request failed or timed out. Check connectivity and the host's OAuth app approval.")
        };
    }
    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        NetworkChange.NetworkAvailabilityChanged -= NetworkAvailabilityChanged;
        _stop.Cancel();
        if (_monitor is not null)
        {
            _monitor.StateChanged -= StateChanged;
            _monitor.DiagnosticReported -= StoreDiagnostic;
            _monitor.RefreshCompleted -= RefreshCompleted;
            _monitor.DisposeAsync().AsTask().GetAwaiter().GetResult();
        }
        _http.Dispose();
        _telemetry?.Dispose();
    }
}
