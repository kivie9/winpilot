using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using WinPilot.Core.Models;
using WinPilot.Core.Security;

namespace WinPilot.Core.Services;

/// <summary>
/// Optional background long-polling listener for Telegram bot commands from authorized Chat IDs.
/// </summary>
public sealed class TelegramCommandListener : IDisposable
{
    private static readonly TimeSpan ErrorLogInterval = TimeSpan.FromSeconds(60);

    private readonly HttpClient _http;
    private readonly Func<AppConfig> _configProvider;
    private readonly ActivityLogger _logger;
    private readonly IRemoteSystemController _system;
    private readonly TimeSpan _powerActionDelay;
    private readonly bool _isPreLogonMode;
    private readonly Func<string>? _userNameProvider;
    private readonly string? _offsetStoreDirectory;
    private readonly UnlockRateLimiter _unlockRateLimiter;
    private readonly Dictionary<string, DateTimeOffset> _pendingUnlockChats = new(StringComparer.OrdinalIgnoreCase);
    private readonly object _syncLock = new();

    private CancellationTokenSource? _cts;
    private string _activeBotToken = string.Empty;
    private string _commandsRegisteredToken = string.Empty;
    private readonly string? _configuredBotUsername;
    private volatile string? _botUsername;
    private long _lastUpdateOffset;
    private string? _lastPollErrorKey;
    private DateTime _lastPollErrorLoggedAt = DateTime.MinValue;

    public bool IsRunning => _cts is not null;
    public bool HasError { get; private set; }
    public string StatusText { get; private set; } = "Đang tắt";
    public string? LastDetectedPrivateChatId { get; private set; }

    public event Action? StatusChanged;

    public TelegramCommandListener(
        Func<AppConfig> configProvider,
        AutomationOrchestrator orchestrator,
        ActivityLogger logger,
        HttpClient? httpClient = null,
        IRemoteSystemController? systemController = null,
        TimeSpan? powerActionDelay = null,
        string? botUsername = null,
        bool isPreLogonMode = false,
        Func<string>? userNameProvider = null,
        string? offsetStoreDirectory = null,
        UnlockRateLimiter? unlockRateLimiter = null)
    {
        _ = orchestrator;
        _configProvider = configProvider;
        _logger = logger;
        _http = httpClient ?? new HttpClient { Timeout = TimeSpan.FromSeconds(35) };
        _system = systemController ?? new WindowsRemoteSystemController();
        _powerActionDelay = powerActionDelay ?? TimeSpan.FromSeconds(2);
        _configuredBotUsername = string.IsNullOrWhiteSpace(botUsername)
            ? null
            : botUsername.Trim().TrimStart('@');
        _botUsername = _configuredBotUsername;
        _isPreLogonMode = isPreLogonMode;
        _userNameProvider = userNameProvider;
        _offsetStoreDirectory = string.IsNullOrWhiteSpace(offsetStoreDirectory) ? null : offsetStoreDirectory.Trim();
        _unlockRateLimiter = unlockRateLimiter ?? new UnlockRateLimiter();
    }

    public void SyncState()
    {
        var cfg = _configProvider();
        string token = (cfg.Telegram.BotToken ?? string.Empty).Trim();
        bool shouldRun = cfg.Telegram.Enabled &&
                         cfg.Telegram.EnableRemoteCommands &&
                         !string.IsNullOrWhiteSpace(token);

        bool notifyStatus = false;

        lock (_syncLock)
        {
            if (shouldRun)
            {
                if (_cts is null || !string.Equals(_activeBotToken, token, StringComparison.Ordinal))
                {
                    if (_cts is not null)
                    {
                        _cts.Cancel();
                        _cts.Dispose();
                        _cts = null;
                    }

                    _lastUpdateOffset = !string.IsNullOrWhiteSpace(_offsetStoreDirectory)
                        ? RemoteAgentCoordinator.LoadUpdateOffset(_offsetStoreDirectory, token)
                        : 0;
                    _lastPollErrorKey = null;
                    _lastPollErrorLoggedAt = DateTime.MinValue;
                    _commandsRegisteredToken = string.Empty;
                    _botUsername = _configuredBotUsername;
                    _activeBotToken = token;
                    _cts = new CancellationTokenSource();

                    notifyStatus = SetStatusLocked("Đang kết nối lắng nghe lệnh...", hasError: false);
                    var loopToken = _cts.Token;
                    _ = PollLoopAsync(loopToken);

                    var allowed = GetAuthorizedChatIds(cfg.Telegram, cfg.RemoteUnlock);
                    _logger.Info(LogCategory.Telegram, allowed.Count > 0
                        ? $"Đã bật lắng nghe lệnh điều khiển từ xa qua Telegram (Chat ID được phép: {string.Join(", ", allowed)})."
                        : "Đã bật lắng nghe lệnh điều khiển từ xa qua Telegram (Cảnh báo: chưa có Chat ID nào được phép ra lệnh).");
                }
            }
            else if (_cts is not null)
            {
                _cts.Cancel();
                _cts.Dispose();
                _cts = null;
                _activeBotToken = string.Empty;
                _commandsRegisteredToken = string.Empty;
                _botUsername = _configuredBotUsername;
                _lastPollErrorKey = null;
                notifyStatus = SetStatusLocked("Đang tắt", hasError: false);
                _logger.Info(LogCategory.Telegram, "Đã tắt lắng nghe lệnh Telegram từ xa.");
            }
        }

        if (notifyStatus)
        {
            StatusChanged?.Invoke();
        }
    }

    /// <summary>
    /// Stops polling immediately without touching configuration flags (used during session lease handoff).
    /// </summary>
    public void Stop(string? statusText = null)
    {
        bool notifyStatus = false;

        lock (_syncLock)
        {
            if (_cts is not null)
            {
                _cts.Cancel();
                _cts.Dispose();
                _cts = null;
                _activeBotToken = string.Empty;
                _commandsRegisteredToken = string.Empty;
                _botUsername = _configuredBotUsername;
                _lastPollErrorKey = null;
                notifyStatus = SetStatusLocked(statusText ?? "Đang tắt", hasError: false);
            }
            else if (!string.IsNullOrWhiteSpace(statusText))
            {
                notifyStatus = SetStatusLocked(statusText, hasError: false);
            }
        }

        if (notifyStatus)
        {
            StatusChanged?.Invoke();
        }
    }

    public void ReloadPersistedOffset()
    {
        if (string.IsNullOrWhiteSpace(_offsetStoreDirectory))
        {
            return;
        }

        lock (_syncLock)
        {
            if (!string.IsNullOrWhiteSpace(_activeBotToken))
            {
                long persisted = RemoteAgentCoordinator.LoadUpdateOffset(_offsetStoreDirectory, _activeBotToken);
                if (persisted > _lastUpdateOffset)
                {
                    _lastUpdateOffset = persisted;
                }
            }
        }
    }

