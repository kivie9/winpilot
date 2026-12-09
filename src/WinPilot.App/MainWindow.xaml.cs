using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Windows;
using Microsoft.Web.WebView2.Core;
using WinPilot.App.Helpers;
using WinPilot.App.Services;
using WinPilot.Core.Models;
using WinPilot.Core.Security;
using WinPilot.Core.Services;
using DataFormats = System.Windows.DataFormats;
using DragDropEffects = System.Windows.DragDropEffects;
using DragEventArgs = System.Windows.DragEventArgs;

namespace WinPilot.App;

public partial class MainWindow : Window
{
    private static readonly JsonSerializerOptions BridgeJsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        Converters = { new JsonStringEnumConverter() }
    };

    private readonly AppConfig _config;
    private readonly ConfigService _configService;
    private readonly ActivityLogger _logger;
    private readonly WindowsStartupManager _startupManager;
    private readonly WindowsScheduledTaskService _taskService;
    private readonly AppLauncherService _launcher;
    private readonly TelegramNotificationService _telegram;
    private readonly WebhookNotificationService _webhooks;
    private readonly VmwareService _vmware;
    private readonly AutomationOrchestrator _orchestrator;
    private readonly TelegramCommandListener _commandListener;
    private readonly SystemResourceMonitor _resourceMonitor;
    private readonly Func<Task> _syncRemoteListenerAsync;
    private readonly Action _onTrayRefresh;
    private readonly Func<bool> _isExitingProvider;
    private readonly Action _exitApp;

    private bool _webReady;
    private volatile bool _systemAgentPipeReady;

    public MainWindow(
        AppConfig config,
        ConfigService configService,
        ActivityLogger logger,
        WindowsStartupManager startupManager,
        WindowsScheduledTaskService taskService,
        AppLauncherService launcher,
        TelegramNotificationService telegram,
        WebhookNotificationService webhooks,
        VmwareService vmware,
        AutomationOrchestrator orchestrator,
        TelegramCommandListener commandListener,
        SystemResourceMonitor resourceMonitor,
        Func<Task> syncRemoteListenerAsync,
        Action onTrayRefresh,
        Func<bool> isExitingProvider,
        Action exitApp)
    {
        InitializeComponent();
        WindowThemeHelper.ApplyDarkTitleBar(this);

        _config = config;
        _configService = configService;
        _logger = logger;
        _startupManager = startupManager;
        _taskService = taskService;
        _launcher = launcher;
        _telegram = telegram;
        _webhooks = webhooks;
        _vmware = vmware;
        _orchestrator = orchestrator;
        _commandListener = commandListener;
        _resourceMonitor = resourceMonitor;
        _syncRemoteListenerAsync = syncRemoteListenerAsync;
        _onTrayRefresh = onTrayRefresh;
        _isExitingProvider = isExitingProvider;
        _exitApp = exitApp;

        _logger.EntryAdded += _ => PushEvent("logsUpdated", GetLogsSnapshot());
        _logger.Cleared += () => PushEvent("logsUpdated", GetLogsSnapshot());
        _orchestrator.StateChanged += () => PushEvent("stateUpdated", BuildStatePayload());
        _commandListener.StatusChanged += () => PushEvent("stateUpdated", BuildStatePayload());
        _resourceMonitor.StateChanged += () => PushEvent("stateUpdated", BuildStatePayload());

        Loaded += MainWindow_Loaded;
    }

    private async void MainWindow_Loaded(object sender, RoutedEventArgs e)
    {
        if (_webReady) return;

        string userDataDir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "WinPilot",
            "WebView2");

        var env = await CoreWebView2Environment.CreateAsync(null, userDataDir);
        await WebView.EnsureCoreWebView2Async(env);

        var core = WebView.CoreWebView2;
        core.Settings.AreDefaultContextMenusEnabled = false;
        core.Settings.AreDevToolsEnabled = true;
        core.Settings.IsStatusBarEnabled = false;
        core.Settings.IsZoomControlEnabled = false;

        core.AddWebResourceRequestedFilter("https://winpilot.app/*", CoreWebView2WebResourceContext.All);
        core.WebResourceRequested += OnWebResourceRequested;
        core.WebMessageReceived += OnWebMessageReceived;

        _webReady = true;
        core.Navigate("https://winpilot.app/index.html");
    }

    private void Host_DragOver(object sender, DragEventArgs e)
    {
        e.Effects = e.Data.GetDataPresent(DataFormats.FileDrop) ? DragDropEffects.Copy : DragDropEffects.None;
        e.Handled = true;
    }

    private void Host_Drop(object sender, DragEventArgs e)
    {
        if (e.Data.GetData(DataFormats.FileDrop) is not string[] files || files.Length == 0) return;

        int added = 0;
        foreach (string file in files)
        {
            string name = Path.GetFileNameWithoutExtension(file);
            _config.StartupApps.Add(new StartupAppEntry
            {
                ProfileId = _config.ActiveProfileId,
                Name = string.IsNullOrWhiteSpace(name) ? file : name,
                Path = file,
                Order = _config.StartupApps.Count
            });
            added++;
            _logger.Info(LogCategory.Settings, $"Đã kéo thả thêm ứng dụng: {name}");
        }

        if (added > 0)
        {
            _configService.Save(_config);
            PushEvent("stateUpdated", BuildStatePayload());
        }
    }

    private static void OnWebResourceRequested(object? sender, CoreWebView2WebResourceRequestedEventArgs e)
    {
        if (sender is not CoreWebView2 core) return;

        var uri = new Uri(e.Request.Uri);
        string relative = uri.AbsolutePath.TrimStart('/');
        if (string.IsNullOrEmpty(relative)) relative = "index.html";

        string resourceName = $"WinPilot.App.wwwroot.{relative.Replace('/', '.')}";
        Stream? stream = Assembly.GetExecutingAssembly().GetManifestResourceStream(resourceName);
        if (stream is null)
        {
            e.Response = core.Environment.CreateWebResourceResponse(null, 404, "Not Found", "");
            return;
        }

        string mime = Path.GetExtension(relative).ToLowerInvariant() switch
        {
            ".html" => "text/html; charset=utf-8",
            ".css" => "text/css; charset=utf-8",
            ".js" => "application/javascript; charset=utf-8",
            ".svg" => "image/svg+xml",
            ".png" => "image/png",
            _ => "application/octet-stream"
        };

        e.Response = core.Environment.CreateWebResourceResponse(stream, 200, "OK", $"Content-Type: {mime}");
    }

    private async void OnWebMessageReceived(object? sender, CoreWebView2WebMessageReceivedEventArgs e)
    {
        string id = string.Empty;
        try
        {
            using var doc = JsonDocument.Parse(e.WebMessageAsJson);
            var root = doc.RootElement;
            id = root.TryGetProperty("id", out var idEl) ? idEl.GetString() ?? "" : "";
            string action = root.GetProperty("action").GetString() ?? "";
            JsonElement payload = root.TryGetProperty("payload", out var pEl) ? pEl : default;

            object? result = await HandleActionAsync(action, payload);
            Reply(id, true, result, null);
        }
        catch (Exception ex)
        {
            Reply(id, false, null, ex.Message);
        }
    }

    private async Task<object?> HandleActionAsync(string action, JsonElement payload)
    {
        switch (action)
        {
            case "getState":
                await RefreshSystemAgentPipeStatusAsync();
                return BuildStatePayload();

            case "toggleAutoStart":
            {
                bool enabled = payload.GetProperty("enabled").GetBoolean();
                _startupManager.SetEnabled(enabled);
                _config.General.AutoStartWithWindows = enabled;
                _configService.Save(_config);
                _logger.Success(LogCategory.Settings, enabled
                    ? "Đã bật tự khởi động WinPilot cùng Windows."
                    : "Đã tắt tự khởi động WinPilot cùng Windows.");
                return BuildStatePayload();
            }

            case "setActiveProfile":
            {
                string profileId = payload.GetProperty("profileId").GetString() ?? "default";
                if (_config.Profiles.Any(p => p.Id == profileId))
                {
                    _config.ActiveProfileId = profileId;
                    _configService.Save(_config);
                    _onTrayRefresh();
                }
                return BuildStatePayload();
            }

            case "createProfile":
            {
                string name = (payload.GetProperty("name").GetString() ?? "").Trim();
                if (string.IsNullOrWhiteSpace(name)) throw new InvalidOperationException("Tên Profile không được trống.");
                var profile = new AppProfile { Id = Guid.NewGuid().ToString("N")[..8], Name = name };
                _config.Profiles.Add(profile);
                _config.ActiveProfileId = profile.Id;
                _configService.Save(_config);
                _onTrayRefresh();
                _logger.Info(LogCategory.Settings, $"Đã tạo Profile mới: {name}");
                return BuildStatePayload();
            }

            case "deleteProfile":
            {
                string profileId = payload.GetProperty("profileId").GetString() ?? "";
                if (_config.Profiles.Count <= 1) throw new InvalidOperationException("Phải giữ lại ít nhất 1 Profile.");
                _config.Profiles.RemoveAll(p => p.Id == profileId);
                _config.StartupApps.RemoveAll(a => a.ProfileId == profileId);
                if (_config.ActiveProfileId == profileId) _config.ActiveProfileId = _config.Profiles[0].Id;
                _configService.Save(_config);
                _onTrayRefresh();
                return BuildStatePayload();
            }

            case "browseAppFiles":
            {
                var dlg = new Microsoft.Win32.OpenFileDialog
                {
                    Title = "Chọn ứng dụng cần tự mở",
                    Multiselect = true,
                    Filter = "Ứng dụng & Shortcut (*.exe;*.lnk;*.bat;*.cmd)|*.exe;*.lnk;*.bat;*.cmd|Tất cả tệp (*.*)|*.*"
                };

                if (dlg.ShowDialog(this) == true)
                {
                    foreach (string file in dlg.FileNames)
                    {
                        string name = Path.GetFileNameWithoutExtension(file);
                        _config.StartupApps.Add(new StartupAppEntry
                        {
                            ProfileId = _config.ActiveProfileId,
                            Name = string.IsNullOrWhiteSpace(name) ? file : name,
                            Path = file,
                            Order = _config.StartupApps.Count
                        });
                        _logger.Info(LogCategory.Settings, $"Đã thêm ứng dụng: {name}");
                    }
                    _configService.Save(_config);
                }

                return BuildStatePayload();
            }

            case "browseWorkDir":
            {
                using var dlg = new System.Windows.Forms.FolderBrowserDialog
                {
                    Description = "Chọn thư mục làm việc cho ứng dụng"
                };
                string? selected = dlg.ShowDialog() == System.Windows.Forms.DialogResult.OK ? dlg.SelectedPath : null;
                return new { path = selected };
            }

            case "scanInstalledApps":
            {
                var items = await Task.Run(() => InstalledAppScanner.ScanShortcuts()
                    .Select(x => new { x.Name, x.FilePath, x.SourceLabel })
                    .ToList());
                return items;
            }

            case "getAppIcons":
            {
                var paths = JsonSerializer.Deserialize<List<string>>(payload.GetProperty("paths").GetRawText(), BridgeJsonOptions) ?? new();
                var map = await Task.Run(() =>
                {
                    var dict = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
                    foreach (string p in paths.Distinct(StringComparer.OrdinalIgnoreCase))
                    {
                        dict[p] = IconExtractor.GetBase64PngIcon(p);
                    }
                    return dict;
                });
                return map;
            }

            case "addInstalledApps":
            {
                var items = JsonSerializer.Deserialize<List<InstalledAppAddDto>>(payload.GetRawText(), BridgeJsonOptions) ?? new();
                foreach (var item in items)
                {
                    _config.StartupApps.Add(new StartupAppEntry
                    {
                        ProfileId = _config.ActiveProfileId,
                        Name = item.Name,
                        Path = item.FilePath,
                        Order = _config.StartupApps.Count
                    });
                    _logger.Info(LogCategory.Settings, $"Đã thêm ứng dụng: {item.Name}");
                }
                _configService.Save(_config);
                return BuildStatePayload();
            }

            case "saveApp":
            {
                var dto = JsonSerializer.Deserialize<StartupAppEntry>(payload.GetRawText(), BridgeJsonOptions)
                    ?? throw new InvalidDataException("Dữ liệu ứng dụng không hợp lệ.");

                if (string.IsNullOrWhiteSpace(dto.ProfileId)) dto.ProfileId = _config.ActiveProfileId;
                if (string.IsNullOrWhiteSpace(dto.Name))
                {
                    dto.Name = Path.GetFileNameWithoutExtension(dto.Path);
                    if (string.IsNullOrWhiteSpace(dto.Name)) dto.Name = dto.Path;
                }

                int existingIdx = _config.StartupApps.FindIndex(a => a.Id == dto.Id);
                if (existingIdx >= 0)
                {
                    dto.Order = existingIdx;
                    _config.StartupApps[existingIdx] = dto;
                    _logger.Info(LogCategory.Settings, $"Đã cập nhật ứng dụng: {dto.Name}");
                }
                else
                {
                    dto.Id = string.IsNullOrWhiteSpace(dto.Id) ? Guid.NewGuid().ToString("N") : dto.Id;
                    dto.Order = _config.StartupApps.Count;
                    _config.StartupApps.Add(dto);
                    _logger.Info(LogCategory.Settings, $"Đã thêm ứng dụng: {dto.Name}");
                }

                _configService.Save(_config);
                return BuildStatePayload();
            }

            case "toggleAppEnabled":
            {
                string appId = payload.GetProperty("id").GetString() ?? "";
                bool enabled = payload.GetProperty("enabled").GetBoolean();
                var app = _config.StartupApps.FirstOrDefault(a => a.Id == appId);
                if (app is not null)
                {
                    app.Enabled = enabled;
                    _configService.Save(_config);
                }
                return BuildStatePayload();
            }

            case "reorderApps":
            {
                var ids = JsonSerializer.Deserialize<List<string>>(payload.GetProperty("orderedIds").GetRawText(), BridgeJsonOptions) ?? new();
                var map = _config.StartupApps.ToDictionary(a => a.Id);
                int order = 0;
                foreach (string appId in ids)
                {
                    if (map.TryGetValue(appId, out var item))
                    {
                        item.Order = order++;
                    }
                }
                _config.StartupApps = _config.StartupApps.OrderBy(a => a.Order).ToList();
                _configService.Save(_config);
                return BuildStatePayload();
            }

            case "deleteApp":
            {
                string appId = payload.GetProperty("id").GetString() ?? "";
                var app = _config.StartupApps.FirstOrDefault(a => a.Id == appId);
                if (app is not null)
                {
                    _config.StartupApps.Remove(app);
                    _configService.Save(_config);
                    _logger.Info(LogCategory.Settings, $"Đã xóa ứng dụng: {app.Name}");
                }
                return BuildStatePayload();
            }

            case "launchSingleApp":
            {
                string appId = payload.GetProperty("id").GetString() ?? "";
                var app = _config.StartupApps.FirstOrDefault(a => a.Id == appId)
                    ?? throw new InvalidOperationException("Không tìm thấy ứng dụng.");
                var res = await Task.Run(() => _launcher.LaunchSingle(app));
                return new { outcome = res.Outcome.ToString(), res.Detail, appName = app.Name };
            }

            case "runStartupNow":
            {
                await _orchestrator.RunStartupWorkflowAsync(_config, isBootLaunch: false);
                return BuildStatePayload();
            }

            case "saveConditions":
            {
                var cond = JsonSerializer.Deserialize<StartupConditions>(payload.GetRawText(), BridgeJsonOptions)
                    ?? new StartupConditions();
                _config.Conditions = cond;
                _configService.Save(_config);
                _logger.Success(LogCategory.Settings, "Đã lưu điều kiện tự động chạy.");
                return BuildStatePayload();
            }

            case "getCurrentWifi":
            {
                string? ssid = await Task.Run(ConditionEvaluator.GetCurrentWifiSsid);
                return new { ssid };
            }

            case "testBot":
            {
                string token = payload.GetProperty("token").GetString() ?? "";
                return await _telegram.TestBotAsync(token);
            }

            case "discoverChats":
            {
                string token = payload.GetProperty("token").GetString() ?? "";
                var (ok, chats, err) = await _telegram.DiscoverChatIdsAsync(token);
                if (!ok) throw new InvalidOperationException(err);
                return chats;
            }

            case "saveTelegram":
            {
                ApplyTelegramPayload(payload);
                _configService.Save(_config);
                await _syncRemoteListenerAsync();
                _onTrayRefresh();
                _logger.Success(LogCategory.Settings, "Đã lưu cấu hình Telegram (Bot Token được mã hóa DPAPI).");
                return BuildStatePayload();
            }

            case "saveResourceAlerts":
            {
                ApplyResourceAlertsPayload(payload);
                _resourceMonitor.ResetTracking();
                _configService.Save(_config);
                _logger.Success(LogCategory.Settings, "Đã lưu cấu hình cảnh báo tài nguyên hệ thống.");
                return BuildStatePayload();
            }

            case "checkResourcesNow":
            {
                var metrics = await _resourceMonitor.CheckNowAsync(sendAlerts: true);
                return new { metrics, state = BuildStatePayload() };
            }

            case "setPreLogonRemoteCommands":
            {
                bool enabled = payload.GetProperty("enabled").GetBoolean();
                ApplyTelegramPayload(payload);
                string exePath = Environment.ProcessPath
                    ?? throw new InvalidOperationException("Không xác định được đường dẫn file thực thi WinPilot.");

                if (enabled)
                {
                    if (string.IsNullOrWhiteSpace(_config.Telegram.BotToken))
                    {
                        throw new InvalidOperationException("Vui lòng nhập Telegram Bot Token trước khi bật chế độ chạy trước khi mở khóa.");
                    }

                    bool prevPreLogonRemote = _config.Telegram.EnablePreLogonRemoteCommands;
                    bool prevEnabled = _config.Telegram.Enabled;
                    bool prevRemote = _config.Telegram.EnableRemoteCommands;

                    _config.Telegram.Enabled = true;
                    _config.Telegram.EnableRemoteCommands = true;
                    _config.Telegram.EnablePreLogonRemoteCommands = true;
                    _configService.Save(_config);
                    await _syncRemoteListenerAsync();

                    try
                    {
                        await Task.Run(() => _taskService.RegisterPreLogonRemoteTask(
                            exePath,
                            _configService.ConfigFilePath,
                            startImmediately: true));
                    }
                    catch
                    {
                        _config.Telegram.EnablePreLogonRemoteCommands = prevPreLogonRemote;
                        _config.Telegram.Enabled = prevEnabled;
                        _config.Telegram.EnableRemoteCommands = prevRemote;
                        _configService.Save(_config);
                        await _syncRemoteListenerAsync();
                        throw;
                    }

                    await WaitForSystemAgentPipeReadyAsync(TimeSpan.FromSeconds(3));
                    _onTrayRefresh();
                    _logger.Success(LogCategory.Settings, "Đã đăng ký tác vụ WinPilot_PreLogonRemote (điều khiển Telegram trước khi mở khóa Windows).");
                }
                else
                {
                    await Task.Run(() => _taskService.UnregisterPreLogonRemoteTask());
                    _config.Telegram.EnablePreLogonRemoteCommands = false;
                    _configService.Save(_config);
                    await _syncRemoteListenerAsync();
                    await RefreshSystemAgentPipeStatusAsync();
                    _onTrayRefresh();
                    _logger.Info(LogCategory.Settings, "Đã tắt và gỡ tác vụ WinPilot_PreLogonRemote.");
                }

                return BuildStatePayload();
            }

            case "syncPreLogonRemoteTask":
            {
                ApplyTelegramPayload(payload);
                string exePath = Environment.ProcessPath
                    ?? throw new InvalidOperationException("Không xác định được đường dẫn file thực thi WinPilot.");

                if (string.IsNullOrWhiteSpace(_config.Telegram.BotToken))
                {
                    throw new InvalidOperationException("Vui lòng nhập Telegram Bot Token trước khi đồng bộ tác vụ.");
                }

                _config.Telegram.Enabled = true;
                _config.Telegram.EnableRemoteCommands = true;
                _config.Telegram.EnablePreLogonRemoteCommands = true;
                _configService.Save(_config);
                await _syncRemoteListenerAsync();

                await Task.Run(() => _taskService.SyncAndRestartPreLogonRemoteTask(exePath, _configService.ConfigFilePath));
                await WaitForSystemAgentPipeReadyAsync(TimeSpan.FromSeconds(3));
                _onTrayRefresh();
                _logger.Info(LogCategory.Settings, "Đã đồng bộ và khởi chạy lại tác vụ WinPilot_PreLogonRemote (SYSTEM).");
                return BuildStatePayload();
            }

            case "saveRemoteUnlock":
            {
                string exePath = Environment.ProcessPath
                    ?? throw new InvalidOperationException("Không xác định được đường dẫn file thực thi WinPilot.");

                bool enabled = payload.TryGetProperty("enabled", out var enEl) && enEl.GetBoolean();
                string rawUser = (payload.TryGetProperty("username", out var uEl) ? uEl.GetString() : string.Empty) ?? string.Empty;
                string rawDomain = (payload.TryGetProperty("domain", out var dEl) ? dEl.GetString() : string.Empty) ?? string.Empty;
                string windowsPassword = (payload.TryGetProperty("windowsPassword", out var wpEl) ? wpEl.GetString() : string.Empty) ?? string.Empty;
                string passcode = (payload.TryGetProperty("passcode", out var pcEl) ? pcEl.GetString() : string.Empty) ?? string.Empty;
                bool allowInGroupChats = payload.TryGetProperty("allowInGroupChats", out var agEl) && agEl.GetBoolean();
                string? privateChatId = payload.TryGetProperty("privateChatId", out var pChatEl)
                    ? ValidatePrivateChatId(pChatEl.GetString())
                    : null;
                int rdpPort = payload.TryGetProperty("rdpPort", out var rpEl) && rpEl.ValueKind == JsonValueKind.Number
                    ? Math.Clamp(rpEl.GetInt32(), 0, 65535)
                    : 0;

                var (parsedUser, parsedDomain) = LsaSecretStore.ParseUsernameAndDomain(rawUser, rawDomain);
                if (string.IsNullOrWhiteSpace(parsedUser))
                {
                    throw new InvalidOperationException("Vui lòng nhập tên tài khoản Windows (Username).");
                }

                if (!string.IsNullOrEmpty(windowsPassword))
                {
                    await Task.Run(() => UnlockCredentialElevationHelper.SaveCredentialsElevated(
                        exePath,
                        new UnlockCredential(parsedUser, parsedDomain, windowsPassword)));
                    _config.RemoteUnlock.CredentialsStoredInLsa = true;
                }
                else if (_config.RemoteUnlock.CredentialsStoredInLsa &&
                         (!string.Equals(parsedUser, _config.RemoteUnlock.Username, StringComparison.OrdinalIgnoreCase) ||
                          !string.Equals(parsedDomain, _config.RemoteUnlock.Domain, StringComparison.OrdinalIgnoreCase)))
                {
                    throw new InvalidOperationException("Khi thay đổi Username hoặc Domain, vui lòng nhập lại mật khẩu Windows để cập nhật LSA Secrets.");
                }

                if (!string.IsNullOrWhiteSpace(passcode))
                {
                    _config.RemoteUnlock.PasscodeHash = UnlockPasscodeHasher.Hash(passcode);
                }

                if (enabled)
                {
                    if (!_config.RemoteUnlock.CredentialsStoredInLsa)
                    {
                        throw new InvalidOperationException("Vui lòng nhập mật khẩu Windows (lưu vào LSA Secrets) trước khi bật mở khóa từ xa.");
                    }
                    if (string.IsNullOrWhiteSpace(_config.RemoteUnlock.PasscodeHash))
                    {
                        throw new InvalidOperationException("Vui lòng đặt mã mở khóa Telegram (tối thiểu 4 ký tự) trước khi bật mở khóa từ xa.");
                    }
                }

                bool prevEnabled = _config.RemoteUnlock.Enabled;
                _config.RemoteUnlock.Username = parsedUser;
                _config.RemoteUnlock.Domain = parsedDomain;
                _config.RemoteUnlock.AllowInGroupChats = allowInGroupChats;
                if (privateChatId is not null)
                {
                    _config.RemoteUnlock.PrivateChatId = privateChatId;
                }
                _config.RemoteUnlock.RdpPort = rdpPort;
                _config.RemoteUnlock.Enabled = enabled;
                _configService.Save(_config);
                await _syncRemoteListenerAsync();

                if (enabled)
                {
                    await RefreshSystemAgentPipeStatusAsync();
                    bool? taskReg = _taskService.QueryTaskRegistered(WindowsScheduledTaskService.PreLogonRemoteTaskName);
                    if (!_systemAgentPipeReady || taskReg != true)
                    {
                        try
                        {
                            await Task.Run(() => _taskService.SyncAndRestartPreLogonRemoteTask(
                                exePath,
                                _configService.ConfigFilePath));
                            await WaitForSystemAgentPipeReadyAsync(TimeSpan.FromSeconds(3));
                        }
                        catch
                        {
                            _config.RemoteUnlock.Enabled = prevEnabled;
                            _configService.Save(_config);
                            throw;
                        }
                    }
                }
                else
                {
                    await RefreshSystemAgentPipeStatusAsync();
                }

                _logger.Success(LogCategory.Settings, "Đã lưu cấu hình mở khóa màn hình từ xa (/unlock).");
                return BuildStatePayload();
            }

            case "toggleRemoteUnlock":
            {
                string exePath = Environment.ProcessPath
                    ?? throw new InvalidOperationException("Không xác định được đường dẫn file thực thi WinPilot.");
                bool enabled = payload.GetProperty("enabled").GetBoolean();

                if (enabled)
                {
                    if (!_config.RemoteUnlock.CredentialsStoredInLsa || string.IsNullOrWhiteSpace(_config.RemoteUnlock.Username))
                    {
                        throw new InvalidOperationException("Vui lòng nhập tài khoản & mật khẩu Windows rồi bấm 'Lưu cấu hình mở khóa' trước khi bật.");
                    }
                    if (string.IsNullOrWhiteSpace(_config.RemoteUnlock.PasscodeHash))
                    {
                        throw new InvalidOperationException("Vui lòng đặt mã mở khóa Telegram trước khi bật.");
                    }
                }

                bool prevEnabled = _config.RemoteUnlock.Enabled;
                _config.RemoteUnlock.Enabled = enabled;
                _configService.Save(_config);

                if (enabled)
                {
                    await RefreshSystemAgentPipeStatusAsync();
                    bool? taskReg = _taskService.QueryTaskRegistered(WindowsScheduledTaskService.PreLogonRemoteTaskName);
                    if (!_systemAgentPipeReady || taskReg != true)
                    {
                        try
                        {
                            await Task.Run(() => _taskService.SyncAndRestartPreLogonRemoteTask(
                                exePath,
                                _configService.ConfigFilePath));
                            await WaitForSystemAgentPipeReadyAsync(TimeSpan.FromSeconds(3));
                        }
                        catch
                        {
                            _config.RemoteUnlock.Enabled = prevEnabled;
                            _configService.Save(_config);
                            throw;
                        }
                    }
                }
                else
                {
                    await RefreshSystemAgentPipeStatusAsync();
                }

                _logger.Info(LogCategory.Settings, enabled
                    ? "Đã bật tính năng mở khóa màn hình từ xa (/unlock)."
                    : "Đã tắt tính năng mở khóa màn hình từ xa (/unlock).");
                return BuildStatePayload();
            }

            case "clearRemoteUnlockCredentials":
            {
                string exePath = Environment.ProcessPath
                    ?? throw new InvalidOperationException("Không xác định được đường dẫn file thực thi WinPilot.");
                await Task.Run(() => UnlockCredentialElevationHelper.ClearCredentialsElevated(exePath));
                _config.RemoteUnlock.CredentialsStoredInLsa = false;
                _config.RemoteUnlock.Enabled = false;
                _configService.Save(_config);
                await RefreshSystemAgentPipeStatusAsync();
                _logger.Info(LogCategory.Settings, "Đã xóa mật khẩu Windows khỏi LSA Secrets.");
                return BuildStatePayload();
            }

            case "restartSystemAgentForUnlock":
            {
                string exePath = Environment.ProcessPath
                    ?? throw new InvalidOperationException("Không xác định được đường dẫn file thực thi WinPilot.");
                if (!_config.RemoteUnlock.Enabled && !_config.Telegram.EnablePreLogonRemoteCommands)
                {
                    throw new InvalidOperationException("Vui lòng bật Mở khóa màn hình từ xa (/unlock) trước khi khởi chạy SYSTEM Agent.");
                }

                await Task.Run(() => _taskService.SyncAndRestartPreLogonRemoteTask(exePath, _configService.ConfigFilePath));
                await WaitForSystemAgentPipeReadyAsync(TimeSpan.FromSeconds(3));
                if (_systemAgentPipeReady)
                {
                    _logger.Success(LogCategory.Settings, "Đã khởi chạy lại dịch vụ nền SYSTEM Agent cho /unlock.");
                }
                else
                {
                    _logger.Warning(LogCategory.Settings, "Đã gửi lệnh khởi chạy SYSTEM Agent nhưng kênh IPC chưa phản hồi.");
                }
                return BuildStatePayload();
            }

            case "setRemoteUnlockGroupPolicy":
            {
                bool allowInGroupChats = payload.GetProperty("allowInGroupChats").GetBoolean();
                _config.RemoteUnlock.AllowInGroupChats = allowInGroupChats;
                _configService.Save(_config);
                _logger.Info(LogCategory.Settings, allowInGroupChats
                    ? "Đã bật cho phép dùng /unlock trong Group/Topic được ủy quyền."
                    : "Đã đặt /unlock chỉ dùng trong Chat riêng (Private Chat).");
                return BuildStatePayload();
            }

            case "setRemoteUnlockPrivateChatId":
            {
                string raw = (payload.TryGetProperty("privateChatId", out var pEl) ? pEl.GetString() : string.Empty) ?? string.Empty;
                string validated = ValidatePrivateChatId(raw);
                _config.RemoteUnlock.PrivateChatId = validated;
                _configService.Save(_config);
                await _syncRemoteListenerAsync();
                _logger.Success(LogCategory.Telegram, string.IsNullOrEmpty(validated)
                    ? "Đã xóa Chat ID cá nhân riêng cho /unlock."
                    : $"Đã lưu Chat ID cá nhân ({validated}) cho Chat riêng & /unlock.");
                return BuildStatePayload();
            }

            case "testPrivateChat":
            {
                string botToken = ((payload.TryGetProperty("botToken", out var btEl) ? btEl.GetString() : null)
                    ?? _config.Telegram.BotToken
                    ?? string.Empty).Trim();
                if (string.IsNullOrWhiteSpace(botToken))
                {
                    throw new InvalidOperationException("Vui lòng nhập Bot Token trước khi test gửi tin.");
                }

                string rawId = (payload.TryGetProperty("privateChatId", out var pEl) ? pEl.GetString() : _config.RemoteUnlock.PrivateChatId) ?? string.Empty;
                string privateChatId = ValidatePrivateChatId(rawId);
                if (string.IsNullOrWhiteSpace(privateChatId))
                {
                    throw new InvalidOperationException("Vui lòng nhập Chat ID cá nhân trước khi test gửi tin.");
                }

                string msg = $"✅ <b>WinPilot — Test gửi tin Chat riêng</b>\n" +
                             $"👤 Thiết bị: <code>{System.Net.WebUtility.HtmlEncode(Environment.MachineName)}</code>\n" +
                             $"🕒 Lúc: <b>{DateTime.Now:HH:mm:ss}</b>\n" +
                             $"💬 Chat ID cá nhân: <code>{System.Net.WebUtility.HtmlEncode(privateChatId)}</code>";

                var res = await _telegram.SendMessageAsync(botToken, privateChatId, msg, "HTML");
                if (res.AllSucceeded)
                {
                    _logger.Success(LogCategory.Telegram, $"[Test Chat riêng {privateChatId}] {res.Summary}");
                }
                else
                {
                    _logger.Warning(LogCategory.Telegram, $"[Test Chat riêng {privateChatId}] {res.Summary}");
                }

                return new { res.AllSucceeded, res.Summary };
            }

            case "saveWebhook":
            {
                var dto = JsonSerializer.Deserialize<CustomWebhookChannel>(payload.GetRawText(), BridgeJsonOptions)
                    ?? throw new InvalidDataException("Dữ liệu webhook không hợp lệ.");
                if (string.IsNullOrWhiteSpace(dto.Url)) throw new InvalidOperationException("Vui lòng nhập Webhook URL.");
                if (string.IsNullOrWhiteSpace(dto.Name)) dto.Name = dto.ChannelType.ToString();

                int idx = _config.ExtraWebhooks.FindIndex(w => w.Id == dto.Id);
                if (idx >= 0) _config.ExtraWebhooks[idx] = dto;
                else
                {
                    dto.Id = string.IsNullOrWhiteSpace(dto.Id) ? Guid.NewGuid().ToString("N") : dto.Id;
                    _config.ExtraWebhooks.Add(dto);
                }
                _configService.Save(_config);
                return BuildStatePayload();
            }

            case "deleteWebhook":
            {
                string id = payload.GetProperty("id").GetString() ?? "";
                _config.ExtraWebhooks.RemoveAll(w => w.Id == id);
                _configService.Save(_config);
                return BuildStatePayload();
            }

            case "testWebhook":
            {
                string id = payload.GetProperty("id").GetString() ?? "";
                var wh = _config.ExtraWebhooks.FirstOrDefault(w => w.Id == id)
                    ?? throw new InvalidOperationException("Không tìm thấy Webhook.");
                var (ok, detail) = await _webhooks.SendSingleAsync(
                    wh, "Test kết nối", $"[WinPilot] Test Webhook từ {Environment.MachineName}", Array.Empty<string>());
                return new { ok, detail };
            }

            case "quickTestTelegram":
            {
                string botToken = (payload.TryGetProperty("botToken", out var bt) ? bt.GetString() : _config.Telegram.BotToken) ?? "";
                string destinationType = (payload.TryGetProperty("destinationType", out var dt) ? dt.GetString() : _config.Telegram.DestinationType.ToString()) ?? "Standard";
                string chatIds = (payload.TryGetProperty("chatIds", out var cids) ? cids.GetString() : _config.Telegram.ChatIds) ?? "";
                string forumChatId = (payload.TryGetProperty("forumChatId", out var fcid) ? fcid.GetString() : _config.Telegram.ForumChatId) ?? "";
                string topicId = (payload.TryGetProperty("topicId", out var tid) ? tid.GetString() : _config.Telegram.TopicId) ?? "";
                string customMessage = (payload.TryGetProperty("customMessage", out var cm) ? cm.GetString() : "") ?? "";

                bool isForum = string.Equals(destinationType, nameof(TelegramDestinationType.ForumTopic), StringComparison.OrdinalIgnoreCase);
                string rawChatIds = (isForum ? forumChatId : chatIds).Trim();
                string? defaultTopicId = isForum ? topicId.Trim() : null;

                if (string.IsNullOrWhiteSpace(botToken))
                {
                    throw new InvalidOperationException("Vui lòng nhập Bot Token trước khi test gửi tin.");
                }

                if (string.IsNullOrWhiteSpace(rawChatIds))
                {
                    throw new InvalidOperationException(isForum
                        ? "Vui lòng nhập Chat ID của Nhóm (Forum)."
                        : "Vui lòng nhập Chat ID nhận thông báo.");
                }

                bool hasInlineTopic = rawChatIds.Contains(':') || rawChatIds.Contains('/') || rawChatIds.Contains('#');
                if (isForum && string.IsNullOrWhiteSpace(defaultTopicId) && !hasInlineTopic)
                {
                    throw new InvalidOperationException("Vui lòng nhập Topic ID (message_thread_id) cho chế độ Forum Topics.");
                }

                string msg;
                if (!string.IsNullOrWhiteSpace(customMessage))
                {
                    msg = System.Net.WebUtility.HtmlEncode(customMessage.Trim());
                }
                else
                {
                    string destDesc = isForum
                        ? $"Topic #{System.Net.WebUtility.HtmlEncode(defaultTopicId)} trong nhóm <code>{System.Net.WebUtility.HtmlEncode(rawChatIds)}</code>"
                        : $"Chat <code>{System.Net.WebUtility.HtmlEncode(rawChatIds)}</code>";
                    msg = $"✅ <b>WinPilot — Tin nhắn test nhanh</b>\n" +
                          $"👤 Thiết bị: <code>{System.Net.WebUtility.HtmlEncode(Environment.MachineName)}</code>\n" +
                          $"🕒 Lúc: <b>{DateTime.Now:HH:mm:ss}</b>\n" +
                          $"📍 Nơi nhận: {destDesc}";
                }

                var res = await _telegram.SendMessageAsync(
                    botToken.Trim(),
                    rawChatIds,
                    msg,
                    "HTML",
                    defaultTopicId: defaultTopicId);

                if (res.AllSucceeded)
                {
                    _logger.Success(LogCategory.Telegram, $"[Test nhanh] {res.Summary}");
                }
                else
                {
                    _logger.Warning(LogCategory.Telegram, $"[Test nhanh] {res.Summary}");
                }

                return new { res.AllSucceeded, res.Summary };
            }

            case "testStartupTelegram":
            {
                ApplyTelegramPayload(payload);
                var names = _config.StartupApps
                    .Where(a => a.ProfileId == _config.ActiveProfileId && a.Enabled)
                    .Select(a => a.Name)
                    .ToList();
                var res = await _orchestrator.SendStartupTelegramAsync(
                    _config,
                    names,
                    recordOfflineJournal: false);
                return new { res.AllSucceeded, res.Summary, state = BuildStatePayload() };
            }

            case "testShutdownTelegram":
            {
                ApplyTelegramPayload(payload);
                var res = await Task.Run(() =>
                    _orchestrator.ExecuteShutdownNotificationSync(_config, ShutdownEventKind.Simulated));
                if (res is null)
                {
                    return new { AllSucceeded = false, Summary = "Thông báo tắt máy đang tắt hoặc thiếu Bot Token / Chat ID.", state = BuildStatePayload() };
                }
                return new { res.AllSucceeded, res.Summary, state = BuildStatePayload() };
            }

            case "renderPreview":
            {
                string template = payload.GetProperty("template").GetString() ?? "";
                bool isShutdown = payload.GetProperty("isShutdown").GetBoolean();
                var enabledNames = _config.StartupApps
                    .Where(a => a.ProfileId == _config.ActiveProfileId && a.Enabled)
                    .Select(a => a.Name)
                    .ToList();
                if (enabledNames.Count == 0) enabledNames.Add("Google Chrome (Ví dụ)");
                string rendered = TemplateRenderer.Render(
                    template,
                    new TemplateContext
                    {
                        EventLabel = isShutdown ? "Tắt máy / Khởi động lại" : "Khởi động máy",
                        AppNames = enabledNames
                    },
                    "HTML");
                return new { html = rendered };
            }

            case "saveSettings":
            {
                var gs = JsonSerializer.Deserialize<GeneralSettings>(payload.GetRawText(), BridgeJsonOptions)
                    ?? throw new InvalidDataException("Dữ liệu cài đặt không hợp lệ.");

                _startupManager.SetEnabled(gs.AutoStartWithWindows);
                _config.General.AutoStartWithWindows = gs.AutoStartWithWindows;
                _config.General.StartMinimizedToTray = gs.StartMinimizedToTray;
                _config.General.MinimizeToTrayOnClose = gs.MinimizeToTrayOnClose;
                _config.General.RunStartupTasksOnlyWithStartupArg = gs.RunStartupTasksOnlyWithStartupArg;
                _config.General.StartupDelaySeconds = Math.Clamp(gs.StartupDelaySeconds, 0, 300);
                _config.General.NetworkWaitTimeoutSeconds = Math.Clamp(gs.NetworkWaitTimeoutSeconds, 0, 300);
                _config.General.LogRetentionDays = Math.Clamp(gs.LogRetentionDays, 0, 365);

                _logger.RetentionDays = _config.General.LogRetentionDays;
                int pruned = _logger.PruneOldLogs();
                if (pruned > 0)
                {
                    _logger.Info(LogCategory.Settings, $"Đã tự động dọn {pruned} tệp nhật ký cũ hơn {_config.General.LogRetentionDays} ngày.");
                }

                _configService.Save(_config);
                _logger.Success(LogCategory.Settings, "Đã lưu cài đặt hệ thống.");
                return BuildStatePayload();
            }

            case "setPreLogonBootNotify":
            {
                bool enabled = payload.GetProperty("enabled").GetBoolean();
                string exePath = Environment.ProcessPath
                    ?? throw new InvalidOperationException("Không xác định được đường dẫn file thực thi WinPilot.");

                if (enabled)
                {
                    if (string.IsNullOrWhiteSpace(_config.Telegram.BotToken))
                    {
                        throw new InvalidOperationException("Vui lòng nhập và lưu Telegram Bot Token trước khi bật chế độ này.");
                    }

                    bool prev = _config.General.PreLogonBootNotifyEnabled;
                    _config.General.PreLogonBootNotifyEnabled = true;
                    _configService.Save(_config);

                    try
                    {
                        await Task.Run(() => _taskService.RegisterBootNotifyTask(exePath, _configService.ConfigFilePath));
                    }
                    catch
                    {
                        _config.General.PreLogonBootNotifyEnabled = prev;
                        _configService.Save(_config);
                        throw;
                    }

                    _logger.Success(LogCategory.Settings, "Đã đăng ký tác vụ WinPilot_BootNotify (chạy trước khi đăng nhập Windows).");
                }
                else
                {
                    await Task.Run(() => _taskService.UnregisterBootNotifyTask());
                    _config.General.PreLogonBootNotifyEnabled = false;
                    _configService.Save(_config);
                    _logger.Info(LogCategory.Settings, "Đã tắt và gỡ tác vụ WinPilot_BootNotify.");
                }

                return BuildStatePayload();
            }

            case "runBootNotifyTaskNow":
            {
                string exePath = Environment.ProcessPath
                    ?? throw new InvalidOperationException("Không xác định được đường dẫn file thực thi WinPilot.");
                if (string.IsNullOrWhiteSpace(_config.Telegram.BotToken))
                {
                    throw new InvalidOperationException("Vui lòng nhập và lưu Telegram Bot Token trước khi chạy thử.");
                }

                _config.General.PreLogonBootNotifyEnabled = true;
                _configService.Save(_config);
                BootNotifyCoordinator.WriteForceRunFlag(_configService.ConfigDirectory);

                await Task.Run(() => _taskService.SyncAndRunBootNotifyTaskNow(exePath, _configService.ConfigFilePath));
                _logger.Info(LogCategory.Settings, "Đã cập nhật tác vụ WinPilot_BootNotify (Boot + Fast Startup + .NET Runtime) và kích hoạt chạy thử (SYSTEM).");
                return BuildStatePayload();
            }

            case "saveWakeSchedule":
            {
                var ws = JsonSerializer.Deserialize<WakeScheduleSettings>(payload.GetRawText(), BridgeJsonOptions)
                    ?? throw new InvalidDataException("Dữ liệu lịch tự bật máy không hợp lệ.");

                if (!TimeSpan.TryParseExact(
                        (ws.WakeTime ?? string.Empty).Trim(),
                        new[] { @"hh\:mm", @"h\:mm" },
                        System.Globalization.CultureInfo.InvariantCulture,
                        out _))
                {
                    throw new InvalidOperationException("Giờ bật máy không hợp lệ (định dạng HH:mm).");
                }

                string exePath = Environment.ProcessPath
                    ?? throw new InvalidOperationException("Không xác định được đường dẫn file thực thi WinPilot.");

                if (ws.Enabled)
                {
                    await Task.Run(() => _taskService.RegisterWakeScheduleTask(exePath, ws));
                    _logger.Success(LogCategory.Settings, $"Đã bật lịch tự mở máy từ Hibernate/Sleep lúc {ws.WakeTime}.");
                }
                else
                {
                    await Task.Run(() => _taskService.UnregisterWakeScheduleTask());
                    _logger.Info(LogCategory.Settings, "Đã tắt và gỡ lịch tự mở máy từ Hibernate/Sleep.");
                }

                _config.WakeSchedule = ws;
                _configService.Save(_config);
                return BuildStatePayload();
            }

            case "enterSleepOrHibernate":
            {
                bool hibernate = payload.GetProperty("hibernate").GetBoolean();
                _logger.Info(LogCategory.Session, hibernate
                    ? "Đang đưa máy vào chế độ Ngủ đông (Hibernate)..."
                    : "Đang đưa máy vào chế độ Ngủ (Sleep)...");

                _ = Dispatcher.BeginInvoke(() =>
                    System.Windows.Forms.Application.SetSuspendState(
                        hibernate ? System.Windows.Forms.PowerState.Hibernate : System.Windows.Forms.PowerState.Suspend,
                        force: false,
                        disableWakeEvent: false));

                return new { ok = true };
            }

            case "exportConfig":
            {
                var dlg = new Microsoft.Win32.SaveFileDialog
                {
                    Title = "Xuất cấu hình WinPilot",
                    Filter = "JSON (*.json)|*.json",
                    FileName = $"winpilot-backup-{DateTime.Now:yyyyMMdd}.json"
                };
                if (dlg.ShowDialog(this) == true)
                {
                    _configService.ExportToFile(_config, dlg.FileName, includeSecrets: false);
                    return new { exported = true, path = dlg.FileName };
                }
                return new { exported = false };
            }

            case "importConfig":
            {
                var dlg = new Microsoft.Win32.OpenFileDialog
                {
                    Title = "Nhập cấu hình WinPilot",
                    Filter = "JSON (*.json)|*.json"
                };
                if (dlg.ShowDialog(this) == true)
                {
                    var imported = _configService.ImportFromFile(dlg.FileName);
                    bool keepPreLogon = _config.General.PreLogonBootNotifyEnabled;
                    bool keepPreLogonRemote = _config.Telegram.EnablePreLogonRemoteCommands;
                    bool keepUnlockEnabled = _config.RemoteUnlock.Enabled;
                    bool keepUnlockLsa = _config.RemoteUnlock.CredentialsStoredInLsa;
                    string keepUnlockPasscode = _config.RemoteUnlock.PasscodeHash;
                    string keepUnlockPrivateChat = _config.RemoteUnlock.PrivateChatId;
                    string keepOwner = _config.General.OwnerUserName;
                    _config.General = imported.General;
                    _config.General.PreLogonBootNotifyEnabled = keepPreLogon;
                    if (!string.IsNullOrWhiteSpace(keepOwner))
                    {
                        _config.General.OwnerUserName = keepOwner;
                    }
                    _config.Profiles = imported.Profiles;
                    _config.ActiveProfileId = imported.ActiveProfileId;
                    _config.StartupApps = imported.StartupApps;
                    _config.Conditions = imported.Conditions;
                    _config.ExtraWebhooks = imported.ExtraWebhooks;
                    _config.Vmware = imported.Vmware;
                    _config.RemoteUnlock = imported.RemoteUnlock;
                    _config.RemoteUnlock.Enabled = keepUnlockEnabled;
                    _config.RemoteUnlock.CredentialsStoredInLsa = keepUnlockLsa;
                    if (string.IsNullOrWhiteSpace(_config.RemoteUnlock.PasscodeHash))
                    {
                        _config.RemoteUnlock.PasscodeHash = keepUnlockPasscode;
                    }
                    if (string.IsNullOrWhiteSpace(_config.RemoteUnlock.PrivateChatId))
                    {
                        _config.RemoteUnlock.PrivateChatId = keepUnlockPrivateChat;
                    }
                    if (!string.IsNullOrWhiteSpace(imported.Telegram.BotToken))
                    {
                        _config.Telegram.BotToken = imported.Telegram.BotToken;
                    }
                    _config.Telegram.DestinationType = imported.Telegram.DestinationType;
                    _config.Telegram.ChatIds = imported.Telegram.ChatIds;
                    _config.Telegram.ForumChatId = imported.Telegram.ForumChatId;
                    _config.Telegram.TopicId = imported.Telegram.TopicId;
                    _config.Telegram.StartupTemplate = imported.Telegram.StartupTemplate;
                    _config.Telegram.ShutdownTemplate = imported.Telegram.ShutdownTemplate;
                    _config.Telegram.NotifyOnStartup = imported.Telegram.NotifyOnStartup;
                    _config.Telegram.NotifyOnShutdown = imported.Telegram.NotifyOnShutdown;
                    _config.Telegram.NotifyOnLogoff = imported.Telegram.NotifyOnLogoff;
                    _config.Telegram.NotifyOnSleep = imported.Telegram.NotifyOnSleep;
                    _config.Telegram.NotifyOnWake = imported.Telegram.NotifyOnWake;
                    _config.Telegram.NotifyOnLock = imported.Telegram.NotifyOnLock;
                    _config.Telegram.NotifyOnUnlock = imported.Telegram.NotifyOnUnlock;
                    _config.Telegram.EnableRemoteCommands = imported.Telegram.EnableRemoteCommands;
                    _config.Telegram.EnablePreLogonRemoteCommands = keepPreLogonRemote;
                    _config.Telegram.AllowedCommandChatIds = imported.Telegram.AllowedCommandChatIds;

                    _configService.Save(_config);
                    await _syncRemoteListenerAsync();
                    _onTrayRefresh();
                    _logger.Success(LogCategory.Settings, "Đã nhập cấu hình từ tệp.");
                    return new { imported = true, state = BuildStatePayload() };
                }
                return new { imported = false };
            }

            case "openLogsFolder":
                Directory.CreateDirectory(_logger.LogDirectory);
                Process.Start(new ProcessStartInfo { FileName = _logger.LogDirectory, UseShellExecute = true });
                return null;

            case "openDataFolder":
                Directory.CreateDirectory(_configService.ConfigDirectory);
                Process.Start(new ProcessStartInfo { FileName = _configService.ConfigDirectory, UseShellExecute = true });
                return null;

            case "uninstallApp":
            {
                bool deleteUserData = !payload.TryGetProperty("deleteUserData", out var dud) || dud.GetBoolean();
                string exePath = Environment.ProcessPath ?? string.Empty;

                var result = await Task.Run(() => WindowsUninstallService.ExecuteUninstall(
                    new UninstallOptions(
                        CurrentExecutablePath: exePath,
                        DeleteUserData: deleteUserData,
                        DeleteBinaries: true),
                    _startupManager,
                    _taskService));

                _ = Dispatcher.InvokeAsync(async () =>
                {
                    await Task.Delay(250);
                    _exitApp();
                });

                return new { ok = true, preservedDev = result.PreservedDevelopmentBinaries };
            }

            case "clearLogs":
                _logger.Clear();
                return GetLogsSnapshot();

            case "deleteAllLogFiles":
            {
                int deletedFiles = _logger.DeleteAllLogFiles();
                return new { deletedFiles, state = BuildStatePayload() };
            }

            case "refreshVms":
                return BuildStatePayload();

            case "scanVmwareVms":
            {
                var discovered = await Task.Run(() => VmwareService.DiscoverInventoryVms());
                int added = 0;
                foreach (var vm in discovered)
                {
                    if (_config.Vmware.Vms.Any(x => string.Equals(x.VmxPath, vm.VmxPath, StringComparison.OrdinalIgnoreCase)))
                    {
                        continue;
                    }

                    _config.Vmware.Vms.Add(new VmwareVmEntry
                    {
                        Name = vm.Name,
                        VmxPath = vm.VmxPath,
                        Enabled = true,
                        Headless = true,
                        Order = _config.Vmware.Vms.Count
                    });
                    added++;
                    _logger.Info(LogCategory.Vmware, $"Đã quét thêm máy ảo: {vm.Name}");
                }

                if (added > 0) _configService.Save(_config);
                return new { added, total = discovered.Count, state = BuildStatePayload() };
            }

            case "browseVmFile":
            {
                var dlg = new Microsoft.Win32.OpenFileDialog
                {
                    Title = "Chọn file cấu hình máy ảo VMware (.vmx)",
                    Multiselect = true,
                    Filter = "VMware Virtual Machine (*.vmx)|*.vmx|Tất cả tệp (*.*)|*.*"
                };

                if (dlg.ShowDialog(this) == true)
                {
                    foreach (string file in dlg.FileNames)
                    {
                        if (_config.Vmware.Vms.Any(x => string.Equals(x.VmxPath, file, StringComparison.OrdinalIgnoreCase)))
                        {
                            continue;
                        }

                        string name = VmwareService.ParseVmxDisplayName(file)
                            ?? Path.GetFileNameWithoutExtension(file);
                        _config.Vmware.Vms.Add(new VmwareVmEntry
                        {
                            Name = string.IsNullOrWhiteSpace(name) ? file : name,
                            VmxPath = file,
                            Enabled = true,
                            Headless = true,
                            Order = _config.Vmware.Vms.Count
                        });
                        _logger.Info(LogCategory.Vmware, $"Đã thêm máy ảo: {name}");
                    }
                    _configService.Save(_config);
                }

                return BuildStatePayload();
            }

            case "browseVmrunFile":
            {
                var dlg = new Microsoft.Win32.OpenFileDialog
                {
                    Title = "Chọn file vmrun.exe của VMware",
                    Filter = "vmrun.exe|vmrun.exe|Ứng dụng (*.exe)|*.exe"
                };
                if (dlg.ShowDialog(this) == true)
                {
                    _config.Vmware.VmrunPath = dlg.FileName;
                    _configService.Save(_config);
                    _logger.Info(LogCategory.Vmware, $"Đã chọn vmrun.exe: {dlg.FileName}");
                }
                return BuildStatePayload();
            }

            case "saveVmwareSettings":
            {
                if (payload.TryGetProperty("autoStartEnabled", out var autoEn))
                    _config.Vmware.AutoStartEnabled = autoEn.GetBoolean();
                if (payload.TryGetProperty("stopVmsOnShutdown", out var stopSd))
                    _config.Vmware.StopVmsOnShutdown = stopSd.GetBoolean();
                if (payload.TryGetProperty("vmrunPath", out var vp))
                    _config.Vmware.VmrunPath = (vp.GetString() ?? "").Trim();

                _configService.Save(_config);
                _logger.Success(LogCategory.Vmware, "Đã lưu cài đặt tự động VMware.");
                return BuildStatePayload();
            }

            case "saveVm":
            {
                var dto = JsonSerializer.Deserialize<VmwareVmEntry>(payload.GetRawText(), BridgeJsonOptions)
                    ?? throw new InvalidDataException("Dữ liệu máy ảo không hợp lệ.");

                if (string.IsNullOrWhiteSpace(dto.VmxPath))
                    throw new InvalidOperationException("Vui lòng nhập đường dẫn file .vmx.");

                if (string.IsNullOrWhiteSpace(dto.Name))
                {
                    dto.Name = VmwareService.ParseVmxDisplayName(dto.VmxPath)
                        ?? Path.GetFileNameWithoutExtension(dto.VmxPath);
                }

                dto.DelaySeconds = Math.Clamp(dto.DelaySeconds, 0, 600);

                int idx = _config.Vmware.Vms.FindIndex(v => v.Id == dto.Id);
                if (idx >= 0)
                {
                    dto.Order = idx;
                    _config.Vmware.Vms[idx] = dto;
                    _logger.Info(LogCategory.Vmware, $"Đã cập nhật máy ảo: {dto.Name}");
                }
                else
                {
                    dto.Id = string.IsNullOrWhiteSpace(dto.Id) ? Guid.NewGuid().ToString("N") : dto.Id;
                    dto.Order = _config.Vmware.Vms.Count;
                    _config.Vmware.Vms.Add(dto);
                    _logger.Info(LogCategory.Vmware, $"Đã thêm máy ảo: {dto.Name}");
                }

                _configService.Save(_config);
                return BuildStatePayload();
            }

            case "toggleVmEnabled":
            {
                string id = payload.GetProperty("id").GetString() ?? "";
                bool enabled = payload.GetProperty("enabled").GetBoolean();
                var vm = _config.Vmware.Vms.FirstOrDefault(v => v.Id == id);
                if (vm is not null)
                {
                    vm.Enabled = enabled;
                    _configService.Save(_config);
                }
                return BuildStatePayload();
            }

            case "toggleVmHeadless":
            {
                string id = payload.GetProperty("id").GetString() ?? "";
                bool headless = payload.GetProperty("headless").GetBoolean();
                var vm = _config.Vmware.Vms.FirstOrDefault(v => v.Id == id);
                if (vm is not null)
                {
                    vm.Headless = headless;
                    _configService.Save(_config);
                }
                return BuildStatePayload();
            }

            case "reorderVms":
            {
                var ids = JsonSerializer.Deserialize<List<string>>(payload.GetProperty("orderedIds").GetRawText(), BridgeJsonOptions) ?? new();
                var map = _config.Vmware.Vms.ToDictionary(v => v.Id);
                int order = 0;
                foreach (string id in ids)
                {
                    if (map.TryGetValue(id, out var item)) item.Order = order++;
                }
                _config.Vmware.Vms = _config.Vmware.Vms.OrderBy(v => v.Order).ToList();
                _configService.Save(_config);
                return BuildStatePayload();
            }

            case "deleteVm":
            {
                string id = payload.GetProperty("id").GetString() ?? "";
                var vm = _config.Vmware.Vms.FirstOrDefault(v => v.Id == id);
                if (vm is not null)
                {
                    _config.Vmware.Vms.Remove(vm);
                    _configService.Save(_config);
                    _logger.Info(LogCategory.Vmware, $"Đã xóa máy ảo khỏi danh sách: {vm.Name}");
                }
                return BuildStatePayload();
            }

            case "startSingleVm":
            {
                string id = payload.GetProperty("id").GetString() ?? "";
                var vm = _config.Vmware.Vms.FirstOrDefault(v => v.Id == id)
                    ?? throw new InvalidOperationException("Không tìm thấy máy ảo.");
                var res = await Task.Run(() => _vmware.StartVm(vm, _config.Vmware.VmrunPath));
                return new { outcome = res.Outcome.ToString(), res.Detail, vmName = vm.Name, state = BuildStatePayload() };
            }

            case "stopSingleVm":
            {
                string id = payload.GetProperty("id").GetString() ?? "";
                var vm = _config.Vmware.Vms.FirstOrDefault(v => v.Id == id)
                    ?? throw new InvalidOperationException("Không tìm thấy máy ảo.");
                var (ok, detail) = await Task.Run(() => _vmware.StopVm(vm, _config.Vmware.VmrunPath));
                return new { ok, detail, vmName = vm.Name, state = BuildStatePayload() };
            }

            case "runAllVmsNow":
            {
                var summary = await _vmware.StartEnabledVmsAsync(_config.Vmware);
                return new { summary.StartedCount, summary.SkippedCount, summary.FailedCount, state = BuildStatePayload() };
            }

            default:
                throw new NotSupportedException($"Hành động không hỗ trợ: {action}");
        }
    }

    private void ApplyTelegramPayload(JsonElement payload)
    {
        if (payload.TryGetProperty("enabled", out var en)) _config.Telegram.Enabled = en.GetBoolean();
        if (payload.TryGetProperty("destinationType", out var dt) &&
            Enum.TryParse<TelegramDestinationType>(dt.GetString(), true, out var parsedDt))
        {
            _config.Telegram.DestinationType = parsedDt;
        }
        if (payload.TryGetProperty("botToken", out var tok)) _config.Telegram.BotToken = tok.GetString() ?? "";
        if (payload.TryGetProperty("chatIds", out var cids)) _config.Telegram.ChatIds = cids.GetString() ?? "";
        if (payload.TryGetProperty("forumChatId", out var fcid)) _config.Telegram.ForumChatId = (fcid.GetString() ?? "").Trim();
        if (payload.TryGetProperty("topicId", out var tid)) _config.Telegram.TopicId = (tid.GetString() ?? "").Trim();
        if (payload.TryGetProperty("notifyOnStartup", out var nos)) _config.Telegram.NotifyOnStartup = nos.GetBoolean();
        if (payload.TryGetProperty("startupSendMode", out var mode) &&
            Enum.TryParse<StartupNotificationMode>(mode.GetString(), true, out var parsedMode))
        {
            _config.Telegram.StartupSendMode = parsedMode;
        }
        if (payload.TryGetProperty("startupTemplate", out var st)) _config.Telegram.StartupTemplate = st.GetString() ?? "";
        if (payload.TryGetProperty("notifyOnShutdown", out var nosd)) _config.Telegram.NotifyOnShutdown = nosd.GetBoolean();
        if (payload.TryGetProperty("notifyOnLogoff", out var nol)) _config.Telegram.NotifyOnLogoff = nol.GetBoolean();
        if (payload.TryGetProperty("notifyOnSleep", out var nosl)) _config.Telegram.NotifyOnSleep = nosl.GetBoolean();
        if (payload.TryGetProperty("notifyOnWake", out var nowk)) _config.Telegram.NotifyOnWake = nowk.GetBoolean();
        if (payload.TryGetProperty("notifyOnLock", out var nolk)) _config.Telegram.NotifyOnLock = nolk.GetBoolean();
        if (payload.TryGetProperty("notifyOnUnlock", out var noul)) _config.Telegram.NotifyOnUnlock = noul.GetBoolean();
        if (payload.TryGetProperty("notifyOnUncleanShutdown", out var nouc)) _config.Telegram.NotifyOnUncleanShutdown = nouc.GetBoolean();
        if (payload.TryGetProperty("shutdownTimeoutMs", out var ms)) _config.Telegram.ShutdownTimeoutMs = Math.Clamp(ms.GetInt32(), 1000, 4500);
        if (payload.TryGetProperty("shutdownTemplate", out var sdt)) _config.Telegram.ShutdownTemplate = sdt.GetString() ?? "";
        if (payload.TryGetProperty("enableRemoteCommands", out var erc)) _config.Telegram.EnableRemoteCommands = erc.GetBoolean();
        if (payload.TryGetProperty("allowedCommandChatIds", out var acc)) _config.Telegram.AllowedCommandChatIds = acc.GetString() ?? "";
        if (payload.TryGetProperty("privateChatId", out var pChatEl))
        {
            _config.RemoteUnlock.PrivateChatId = ValidatePrivateChatId(pChatEl.GetString());
        }
        if (payload.TryGetProperty("resourceAlerts", out var raEl) && raEl.ValueKind == JsonValueKind.Object)
        {
            ApplyResourceAlertsPayload(raEl);
            _resourceMonitor.ResetTracking();
        }
    }

    private void ApplyResourceAlertsPayload(JsonElement payload)
    {
        var ra = _config.ResourceAlerts;
        if (payload.TryGetProperty("enabled", out var en)) ra.Enabled = en.GetBoolean();
        if (payload.TryGetProperty("diskAlertEnabled", out var dae)) ra.DiskAlertEnabled = dae.GetBoolean();
        if (payload.TryGetProperty("diskMinFreeGb", out var dmg)) ra.DiskMinFreeGb = Math.Clamp(dmg.GetInt32(), 1, 500);
        if (payload.TryGetProperty("diskSystemDriveOnly", out var dsdo)) ra.DiskSystemDriveOnly = dsdo.GetBoolean();
        if (payload.TryGetProperty("cpuAlertEnabled", out var cae)) ra.CpuAlertEnabled = cae.GetBoolean();
        if (payload.TryGetProperty("cpuThresholdPercent", out var ctp)) ra.CpuThresholdPercent = Math.Clamp(ctp.GetInt32(), 50, 100);
        if (payload.TryGetProperty("ramAlertEnabled", out var rae)) ra.RamAlertEnabled = rae.GetBoolean();
        if (payload.TryGetProperty("ramThresholdPercent", out var rtp)) ra.RamThresholdPercent = Math.Clamp(rtp.GetInt32(), 50, 100);
        if (payload.TryGetProperty("sustainedMinutes", out var sm)) ra.SustainedMinutes = Math.Clamp(sm.GetInt32(), 1, 60);
        if (payload.TryGetProperty("cooldownMinutes", out var cm)) ra.CooldownMinutes = Math.Clamp(cm.GetInt32(), 5, 1440);
    }

    private object BuildStatePayload()
    {
        bool regEnabled = _startupManager.IsEnabled();
        _config.General.AutoStartWithWindows = regEnabled;
        bool? bootTaskReg = _taskService.QueryTaskRegistered(WindowsScheduledTaskService.BootNotifyTaskName);
        bool? preLogonRemoteReg = _taskService.QueryTaskRegistered(WindowsScheduledTaskService.PreLogonRemoteTaskName);
        bool preLogonRemoteAgentRunning = RemoteAgentCoordinator.IsLockHeld(
            _configService.ConfigDirectory,
            RemoteAgentCoordinator.AgentInstanceLockFileName);
        bool? wakeTaskReg = _taskService.QueryTaskRegistered(WindowsScheduledTaskService.WakeScheduleTaskName);
        var rdpStatus = WtsSessionInspector.QueryRdpStatus();

        var apps = _config.StartupApps
            .Where(a => a.ProfileId == _config.ActiveProfileId)
            .OrderBy(a => a.Order)
            .Select(a => new
            {
                a.Id,
                a.ProfileId,
                a.Name,
                a.Path,
                a.Arguments,
                a.WorkingDirectory,
                a.DelaySeconds,
                windowMode = a.WindowMode.ToString(),
                a.RunAsAdmin,
                a.SkipIfAlreadyRunning,
                a.Enabled,
                a.Order,
                a.Notes,
                exists = AppLauncherService.TargetExists(a.Path),
                iconDataUrl = IconExtractor.GetBase64PngIcon(a.Path)
            })
            .ToList();

        var logStats = _logger.GetDiskLogStats();

        return new
        {
            deviceName = Environment.MachineName,
            userName = Environment.UserName,
            localIp = TemplateRenderer.GetLocalIPv4(),
            registryEnabled = regEnabled,
            registryCommand = _startupManager.GetRegisteredCommand(),
            preLogonBootNotifyRegistered = bootTaskReg ?? _config.General.PreLogonBootNotifyEnabled,
            preLogonBootNotifyQueryUncertain = bootTaskReg is null,
            wakeSchedule = _config.WakeSchedule,
            wakeTaskRegistered = wakeTaskReg ?? _config.WakeSchedule.Enabled,
            configPath = _configService.ConfigFilePath,
            logDirectory = _logger.LogDirectory,
            logStorage = new
            {
                fileCount = logStats.FileCount,
                totalBytes = logStats.TotalBytes
            },
            activeProfileId = _config.ActiveProfileId,
            profiles = _config.Profiles,
            conditions = _config.Conditions,
            extraWebhooks = _config.ExtraWebhooks,
            general = _config.General,
            apps,
            vmware = BuildVmwarePayload(),
            telegram = new
            {
                _config.Telegram.Enabled,
                destinationType = _config.Telegram.DestinationType.ToString(),
                botToken = _config.Telegram.BotToken,
                _config.Telegram.ChatIds,
                _config.Telegram.ForumChatId,
                _config.Telegram.TopicId,
                _config.Telegram.NotifyOnStartup,
                startupSendMode = _config.Telegram.StartupSendMode.ToString(),
                _config.Telegram.StartupTemplate,
                _config.Telegram.NotifyOnShutdown,
                _config.Telegram.NotifyOnLogoff,
                _config.Telegram.NotifyOnSleep,
                _config.Telegram.NotifyOnWake,
                _config.Telegram.NotifyOnLock,
                _config.Telegram.NotifyOnUnlock,
                _config.Telegram.NotifyOnUncleanShutdown,
                _config.Telegram.ShutdownTimeoutMs,
                _config.Telegram.ShutdownTemplate,
                _config.Telegram.EnableRemoteCommands,
                _config.Telegram.EnablePreLogonRemoteCommands,
                preLogonRemoteTaskRegistered = preLogonRemoteReg ?? _config.Telegram.EnablePreLogonRemoteCommands,
                preLogonRemoteTaskQueryUncertain = preLogonRemoteReg is null,
                preLogonRemoteAgentRunning,
                _config.Telegram.AllowedCommandChatIds,
                authorizedChatIds = TelegramCommandListener.GetAuthorizedChatIds(_config.Telegram, _config.RemoteUnlock),
                remoteCommandRunning = _commandListener.IsRunning,
                remoteCommandHasError = _commandListener.HasError,
                remoteCommandStatus = _commandListener.StatusText,
                isConfigured = _config.Telegram.Enabled &&
                               !string.IsNullOrWhiteSpace(_config.Telegram.BotToken) &&
                               TelegramNotificationService.ParseChatTargets(
                                   _config.Telegram.GetEffectiveChatIds(),
                                   _config.Telegram.GetEffectiveTopicId()).Count > 0
            },
            remoteUnlock = new
            {
                enabled = _config.RemoteUnlock.Enabled,
                username = _config.RemoteUnlock.Username,
                domain = _config.RemoteUnlock.Domain,
                credentialsStoredInLsa = _config.RemoteUnlock.CredentialsStoredInLsa,
                passcodeConfigured = !string.IsNullOrWhiteSpace(_config.RemoteUnlock.PasscodeHash),
                allowInGroupChats = _config.RemoteUnlock.AllowInGroupChats,
                privateChatId = _config.RemoteUnlock.PrivateChatId,
                hasPrivateAuthorizedChatId = TelegramCommandListener.HasPrivateAuthorizedChatId(
                    TelegramCommandListener.GetAuthorizedChatIds(_config.Telegram, _config.RemoteUnlock)),
                suggestedPrivateChatId = !string.IsNullOrWhiteSpace(_commandListener.LastDetectedPrivateChatId)
                    ? _commandListener.LastDetectedPrivateChatId
                    : (TelegramNotificationService.ParseChatTargets(_config.Telegram.ChatIds)
                        .Select(t => t.ChatId)
                        .FirstOrDefault(id => !id.StartsWith('-')) ?? string.Empty),
                rdpPort = _config.RemoteUnlock.RdpPort,
                rdpEnabled = rdpStatus.Enabled,
                detectedRdpPort = rdpStatus.Port,
                tsconExists = rdpStatus.TsconExists,
                systemAgentPipeReady = _systemAgentPipeReady
            },
            resourceAlerts = new
            {
                _config.ResourceAlerts.Enabled,
                _config.ResourceAlerts.DiskAlertEnabled,
                _config.ResourceAlerts.DiskMinFreeGb,
                _config.ResourceAlerts.DiskSystemDriveOnly,
                _config.ResourceAlerts.CpuAlertEnabled,
                _config.ResourceAlerts.CpuThresholdPercent,
                _config.ResourceAlerts.RamAlertEnabled,
                _config.ResourceAlerts.RamThresholdPercent,
                _config.ResourceAlerts.SustainedMinutes,
                _config.ResourceAlerts.CooldownMinutes,
                lastCheckedAt = _resourceMonitor.LastCheckedAt?.ToLocalTime().ToString("HH:mm:ss"),
                lastAlertSummary = _resourceMonitor.LastAlertSummary,
                lastMetrics = _resourceMonitor.LastMetrics is null
                    ? null
                    : new
                    {
                        cpuUsagePercent = _resourceMonitor.LastMetrics.CpuUsagePercent,
                        ramUsagePercent = _resourceMonitor.LastMetrics.RamUsagePercent,
                        usedRamMb = _resourceMonitor.LastMetrics.UsedRamMb,
                        totalRamMb = _resourceMonitor.LastMetrics.TotalRamMb,
                        drives = _resourceMonitor.LastMetrics.Drives.Select(d => new
                        {
                            name = d.Name,
                            freeGb = d.FreeGb,
                            totalGb = d.TotalGb
                        }).ToList()
                    }
            },
            stats = new
            {
                _config.Stats.LastStartupSummary,
                _config.Stats.LastTelegramStatus,
                lastShutdownStatus = _orchestrator.LastShutdownStatus
            },
            logs = GetLogsSnapshot()
        };
    }

    private static string ValidatePrivateChatId(string? raw)
    {
        string trimmed = (raw ?? string.Empty).Trim();
        if (string.IsNullOrEmpty(trimmed))
        {
            return string.Empty;
        }

        if (trimmed.StartsWith('-') || !long.TryParse(trimmed, out long numericId) || numericId <= 0)
        {
            throw new InvalidOperationException("Chat ID cá nhân phải là số dương (ví dụ: 123456789), không dùng ID Group bắt đầu bằng dấu '-'.");
        }

        return trimmed;
    }

    private async Task WaitForSystemAgentPipeReadyAsync(TimeSpan timeout)
    {
        DateTime deadline = DateTime.UtcNow + timeout;
        while (true)
        {
            await RefreshSystemAgentPipeStatusAsync().ConfigureAwait(false);
            if (_systemAgentPipeReady || DateTime.UtcNow >= deadline)
            {
                return;
            }

            await Task.Delay(250).ConfigureAwait(false);
        }
    }

    private async Task RefreshSystemAgentPipeStatusAsync()
    {
        bool agentRunning = RemoteAgentCoordinator.IsLockHeld(
            _configService.ConfigDirectory,
            RemoteAgentCoordinator.AgentInstanceLockFileName);
        _systemAgentPipeReady = agentRunning && await SystemAgentPipeClient.PingAsync().ConfigureAwait(false);
    }

    private object BuildVmwarePayload()
    {
        string? resolvedVmrun = VmwareService.ResolveVmrunPath(_config.Vmware.VmrunPath);
        var runningSet = resolvedVmrun is not null
            ? _vmware.GetRunningVmxPaths(resolvedVmrun)
            : new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        var vms = _config.Vmware.Vms
            .OrderBy(v => v.Order)
            .Select(v => new
            {
                v.Id,
                v.Name,
                v.VmxPath,
                v.Enabled,
                v.Headless,
                v.DelaySeconds,
                v.Order,
                v.Notes,
                exists = !string.IsNullOrWhiteSpace(v.VmxPath) && File.Exists(v.VmxPath),
                isRunning = !string.IsNullOrWhiteSpace(v.VmxPath) && runningSet.Contains(v.VmxPath)
            })
            .ToList();

        return new
        {
            vmrunPath = _config.Vmware.VmrunPath,
            resolvedVmrunPath = resolvedVmrun ?? string.Empty,
            vmrunFound = resolvedVmrun is not null,
            autoStartEnabled = _config.Vmware.AutoStartEnabled,
            stopVmsOnShutdown = _config.Vmware.StopVmsOnShutdown,
            vms
        };
    }

    private object GetLogsSnapshot() =>
        _logger.GetSnapshot()
            .Reverse()
            .Select(l => new
            {
                time = l.FormattedTimestamp,
                dateTime = l.FormattedDateTime,
                level = l.Level.ToString(),
                category = l.Category.ToString(),
                message = l.Message
            })
            .ToList();

    private void Reply(string id, bool ok, object? data, string? error)
    {
        if (!_webReady) return;
        string json = JsonSerializer.Serialize(new { id, ok, data, error }, BridgeJsonOptions);
        Dispatcher.InvokeAsync(() => WebView.CoreWebView2.PostWebMessageAsJson(json));
    }

    private void PushEvent(string eventName, object? data)
    {
        if (!_webReady) return;
        string json = JsonSerializer.Serialize(new { @event = eventName, data }, BridgeJsonOptions);
        Dispatcher.InvokeAsync(() => WebView.CoreWebView2.PostWebMessageAsJson(json));
    }

    private void Window_Closing(object? sender, CancelEventArgs e)
    {
        if (!_isExitingProvider() && _config.General.MinimizeToTrayOnClose)
        {
            e.Cancel = true;
            Hide();
        }
    }

    private sealed record InstalledAppAddDto(string Name, string FilePath);
}