    public async Task ProcessUpdateJsonAsync(string jsonBody, AppConfig config, CancellationToken ct = default)
    {
        using var doc = JsonDocument.Parse(jsonBody);
        if (!doc.RootElement.TryGetProperty("ok", out var okEl) || !okEl.GetBoolean()) return;
        if (!doc.RootElement.TryGetProperty("result", out var updates) || updates.ValueKind != JsonValueKind.Array) return;

        var allowedIds = GetAuthorizedChatIds(config.Telegram, config.RemoteUnlock);
        long initialOffset = _lastUpdateOffset;

        try
        {
            foreach (var update in updates.EnumerateArray())
            {
                if (update.TryGetProperty("update_id", out var uid))
                {
                    _lastUpdateOffset = Math.Max(_lastUpdateOffset, uid.GetInt64() + 1);
                }

                if (update.TryGetProperty("callback_query", out var cb))
                {
                    await HandleCallbackQueryAsync(cb, allowedIds, config, ct).ConfigureAwait(false);
                    continue;
                }

                if (!update.TryGetProperty("message", out var msg)) continue;
                if (!msg.TryGetProperty("chat", out var chat) || !chat.TryGetProperty("id", out var idEl)) continue;
                if (!msg.TryGetProperty("text", out var textEl)) continue;

                string text = (textEl.GetString() ?? string.Empty).Trim();
                if (string.IsNullOrWhiteSpace(text)) continue;

                string chatId = idEl.ToString();
                int? threadId = ExtractThreadId(msg);
                string chatType = chat.TryGetProperty("type", out var typeEl)
                    ? (typeEl.GetString() ?? "private").Trim().ToLowerInvariant()
                    : "private";
                long? messageId = msg.TryGetProperty("message_id", out var midEl) &&
                                  midEl.ValueKind == JsonValueKind.Number &&
                                  midEl.TryGetInt64(out long mid) &&
                                  mid > 0
                    ? mid
                    : null;
                string token = config.Telegram.BotToken.Trim();

                if (!text.StartsWith('/'))
                {
                    if (allowedIds.Count > 0 &&
                        allowedIds.Contains(chatId, StringComparer.OrdinalIgnoreCase) &&
                        TryConsumePendingUnlock(chatId))
                    {
                        if (messageId.HasValue)
                        {
                            await DeleteMessageAsync(token, chatId, messageId, ct).ConfigureAwait(false);
                        }

                        var unlockResp = HandleUnlockCommand(text, chatId, threadId, chatType, config, ct);
                        _logger.Info(LogCategory.Telegram, $"Nhận mã /unlock qua menu nút bấm từ Chat ID {chatId}.");
                        await SendCommandResponseAsync(token, chatId, threadId, "/unlock", unlockResp, ct).ConfigureAwait(false);
                    }
                    continue;
                }

                int spaceIdx = text.IndexOfAny(new[] { ' ', '\t', '\r', '\n' });
                string rawCmd = spaceIdx >= 0 ? text[..spaceIdx] : text;
                string args = spaceIdx >= 0 ? text[(spaceIdx + 1)..].Trim() : string.Empty;
                int atIdx = rawCmd.IndexOf('@');
                if (atIdx >= 0)
                {
                    string targetBot = rawCmd[(atIdx + 1)..].Trim();
                    string? ownBot = _botUsername;
                    if (!string.IsNullOrWhiteSpace(targetBot) &&
                        !string.IsNullOrWhiteSpace(ownBot) &&
                        !string.Equals(targetBot, ownBot, StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }
                }

                string cmd = (atIdx >= 0 ? rawCmd[..atIdx] : rawCmd).ToLowerInvariant();
                if (string.IsNullOrWhiteSpace(cmd)) continue;

                if (allowedIds.Count == 0)
                {
                    _logger.Warning(LogCategory.Telegram, $"Bỏ qua lệnh '{cmd}' từ Chat ID {chatId} vì chưa cấu hình Chat ID được phép.");
                    continue;
                }

                if (!allowedIds.Contains(chatId, StringComparer.OrdinalIgnoreCase))
                {
                    if (string.Equals(chatType, "private", StringComparison.OrdinalIgnoreCase))
                    {
                        RecordDetectedPrivateChatId(chatId);
                    }
                    _logger.Warning(LogCategory.Telegram, $"Bỏ qua lệnh '{cmd}' từ Chat ID {chatId} (chỉ cho phép: {string.Join(", ", allowedIds)}). Nếu muốn ra lệnh từ chat này, hãy thêm {chatId} vào ô 'Chat ID được phép ra lệnh'.");
                    continue;
                }

                ClearPendingUnlock(chatId);

                if (cmd == "/unlock" && !string.IsNullOrWhiteSpace(args) && messageId.HasValue)
                {
                    await DeleteMessageAsync(token, chatId, messageId, ct).ConfigureAwait(false);
                }

                string? senderUserId = ExtractSenderUserId(msg);
                var response = await ExecuteCommandAsync(cmd, args, chatId, threadId, chatType, config, ct, allowedIds, senderUserId).ConfigureAwait(false);
                if (response is null) continue;

                _logger.Info(LogCategory.Telegram, $"Nhận lệnh {cmd} từ Chat ID {chatId}{(threadId.HasValue ? $" (Topic #{threadId.Value})" : "")}.");

                await SendCommandResponseAsync(token, chatId, threadId, cmd, response, ct).ConfigureAwait(false);
            }
        }
        finally
        {
            if (_lastUpdateOffset > initialOffset && !string.IsNullOrWhiteSpace(_offsetStoreDirectory))
            {
                RemoteAgentCoordinator.SaveUpdateOffset(_offsetStoreDirectory, config.Telegram.BotToken, _lastUpdateOffset);
            }
        }
    }

    private static int? ExtractThreadId(JsonElement msg)
    {
        int? threadId = msg.TryGetProperty("message_thread_id", out var mtEl) &&
                        mtEl.ValueKind == JsonValueKind.Number &&
                        mtEl.TryGetInt32(out int tid) &&
                        tid > 0
            ? tid
            : null;
        if (msg.TryGetProperty("is_topic_message", out var isTopicEl) &&
            isTopicEl.ValueKind == JsonValueKind.False)
        {
            threadId = null;
        }
        return threadId;
    }

    private async Task HandleCallbackQueryAsync(
        JsonElement cb,
        IReadOnlyList<string> allowedIds,
        AppConfig config,
        CancellationToken ct)
    {
        if (!cb.TryGetProperty("id", out var cbIdEl)) return;
        string callbackQueryId = cbIdEl.GetString() ?? string.Empty;
        if (string.IsNullOrWhiteSpace(callbackQueryId)) return;

        string data = cb.TryGetProperty("data", out var dataEl) ? (dataEl.GetString() ?? string.Empty).Trim() : string.Empty;
        if (!data.StartsWith("wp:", StringComparison.Ordinal)) return;

        if (!cb.TryGetProperty("message", out var msg)) return;
        if (!msg.TryGetProperty("chat", out var chat) || !chat.TryGetProperty("id", out var idEl)) return;

        string chatId = idEl.ToString();
        int? threadId = ExtractThreadId(msg);
        string chatType = chat.TryGetProperty("type", out var typeEl)
            ? (typeEl.GetString() ?? "private").Trim().ToLowerInvariant()
            : "private";
        long? messageId = msg.TryGetProperty("message_id", out var midEl) &&
                          midEl.ValueKind == JsonValueKind.Number &&
                          midEl.TryGetInt64(out long mid) &&
                          mid > 0
            ? mid
            : null;

        string token = (config.Telegram.BotToken ?? string.Empty).Trim();

        if (allowedIds.Count == 0)
        {
            _logger.Warning(LogCategory.Telegram, $"Bỏ qua thao tác nút '{data}' từ Chat ID {chatId} vì chưa cấu hình Chat ID được phép.");
            await AnswerCallbackQueryAsync(token, callbackQueryId, "Chưa cấu hình Chat ID được phép.", showAlert: true, ct).ConfigureAwait(false);
            return;
        }

        if (!allowedIds.Contains(chatId, StringComparer.OrdinalIgnoreCase))
        {
            _logger.Warning(LogCategory.Telegram, $"Bỏ qua thao tác nút '{data}' từ Chat ID {chatId} (chỉ cho phép: {string.Join(", ", allowedIds)}).");
            await AnswerCallbackQueryAsync(token, callbackQueryId, "Chat này không được phép ra lệnh.", showAlert: true, ct).ConfigureAwait(false);
            return;
        }

        if (string.Equals(data, "wp:dismiss", StringComparison.Ordinal))
        {
            await AnswerCallbackQueryAsync(token, callbackQueryId, "Đã hủy.", showAlert: false, ct).ConfigureAwait(false);
            await DeleteMessageAsync(token, chatId, messageId, ct).ConfigureAwait(false);
            return;
        }

        string toastText = "Đang xử lý...";
        CommandResponse? response = null;

        switch (data)
        {
            case "wp:confirm_restart":
                toastText = "Xác nhận khởi động lại";
                response = new CommandResponse(
                    "⚠️ <b>Xác nhận hẹn giờ khởi động lại máy?</b>",
                    ReplyMarkup: new
                    {
                        inline_keyboard = new object[]
                        {
                            new object[]
                            {
                                new { text = "✅ Khởi động lại (30s)", callback_data = "wp:restart:30" },
                                new { text = "⚡ Ngay (5s)", callback_data = "wp:restart:now" }
                            },
                            new object[]
                            {
                                new { text = "↩️ Hủy", callback_data = "wp:dismiss" }
                            }
                        }
                    });
                break;

            case "wp:restart:30":
                toastText = "Đang hẹn giờ khởi động lại (30s)...";
                response = await ExecuteCommandAsync("/restart", "30", chatId, threadId, "private", config, ct).ConfigureAwait(false);
                break;

            case "wp:restart:now":
                toastText = "Đang khởi động lại (5s)...";
                response = await ExecuteCommandAsync("/restart", "now", chatId, threadId, "private", config, ct).ConfigureAwait(false);
                break;

            case "wp:menu":
            case "wp:pc":
                toastText = "Mở bảng điều khiển";
                response = await ExecuteCommandAsync("/pc", string.Empty, chatId, threadId, "private", config, ct).ConfigureAwait(false);
                break;

            case "wp:unlock":
            {
                var unlockCfg = config.RemoteUnlock;
                if (!unlockCfg.Enabled)
                {
                    toastText = "Mở khóa đang tắt";
                    response = new CommandResponse(
                        "🔒 Tính năng mở khóa từ xa (<code>/unlock</code>) hiện đang tắt. Hãy bật trong tab <b>Thông báo &amp; Kênh → Điều khiển từ xa</b> trên WinPilot.");
                    break;
                }

                if (!string.Equals(chatType, "private", StringComparison.OrdinalIgnoreCase) && !unlockCfg.AllowInGroupChats)
                {
                    string? senderUserId = ExtractSenderUserId(cb);
                    toastText = "Chỉ dùng trong Chat riêng";
                    _logger.Warning(LogCategory.Telegram, $"Từ chối nút wp:unlock từ {chatType} chat {chatId} vì chỉ cho phép trong chat riêng.");
                    response = new CommandResponse(BuildPrivateChatRequiredMessage(chatId, senderUserId, allowedIds));
                    break;
                }

                if (string.IsNullOrWhiteSpace(unlockCfg.PasscodeHash))
                {
                    toastText = "Chưa đặt mã mở khóa";
                    response = new CommandResponse("⚠️ Chưa thiết lập mã mở khóa Telegram trên WinPilot.");
                    break;
                }

                var (allowed, remainingLockout) = _unlockRateLimiter.CheckAllowed();
                if (!allowed)
                {
                    int mins = Math.Max(1, (int)Math.Ceiling(remainingLockout.TotalMinutes));
                    toastText = "Đang tạm khóa";
                    response = new CommandResponse(
                        $"🚫 Lệnh <code>/unlock</code> đang bị tạm khóa do nhập sai nhiều lần. Vui lòng thử lại sau khoảng <b>{mins} phút</b>.");
                    break;
                }

                SetPendingUnlock(chatId, TimeSpan.FromMinutes(2));
                toastText = "Nhập mã mở khóa...";
                response = new CommandResponse(
                    "🔐 <b>Nhập mã mở khóa Windows</b> (trong 2 phút):\n<i>(Tin nhắn chứa mã sẽ được Bot tự động xóa ngay sau khi nhận.)</i>",
                    ReplyMarkup: new
                    {
                        force_reply = true,
                        selective = true,
                        input_field_placeholder = "Nhập mã mở khóa..."
                    });
                break;
            }

            case "wp:status":
            case "wp:sys":
            case "wp:ip":
            case "wp:ping":
            case "wp:screen":
            case "wp:logs":
            case "wp:id":
            case "wp:help":
            case "wp:lock":
            case "wp:sleep":
            case "wp:cancel":
            {
                string slashCmd = "/" + data[3..];
                toastText = $"Đang chạy {slashCmd}...";
                response = await ExecuteCommandAsync(slashCmd, string.Empty, chatId, threadId, "private", config, ct).ConfigureAwait(false);
                break;
            }

            default:
                await AnswerCallbackQueryAsync(token, callbackQueryId, "Thao tác không hợp lệ.", showAlert: false, ct).ConfigureAwait(false);
                return;
        }

        await AnswerCallbackQueryAsync(token, callbackQueryId, toastText, showAlert: false, ct).ConfigureAwait(false);
        if (response is null) return;

        _logger.Info(LogCategory.Telegram, $"Nhận thao tác nút {data} từ Chat ID {chatId}{(threadId.HasValue ? $" (Topic #{threadId.Value})" : "")}.");
        await SendCommandResponseAsync(token, chatId, threadId, data, response, ct).ConfigureAwait(false);
    }

    private async Task SendCommandResponseAsync(
        string token,
        string chatId,
        int? threadId,
        string commandLabel,
        CommandResponse response,
        CancellationToken ct)
    {
        if (response.PhotoPng is { Length: > 0 })
        {
            await SendPhotoAsync(token, chatId, threadId, response.PhotoPng, response.Text, ct).ConfigureAwait(false);
        }
        else if (!string.IsNullOrWhiteSpace(response.Text))
        {
            await SendReplyAsync(token, chatId, threadId, response.Text, ct, response.ReplyMarkup).ConfigureAwait(false);
        }

        if (response.PostReplyAction is not null)
        {
            try
            {
                await response.PostReplyAction().ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                // Listener stopping.
            }
            catch (Exception ex)
            {
                _logger.Warning(LogCategory.Telegram, $"Lỗi thực thi tác vụ sau lệnh {commandLabel}: {ex.Message}");
            }
        }
    }

    public static IReadOnlyList<string> GetAuthorizedChatIds(TelegramSettings tg) =>
        GetAuthorizedChatIds(tg, null);

    public static IReadOnlyList<string> GetAuthorizedChatIds(TelegramSettings tg, RemoteUnlockSettings? unlock)
    {
        string raw = string.IsNullOrWhiteSpace(tg.AllowedCommandChatIds) ? tg.GetEffectiveChatIds() : tg.AllowedCommandChatIds;
        var list = TelegramNotificationService.ParseChatTargets(raw)
            .Select(t => t.ChatId);

        if (!string.IsNullOrWhiteSpace(unlock?.PrivateChatId))
        {
            list = list.Concat(
                TelegramNotificationService.ParseChatTargets(unlock.PrivateChatId)
                    .Select(t => t.ChatId));
        }

        return list
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    private async Task<CommandResponse?> ExecuteCommandAsync(
        string cmd,
        string args,
        string chatId,
        int? threadId,
        string chatType,
        AppConfig config,
        CancellationToken ct,
        IReadOnlyList<string>? allowedIds = null,
        string? senderUserId = null)
    {
        switch (cmd)
        {
            case "/ping":
            {
                string modeSuffix = _isPreLogonMode ? " (🔒 Chế độ trước mở khóa)" : string.Empty;
                return new CommandResponse(
                    $"🏓 <b>Pong!</b> <code>{WebUtility.HtmlEncode(Environment.MachineName)}</code> đang online lúc <b>{DateTime.Now:HH:mm:ss}</b>{modeSuffix}.");
            }

            case "/id":
                return new CommandResponse(threadId.HasValue
                    ? $"🆔 <b>Thông tin hội thoại hiện tại</b>\n" +
                      $"• Chat ID: <code>{chatId}</code>\n" +
                      $"• Topic ID: <code>{threadId.Value}</code>\n" +
                      $"• Dạng gộp: <code>{chatId}:{threadId.Value}</code>"
                    : $"🆔 <b>Thông tin hội thoại hiện tại</b>\n" +
                      $"• Chat ID: <code>{chatId}</code>\n" +
                      $"• Topic ID: <i>Không có (chat riêng hoặc General)</i>");

            case "/status":
                return new CommandResponse(await BuildStatusMessageAsync(ct).ConfigureAwait(false));

            case "/sys":
                return new CommandResponse(await BuildSysMessageAsync(ct).ConfigureAwait(false));

            case "/ip":
                return new CommandResponse(await BuildIpMessageAsync(ct).ConfigureAwait(false));

            case "/logs":
                return new CommandResponse(BuildLogsMessage(args));

            case "/screen":
            case "/screenshot":
            {
                byte[]? png = await Task.Run(_system.CaptureScreenPng, ct).ConfigureAwait(false);
                if (png is { Length: > 0 })
                {
                    return new CommandResponse(
                        $"📸 Ảnh màn hình <code>{WebUtility.HtmlEncode(Environment.MachineName)}</code> lúc <b>{DateTime.Now:HH:mm:ss}</b>",
                        PhotoPng: png);
                }

                return new CommandResponse("⚠️ Không thể chụp màn hình (có thể máy đang khóa màn hình hoặc không có desktop hoạt động).");
            }

            case "/lock":
            {
                if (_isPreLogonMode)
                {
                    return new CommandResponse("🔒 Máy đang ở màn hình khóa (chưa mở khóa Windows).");
                }

                var (_, detail) = await Task.Run(_system.LockWorkstation, ct).ConfigureAwait(false);
                return new CommandResponse(WebUtility.HtmlEncode(detail));
            }

            case "/unlock":
                return HandleUnlockCommand(args, chatId, threadId, chatType, config, ct, allowedIds, senderUserId);

            case "/sleep":
                return new CommandResponse(
                    "🌙 Đang đưa máy vào chế độ Ngủ (Sleep)...",
                    PostReplyAction: async () =>
                    {
                        if (_powerActionDelay > TimeSpan.Zero)
                        {
                            await Task.Delay(_powerActionDelay, ct).ConfigureAwait(false);
                        }
                        var (ok, detail) = _system.Sleep();
                        if (!ok)
                        {
                            _logger.Warning(LogCategory.Telegram, $"Lỗi lệnh /sleep: {detail}");
                            string botToken = (_configProvider().Telegram.BotToken ?? string.Empty).Trim();
                            if (!string.IsNullOrWhiteSpace(botToken))
                            {
                                await SendReplyAsync(botToken, chatId, threadId, WebUtility.HtmlEncode(detail), ct).ConfigureAwait(false);
                            }
                        }
                    });

            case "/restart":
            case "/reboot":
                return new CommandResponse(HandleScheduledPowerCommand(restart: true, args));

            case "/cancel":
            {
                var (_, detail) = _system.CancelScheduledPowerAction();
                return new CommandResponse(WebUtility.HtmlEncode(detail));
            }

            case "/pc":
            case "/menu":
                return BuildControlPanelResponse();

            case "/help":
            case "/start":
                return new CommandResponse(BuildHelpMessage());

            default:
                return null;
        }
    }

    private string ResolveUserName()
    {
        string? provided = _userNameProvider?.Invoke();
        return string.IsNullOrWhiteSpace(provided) ? Environment.UserName : provided.Trim();
    }

    private async Task<string> BuildStatusMessageAsync(CancellationToken ct)
    {
        var metrics = await Task.Run(_system.GetSystemMetrics, ct).ConfigureAwait(false);
        string uptime = TemplateRenderer.FormatUptime(TimeSpan.FromMilliseconds(Environment.TickCount64));
        string effectiveUser = ResolveUserName();

        var sb = new StringBuilder();
        sb.AppendLine(_isPreLogonMode
            ? "🟢 <b>WinPilot đang hoạt động</b> <i>(🔒 Chế độ trước mở khóa)</i>"
            : "🟢 <b>WinPilot đang hoạt động</b>");
        sb.AppendLine($"• Máy: <code>{WebUtility.HtmlEncode(Environment.MachineName)}</code> ({WebUtility.HtmlEncode(effectiveUser)})");
        sb.AppendLine($"• IP LAN: <code>{WebUtility.HtmlEncode(TemplateRenderer.GetLocalIPv4())}</code>");
        sb.AppendLine($"• Tailscale: <code>{WebUtility.HtmlEncode(TemplateRenderer.GetTailscaleIPv4())}</code>");
        sb.AppendLine($"• Uptime: <code>{uptime}</code>");
        sb.Append($"• CPU: <b>{metrics.CpuUsagePercent}%</b> · RAM: <b>{metrics.UsedRamMb:N0}/{metrics.TotalRamMb:N0} MB ({metrics.RamUsagePercent}%)</b>");
        if (metrics.Drives.Count > 0)
        {
            var d = metrics.Drives[0];
            sb.Append($"\n• Ổ {WebUtility.HtmlEncode(d.Name)}: còn <b>{d.FreeGb:0.0} GB</b> / {d.TotalGb:0.0} GB");
        }
        return sb.ToString();
    }

    private async Task<string> BuildSysMessageAsync(CancellationToken ct)
    {
        var metrics = await Task.Run(_system.GetSystemMetrics, ct).ConfigureAwait(false);
        string? wifi = await Task.Run(ConditionEvaluator.GetCurrentWifiSsid, ct).ConfigureAwait(false);
        string uptime = TemplateRenderer.FormatUptime(TimeSpan.FromMilliseconds(Environment.TickCount64));
        string effectiveUser = ResolveUserName();
        string preLogonNote = _isPreLogonMode ? " — chưa đăng nhập" : string.Empty;

        var sb = new StringBuilder();
        sb.AppendLine("💻 <b>Chi tiết hệ thống</b>");
        sb.AppendLine($"• Thiết bị: <code>{WebUtility.HtmlEncode(Environment.MachineName)}</code> ({WebUtility.HtmlEncode(effectiveUser)}{preLogonNote})");
        sb.AppendLine($"• HĐH: <code>{WebUtility.HtmlEncode(Environment.OSVersion.VersionString)}</code>");
        sb.AppendLine($"• Uptime: <code>{uptime}</code>");
        sb.AppendLine($"• CPU: <b>{metrics.CpuUsagePercent}%</b>");
        sb.AppendLine($"• RAM: <b>{metrics.UsedRamMb:N0} / {metrics.TotalRamMb:N0} MB ({metrics.RamUsagePercent}%)</b>");
        sb.AppendLine($"• Tiến trình: <b>{metrics.ProcessCount}</b>");
        sb.AppendLine($"• Wi-Fi: <code>{WebUtility.HtmlEncode(string.IsNullOrWhiteSpace(wifi) ? "Không có / Dây LAN" : wifi)}</code>");
        sb.AppendLine($"• IP LAN: <code>{WebUtility.HtmlEncode(TemplateRenderer.GetLocalIPv4())}</code>");
        sb.AppendLine($"• Tailscale: <code>{WebUtility.HtmlEncode(TemplateRenderer.GetTailscaleIPv4())}</code>");
        if (metrics.Drives.Count > 0)
        {
            sb.AppendLine("• <b>Ổ đĩa:</b>");
            foreach (var d in metrics.Drives)
            {
                sb.AppendLine($"  - <code>{WebUtility.HtmlEncode(d.Name)}</code>: còn <b>{d.FreeGb:0.0} GB</b> / {d.TotalGb:0.0} GB");
            }
        }
        return sb.ToString().TrimEnd();
    }

    private async Task<string> BuildIpMessageAsync(CancellationToken ct)
    {
        string localIp = TemplateRenderer.GetLocalIPv4();
        string tailscaleIp = TemplateRenderer.GetTailscaleIPv4();
        string? wifi = await Task.Run(ConditionEvaluator.GetCurrentWifiSsid, ct).ConfigureAwait(false);
        string publicIp = await FetchPublicIpAsync(ct).ConfigureAwait(false);

        return $"🌐 <b>Thông tin mạng — {WebUtility.HtmlEncode(Environment.MachineName)}</b>\n" +
               $"• Wi-Fi SSID: <code>{WebUtility.HtmlEncode(string.IsNullOrWhiteSpace(wifi) ? "Không có / Dây LAN" : wifi)}</code>\n" +
               $"• IP nội bộ (LAN): <code>{WebUtility.HtmlEncode(localIp)}</code>\n" +
               $"• IP Tailscale: <code>{WebUtility.HtmlEncode(tailscaleIp)}</code>\n" +
               $"• IP Public: <code>{WebUtility.HtmlEncode(publicIp)}</code>";
    }

    private async Task<string> FetchPublicIpAsync(CancellationToken ct)
    {
        try
        {
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(TimeSpan.FromSeconds(3));
            string ip = (await _http.GetStringAsync("https://api.ipify.org", timeoutCts.Token).ConfigureAwait(false)).Trim();
            return IPAddress.TryParse(ip, out _) ? ip : "Không lấy được";
        }
        catch
        {
            return "Không lấy được";
        }
    }

    private string BuildLogsMessage(string args)
    {
        int count = 10;
        if (!string.IsNullOrWhiteSpace(args) && int.TryParse(args.Split(' ')[0], out int parsed))
        {
            count = Math.Clamp(parsed, 1, 25);
        }

        var snapshot = _logger.GetSnapshot();
        if (snapshot.Count == 0)
        {
            return "📋 Nhật ký hoạt động hiện đang trống.";
        }

        var recent = snapshot.Skip(Math.Max(0, snapshot.Count - count)).ToList();
        var sb = new StringBuilder();
        sb.AppendLine($"📋 <b>{recent.Count} dòng nhật ký gần nhất:</b>");
        foreach (var entry in recent)
        {
            string line = $"<code>[{entry.FormattedTimestamp}] [{entry.Level}] [{entry.Category}]</code> {WebUtility.HtmlEncode(entry.Message)}";
            if (sb.Length + line.Length + 1 > 3600)
            {
                sb.AppendLine("<i>... (đã rút gọn do vượt giới hạn ký tự)</i>");
                break;
            }
            sb.AppendLine(line);
        }

        return sb.ToString().TrimEnd();
    }

    private CommandResponse HandleUnlockCommand(
        string args,
        string chatId,
        int? threadId,
        string chatType,
        AppConfig config,
        CancellationToken ct,
        IReadOnlyList<string>? allowedIds = null,
        string? senderUserId = null)
    {
        var unlockCfg = config.RemoteUnlock;
        if (!unlockCfg.Enabled)
        {
            return new CommandResponse(
                "🔒 Tính năng mở khóa từ xa (<code>/unlock</code>) hiện đang tắt. Hãy bật trong tab <b>Thông báo &amp; Kênh → Điều khiển từ xa</b> trên WinPilot.");
        }

        if (!string.Equals(chatType, "private", StringComparison.OrdinalIgnoreCase) && !unlockCfg.AllowInGroupChats)
        {
            _logger.Warning(LogCategory.Telegram, $"Từ chối /unlock từ {chatType} chat {chatId} vì chỉ cho phép trong chat riêng.");
            return new CommandResponse(BuildPrivateChatRequiredMessage(chatId, senderUserId, allowedIds ?? GetAuthorizedChatIds(config.Telegram, config.RemoteUnlock)));
        }

        if (string.IsNullOrWhiteSpace(unlockCfg.PasscodeHash))
        {
            return new CommandResponse("⚠️ Chưa thiết lập mã mở khóa Telegram trên WinPilot.");
        }

        string passcode = (args ?? string.Empty).Trim();
        if (string.IsNullOrWhiteSpace(passcode))
        {
            return new CommandResponse("Cú pháp: <code>/unlock &lt;mã mở khóa&gt;</code>\n<i>(Tin nhắn chứa mã sẽ được Bot tự động xóa ngay sau khi nhận.)</i>");
        }

        var (allowed, remainingLockout) = _unlockRateLimiter.CheckAllowed();
        if (!allowed)
        {
            int mins = Math.Max(1, (int)Math.Ceiling(remainingLockout.TotalMinutes));
            return new CommandResponse($"🚫 Lệnh <code>/unlock</code> đang bị tạm khóa do nhập sai nhiều lần. Vui lòng thử lại sau khoảng <b>{mins} phút</b>.");
        }

        if (!UnlockPasscodeHasher.Verify(passcode, unlockCfg.PasscodeHash))
        {
            var (justLockedOut, remainingAttempts, lockoutDuration) = _unlockRateLimiter.RecordFailure();
            _logger.Warning(LogCategory.Telegram, $"Nhập sai mã /unlock từ Chat ID {chatId} (còn {remainingAttempts} lần thử).");

            if (justLockedOut)
            {
                int mins = Math.Max(1, (int)Math.Ceiling(lockoutDuration.TotalMinutes));
                return new CommandResponse($"🚨 <b>Cảnh báo bảo mật:</b> Nhập sai mã mở khóa quá nhiều lần! Tính năng <code>/unlock</code> đã bị tạm khóa trong <b>{mins} phút</b>.");
            }

            return new CommandResponse($"❌ Sai mã mở khóa (còn <b>{remainingAttempts}</b> lần thử).");
        }

        _unlockRateLimiter.Reset();

        return new CommandResponse(
            "🔓 Đang xác thực và mở khóa màn hình Windows...",
            PostReplyAction: async () =>
            {
                var (ok, detail) = await _system.UnlockWorkstationAsync(passcode, ct).ConfigureAwait(false);
                if (ok)
                {
                    _logger.Success(LogCategory.Telegram, $"Đã thực thi /unlock thành công cho Chat ID {chatId}.");
                }
                else
                {
                    _logger.Warning(LogCategory.Telegram, $"Lỗi thực thi /unlock cho Chat ID {chatId}: {detail}");
                }

                string botToken = (_configProvider().Telegram.BotToken ?? string.Empty).Trim();
                if (!string.IsNullOrWhiteSpace(botToken))
                {
                    await SendReplyAsync(botToken, chatId, threadId, WebUtility.HtmlEncode(detail), ct).ConfigureAwait(false);
                }
            });
    }

    private string HandleScheduledPowerCommand(bool restart, string args)
    {
        int delaySeconds = 30;
        if (!string.IsNullOrWhiteSpace(args))
        {
            string token = args.Split(' ', StringSplitOptions.RemoveEmptyEntries)[0];
            if (token.Equals("now", StringComparison.OrdinalIgnoreCase))
            {
                delaySeconds = 5;
            }
            else if (int.TryParse(token, out int parsed) && parsed > 0)
            {
                delaySeconds = Math.Clamp(parsed, 5, 86400);
            }
            else
            {
                string cmdName = restart ? "/restart" : "/shutdown";
                return $"Cú pháp: <code>{cmdName} [giây | now]</code> (mặc định 30s, tối thiểu 5s).";
            }
        }

        var (_, detail) = _system.SchedulePowerAction(restart, delaySeconds);
        return WebUtility.HtmlEncode(detail);
    }

    private CommandResponse BuildControlPanelResponse()
    {
        string subtitle = _isPreLogonMode
            ? "<i>🔒 Đang chạy ở màn hình khóa (chưa mở khóa)</i>\nChọn thao tác bên dưới:"
            : "Chọn thao tác bên dưới:";

        return new(
            $"🖥️ <b>Bảng điều khiển WinPilot — <code>{WebUtility.HtmlEncode(Environment.MachineName)}</code></b>\n{subtitle}",
            ReplyMarkup: new
            {
                inline_keyboard = new object[]
                {
                    new object[]
                    {
                        new { text = "📊 Status", callback_data = "wp:status" },
                        new { text = "💻 Sys", callback_data = "wp:sys" },
                        new { text = "🌐 IP", callback_data = "wp:ip" },
                        new { text = "📸 Screen", callback_data = "wp:screen" }
                    },
                    new object[]
                    {
                        new { text = "🏓 Ping", callback_data = "wp:ping" },
                        new { text = "📋 Logs", callback_data = "wp:logs" },
                        new { text = "🆔 ID", callback_data = "wp:id" },
                        new { text = "❓ Help", callback_data = "wp:help" }
                    },
                    new object[]
                    {
                        new { text = "🔒 Lock", callback_data = "wp:lock" },
                        new { text = "🔓 Unlock", callback_data = "wp:unlock" },
                        new { text = "🌙 Sleep", callback_data = "wp:sleep" },
                        new { text = "🔄 Restart", callback_data = "wp:confirm_restart" }
                    },
                    new object[]
                    {
                        new { text = "❌ Hủy hẹn khởi động lại", callback_data = "wp:cancel" }
                    }
                }
            });
    }

    private static string BuildHelpMessage() =>
        "<b>Lệnh điều khiển WinPilot:</b>\n\n" +
        "/pc (hoặc /menu) — Mở bảng nút bấm điều khiển nhanh (gọn cho Group)\n\n" +
        "<b>📊 Giám sát &amp; Hệ thống</b>\n" +
        "/status — Tổng quan CPU, RAM, ổ đĩa &amp; mạng\n" +
        "/sys — Chi tiết phần cứng, ổ đĩa &amp; mạng\n" +
        "/ip — IP LAN, Tailscale, Wi-Fi &amp; Public IP\n" +
        "/ping — Kiểm tra máy còn online\n" +
        "/screen — Chụp ảnh màn hình hiện tại\n" +
        "/logs [số] — Xem nhật ký gần nhất (mặc định 10)\n\n" +
        "<b>🔌 Nguồn &amp; Phiên Windows</b>\n" +
        "/lock — Khóa màn hình (Win+L)\n" +
        "/unlock &lt;mã&gt; — Mở khóa màn hình Windows (chỉ chat riêng)\n" +
        "/sleep — Đưa máy vào chế độ Ngủ (Sleep)\n" +
        "/restart [giây|now] — Hẹn giờ khởi động lại\n" +
        "/cancel — Hủy lịch khởi động lại máy\n\n" +
        "<b>ℹ️ Khác</b>\n" +
        "/id — Xem Chat ID &amp; Topic ID hiện tại";

    private async Task PollLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                var cfg = _configProvider();
                string token = (cfg.Telegram.BotToken ?? string.Empty).Trim();
                if (string.IsNullOrWhiteSpace(token))
                {
                    await Task.Delay(3000, ct).ConfigureAwait(false);
                    continue;
                }

                string url = $"https://api.telegram.org/bot{token}/getUpdates?offset={_lastUpdateOffset}&timeout=25";
                using var resp = await _http.GetAsync(url, ct).ConfigureAwait(false);
                string body = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);

                if (resp.IsSuccessStatusCode)
                {
                    _lastPollErrorKey = null;
                    if (!ct.IsCancellationRequested)
                    {
                        UpdateStatus("Đang lắng nghe lệnh", hasError: false);
                        if (!string.Equals(_commandsRegisteredToken, token, StringComparison.Ordinal))
                        {
                            _commandsRegisteredToken = token;
                            _ = RegisterBotCommandsAsync(token, ct);
                        }
                    }
                    await ProcessUpdateJsonAsync(body, cfg, ct).ConfigureAwait(false);
                }
                else
                {
                    string desc = ExtractTelegramError(body, resp.StatusCode);
                    string msg = resp.StatusCode switch
                    {
                        HttpStatusCode.Conflict when desc.Contains("webhook", StringComparison.OrdinalIgnoreCase) =>
                            "Lỗi 409 Conflict: Bot đang gắn Webhook ở nơi khác — không thể nhận lệnh qua getUpdates. Hãy tạo Bot riêng cho WinPilot hoặc gỡ Webhook.",
                        HttpStatusCode.Conflict =>
                            $"Lỗi 409 Conflict: Có nơi khác đang dùng chung Bot Token này ({desc}).",
                        HttpStatusCode.Unauthorized =>
                            $"Lỗi 401 Unauthorized: Bot Token không hợp lệ ({desc}).",
                        _ =>
                            $"Lỗi lắng nghe lệnh Telegram (HTTP {(int)resp.StatusCode}): {desc}"
                    };

                    if (!ct.IsCancellationRequested)
                    {
                        LogPollErrorRateLimited($"http:{(int)resp.StatusCode}:{desc}", msg);
                        UpdateStatus(msg, hasError: true);
                    }

                    int delayMs = resp.StatusCode == HttpStatusCode.Conflict ? 15000 : 5000;
                    await Task.Delay(delayMs, ct).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                string msg = $"Lỗi kết nối lắng nghe lệnh Telegram: {ex.Message}";
                if (!ct.IsCancellationRequested)
                {
                    LogPollErrorRateLimited($"ex:{ex.GetType().Name}:{ex.Message}", msg);
                    UpdateStatus(msg, hasError: true);
                }

                try { await Task.Delay(5000, ct).ConfigureAwait(false); } catch { break; }
            }
        }
    }

    private async Task RegisterBotCommandsAsync(string botToken, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(_botUsername))
        {
            try
            {
                string meUrl = $"https://api.telegram.org/bot{botToken}/getMe";
                using var meResp = await _http.GetAsync(meUrl, ct).ConfigureAwait(false);
                if (meResp.IsSuccessStatusCode)
                {
                    string meBody = await meResp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
                    using var meDoc = JsonDocument.Parse(meBody);
                    if (meDoc.RootElement.TryGetProperty("ok", out var okEl) &&
                        okEl.GetBoolean() &&
                        meDoc.RootElement.TryGetProperty("result", out var resEl) &&
                        resEl.TryGetProperty("username", out var userEl))
                    {
                        string? uname = userEl.GetString()?.Trim().TrimStart('@');
                        if (!string.IsNullOrWhiteSpace(uname))
                        {
                            _botUsername = uname;
                        }
                    }
                }
            }
            catch
            {
                // Best-effort bot username lookup.
            }
        }

        var groupCommands = new object[]
        {
            new { command = "pc", description = "[PC] Mở bảng điều khiển nút bấm WinPilot" },
            new { command = "help", description = "[PC] Xem danh sách lệnh WinPilot" }
        };

        var privateCommands = new object[]
        {
            new { command = "pc", description = "Mở bảng điều khiển nút bấm" },
            new { command = "status", description = "Tổng quan CPU, RAM, ổ đĩa & mạng" },
            new { command = "sys", description = "Chi tiết CPU, RAM, ổ đĩa & mạng" },
            new { command = "ip", description = "Xem IP LAN, Tailscale, Wi-Fi & Public IP" },
            new { command = "ping", description = "Kiểm tra máy còn online" },
            new { command = "screen", description = "Chụp ảnh màn hình hiện tại" },
            new { command = "logs", description = "Xem nhật ký hoạt động gần nhất" },
            new { command = "lock", description = "Khóa màn hình Windows" },
            new { command = "unlock", description = "Mở khóa màn hình (/unlock <mã>)" },
            new { command = "sleep", description = "Đưa máy vào chế độ Ngủ (Sleep)" },
            new { command = "restart", description = "Hẹn giờ khởi động lại (/restart [giây|now])" },
            new { command = "cancel", description = "Hủy lịch khởi động lại máy" },
            new { command = "id", description = "Xem Chat ID & Topic ID hiện tại" },
            new { command = "help", description = "Xem hướng dẫn tất cả lệnh" }
        };

        string url = $"https://api.telegram.org/bot{botToken}/setMyCommands";
        var payloads = new object[]
        {
            new { commands = groupCommands, scope = new { type = "default" } },
            new { commands = groupCommands, scope = new { type = "all_group_chats" } },
            new { commands = privateCommands, scope = new { type = "all_private_chats" } }
        };

        foreach (var payload in payloads)
        {
            try
            {
                await _http.PostAsJsonAsync(url, payload, ct).ConfigureAwait(false);
            }
            catch
            {
                // Best-effort menu sync.
            }
        }
    }

    private static string? ExtractSenderUserId(JsonElement container)
    {
        if (!container.TryGetProperty("from", out var fromEl) ||
            !fromEl.TryGetProperty("id", out var idEl))
        {
            return null;
        }

        string raw = idEl.ToString().Trim();
        return string.IsNullOrWhiteSpace(raw) ? null : raw;
    }

    public static bool HasPrivateAuthorizedChatId(IReadOnlyList<string> allowedIds) =>
        allowedIds.Any(id => !string.IsNullOrWhiteSpace(id) && !id.Trim().StartsWith('-'));

    private void RecordDetectedPrivateChatId(string? candidate)
    {
        if (string.IsNullOrWhiteSpace(candidate))
        {
            return;
        }

        string trimmed = candidate.Trim();
        if (trimmed.StartsWith('-') || !long.TryParse(trimmed, out long numericId) || numericId <= 0)
        {
            return;
        }

        bool changed = false;
        lock (_syncLock)
        {
            if (!string.Equals(LastDetectedPrivateChatId, trimmed, StringComparison.Ordinal))
            {
                LastDetectedPrivateChatId = trimmed;
                changed = true;
            }
        }

        if (changed)
        {
            StatusChanged?.Invoke();
        }
    }

    private string BuildPrivateChatRequiredMessage(
        string groupChatId,
        string? senderUserId,
        IReadOnlyList<string> allowedIds)
    {
        RecordDetectedPrivateChatId(senderUserId);

        if (!HasPrivateAuthorizedChatId(allowedIds))
        {
            string exampleId = !string.IsNullOrWhiteSpace(senderUserId) && !senderUserId.StartsWith('-')
                ? $"<code>{WebUtility.HtmlEncode(senderUserId)}</code>"
                : "<code>&lt;ChatID_Cá_Nhân&gt;</code>";

            string userIdNote = !string.IsNullOrWhiteSpace(senderUserId) && !senderUserId.StartsWith('-')
                ? $" (Chat ID cá nhân của bạn là <code>{WebUtility.HtmlEncode(senderUserId)}</code>)"
                : string.Empty;

            return
                "🛡️ Vì lý do bảo mật, lệnh <code>/unlock</code> đang đặt chế độ <b>chỉ dùng trong Chat riêng (Private Chat)</b> với Bot.\n\n" +
                $"⚠️ Tuy nhiên hiện bạn mới chỉ cấu hình nhóm này (<code>{WebUtility.HtmlEncode(groupChatId)}</code>) và chưa điền Chat ID cá nhân, nên Bot đang bỏ qua tin nhắn từ Chat riêng{userIdNote}.\n\n" +
                "<b>Cách khắc phục (chọn 1 trong 2):</b>\n" +
                $"1️⃣ Mở WinPilot → <b>Điều khiển từ xa</b>, nhập {exampleId} vào ô riêng <b>Chat ID cá nhân (dùng cho Chat riêng &amp; /unlock)</b> (hoặc bấm nút gợi ý trong app).\n" +
                "2️⃣ Hoặc tắt tùy chọn <i>Chỉ cho phép lệnh /unlock trong Chat riêng</i> để dùng được ngay trong nhóm này.";
        }

        return "🛡️ Vì lý do bảo mật, lệnh <code>/unlock</code> chỉ được phép dùng trong <b>chat riêng (Private Chat)</b> với Bot.";
    }

    private void SetPendingUnlock(string chatId, TimeSpan ttl)
    {
        lock (_syncLock)
        {
            _pendingUnlockChats[chatId] = DateTimeOffset.UtcNow + ttl;
        }
    }

    private void ClearPendingUnlock(string chatId)
    {
        lock (_syncLock)
        {
            _pendingUnlockChats.Remove(chatId);
        }
    }

    private bool TryConsumePendingUnlock(string chatId)
    {
        lock (_syncLock)
        {
            if (!_pendingUnlockChats.TryGetValue(chatId, out var expiresAt))
            {
                return false;
            }

            _pendingUnlockChats.Remove(chatId);
            return DateTimeOffset.UtcNow <= expiresAt;
        }
    }

    private void UpdateStatus(string statusText, bool hasError)
    {
        bool changed;
        lock (_syncLock)
        {
            changed = SetStatusLocked(statusText, hasError);
        }

        if (changed)
        {
            StatusChanged?.Invoke();
        }
    }

    private bool SetStatusLocked(string statusText, bool hasError)
    {
        if (string.Equals(StatusText, statusText, StringComparison.Ordinal) && HasError == hasError)
        {
            return false;
        }

        StatusText = statusText;
        HasError = hasError;
        return true;
    }

    private void LogPollErrorRateLimited(string errorKey, string message)
    {
        var now = DateTime.UtcNow;
        if (!string.Equals(_lastPollErrorKey, errorKey, StringComparison.Ordinal) ||
            (now - _lastPollErrorLoggedAt) >= ErrorLogInterval)
        {
            _lastPollErrorKey = errorKey;
            _lastPollErrorLoggedAt = now;
            _logger.Warning(LogCategory.Telegram, message);
        }
    }

    private static string ExtractTelegramError(string body, HttpStatusCode statusCode)
    {
        try
        {
            using var doc = JsonDocument.Parse(body);
            if (doc.RootElement.TryGetProperty("description", out var desc))
            {
                return desc.GetString() ?? $"HTTP {(int)statusCode}";
            }
        }
        catch
        {
            // Non-JSON response body.
        }

        return $"HTTP {(int)statusCode}";
    }

    private async Task SendReplyAsync(
        string botToken,
        string chatId,
        int? threadId,
        string text,
        CancellationToken ct,
        object? replyMarkup = null)
    {
        try
        {
            string url = $"https://api.telegram.org/bot{botToken}/sendMessage";
            var payload = new Dictionary<string, object?>
            {
                ["chat_id"] = chatId,
                ["text"] = text,
                ["parse_mode"] = "HTML",
                ["disable_web_page_preview"] = true
            };

            if (threadId is > 0)
            {
                payload["message_thread_id"] = threadId.Value;
            }

            if (replyMarkup is not null)
            {
                payload["reply_markup"] = replyMarkup;
            }

            using var resp = await _http.PostAsJsonAsync(url, payload, ct).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode)
            {
                string body = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
                string desc = ExtractTelegramError(body, resp.StatusCode);
                _logger.Warning(
                    LogCategory.Telegram,
                    $"Không thể gửi phản hồi lệnh tới {chatId}{(threadId.HasValue ? $":{threadId.Value}" : "")} (HTTP {(int)resp.StatusCode}: {desc}).");
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // Listener is stopping.
        }
        catch (Exception ex)
        {
            _logger.Warning(LogCategory.Telegram, $"Lỗi gửi phản hồi lệnh tới {chatId}: {ex.Message}");
        }
    }

    private async Task SendPhotoAsync(
        string botToken,
        string chatId,
        int? threadId,
        byte[] pngBytes,
        string? caption,
        CancellationToken ct)
    {
        try
        {
            string url = $"https://api.telegram.org/bot{botToken}/sendPhoto";
            using var form = new MultipartFormDataContent();
            form.Add(new StringContent(chatId), "chat_id");
            if (threadId is > 0)
            {
                form.Add(new StringContent(threadId.Value.ToString()), "message_thread_id");
            }
            if (!string.IsNullOrWhiteSpace(caption))
            {
                form.Add(new StringContent(caption), "caption");
                form.Add(new StringContent("HTML"), "parse_mode");
            }

            var fileContent = new ByteArrayContent(pngBytes);
            fileContent.Headers.ContentType = new MediaTypeHeaderValue("image/png");
            form.Add(fileContent, "photo", "screenshot.png");

            using var resp = await _http.PostAsync(url, form, ct).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode)
            {
                string body = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
                string desc = ExtractTelegramError(body, resp.StatusCode);
                _logger.Warning(
                    LogCategory.Telegram,
                    $"Không thể gửi ảnh màn hình tới {chatId}{(threadId.HasValue ? $":{threadId.Value}" : "")} (HTTP {(int)resp.StatusCode}: {desc}).");
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // Listener is stopping.
        }
        catch (Exception ex)
        {
            _logger.Warning(LogCategory.Telegram, $"Lỗi gửi ảnh màn hình tới {chatId}: {ex.Message}");
        }
    }

    private async Task AnswerCallbackQueryAsync(
        string botToken,
        string callbackQueryId,
        string? text,
        bool showAlert,
        CancellationToken ct)
    {
        try
        {
            string url = $"https://api.telegram.org/bot{botToken}/answerCallbackQuery";
            var payload = new Dictionary<string, object?>
            {
                ["callback_query_id"] = callbackQueryId,
                ["show_alert"] = showAlert
            };

            if (!string.IsNullOrWhiteSpace(text))
            {
                payload["text"] = text;
            }

            await _http.PostAsJsonAsync(url, payload, ct).ConfigureAwait(false);
        }
        catch
        {
            // Best-effort callback acknowledgment.
        }
    }

    private async Task DeleteMessageAsync(string botToken, string chatId, long? messageId, CancellationToken ct)
    {
        if (messageId is not > 0) return;

        try
        {
            string url = $"https://api.telegram.org/bot{botToken}/deleteMessage";
            await _http.PostAsJsonAsync(url, new { chat_id = chatId, message_id = messageId.Value }, ct).ConfigureAwait(false);
        }
        catch
        {
            // Best-effort message cleanup.
        }
    }

    public void Dispose()
    {
        lock (_syncLock)
        {
            _cts?.Cancel();
            _cts?.Dispose();
            _cts = null;
            _activeBotToken = string.Empty;
            _commandsRegisteredToken = string.Empty;
            _botUsername = _configuredBotUsername;
        }
    }

    private sealed record CommandResponse(
        string Text,
        byte[]? PhotoPng = null,
        Func<Task>? PostReplyAction = null,
        object? ReplyMarkup = null);
}
