using System.Net;
using System.Text;
using System.Text.Json;
using System.Xml.Linq;
using WinPilot.Core.Models;
using WinPilot.Core.Security;
using WinPilot.Core.Services;

namespace WinPilot.Core.Tests;

public sealed class CoreServicesTests : IDisposable
{
    private readonly string _tempDir;

    public CoreServicesTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "WinPilotTests_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempDir))
        {
            Directory.Delete(_tempDir, recursive: true);
        }
    }

    [Fact]
    public void DpapiProtector_RoundTrips_BotToken_WithoutPlaintextLeak()
    {
        var protector = new DpapiSecretProtector();
        const string token = "123456789:ABCdefGHIjklMNOpqrsTUVwxyz";

        string cipher = protector.Protect(token);
        Assert.StartsWith("dpapi:", cipher);
        Assert.DoesNotContain(token, cipher);

        string decrypted = protector.Unprotect(cipher);
        Assert.Equal(token, decrypted);
    }

    [Fact]
    public void ConfigService_SaveLoad_EncryptsTokenOnDisk_And_StripsOnExport()
    {
        string cfgPath = Path.Combine(_tempDir, "config.json");
        var service = new ConfigService(cfgPath);

        var config = new AppConfig();
        config.Telegram.BotToken = "999888:SecretTokenValue";
        config.Telegram.ChatIds = "111, 222";
        config.StartupApps.Add(new StartupAppEntry { Name = "TestApp", Path = @"C:\Windows\notepad.exe" });

        service.Save(config);

        string rawJson = File.ReadAllText(cfgPath);
        Assert.DoesNotContain("999888:SecretTokenValue", rawJson);

        var loaded = service.Load();
        Assert.Equal("999888:SecretTokenValue", loaded.Telegram.BotToken);
        Assert.Single(loaded.StartupApps);

        string exportPath = Path.Combine(_tempDir, "export.json");
        service.ExportToFile(loaded, exportPath, includeSecrets: false);
        string exportedJson = File.ReadAllText(exportPath);
        Assert.DoesNotContain("999888:SecretTokenValue", exportedJson);
        Assert.Contains("\"EncryptedBotToken\": \"\"", exportedJson);
    }

    [Fact]
    public void TemplateRenderer_ReplacesVariables_And_EscapesHtml()
    {
        var ctx = new TemplateContext
        {
            PcName = "PC<Main>&1",
            UserName = "Long",
            Now = new DateTimeOffset(2026, 11, 26, 9, 30, 0, TimeSpan.FromHours(7)),
            Uptime = TimeSpan.FromMinutes(125),
            LocalIp = "192.168.1.50",
            TailscaleIp = "100.88.12.34",
            EventLabel = "Khởi động",
            AppNames = new[] { "Chrome & Edge", "VSCode" }
        };

        string rendered = TemplateRenderer.Render(
            "<b>{pc_name}</b> {user} {tailscale_ip} {apps_count}\n{apps_list}",
            ctx,
            "HTML");

        Assert.Contains("PC&lt;Main&gt;&amp;1", rendered);
        Assert.Contains("100.88.12.34", rendered);
        Assert.Contains("• Chrome &amp; Edge", rendered);
        Assert.Contains("• VSCode", rendered);
        Assert.Contains("Long 100.88.12.34 2", rendered);
    }

    [Fact]
    public void ParseChatIds_SplitsDeduplicatesAndTrims()
    {
        var ids = TelegramNotificationService.ParseChatIds(" 1001, -100200 ; 1001\n 3003 ");
        Assert.Equal(new[] { "1001", "-100200", "3003" }, ids);
    }

    [Fact]
    public async Task TelegramService_SendsToMultipleRecipients_And_HandlesPartialFailure()
    {
        var handler = new StubHttpHandler(async req =>
        {
            string body = await req.Content!.ReadAsStringAsync();
            if (body.Contains("\"-1002\""))
            {
                return new HttpResponseMessage(HttpStatusCode.BadRequest)
                {
                    Content = new StringContent("{\"ok\":false,\"description\":\"Bad Request: chat not found\"}", Encoding.UTF8, "application/json")
                };
            }

            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("{\"ok\":true,\"result\":{\"message_id\":1}}", Encoding.UTF8, "application/json")
            };
        });

        using var http = new HttpClient(handler);
        var tg = new TelegramNotificationService(http);

        var result = await tg.SendMessageAsync("tok", "1001, -1002", "Hello");
        Assert.False(result.AllSucceeded);
        Assert.Equal(2, result.Recipients.Count);
        Assert.True(result.Recipients[0].Success);
        Assert.False(result.Recipients[1].Success);
        Assert.Contains("chat not found", result.Recipients[1].Detail);
    }

    [Fact]
    public async Task TelegramService_RetriesTransientNetworkError_ThenSucceeds()
    {
        int calls = 0;
        var handler = new StubHttpHandler(_ =>
        {
            calls++;
            if (calls == 1)
            {
                throw new HttpRequestException("Network is unreachable");
            }

            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("{\"ok\":true}", Encoding.UTF8, "application/json")
            };
        });

        using var http = new HttpClient(handler);
        var tg = new TelegramNotificationService(http);

        var result = await tg.SendWithNetworkRetryAsync("tok", "1001", "Boot", "HTML", maxWaitSeconds: 10);
        Assert.True(result.AllSucceeded);
        Assert.Equal(2, calls);
    }

    [Fact]
    public async Task TelegramService_DiscoverChatIds_ExtractsUniqueChats()
    {
        const string updatesJson = """
        {
          "ok": true,
          "result": [
            { "update_id": 1, "message": { "chat": { "id": 12345, "type": "private", "first_name": "Long", "username": "longdev" } } },
            { "update_id": 2, "message": { "chat": { "id": -100999, "type": "supergroup", "title": "Ops Alerts" } } },
            { "update_id": 3, "message": { "chat": { "id": 12345, "type": "private", "first_name": "Long", "username": "longdev" } } }
          ]
        }
        """;

        var handler = new StubHttpHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(updatesJson, Encoding.UTF8, "application/json")
        });

        using var http = new HttpClient(handler);
        var tg = new TelegramNotificationService(http);

        var (ok, chats, error) = await tg.DiscoverChatIdsAsync("tok");
        Assert.True(ok, error);
        Assert.Equal(2, chats.Count);
        Assert.Contains(chats, c => c.ChatId == "12345" && c.Username == "longdev");
        Assert.Contains(chats, c => c.ChatId == "-100999" && c.Title == "Ops Alerts");
    }

    [Fact]
    public void AppLauncher_SkipsRunningProcess_And_DetectsMissingFile()
    {
        var logger = new ActivityLogger(Path.Combine(_tempDir, "logs"));
        var launcher = new AppLauncherService(logger, procName => string.Equals(procName, "notepad", StringComparison.OrdinalIgnoreCase));

        var notepadPath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "notepad.exe");
        var skipResult = launcher.LaunchSingle(new StartupAppEntry
        {
            Name = "Notepad",
            Path = notepadPath,
            SkipIfAlreadyRunning = true
        });
        Assert.Equal(LaunchOutcome.SkippedAlreadyRunning, skipResult.Outcome);

        var missingResult = launcher.LaunchSingle(new StartupAppEntry
        {
            Name = "GhostApp",
            Path = Path.Combine(_tempDir, "does-not-exist.exe")
        });
        Assert.Equal(LaunchOutcome.MissingFile, missingResult.Outcome);
    }

    [Fact]
    public void Orchestrator_DeduplicatesShutdownNotification_UntilReset()
    {
        int sendCalls = 0;
        var handler = new StubHttpHandler(_ =>
        {
            Interlocked.Increment(ref sendCalls);
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("{\"ok\":true}", Encoding.UTF8, "application/json")
            };
        });

        using var http = new HttpClient(handler);
        var logger = new ActivityLogger(Path.Combine(_tempDir, "logs"));
        var cfgService = new ConfigService(Path.Combine(_tempDir, "cfg.json"));
        var tg = new TelegramNotificationService(http, logger);
        var launcher = new AppLauncherService(logger);
        var orchestrator = new AutomationOrchestrator(cfgService, launcher, tg, logger);

        var config = new AppConfig();
        config.Telegram.BotToken = "tok";
        config.Telegram.ChatIds = "123";

        var first = orchestrator.ExecuteShutdownNotificationSync(config, ShutdownEventKind.ShutdownOrRestart);
        var second = orchestrator.ExecuteShutdownNotificationSync(config, ShutdownEventKind.ShutdownOrRestart);

        Assert.NotNull(first);
        Assert.True(first!.AllSucceeded);
        Assert.Null(second);
        Assert.Equal(1, sendCalls);

        orchestrator.ResetShutdownGuard();
        var third = orchestrator.ExecuteShutdownNotificationSync(config, ShutdownEventKind.ShutdownOrRestart);
        Assert.NotNull(third);
        Assert.Equal(2, sendCalls);
    }

    [Fact]
    public void ConditionEvaluator_ChecksWeekdayAndWifiSsid()
    {
        var monday = new DateTime(2026, 11, 23, 9, 0, 0); // Monday
        var cond = new StartupConditions
        {
            Enabled = true,
            AllowedDays = new List<int> { 1, 2, 3, 4, 5 },
            AllowedWifiSsids = "Office_5G, HomeWiFi"
        };

        var okEval = new ConditionEvaluator(() => "Office_5G", () => monday);
        Assert.True(okEval.Evaluate(cond).Allowed);

        var wrongWifi = new ConditionEvaluator(() => "Starbucks_Free", () => monday);
        Assert.False(wrongWifi.Evaluate(cond).Allowed);

        var sunday = new DateTime(2026, 11, 22, 9, 0, 0); // Sunday
        var wrongDay = new ConditionEvaluator(() => "Office_5G", () => sunday);
        Assert.False(wrongDay.Evaluate(cond).Allowed);
    }

    [Fact]
    public async Task WebhookService_FormatsDiscordAndSlackPayloads()
    {
        var capturedBodies = new List<string>();
        var handler = new StubHttpHandler(async req =>
        {
            capturedBodies.Add(await req.Content!.ReadAsStringAsync());
            return new HttpResponseMessage(HttpStatusCode.NoContent);
        });

        using var http = new HttpClient(handler);
        var svc = new WebhookNotificationService(http);

        var channels = new[]
        {
            new CustomWebhookChannel { Name = "DC", ChannelType = WebhookChannelType.Discord, Url = "https://example.com/dc", Enabled = true },
            new CustomWebhookChannel { Name = "SL", ChannelType = WebhookChannelType.Slack, Url = "https://example.com/sl", Enabled = true }
        };

        await svc.SendToAllAsync(channels, isStartup: true, "Khởi động", "<b>Boot</b> OK", new[] { "Chrome" });

        Assert.Equal(2, capturedBodies.Count);
        Assert.Contains(capturedBodies, b => b.Contains("\"content\":\"Boot OK\""));
        Assert.Contains(capturedBodies, b => b.Contains("\"text\":\"Boot OK\""));
    }

    [Fact]
    public async Task TelegramCommandListener_IgnoresUnauthorizedChat_And_RepliesToOwner()
    {
        var sentPayloads = new List<string>();
        var handler = new StubHttpHandler(async req =>
        {
            sentPayloads.Add(await req.Content!.ReadAsStringAsync());
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("{\"ok\":true}", Encoding.UTF8, "application/json")
            };
        });

        using var http = new HttpClient(handler);
        var logger = new ActivityLogger(Path.Combine(_tempDir, "logs"));
        var cfgService = new ConfigService(Path.Combine(_tempDir, "cfg.json"));
        var tg = new TelegramNotificationService(http, logger);
        var launcher = new AppLauncherService(logger);
        var orchestrator = new AutomationOrchestrator(cfgService, launcher, tg, logger);

        var config = new AppConfig();
        config.Telegram.BotToken = "tok";
        config.Telegram.ChatIds = "777";
        config.Telegram.EnableRemoteCommands = true;

        using var listener = new TelegramCommandListener(() => config, orchestrator, logger, http);

        const string updates = """
        {
          "ok": true,
          "result": [
            { "update_id": 10, "message": { "chat": { "id": 999 }, "text": "/status" } },
            { "update_id": 11, "message": { "chat": { "id": 777 }, "text": "/status" } }
          ]
        }
        """;

        await listener.ProcessUpdateJsonAsync(updates, config);

        Assert.Single(sentPayloads);
        Assert.Contains("777", sentPayloads[0]);
        Assert.DoesNotContain("999", sentPayloads[0]);
    }

    [Fact]
    public async Task TelegramService_ReEvaluatesMessageFactory_OnNetworkRetry()
    {
        int calls = 0;
        string? deliveredBody = null;
        var handler = new StubHttpHandler(async req =>
        {
            calls++;
            if (calls == 1)
            {
                throw new HttpRequestException("DNS not ready");
            }
            deliveredBody = await req.Content!.ReadAsStringAsync();
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("{\"ok\":true}", Encoding.UTF8, "application/json")
            };
        });

        using var http = new HttpClient(handler);
        var tg = new TelegramNotificationService(http);

        var result = await tg.SendWithNetworkRetryAsync(
            "tok",
            "1001",
            () => calls == 0 ? "IP: Offline" : "IP: 192.168.1.99",
            "HTML",
            maxWaitSeconds: 10);

        Assert.True(result.AllSucceeded);
        Assert.Equal(2, calls);
        Assert.Contains("192.168.1.99", deliveredBody);
    }

    [Fact]
    public void VmwareService_ParsesInventoryAndRunningList()
    {
        string inventory = """
            .encoding = "windows-1252"
            vmlist5.config = "D:\mayao\ubuntu\Ubuntu 64-bit.vmx"
            vmlist5.DisplayName = "Ubuntu 64-bit"
            vmlist1.config = ""
            vmlist2.config = "D:\mayao\kali\Kali.vmx"
            """;

        var discovered = VmwareService.ParseInventoryContent(inventory);
        Assert.Equal(2, discovered.Count);
        Assert.Equal("Ubuntu 64-bit", discovered[0].Name);
        Assert.Equal(@"D:\mayao\ubuntu\Ubuntu 64-bit.vmx", discovered[0].VmxPath);
        Assert.Equal("Kali", discovered[1].Name);

        string vmrunOut = """
            Total running VMs: 1
            D:\mayao\ubuntu\Ubuntu 64-bit.vmx
            """;
        var running = VmwareService.ParseVmrunListOutput(vmrunOut);
        Assert.Single(running);
        Assert.Contains(@"d:\mayao\ubuntu\ubuntu 64-bit.vmx", running);
    }

    [Fact]
    public void VmwareService_StartVm_UsesNogui_And_SkipsIfAlreadyRunning()
    {
        string fakeVmrun = Path.Combine(_tempDir, "vmrun.exe");
        string fakeVmx = Path.Combine(_tempDir, "Ubuntu.vmx");
        File.WriteAllText(fakeVmrun, "");
        File.WriteAllText(fakeVmx, "displayName = \"Ubuntu Test\"\n");

        var calls = new List<string>();
        var svc = new VmwareService(new ActivityLogger(), (file, args, _) =>
        {
            calls.Add(args);
            if (args == "list") return (0, "Total running VMs: 0\n", "");
            return (0, "", "");
        });

        var vm = new VmwareVmEntry { Name = "Ubuntu", VmxPath = fakeVmx, Headless = true };
        var running = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        var first = svc.StartVm(vm, fakeVmrun, running);
        Assert.Equal(VmLaunchOutcome.Started, first.Outcome);
        Assert.Contains($"-T ws start \"{fakeVmx}\" nogui", calls);

        var second = svc.StartVm(vm, fakeVmrun, running);
        Assert.Equal(VmLaunchOutcome.SkippedAlreadyRunning, second.Outcome);
    }

    [Fact]
    public void PendingNotificationStore_PersistsUpsertAndRemove()
    {
        string storePath = Path.Combine(_tempDir, "pending.json");
        var store = new PendingNotificationStore(storePath);

        var item = new PendingNotificationItem
        {
            Id = "boot-1",
            IsStartup = true,
            EventLabel = "Khởi động máy",
            AppNames = new List<string> { "Chrome" },
            LastError = "Timeout"
        };

        store.Upsert(item);
        var reloaded = new PendingNotificationStore(storePath).LoadAll();
        Assert.Single(reloaded);
        Assert.Equal("boot-1", reloaded[0].Id);
        Assert.Equal("Chrome", reloaded[0].AppNames[0]);

        store.Remove("boot-1");
        Assert.Empty(new PendingNotificationStore(storePath).LoadAll());
    }

    [Fact]
    public async Task AutomationOrchestrator_FlushPendingNotifications_DeliversAndRemovesItem()
    {
        string cfgPath = Path.Combine(_tempDir, "config.json");
        string storePath = Path.Combine(_tempDir, "pending.json");
        var logger = new ActivityLogger(Path.Combine(_tempDir, "logs"));
        var cfgService = new ConfigService(cfgPath);
        var pendingStore = new PendingNotificationStore(storePath);

        pendingStore.Upsert(new PendingNotificationItem
        {
            Id = "pending-boot",
            IsStartup = true,
            EventLabel = "Khởi động máy",
            AppNames = new List<string> { "WinPilot" }
        });

        int sendCalls = 0;
        var handler = new StubHttpHandler(_ =>
        {
            sendCalls++;
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("{\"ok\":true,\"result\":{\"message_id\":10}}", Encoding.UTF8, "application/json")
            };
        });

        var telegram = new TelegramNotificationService(new HttpClient(handler), logger);
        var orchestrator = new AutomationOrchestrator(
            cfgService,
            new AppLauncherService(logger),
            telegram,
            logger,
            pendingStore: pendingStore);

        var config = new AppConfig();
        config.Telegram.Enabled = true;
        config.Telegram.BotToken = "123:abc";
        config.Telegram.ChatIds = "1001";

        await orchestrator.FlushPendingNotificationsAsync(config);

        Assert.Equal(1, sendCalls);
        Assert.Empty(pendingStore.LoadAll());
    }

    [Fact]
    public void DpapiProtector_LocalMachine_RoundTrips_WithoutPlaintextLeak()
    {
        var protector = new DpapiSecretProtector();
        const string token = "555666:LocalMachineSecretToken";

        string cipher = protector.ProtectForLocalMachine(token);
        Assert.StartsWith("dpapi-lm:", cipher);
        Assert.DoesNotContain(token, cipher);

        string decrypted = protector.Unprotect(cipher);
        Assert.Equal(token, decrypted);
    }

    [Fact]
    public void ConfigService_BootNotifyToken_SavedOnlyWhenEnabled_And_PreservedBySystemMode()
    {
        string cfgPath = Path.Combine(_tempDir, "config.json");
        var userService = new ConfigService(cfgPath);

        var config = new AppConfig();
        config.Telegram.BotToken = "777888:SecretBootToken";
        config.General.PreLogonBootNotifyEnabled = false;
        userService.Save(config);

        var loadedDisabled = userService.Load();
        Assert.Equal(string.Empty, loadedDisabled.Telegram.BootNotifyEncryptedBotToken);

        config.General.PreLogonBootNotifyEnabled = true;
        userService.Save(config);

        var loadedEnabled = userService.Load();
        Assert.StartsWith("dpapi:", loadedEnabled.Telegram.EncryptedBotToken);
        Assert.StartsWith("dpapi-lm:", loadedEnabled.Telegram.BootNotifyEncryptedBotToken);

        string originalUserCipher = loadedEnabled.Telegram.EncryptedBotToken;

        var systemService = new ConfigService(cfgPath, preserveExistingUserSecrets: true);
        var sysLoaded = systemService.Load();
        Assert.Equal("777888:SecretBootToken", sysLoaded.Telegram.BotToken);
        sysLoaded.Stats.LastTelegramStatus = "Updated by SYSTEM";
        systemService.Save(sysLoaded);

        var afterSystemSave = userService.Load();
        Assert.Equal(originalUserCipher, afterSystemSave.Telegram.EncryptedBotToken);
        Assert.Equal("Updated by SYSTEM", afterSystemSave.Stats.LastTelegramStatus);

        string exportPath = Path.Combine(_tempDir, "export-clean.json");
        userService.ExportToFile(afterSystemSave, exportPath, includeSecrets: false);
        string exportedJson = File.ReadAllText(exportPath);
        Assert.DoesNotContain("777888:SecretBootToken", exportedJson);
        Assert.Contains("\"EncryptedBotToken\": \"\"", exportedJson);
        Assert.Contains("\"BootNotifyEncryptedBotToken\": \"\"", exportedJson);
    }

    [Fact]
    public void ScheduledTaskService_BuildBootNotifyXml_ContainsSystemAndConfigArgs()
    {
        string xml = WindowsScheduledTaskService.BuildBootNotifyTaskXml(
            @"C:\Program Files\WinPilot\WinPilot.exe",
            @"C:\Users\Long&Co\AppData\Roaming\WinPilot\config.json");

        var doc = XDocument.Parse(xml);
        XNamespace ns = "http://schemas.microsoft.com/windows/2004/02/mit/task";

        Assert.NotNull(doc.Root?.Element(ns + "Triggers")?.Element(ns + "BootTrigger"));
        Assert.Equal("S-1-5-18", doc.Root?.Element(ns + "Principals")?.Element(ns + "Principal")?.Element(ns + "UserId")?.Value);

        var exec = doc.Root?.Element(ns + "Actions")?.Element(ns + "Exec");
        Assert.Equal(@"C:\Program Files\WinPilot\WinPilot.exe", exec?.Element(ns + "Command")?.Value);
        string? args = exec?.Element(ns + "Arguments")?.Value;
        Assert.NotNull(args);
        Assert.Contains("--boot-notify --config", args);
        Assert.Contains(@"Long&Co", args);
    }

    [Fact]
    public void ScheduledTaskService_BuildWakeScheduleXml_SetsWakeToRunAndSelectedDays()
    {
        var weekly = new WakeScheduleSettings
        {
            Enabled = true,
            WakeTime = "06:45",
            DaysOfWeek = new List<int> { 1, 3, 5 }
        };

        string weeklyXml = WindowsScheduledTaskService.BuildWakeScheduleTaskXml(@"C:\WinPilot\WinPilot.exe", weekly);
        var weeklyDoc = XDocument.Parse(weeklyXml);
        XNamespace ns = "http://schemas.microsoft.com/windows/2004/02/mit/task";

        Assert.Equal("true", weeklyDoc.Root?.Element(ns + "Settings")?.Element(ns + "WakeToRun")?.Value);
        var trigger = weeklyDoc.Root?.Element(ns + "Triggers")?.Element(ns + "CalendarTrigger");
        Assert.Equal("2026-01-01T06:45:00", trigger?.Element(ns + "StartBoundary")?.Value);
        var daysEl = trigger?.Element(ns + "ScheduleByWeek")?.Element(ns + "DaysOfWeek");
        Assert.NotNull(daysEl?.Element(ns + "Monday"));
        Assert.NotNull(daysEl?.Element(ns + "Wednesday"));
        Assert.NotNull(daysEl?.Element(ns + "Friday"));
        Assert.Null(daysEl?.Element(ns + "Sunday"));
        Assert.Equal("--wake-ping", weeklyDoc.Root?.Element(ns + "Actions")?.Element(ns + "Exec")?.Element(ns + "Arguments")?.Value);

        var daily = new WakeScheduleSettings
        {
            Enabled = true,
            WakeTime = "08:00",
            DaysOfWeek = new List<int> { 0, 1, 2, 3, 4, 5, 6 }
        };

        string dailyXml = WindowsScheduledTaskService.BuildWakeScheduleTaskXml(@"C:\WinPilot\WinPilot.exe", daily);
        var dailyDoc = XDocument.Parse(dailyXml);
        Assert.NotNull(dailyDoc.Root?.Element(ns + "Triggers")?.Element(ns + "CalendarTrigger")?.Element(ns + "ScheduleByDay"));
    }

    [Fact]
    public void ParseChatTargets_SupportsInlineTopicSeparators_And_DefaultTopicForGroupsOnly()
    {
        var targets = TelegramNotificationService.ParseChatTargets(
            "1001, -100222:42 ; -100333/77, -100222#42\n -100444",
            defaultTopicId: "99");

        Assert.Equal(4, targets.Count);
        Assert.Equal("1001", targets[0].ChatId);
        Assert.Null(targets[0].MessageThreadId);

        Assert.Equal("-100222", targets[1].ChatId);
        Assert.Equal(42, targets[1].MessageThreadId);

        Assert.Equal("-100333", targets[2].ChatId);
        Assert.Equal(77, targets[2].MessageThreadId);

        Assert.Equal("-100444", targets[3].ChatId);
        Assert.Equal(99, targets[3].MessageThreadId);
    }

    [Fact]
    public async Task TelegramService_SendMessage_IncludesMessageThreadId_WhenTopicSpecified()
    {
        var bodies = new List<string>();
        var handler = new StubHttpHandler(async req =>
        {
            bodies.Add(await req.Content!.ReadAsStringAsync());
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("{\"ok\":true,\"result\":{\"message_id\":1}}", Encoding.UTF8, "application/json")
            };
        });

        var tg = new TelegramNotificationService(new HttpClient(handler));
        var result = await tg.SendMessageAsync("tok", "1001, -100999:42", "Hello topic");

        Assert.True(result.AllSucceeded);
        Assert.Equal(2, bodies.Count);

        string privateBody = Assert.Single(bodies, b => b.Contains("\"1001\""));
        Assert.DoesNotContain("message_thread_id", privateBody);

        string topicBody = Assert.Single(bodies, b => b.Contains("\"-100999\""));
        Assert.Contains("\"message_thread_id\":42", topicBody);
    }

    [Fact]
    public async Task TelegramService_DiscoverChatIds_ExtractsTopicIdAndTopicName()
    {
        const string updatesJson = """
            {
              "ok": true,
              "result": [
                {
                  "update_id": 10,
                  "message": {
                    "message_id": 55,
                    "message_thread_id": 42,
                    "chat": { "id": -100555, "title": "HomeLab Ops", "type": "supergroup" },
                    "reply_to_message": {
                      "message_id": 42,
                      "forum_topic_created": { "name": "Server Alerts" }
                    },
                    "text": "/start"
                  }
                }
              ]
            }
            """;

        var handler = new StubHttpHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(updatesJson, Encoding.UTF8, "application/json")
        });

        var tg = new TelegramNotificationService(new HttpClient(handler));
        var (ok, chats, err) = await tg.DiscoverChatIdsAsync("tok");

        Assert.True(ok);
        Assert.Equal(string.Empty, err);
        var discovered = Assert.Single(chats);
        Assert.Equal("-100555", discovered.ChatId);
        Assert.Equal(42, discovered.MessageThreadId);
        Assert.Equal("Server Alerts", discovered.TopicName);
        Assert.Equal("-100555:42", discovered.TargetId);
    }

    [Fact]
    public async Task TelegramCommandListener_RepliesInSameTopic_And_HandlesIdCommand()
    {
        var sentBodies = new List<string>();
        var handler = new StubHttpHandler(async req =>
        {
            sentBodies.Add(await req.Content!.ReadAsStringAsync());
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("{\"ok\":true,\"result\":{\"message_id\":2}}", Encoding.UTF8, "application/json")
            };
        });

        var logger = new ActivityLogger(Path.Combine(_tempDir, "logs"));
        var cfgService = new ConfigService(Path.Combine(_tempDir, "cfg.json"));
        var orchestrator = new AutomationOrchestrator(
            cfgService,
            new AppLauncherService(logger),
            new TelegramNotificationService(new HttpClient(handler), logger),
            logger);

        var config = new AppConfig();
        config.Telegram.Enabled = true;
        config.Telegram.BotToken = "tok";
        config.Telegram.ChatIds = "-100555:42";

        var listener = new TelegramCommandListener(() => config, orchestrator, logger, new HttpClient(handler));

        const string updateJson = """
            {
              "ok": true,
              "result": [
                {
                  "update_id": 100,
                  "message": {
                    "message_id": 88,
                    "message_thread_id": 42,
                    "chat": { "id": -100555, "type": "supergroup" },
                    "text": "/id"
                  }
                },
                {
                  "update_id": 101,
                  "message": {
                    "message_id": 89,
                    "message_thread_id": 42,
                    "chat": { "id": -100555, "type": "supergroup" },
                    "text": "/status"
                  }
                }
              ]
            }
            """;

        await listener.ProcessUpdateJsonAsync(updateJson, config);

        Assert.Equal(2, sentBodies.Count);
        Assert.All(sentBodies, b =>
        {
            Assert.Contains("\"-100555\"", b);
            Assert.Contains("\"message_thread_id\":42", b);
        });
        Assert.Contains("-100555:42", sentBodies[0]);
    }

    [Fact]
    public void TelegramSettings_DestinationType_KeepsStandardAndForumConfigsSeparate()
    {
        var tg = new TelegramSettings
        {
            DestinationType = TelegramDestinationType.Standard,
            ChatIds = "123456, -100999",
            ForumChatId = "-1001234567890",
            TopicId = "5"
        };

        Assert.Equal("123456, -100999", tg.GetEffectiveChatIds());
        Assert.Null(tg.GetEffectiveTopicId());

        tg.DestinationType = TelegramDestinationType.ForumTopic;
        Assert.Equal("-1001234567890", tg.GetEffectiveChatIds());
        Assert.Equal("5", tg.GetEffectiveTopicId());

        tg.DestinationType = TelegramDestinationType.Standard;
        Assert.Equal("123456, -100999", tg.GetEffectiveChatIds());
        Assert.Null(tg.GetEffectiveTopicId());
    }

    [Fact]
    public void ScheduledTaskService_BuildBootNotifyXml_IncludesFastStartupEventTrigger_And_OptionalDotnetRoot()
    {
        string xmlDefault = WindowsScheduledTaskService.BuildBootNotifyTaskXml(
            @"D:\App\WinPilot.exe",
            @"C:\Users\TestUser\AppData\Roaming\WinPilot\config.json");

        var docDefault = XDocument.Parse(xmlDefault);
        XNamespace ns = "http://schemas.microsoft.com/windows/2004/02/mit/task";

        var triggers = docDefault.Root?.Element(ns + "Triggers");
        Assert.NotNull(triggers?.Element(ns + "BootTrigger"));
        var eventTrigger = triggers?.Element(ns + "EventTrigger");
        Assert.NotNull(eventTrigger);
        string sub = eventTrigger?.Element(ns + "Subscription")?.Value ?? string.Empty;
        Assert.Contains("Microsoft-Windows-Kernel-Boot", sub);
        Assert.Contains("EventID=27", sub);
        Assert.Contains("BootType']='1'", sub);

        string xmlWithDotnet = WindowsScheduledTaskService.BuildBootNotifyTaskXml(
            @"D:\App\WinPilot.exe",
            @"C:\Users\TestUser\AppData\Roaming\WinPilot\config.json",
            dotnetRoot: @"C:\Users\TestUser\AppData\Local\Microsoft\dotnet");

        var docDotnet = XDocument.Parse(xmlWithDotnet);
        var exec = docDotnet.Root?.Element(ns + "Actions")?.Element(ns + "Exec");
        Assert.Equal("cmd.exe", exec?.Element(ns + "Command")?.Value);
        string cmdArgs = exec?.Element(ns + "Arguments")?.Value ?? string.Empty;
        Assert.Contains(@"DOTNET_ROOT=C:\Users\TestUser\AppData\Local\Microsoft\dotnet", cmdArgs);
        Assert.Contains(@"""D:\App\WinPilot.exe"" --boot-notify --config ""C:\Users\TestUser\AppData\Roaming\WinPilot\config.json""", cmdArgs);
    }

    [Fact]
    public void BootNotifyCoordinator_ParsesKernelBootEvent27_And_DeduplicatesPerBootSession()
    {
        const string coldBootXml = "<Event xmlns='http://schemas.microsoft.com/win/2004/08/events/event'><System><EventRecordID>50323</EventRecordID></System><EventData><Data Name='BootType'>0</Data></EventData></Event>";
        const string fastStartupXml = "<Event xmlns='http://schemas.microsoft.com/win/2004/08/events/event'><System><EventRecordID>49732</EventRecordID></System><EventData><Data Name='BootType'>1</Data></EventData></Event>";
        const string hibernateXml = "<Event xmlns='http://schemas.microsoft.com/win/2004/08/events/event'><System><EventRecordID>49999</EventRecordID></System><EventData><Data Name='BootType'>2</Data></EventData></Event>";

        Assert.Equal("evt27:50323", BootNotifyCoordinator.ParseKernelBootEvent27Id(coldBootXml));
        Assert.Equal("evt27:49732", BootNotifyCoordinator.ParseKernelBootEvent27Id(fastStartupXml));
        Assert.Null(BootNotifyCoordinator.ParseKernelBootEvent27Id(hibernateXml));

        BootNotifyCoordinator.MarkSentForBoot(_tempDir, "evt27:50323");
        Assert.True(BootNotifyCoordinator.WasSentForBoot(_tempDir, "evt27:50323"));
        Assert.False(BootNotifyCoordinator.WasSentForBoot(_tempDir, "evt27:50400"));

        BootNotifyCoordinator.WriteForceRunFlag(_tempDir);
        Assert.True(BootNotifyCoordinator.ConsumeForceRunFlag(_tempDir));
        Assert.False(BootNotifyCoordinator.ConsumeForceRunFlag(_tempDir));

        var cfgWithoutOwner = new AppConfig();
        Assert.Equal("TestUser", BootNotifyCoordinator.ResolveEffectiveUserName(
            cfgWithoutOwner,
            @"C:\Users\TestUser\AppData\Roaming\WinPilot\config.json"));

        cfgWithoutOwner.General.OwnerUserName = "CustomOwner";
        Assert.Equal("CustomOwner", BootNotifyCoordinator.ResolveEffectiveUserName(
            cfgWithoutOwner,
            @"C:\Users\TestUser\AppData\Roaming\WinPilot\config.json"));
    }

    [Fact]
    public async Task AutomationOrchestrator_BootDedup_SkipsDuplicateStartupAndStalePendingItem()
    {
        int sendCalls = 0;
        var handler = new StubHttpHandler(_ =>
        {
            Interlocked.Increment(ref sendCalls);
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("{\"ok\":true,\"result\":{\"message_id\":1}}", Encoding.UTF8, "application/json")
            };
        });

        string cfgPath = Path.Combine(_tempDir, "config.json");
        string storePath = Path.Combine(_tempDir, "pending.json");
        var logger = new ActivityLogger(Path.Combine(_tempDir, "logs"));
        var cfgService = new ConfigService(cfgPath);
        var pendingStore = new PendingNotificationStore(storePath);

        const string bootId = "evt27:999";
        BootNotifyCoordinator.MarkSentForBoot(_tempDir, bootId);
        pendingStore.Upsert(new PendingNotificationItem
        {
            Id = "dup-boot",
            IsStartup = true,
            BootSessionId = bootId,
            EventLabel = "Khởi động máy"
        });

        var orchestrator = new AutomationOrchestrator(
            cfgService,
            new AppLauncherService(logger),
            new TelegramNotificationService(new HttpClient(handler), logger),
            logger,
            pendingStore: pendingStore,
            bootSessionIdProvider: () => bootId);

        var config = new AppConfig();
        config.General.StartupDelaySeconds = 0;
        config.Telegram.Enabled = true;
        config.Telegram.NotifyOnStartup = true;
        config.Telegram.BotToken = "tok";
        config.Telegram.ChatIds = "123";

        await orchestrator.RunStartupWorkflowAsync(config, isBootLaunch: true);
        await orchestrator.FlushPendingNotificationsAsync(config);

        Assert.Equal(0, sendCalls);
        Assert.Empty(pendingStore.LoadAll());
        Assert.Contains("trước đăng nhập", orchestrator.LastStartupStatus);
    }

    [Fact]
    public async Task AutomationOrchestrator_StartupConditionsNotMet_StillSendsStartupTelegram()
    {
        int sendCalls = 0;
        var handler = new StubHttpHandler(_ =>
        {
            Interlocked.Increment(ref sendCalls);
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("{\"ok\":true,\"result\":{\"message_id\":2}}", Encoding.UTF8, "application/json")
            };
        });

        string cfgPath = Path.Combine(_tempDir, "config.json");
        var logger = new ActivityLogger(Path.Combine(_tempDir, "logs"));
        var cfgService = new ConfigService(cfgPath);
        var condEval = new ConditionEvaluator(() => "GuestWifi", () => new DateTime(2026, 11, 22, 9, 0, 0));

        var orchestrator = new AutomationOrchestrator(
            cfgService,
            new AppLauncherService(logger),
            new TelegramNotificationService(new HttpClient(handler), logger),
            logger,
            conditions: condEval,
            bootSessionIdProvider: () => "evt27:777");

        var config = new AppConfig();
        config.General.StartupDelaySeconds = 0;
        config.Conditions.Enabled = true;
        config.Conditions.AllowedDays = new List<int> { 1 }; // Monday only, test date is Sunday
        config.Telegram.Enabled = true;
        config.Telegram.NotifyOnStartup = true;
        config.Telegram.BotToken = "tok";
        config.Telegram.ChatIds = "123";
        config.StartupApps.Add(new StartupAppEntry
        {
            Name = "ShouldNotLaunch",
            Path = Path.Combine(_tempDir, "nonexistent.exe"),
            Enabled = true
        });

        await orchestrator.RunStartupWorkflowAsync(config, isBootLaunch: true);

        Assert.Equal(1, sendCalls);
        Assert.Contains("Bỏ qua app", orchestrator.LastStartupStatus);
        Assert.Contains("Telegram OK", orchestrator.LastStartupStatus);
    }

    [Fact]
    public async Task AutomationOrchestrator_SendStartupTelegram_RespectsUserNameOverride_And_PersistStatsFalse()
    {
        string? deliveredBody = null;
        var handler = new StubHttpHandler(async req =>
        {
            deliveredBody = await req.Content!.ReadAsStringAsync();
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("{\"ok\":true,\"result\":{\"message_id\":3}}", Encoding.UTF8, "application/json")
            };
        });

        string cfgPath = Path.Combine(_tempDir, "config.json");
        var logger = new ActivityLogger(Path.Combine(_tempDir, "logs"));
        var cfgService = new ConfigService(cfgPath);

        var config = new AppConfig();
        config.Telegram.Enabled = true;
        config.Telegram.BotToken = "tok";
        config.Telegram.ChatIds = "123";
        config.Telegram.StartupTemplate = "User:{user}";
        config.Stats.LastTelegramStatus = "ExistingStatus";
        cfgService.Save(config);

        var orchestrator = new AutomationOrchestrator(
            cfgService,
            new AppLauncherService(logger),
            new TelegramNotificationService(new HttpClient(handler), logger),
            logger);

        var res = await orchestrator.SendStartupTelegramAsync(
            config,
            Array.Empty<string>(),
            persistStats: false,
            userNameOverride: "TestUser");

        Assert.True(res.AllSucceeded);
        Assert.Contains("User:TestUser", deliveredBody);
        Assert.Equal("ExistingStatus", cfgService.Load().Stats.LastTelegramStatus);
    }

    [Fact]
    public async Task AutomationOrchestrator_InitialLogonAfterPreLogonBootNotify_SendsUnlockNotification_WhenNotifyOnUnlockEnabled()
    {
        var sentBodies = new List<string>();
        var handler = new StubHttpHandler(async req =>
        {
            sentBodies.Add(await req.Content!.ReadAsStringAsync());
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("{\"ok\":true,\"result\":{\"message_id\":4}}", Encoding.UTF8, "application/json")
            };
        });

        string cfgPath = Path.Combine(_tempDir, "config.json");
        var logger = new ActivityLogger(Path.Combine(_tempDir, "logs"));
        var cfgService = new ConfigService(cfgPath);

        const string bootId = "evt27:888";
        BootNotifyCoordinator.MarkSentForBoot(_tempDir, bootId);

        var orchestrator = new AutomationOrchestrator(
            cfgService,
            new AppLauncherService(logger),
            new TelegramNotificationService(new HttpClient(handler), logger),
            logger,
            bootSessionIdProvider: () => bootId);

        var config = new AppConfig();
        config.General.StartupDelaySeconds = 0;
        config.Telegram.Enabled = true;
        config.Telegram.NotifyOnStartup = true;
        config.Telegram.NotifyOnUnlock = true;
        config.Telegram.BotToken = "tok";
        config.Telegram.ChatIds = "123";

        await orchestrator.RunStartupWorkflowAsync(config, isBootLaunch: true);

        Assert.Single(sentBodies);
        using var doc = System.Text.Json.JsonDocument.Parse(sentBodies[0]);
        string text = WebUtility.HtmlDecode(doc.RootElement.GetProperty("text").GetString() ?? string.Empty);
        Assert.Contains("Đã mở khóa / đăng nhập Windows", text);
        Assert.Contains("trước đăng nhập", orchestrator.LastStartupStatus);
        Assert.Contains("Mở khóa OK", orchestrator.LastStartupStatus);
    }

    [Fact]
    public async Task AutomationOrchestrator_InitialLogonWithoutPreLogonBootNotify_DoesNotDoubleSendUnlock()
    {
        var sentBodies = new List<string>();
        var handler = new StubHttpHandler(async req =>
        {
            sentBodies.Add(await req.Content!.ReadAsStringAsync());
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("{\"ok\":true,\"result\":{\"message_id\":5}}", Encoding.UTF8, "application/json")
            };
        });

        string cfgPath = Path.Combine(_tempDir, "config.json");
        var logger = new ActivityLogger(Path.Combine(_tempDir, "logs"));
        var cfgService = new ConfigService(cfgPath);

        var orchestrator = new AutomationOrchestrator(
            cfgService,
            new AppLauncherService(logger),
            new TelegramNotificationService(new HttpClient(handler), logger),
            logger,
            bootSessionIdProvider: () => "evt27:889");

        var config = new AppConfig();
        config.General.StartupDelaySeconds = 0;
        config.Telegram.Enabled = true;
        config.Telegram.NotifyOnStartup = true;
        config.Telegram.NotifyOnUnlock = true;
        config.Telegram.BotToken = "tok";
        config.Telegram.ChatIds = "123";

        await orchestrator.RunStartupWorkflowAsync(config, isBootLaunch: true);

        Assert.Single(sentBodies);
        using var doc = System.Text.Json.JsonDocument.Parse(sentBodies[0]);
        string text = doc.RootElement.GetProperty("text").GetString() ?? string.Empty;
        Assert.Contains("THÔNG BÁO KHỞI ĐỘNG", text);
    }

    [Fact]
    public async Task TelegramCommandListener_UnauthorizedCommand_LogsWarningWithChatId()
    {
        var handler = new StubHttpHandler(_ => new HttpResponseMessage(HttpStatusCode.OK));
        var logger = new ActivityLogger(Path.Combine(_tempDir, "logs"));
        var cfgService = new ConfigService(Path.Combine(_tempDir, "cfg.json"));
        var orchestrator = new AutomationOrchestrator(
            cfgService,
            new AppLauncherService(logger),
            new TelegramNotificationService(new HttpClient(handler), logger),
            logger);

        var config = new AppConfig();
        config.Telegram.Enabled = true;
        config.Telegram.BotToken = "tok";
        config.Telegram.ChatIds = "777";
        config.Telegram.EnableRemoteCommands = true;

        using var listener = new TelegramCommandListener(() => config, orchestrator, logger, new HttpClient(handler));

        const string updates = """
        {
          "ok": true,
          "result": [
            { "update_id": 10, "message": { "chat": { "id": 999 }, "text": "/status" } }
          ]
        }
        """;

        await listener.ProcessUpdateJsonAsync(updates, config);

        var warnings = logger.GetSnapshot().Where(e => e.Level == LogLevel.Warning).ToList();
        Assert.Contains(warnings, w => w.Message.Contains("999") && w.Message.Contains("/status"));
    }

    [Fact]
    public async Task TelegramCommandListener_Non200Reply_LogsWarningWithTelegramDescription()
    {
        var handler = new StubHttpHandler(_ => new HttpResponseMessage(HttpStatusCode.Forbidden)
        {
            Content = new StringContent("{\"ok\":false,\"description\":\"Forbidden: bot was kicked from the supergroup chat\"}", Encoding.UTF8, "application/json")
        });

        var logger = new ActivityLogger(Path.Combine(_tempDir, "logs"));
        var cfgService = new ConfigService(Path.Combine(_tempDir, "cfg.json"));
        var orchestrator = new AutomationOrchestrator(
            cfgService,
            new AppLauncherService(logger),
            new TelegramNotificationService(new HttpClient(handler), logger),
            logger);

        var config = new AppConfig();
        config.Telegram.Enabled = true;
        config.Telegram.BotToken = "tok";
        config.Telegram.ChatIds = "-100555";

        using var listener = new TelegramCommandListener(() => config, orchestrator, logger, new HttpClient(handler));

        const string updates = """
        {
          "ok": true,
          "result": [
            { "update_id": 11, "message": { "chat": { "id": -100555 }, "text": "/status" } }
          ]
        }
        """;

        await listener.ProcessUpdateJsonAsync(updates, config);

        var warnings = logger.GetSnapshot().Where(e => e.Level == LogLevel.Warning).ToList();
        Assert.Contains(warnings, w => w.Message.Contains("403") && w.Message.Contains("bot was kicked"));
    }

    [Fact]
    public async Task TelegramCommandListener_PollConflict409Webhook_SetsErrorStatusAndLogsWarning()
    {
        var polledTcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var handler = new StubHttpHandler(async (_, ct) =>
        {
            polledTcs.TrySetResult();
            await Task.Yield();
            return new HttpResponseMessage(HttpStatusCode.Conflict)
            {
                Content = new StringContent("{\"ok\":false,\"error_code\":409,\"description\":\"Conflict: can't use getUpdates method while webhook is active; use deleteWebhook to delete the webhook first\"}", Encoding.UTF8, "application/json")
            };
        });

        var logger = new ActivityLogger(Path.Combine(_tempDir, "logs"));
        var cfgService = new ConfigService(Path.Combine(_tempDir, "cfg.json"));
        var orchestrator = new AutomationOrchestrator(
            cfgService,
            new AppLauncherService(logger),
            new TelegramNotificationService(new HttpClient(handler), logger),
            logger);

        var config = new AppConfig();
        config.Telegram.Enabled = true;
        config.Telegram.BotToken = "tok";
        config.Telegram.ChatIds = "123";
        config.Telegram.EnableRemoteCommands = true;

        using var listener = new TelegramCommandListener(() => config, orchestrator, logger, new HttpClient(handler));
        var errorStatusTcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        listener.StatusChanged += () =>
        {
            if (listener.HasError) errorStatusTcs.TrySetResult();
        };

        listener.SyncState();

        await Task.WhenAll(polledTcs.Task, errorStatusTcs.Task).WaitAsync(TimeSpan.FromSeconds(5));

        Assert.True(listener.IsRunning);
        Assert.True(listener.HasError);
        Assert.Contains("409", listener.StatusText);

        var warnings = logger.GetSnapshot().Where(e => e.Level == LogLevel.Warning).ToList();
        Assert.Contains(warnings, w => w.Message.Contains("409") && w.Message.Contains("Webhook"));
    }

    [Fact]
    public async Task TelegramCommandListener_TokenChange_RestartsListenerAndResetsOffset()
    {
        var requestedUrls = new List<string>();
        var firstTokenDone = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var secondTokenPolled = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        int tok1Calls = 0;

        var handler = new StubHttpHandler(async (req, ct) =>
        {
            string uri = req.RequestUri?.ToString() ?? string.Empty;
            lock (requestedUrls) requestedUrls.Add(uri);

            if (uri.Contains("/bottok1/"))
            {
                int count = Interlocked.Increment(ref tok1Calls);
                if (count == 1)
                {
                    firstTokenDone.TrySetResult();
                    return new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = new StringContent("{\"ok\":true,\"result\":[{\"update_id\":50,\"message\":{\"chat\":{\"id\":123},\"text\":\"hello\"}}]}", Encoding.UTF8, "application/json")
                    };
                }

                await Task.Delay(Timeout.Infinite, ct);
            }

            if (uri.Contains("/bottok2/"))
            {
                secondTokenPolled.TrySetResult(uri);
                await Task.Delay(Timeout.Infinite, ct);
            }

            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("{\"ok\":true,\"result\":[]}", Encoding.UTF8, "application/json")
            };
        });

        var logger = new ActivityLogger(Path.Combine(_tempDir, "logs"));
        var cfgService = new ConfigService(Path.Combine(_tempDir, "cfg.json"));
        var orchestrator = new AutomationOrchestrator(
            cfgService,
            new AppLauncherService(logger),
            new TelegramNotificationService(new HttpClient(handler), logger),
            logger);

        var config = new AppConfig();
        config.Telegram.Enabled = true;
        config.Telegram.BotToken = "tok1";
        config.Telegram.ChatIds = "123";
        config.Telegram.EnableRemoteCommands = true;

        using var listener = new TelegramCommandListener(() => config, orchestrator, logger, new HttpClient(handler));
        listener.SyncState();
        await firstTokenDone.Task.WaitAsync(TimeSpan.FromSeconds(5));

        config.Telegram.BotToken = "tok2";
        listener.SyncState();

        string tok2Url = await secondTokenPolled.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Contains("/bottok2/getUpdates?offset=0", tok2Url);
    }

    [Fact]
    public async Task TelegramCommandListener_MonitoringCommands_ReturnExpectedMetricsAndLogs()
    {
        var sentBodies = new List<string>();
        var handler = new StubHttpHandler(async req =>
        {
            sentBodies.Add(await req.Content!.ReadAsStringAsync());
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("{\"ok\":true,\"result\":{\"message_id\":10}}", Encoding.UTF8, "application/json")
            };
        });

        var logger = new ActivityLogger(Path.Combine(_tempDir, "logs"));
        logger.Info(LogCategory.System, "Log line 1");
        logger.Success(LogCategory.Telegram, "Log line 2");

        var cfgService = new ConfigService(Path.Combine(_tempDir, "cfg.json"));
        var orchestrator = new AutomationOrchestrator(
            cfgService,
            new AppLauncherService(logger),
            new TelegramNotificationService(new HttpClient(handler), logger),
            logger);

        var fakeSys = new FakeRemoteSystemController
        {
            Metrics = new SystemMetrics(
                42,
                8192,
                16384,
                50,
                120,
                new[] { new DriveMetric("C:", 110.5, 476.0) })
        };

        var config = new AppConfig();
        config.Telegram.Enabled = true;
        config.Telegram.BotToken = "tok";
        config.Telegram.ChatIds = "123";

        using var listener = new TelegramCommandListener(
            () => config,
            orchestrator,
            logger,
            new HttpClient(handler),
            systemController: fakeSys);

        const string updates = """
        {
          "ok": true,
          "result": [
            { "update_id": 1, "message": { "chat": { "id": 123 }, "text": "/ping" } },
            { "update_id": 2, "message": { "chat": { "id": 123 }, "text": "/status" } },
            { "update_id": 3, "message": { "chat": { "id": 123 }, "text": "/sys" } },
            { "update_id": 4, "message": { "chat": { "id": 123 }, "text": "/logs 10" } }
          ]
        }
        """;

        await listener.ProcessUpdateJsonAsync(updates, config);

        Assert.Equal(4, sentBodies.Count);
        Assert.Contains("Pong!", ExtractReplyText(sentBodies[0]));
        string statusText = ExtractReplyText(sentBodies[1]);
        Assert.Contains("42%", statusText);
        Assert.Contains(8192.ToString("N0"), statusText);
        Assert.Contains($"{110.5:0.0} GB", ExtractReplyText(sentBodies[2]));
        Assert.Contains("Log line 2", ExtractReplyText(sentBodies[3]));
    }

    [Fact]
    public async Task TelegramCommandListener_ScreenCommand_SendsPhotoOrFallbackWarning()
    {
        var requests = new List<(string Url, string ContentType, byte[] Bytes)>();
        var handler = new StubHttpHandler(async req =>
        {
            string url = req.RequestUri?.ToString() ?? "";
            string ctHeader = req.Content?.Headers.ContentType?.ToString() ?? "";
            byte[] bytes = req.Content is not null ? await req.Content.ReadAsByteArrayAsync() : Array.Empty<byte>();
            requests.Add((url, ctHeader, bytes));
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("{\"ok\":true,\"result\":{\"message_id\":11}}", Encoding.UTF8, "application/json")
            };
        });

        var logger = new ActivityLogger(Path.Combine(_tempDir, "logs"));
        var cfgService = new ConfigService(Path.Combine(_tempDir, "cfg.json"));
        var orchestrator = new AutomationOrchestrator(
            cfgService,
            new AppLauncherService(logger),
            new TelegramNotificationService(new HttpClient(handler), logger),
            logger);

        var fakeSys = new FakeRemoteSystemController
        {
            ScreenshotBytes = new byte[] { 0x89, 0x50, 0x4E, 0x47, 1, 2, 3 }
        };

        var config = new AppConfig();
        config.Telegram.Enabled = true;
        config.Telegram.BotToken = "tok";
        config.Telegram.ChatIds = "123";

        using var listener = new TelegramCommandListener(
            () => config,
            orchestrator,
            logger,
            new HttpClient(handler),
            systemController: fakeSys);

        const string screenOkUpdate = """
        {
          "ok": true,
          "result": [
            { "update_id": 10, "message": { "chat": { "id": 123 }, "text": "/screen" } }
          ]
        }
        """;

        await listener.ProcessUpdateJsonAsync(screenOkUpdate, config);

        Assert.Single(requests);
        Assert.EndsWith("/sendPhoto", requests[0].Url);
        Assert.Contains("multipart/form-data", requests[0].ContentType);

        fakeSys.ScreenshotBytes = null;
        const string screenNullUpdate = """
        {
          "ok": true,
          "result": [
            { "update_id": 11, "message": { "chat": { "id": 123 }, "text": "/screenshot" } }
          ]
        }
        """;

        await listener.ProcessUpdateJsonAsync(screenNullUpdate, config);

        Assert.Equal(2, requests.Count);
        Assert.EndsWith("/sendMessage", requests[1].Url);
        string bodyText = ExtractReplyText(Encoding.UTF8.GetString(requests[1].Bytes));
        Assert.Contains("Không thể chụp màn hình", bodyText);
    }

    private static string ExtractReplyText(string jsonPayload)
    {
        using var doc = System.Text.Json.JsonDocument.Parse(jsonPayload);
        return WebUtility.HtmlDecode(doc.RootElement.GetProperty("text").GetString() ?? string.Empty);
    }

    [Fact]
    public async Task TelegramCommandListener_PowerCommands_InvokeSystemControllerActions_And_IgnoreRemovedCommands()
    {
        var sentBodies = new List<string>();
        var handler = new StubHttpHandler(async req =>
        {
            sentBodies.Add(await req.Content!.ReadAsStringAsync());
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("{\"ok\":true,\"result\":{\"message_id\":15}}", Encoding.UTF8, "application/json")
            };
        });

        var logger = new ActivityLogger(Path.Combine(_tempDir, "logs"));
        var cfgService = new ConfigService(Path.Combine(_tempDir, "cfg.json"));
        var orchestrator = new AutomationOrchestrator(
            cfgService,
            new AppLauncherService(logger),
            new TelegramNotificationService(new HttpClient(handler), logger),
            logger);

        var fakeSys = new FakeRemoteSystemController();

        var config = new AppConfig();
        config.Telegram.Enabled = true;
        config.Telegram.BotToken = "tok";
        config.Telegram.ChatIds = "123";

        using var listener = new TelegramCommandListener(
            () => config,
            orchestrator,
            logger,
            new HttpClient(handler),
            systemController: fakeSys,
            powerActionDelay: TimeSpan.Zero);

        const string updates = """
        {
          "ok": true,
          "result": [
            { "update_id": 50, "message": { "chat": { "id": 123 }, "text": "/lock" } },
            { "update_id": 51, "message": { "chat": { "id": 123 }, "text": "/sleep" } },
            { "update_id": 52, "message": { "chat": { "id": 123 }, "text": "/hibernate" } },
            { "update_id": 53, "message": { "chat": { "id": 123 }, "text": "/shutdown 60" } },
            { "update_id": 54, "message": { "chat": { "id": 123 }, "text": "/restart now" } },
            { "update_id": 55, "message": { "chat": { "id": 123 }, "text": "/cancel" } },
            { "update_id": 56, "message": { "chat": { "id": 123 }, "text": "/kill notepad" } },
            { "update_id": 57, "message": { "chat": { "id": 123 }, "text": "/apps" } },
            { "update_id": 58, "message": { "chat": { "id": 123 }, "text": "/run" } },
            { "update_id": 59, "message": { "chat": { "id": 123 }, "text": "/vms" } },
            { "update_id": 60, "message": { "chat": { "id": 123 }, "text": "/vmstart 1" } },
            { "update_id": 61, "message": { "chat": { "id": 123 }, "text": "/vmstop 1" } }
          ]
        }
        """;

        await listener.ProcessUpdateJsonAsync(updates, config);

        Assert.Equal(4, sentBodies.Count);
        Assert.Equal(1, fakeSys.LockCount);
        Assert.Equal(1, fakeSys.SleepCount);
        Assert.Equal(new[] { (true, 5) }, fakeSys.ScheduledPowerCalls);
        Assert.Equal(1, fakeSys.CancelPowerCount);
    }

    [Fact]
    public async Task TelegramCommandListener_PcMenuAndCallbackQuery_RendersInlineKeyboardAndExecutesAction()
    {
        var requests = new List<(string Url, string Body)>();
        var handler = new StubHttpHandler(async req =>
        {
            string body = req.Content is null ? string.Empty : await req.Content.ReadAsStringAsync();
            requests.Add((req.RequestUri?.ToString() ?? string.Empty, body));
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("{\"ok\":true}", Encoding.UTF8, "application/json")
            };
        });

        var logger = new ActivityLogger(Path.Combine(_tempDir, "logs"));
        var cfgService = new ConfigService(Path.Combine(_tempDir, "cfg.json"));
        var http = new HttpClient(handler);
        var orchestrator = new AutomationOrchestrator(
            cfgService,
            new AppLauncherService(logger),
            new TelegramNotificationService(http, logger),
            logger);

        var fakeSys = new FakeRemoteSystemController();
        var config = new AppConfig();
        config.Telegram.Enabled = true;
        config.Telegram.BotToken = "tok";
        config.Telegram.ChatIds = "-100555:42";
        config.Telegram.EnableRemoteCommands = true;

        using var listener = new TelegramCommandListener(
            () => config,
            orchestrator,
            logger,
            http,
            fakeSys,
            TimeSpan.Zero);

        const string pcAndCallbackUpdates = """
            {
              "ok": true,
              "result": [
                {
                  "update_id": 1,
                  "message": {
                    "chat": { "id": -100555 },
                    "message_thread_id": 42,
                    "is_topic_message": true,
                    "text": "/pc"
                  }
                },
                {
                  "update_id": 2,
                  "callback_query": {
                    "id": "cb-ping",
                    "data": "wp:ping",
                    "message": {
                      "message_id": 100,
                      "chat": { "id": -100555 },
                      "message_thread_id": 42,
                      "is_topic_message": true
                    }
                  }
                },
                {
                  "update_id": 3,
                  "callback_query": {
                    "id": "cb-confirm",
                    "data": "wp:confirm_restart",
                    "message": {
                      "message_id": 100,
                      "chat": { "id": -100555 },
                      "message_thread_id": 42,
                      "is_topic_message": true
                    }
                  }
                }
              ]
            }
            """;

        await listener.ProcessUpdateJsonAsync(pcAndCallbackUpdates, config);

        var sendMessages = requests.Where(r => r.Url.EndsWith("/sendMessage")).ToList();
        var answers = requests.Where(r => r.Url.EndsWith("/answerCallbackQuery")).ToList();

        Assert.Equal(3, sendMessages.Count);
        Assert.Equal(2, answers.Count);

        Assert.Contains("\"inline_keyboard\"", sendMessages[0].Body);
        Assert.Contains("wp:status", sendMessages[0].Body);
        Assert.Contains("wp:screen", sendMessages[0].Body);
        Assert.Contains("wp:sleep", sendMessages[0].Body);
        Assert.Contains("wp:confirm_restart", sendMessages[0].Body);
        Assert.DoesNotContain("wp:confirm_shutdown", sendMessages[0].Body);

        Assert.Contains("\"message_thread_id\":42", sendMessages[1].Body);
        Assert.Contains("Pong!", sendMessages[1].Body);

        Assert.Contains("wp:restart:30", sendMessages[2].Body);
        Assert.Contains("wp:restart:now", sendMessages[2].Body);
        Assert.Contains("wp:dismiss", sendMessages[2].Body);
        Assert.Empty(fakeSys.ScheduledPowerCalls);

        requests.Clear();
        const string executeRestartAndUnauthorized = """
            {
              "ok": true,
              "result": [
                {
                  "update_id": 4,
                  "callback_query": {
                    "id": "cb-exec",
                    "data": "wp:restart:30",
                    "message": {
                      "message_id": 101,
                      "chat": { "id": -100555 },
                      "message_thread_id": 42,
                      "is_topic_message": true
                    }
                  }
                },
                {
                  "update_id": 5,
                  "callback_query": {
                    "id": "cb-unauth",
                    "data": "wp:sleep",
                    "message": {
                      "message_id": 102,
                      "chat": { "id": 999999 }
                    }
                  }
                }
              ]
            }
            """;

        await listener.ProcessUpdateJsonAsync(executeRestartAndUnauthorized, config);

        Assert.Equal(new[] { (true, 30) }, fakeSys.ScheduledPowerCalls);
        Assert.Equal(0, fakeSys.SleepCount);
        var unauthAnswer = Assert.Single(requests, r => r.Url.EndsWith("/answerCallbackQuery") && r.Body.Contains("cb-unauth"));
        Assert.Contains("\"show_alert\":true", unauthAnswer.Body);
    }

    [Fact]
    public async Task TelegramCommandListener_IgnoresOtherBotMention_And_HandlesOwnMention()
    {
        var sentBodies = new List<string>();
        var handler = new StubHttpHandler(async req =>
        {
            if (req.Content is not null)
            {
                sentBodies.Add(await req.Content.ReadAsStringAsync());
            }
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("{\"ok\":true}", Encoding.UTF8, "application/json")
            };
        });

        var logger = new ActivityLogger(Path.Combine(_tempDir, "logs"));
        var cfgService = new ConfigService(Path.Combine(_tempDir, "cfg.json"));
        var http = new HttpClient(handler);
        var orchestrator = new AutomationOrchestrator(
            cfgService,
            new AppLauncherService(logger),
            new TelegramNotificationService(http, logger),
            logger);

        var config = new AppConfig();
        config.Telegram.Enabled = true;
        config.Telegram.BotToken = "tok";
        config.Telegram.ChatIds = "-100555";
        config.Telegram.EnableRemoteCommands = true;

        using var listener = new TelegramCommandListener(
            () => config,
            orchestrator,
            logger,
            http,
            botUsername: "winpilot_bot");

        const string updates = """
            {
              "ok": true,
              "result": [
                { "update_id": 1, "message": { "chat": { "id": -100555 }, "text": "/ping@other_bot" } },
                { "update_id": 2, "message": { "chat": { "id": -100555 }, "text": "/ping@WinPilot_Bot" } },
                { "update_id": 3, "message": { "chat": { "id": -100555 }, "text": "/ping" } }
              ]
            }
            """;

        await listener.ProcessUpdateJsonAsync(updates, config);

        Assert.Equal(2, sentBodies.Count);
        Assert.All(sentBodies, b => Assert.Contains("Pong!", b));
    }

    [Fact]
    public async Task TelegramCommandListener_RegistersScopedCommands_CompactInGroupsAndFullInPrivate()
    {
        var setCommandBodies = new List<string>();
        var allThreePosted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int getUpdatesCalls = 0;

        var handler = new StubHttpHandler(async (req, ct) =>
        {
            string uri = req.RequestUri?.ToString() ?? string.Empty;
            if (uri.EndsWith("/getMe"))
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("{\"ok\":true,\"result\":{\"id\":1,\"is_bot\":true,\"username\":\"my_pc_bot\"}}", Encoding.UTF8, "application/json")
                };
            }

            if (uri.EndsWith("/setMyCommands"))
            {
                string body = req.Content is null ? string.Empty : await req.Content.ReadAsStringAsync(ct);
                lock (setCommandBodies)
                {
                    setCommandBodies.Add(body);
                    if (setCommandBodies.Count >= 3)
                    {
                        allThreePosted.TrySetResult();
                    }
                }
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("{\"ok\":true,\"result\":true}", Encoding.UTF8, "application/json")
                };
            }

            if (uri.Contains("/getUpdates"))
            {
                if (Interlocked.Increment(ref getUpdatesCalls) == 1)
                {
                    return new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = new StringContent("{\"ok\":true,\"result\":[]}", Encoding.UTF8, "application/json")
                    };
                }
                await Task.Delay(Timeout.Infinite, ct);
            }

            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("{\"ok\":true}", Encoding.UTF8, "application/json")
            };
        });

        var logger = new ActivityLogger(Path.Combine(_tempDir, "logs"));
        var cfgService = new ConfigService(Path.Combine(_tempDir, "cfg.json"));
        var http = new HttpClient(handler);
        var orchestrator = new AutomationOrchestrator(
            cfgService,
            new AppLauncherService(logger),
            new TelegramNotificationService(http, logger),
            logger);

        var config = new AppConfig();
        config.Telegram.Enabled = true;
        config.Telegram.BotToken = "tok-scope";
        config.Telegram.ChatIds = "-100555";
        config.Telegram.EnableRemoteCommands = true;

        using var listener = new TelegramCommandListener(() => config, orchestrator, logger, http);
        listener.SyncState();
        await allThreePosted.Task.WaitAsync(TimeSpan.FromSeconds(5));

        List<string> captured;
        lock (setCommandBodies) captured = setCommandBodies.ToList();

        string? groupBody = captured.FirstOrDefault(b => b.Contains("\"all_group_chats\""));
        string? privateBody = captured.FirstOrDefault(b => b.Contains("\"all_private_chats\""));
        string? defaultBody = captured.FirstOrDefault(b => b.Contains("\"default\""));

        Assert.NotNull(groupBody);
        Assert.NotNull(privateBody);
        Assert.NotNull(defaultBody);

        using var groupDoc = JsonDocument.Parse(groupBody!);
        var groupCmds = groupDoc.RootElement.GetProperty("commands").EnumerateArray()
            .Select(c => c.GetProperty("command").GetString())
            .ToList();
        Assert.Equal(new[] { "pc", "help" }, groupCmds);

        using var privateDoc = JsonDocument.Parse(privateBody!);
        var privateCmds = privateDoc.RootElement.GetProperty("commands").EnumerateArray()
            .Select(c => c.GetProperty("command").GetString())
            .ToList();
        Assert.Contains("pc", privateCmds);
        Assert.Contains("status", privateCmds);
        Assert.Contains("screen", privateCmds);
        Assert.Contains("sleep", privateCmds);
        Assert.DoesNotContain("shutdown", privateCmds);
        Assert.True(privateCmds.Count > groupCmds.Count);

        // Verify getMe populated bot username so @other_bot is ignored while @my_pc_bot succeeds.
        const string mentionUpdates = """
            {
              "ok": true,
              "result": [
                { "update_id": 10, "message": { "chat": { "id": -100555 }, "text": "/ping@other_bot" } },
                { "update_id": 11, "message": { "chat": { "id": -100555 }, "text": "/ping@my_pc_bot" } }
              ]
            }
            """;
        await listener.ProcessUpdateJsonAsync(mentionUpdates, config);
        var pingLogs = logger.GetSnapshot().Where(e => e.Message.Contains("Nhận lệnh /ping")).ToList();
        Assert.Single(pingLogs);
    }

    [Fact]
    public async Task AutomationOrchestrator_UnlockAndStartupNotifications_AttachQuickMenuWhenRemoteCommandsEnabled()
    {
        var sentBodies = new List<string>();
        var handler = new StubHttpHandler(async req =>
        {
            if (req.Content is not null)
            {
                sentBodies.Add(await req.Content.ReadAsStringAsync());
            }
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("{\"ok\":true}", Encoding.UTF8, "application/json")
            };
        });

        var logger = new ActivityLogger(Path.Combine(_tempDir, "logs"));
        var cfgService = new ConfigService(Path.Combine(_tempDir, "cfg.json"));
        var http = new HttpClient(handler);
        var tgService = new TelegramNotificationService(http, logger);
        var orchestrator = new AutomationOrchestrator(
            cfgService,
            new AppLauncherService(logger),
            tgService,
            logger,
            pendingStore: new PendingNotificationStore(Path.Combine(_tempDir, "pending.json")));

        var config = new AppConfig();
        config.Telegram.Enabled = true;
        config.Telegram.BotToken = "tok";
        config.Telegram.ChatIds = "123456";
        config.Telegram.NotifyOnUnlock = true;
        config.Telegram.NotifyOnWake = true;
        config.Telegram.EnableRemoteCommands = true;

        await orchestrator.ExecuteUnlockNotificationAsync(config);
        await orchestrator.SendStartupTelegramAsync(config, Array.Empty<string>(), scheduleOfflineRecovery: false, networkWaitTimeoutOverrideSeconds: 0);
        await orchestrator.ExecuteWakeNotificationAsync(config);

        Assert.Equal(3, sentBodies.Count);
        Assert.All(sentBodies, b =>
        {
            Assert.Contains("\"reply_markup\"", b);
            Assert.Contains("wp:menu", b);
            Assert.Contains("wp:help", b);
        });

        sentBodies.Clear();
        config.Telegram.EnableRemoteCommands = false;
        await orchestrator.ExecuteUnlockNotificationAsync(config);

        var disabledBody = Assert.Single(sentBodies);
        Assert.DoesNotContain("\"reply_markup\"", disabledBody);
    }

    [Fact]
    public void ScheduledTaskService_BuildPreLogonRemoteXml_SetsUnlimitedExecution_BootAndFastStartupTriggers_And_DotnetRoot()
    {
        string xmlDefault = WindowsScheduledTaskService.BuildPreLogonRemoteTaskXml(
            @"D:\App\WinPilot.exe",
            @"C:\Users\TestUser\AppData\Roaming\WinPilot\config.json");

        var docDefault = XDocument.Parse(xmlDefault);
        XNamespace ns = "http://schemas.microsoft.com/windows/2004/02/mit/task";

        var triggers = docDefault.Root?.Element(ns + "Triggers");
        Assert.NotNull(triggers?.Element(ns + "BootTrigger"));
        var eventTrigger = triggers?.Element(ns + "EventTrigger");
        Assert.NotNull(eventTrigger);
        Assert.Contains("BootType']='1'", eventTrigger?.Element(ns + "Subscription")?.Value ?? string.Empty);

        var settings = docDefault.Root?.Element(ns + "Settings");
        Assert.Equal("PT0S", settings?.Element(ns + "ExecutionTimeLimit")?.Value);
        Assert.Equal("PT1M", settings?.Element(ns + "RestartOnFailure")?.Element(ns + "Interval")?.Value);
        Assert.Equal("3", settings?.Element(ns + "RestartOnFailure")?.Element(ns + "Count")?.Value);

        var execDefault = docDefault.Root?.Element(ns + "Actions")?.Element(ns + "Exec");
        Assert.Equal(@"D:\App\WinPilot.exe", execDefault?.Element(ns + "Command")?.Value);
        Assert.Equal(@"--remote-agent --config ""C:\Users\TestUser\AppData\Roaming\WinPilot\config.json""", execDefault?.Element(ns + "Arguments")?.Value);

        string xmlWithDotnet = WindowsScheduledTaskService.BuildPreLogonRemoteTaskXml(
            @"D:\App\WinPilot.exe",
            @"C:\Users\TestUser\AppData\Roaming\WinPilot\config.json",
            dotnetRoot: @"C:\Users\TestUser\AppData\Local\Microsoft\dotnet");

        var docDotnet = XDocument.Parse(xmlWithDotnet);
        var execDotnet = docDotnet.Root?.Element(ns + "Actions")?.Element(ns + "Exec");
        Assert.Equal("cmd.exe", execDotnet?.Element(ns + "Command")?.Value);
        string cmdArgs = execDotnet?.Element(ns + "Arguments")?.Value ?? string.Empty;
        Assert.Contains(@"DOTNET_ROOT=C:\Users\TestUser\AppData\Local\Microsoft\dotnet", cmdArgs);
        Assert.Contains(@"--remote-agent --config ""C:\Users\TestUser\AppData\Roaming\WinPilot\config.json""", cmdArgs);
    }

    [Fact]
    public void ConfigService_EnablePreLogonRemoteCommands_PersistsLocalMachineBotToken()
    {
        string cfgPath = Path.Combine(_tempDir, "cfg-prelogon-remote.json");
        var cfgService = new ConfigService(cfgPath);

        var config = new AppConfig();
        config.General.PreLogonBootNotifyEnabled = false;
        config.Telegram.Enabled = true;
        config.Telegram.EnableRemoteCommands = true;
        config.Telegram.EnablePreLogonRemoteCommands = true;
        config.Telegram.BotToken = "123456:SECRET_PRELOGON_TOKEN";

        cfgService.Save(config);

        string rawJson = File.ReadAllText(cfgPath);
        Assert.Contains("\"BootNotifyEncryptedBotToken\": \"dpapi-lm:", rawJson);

        var reloaded = cfgService.Load();
        Assert.True(reloaded.Telegram.EnablePreLogonRemoteCommands);
        Assert.Equal("123456:SECRET_PRELOGON_TOKEN", reloaded.Telegram.BotToken);
    }

    [Fact]
    public async Task RemoteAgentCoordinator_ExclusiveLock_WaitForRelease_And_UpdateOffsetPersistence()
    {
        Assert.False(RemoteAgentCoordinator.IsLockHeld(_tempDir, RemoteAgentCoordinator.TrayRemoteLockFileName));

        var lease = RemoteAgentCoordinator.TryAcquireExclusiveLock(_tempDir, RemoteAgentCoordinator.TrayRemoteLockFileName);
        Assert.NotNull(lease);
        Assert.True(RemoteAgentCoordinator.IsLockHeld(_tempDir, RemoteAgentCoordinator.TrayRemoteLockFileName));
        Assert.Null(RemoteAgentCoordinator.TryAcquireExclusiveLock(_tempDir, RemoteAgentCoordinator.TrayRemoteLockFileName));

        var waitTask = RemoteAgentCoordinator.WaitForLockReleaseAsync(
            _tempDir,
            RemoteAgentCoordinator.TrayRemoteLockFileName,
            TimeSpan.FromSeconds(2));

        await Task.Delay(150);
        lease!.Dispose();

        Assert.True(await waitTask);
        Assert.False(RemoteAgentCoordinator.IsLockHeld(_tempDir, RemoteAgentCoordinator.TrayRemoteLockFileName));

        RemoteAgentCoordinator.SaveUpdateOffset(_tempDir, "bot-token-a", 420);
        Assert.Equal(420, RemoteAgentCoordinator.LoadUpdateOffset(_tempDir, "bot-token-a"));
        Assert.Equal(0, RemoteAgentCoordinator.LoadUpdateOffset(_tempDir, "bot-token-b"));

        RemoteAgentCoordinator.SaveUpdateOffset(_tempDir, "bot-token-a", 455);
        Assert.Equal(455, RemoteAgentCoordinator.LoadUpdateOffset(_tempDir, "bot-token-a"));
    }

    [Fact]
    public async Task TelegramCommandListener_PreLogonMode_HandlesAllCommands_UsesEffectiveUser_And_StopsCleanly()
    {
        var sentBodies = new List<string>();
        var handler = new StubHttpHandler(async req =>
        {
            if (req.Content is not null)
            {
                sentBodies.Add(await req.Content.ReadAsStringAsync());
            }
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("{\"ok\":true,\"result\":{\"message_id\":77}}", Encoding.UTF8, "application/json")
            };
        });

        var logger = new ActivityLogger(Path.Combine(_tempDir, "logs"));
        logger.Info(LogCategory.System, "Log sample trước mở khóa");
        var cfgService = new ConfigService(Path.Combine(_tempDir, "cfg.json"));
        var http = new HttpClient(handler);
        var orchestrator = new AutomationOrchestrator(
            cfgService,
            new AppLauncherService(logger),
            new TelegramNotificationService(http, logger),
            logger);

        var fakeSys = new FakeRemoteSystemController();
        var config = new AppConfig();
        config.Telegram.Enabled = true;
        config.Telegram.BotToken = "prelogon-tok";
        config.Telegram.ChatIds = "123456";
        config.Telegram.EnableRemoteCommands = true;

        using var listener = new TelegramCommandListener(
            () => config,
            orchestrator,
            logger,
            http,
            systemController: fakeSys,
            powerActionDelay: TimeSpan.Zero,
            isPreLogonMode: true,
            userNameProvider: () => "TestUser",
            offsetStoreDirectory: _tempDir);

        const string updates = """
            {
              "ok": true,
              "result": [
                { "update_id": 200, "message": { "chat": { "id": 123456 }, "text": "/ping" } },
                { "update_id": 201, "message": { "chat": { "id": 123456 }, "text": "/status" } },
                { "update_id": 202, "message": { "chat": { "id": 123456 }, "text": "/sys" } },
                { "update_id": 203, "message": { "chat": { "id": 123456 }, "text": "/ip" } },
                { "update_id": 204, "message": { "chat": { "id": 123456 }, "text": "/logs 5" } },
                { "update_id": 205, "message": { "chat": { "id": 123456 }, "text": "/lock" } },
                { "update_id": 206, "message": { "chat": { "id": 123456 }, "text": "/sleep" } },
                { "update_id": 207, "message": { "chat": { "id": 123456 }, "text": "/restart 60" } },
                { "update_id": 208, "message": { "chat": { "id": 123456 }, "text": "/cancel" } }
              ]
            }
            """;

        await listener.ProcessUpdateJsonAsync(updates, config);

        Assert.Equal(9, sentBodies.Count);
        Assert.Contains("Chế độ trước mở khóa", ExtractReplyText(sentBodies[0]));
        Assert.Contains("TestUser", ExtractReplyText(sentBodies[1]));
        Assert.Contains("Chế độ trước mở khóa", ExtractReplyText(sentBodies[1]));
        Assert.Contains("TestUser — chưa đăng nhập", ExtractReplyText(sentBodies[2]));
        Assert.Contains("IP nội bộ (LAN)", ExtractReplyText(sentBodies[3]));
        Assert.Contains("Log sample trước mở khóa", ExtractReplyText(sentBodies[4]));
        Assert.Contains("đang ở màn hình khóa", ExtractReplyText(sentBodies[5]));
        Assert.Equal(0, fakeSys.LockCount);
        Assert.Equal(1, fakeSys.SleepCount);
        Assert.Equal(new[] { (true, 60) }, fakeSys.ScheduledPowerCalls);
        Assert.Equal(1, fakeSys.CancelPowerCount);
        Assert.Equal(209, RemoteAgentCoordinator.LoadUpdateOffset(_tempDir, "prelogon-tok"));

        listener.Stop("Đang nhường khay hệ thống");
        Assert.False(listener.IsRunning);
        Assert.Equal("Đang nhường khay hệ thống", listener.StatusText);
    }

    [Fact]
    public void WindowsUninstallService_BuildUninstallCommand_PrefersSideBySideUninstaller_And_FallsBackToFlag()
    {
        string isolatedDir = Path.Combine(_tempDir, "install");
        Directory.CreateDirectory(isolatedDir);
        string mainExe = Path.Combine(isolatedDir, "WinPilot.exe");

        Assert.Equal($"\"{mainExe}\" --uninstall", WindowsUninstallService.BuildUninstallCommand(mainExe));

        string uninstallerExe = Path.Combine(isolatedDir, "Uninstall-WinPilot.exe");
        File.WriteAllText(uninstallerExe, "stub");

        Assert.Equal($"\"{uninstallerExe}\"", WindowsUninstallService.BuildUninstallCommand(mainExe));
    }

    [Fact]
    public void WindowsUninstallService_IsDevelopmentBuildDirectory_DetectsBinAndRepoDirs_AllowsNormalUserDirs()
    {
        Assert.True(WindowsUninstallService.IsDevelopmentBuildDirectory(@"D:\project\WinPilot\src\WinPilot.App\bin\Debug\net8.0-windows"));
        Assert.True(WindowsUninstallService.IsDevelopmentBuildDirectory(@"D:\project\WinPilot\src\WinPilot.App\bin\Release\net8.0-windows"));
        Assert.True(WindowsUninstallService.IsDevelopmentBuildDirectory(@"D:\project\WinPilot\src\WinPilot.App\obj\Release"));

        string repoSimDir = Path.Combine(_tempDir, "repo", "publish");
        Directory.CreateDirectory(repoSimDir);
        File.WriteAllText(Path.Combine(_tempDir, "repo", "WinPilot.sln"), "");
        Assert.True(WindowsUninstallService.IsDevelopmentBuildDirectory(repoSimDir));

        string normalInstallDir = Path.Combine(_tempDir, "AppInstall");
        Directory.CreateDirectory(normalInstallDir);
        Assert.False(WindowsUninstallService.IsDevelopmentBuildDirectory(normalInstallDir));
    }

    [Fact]
    public void WindowsUninstallService_BuildPostExitCleanupScript_IncludesDeferredFilesAndDirs_And_SelfDeletes()
    {
        string script = WindowsUninstallService.BuildPostExitCleanupScript(
            new[] { @"C:\Apps\WinPilot\WinPilot.exe", @"C:\Apps\WinPilot\Uninstall-WinPilot.exe" },
            new[] { @"C:\Users\Test\AppData\Local\WinPilot" });

        Assert.Contains(@"del /F /Q ""C:\Apps\WinPilot\WinPilot.exe""", script);
        Assert.Contains(@"del /F /Q ""C:\Apps\WinPilot\Uninstall-WinPilot.exe""", script);
        Assert.Contains(@"rd /S /Q ""C:\Users\Test\AppData\Local\WinPilot""", script);
        Assert.Contains(@"del /F /Q ""%~f0""", script);
    }

    [Fact]
    public void WindowsUninstallService_RegisterAndUnregisterUninstallEntry_RoundTripsInCustomRegistryPath()
    {
        string testSubKey = $@"Software\WinPilotTests\Uninstall_{Guid.NewGuid():N}";
        string exeDir = Path.Combine(_tempDir, "portable");
        Directory.CreateDirectory(exeDir);
        string exePath = Path.Combine(exeDir, "WinPilot.exe");
        File.WriteAllBytes(exePath, new byte[4096]);

        try
        {
            WindowsUninstallService.RegisterUninstallEntry(exePath, "1.2.3", testSubKey);

            using (var key = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(testSubKey, writable: false))
            {
                Assert.NotNull(key);
                Assert.Equal("WinPilot", key!.GetValue("DisplayName"));
                Assert.Equal("1.2.3", key.GetValue("DisplayVersion"));
                Assert.Equal(exeDir, key.GetValue("InstallLocation"));
                Assert.Equal($"\"{exePath}\" --uninstall", key.GetValue("UninstallString"));
                Assert.Equal(1, key.GetValue("NoModify"));
            }

            WindowsUninstallService.UnregisterUninstallEntry(testSubKey);

            using var deletedKey = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(testSubKey, writable: false);
            Assert.Null(deletedKey);
        }
        finally
        {
            Microsoft.Win32.Registry.CurrentUser.DeleteSubKeyTree(testSubKey, throwOnMissingSubKey: false);
            Microsoft.Win32.Registry.CurrentUser.DeleteSubKey(@"Software\WinPilotTests", throwOnMissingSubKey: false);
        }
    }

    [Fact]
    public void UnlockPasscodeHasher_HashesAndVerifies_WithRandomSaltAndLengthBounds()
    {
        Assert.Throws<ArgumentException>(() => UnlockPasscodeHasher.Hash("123"));
        Assert.Throws<ArgumentException>(() => UnlockPasscodeHasher.Hash(new string('a', 65)));

        string hash1 = UnlockPasscodeHasher.Hash("  482910  ");
        string hash2 = UnlockPasscodeHasher.Hash("482910");

        Assert.StartsWith("pbkdf2-sha256:", hash1);
        Assert.NotEqual(hash1, hash2);
        Assert.True(UnlockPasscodeHasher.Verify("482910", hash1));
        Assert.True(UnlockPasscodeHasher.Verify(" 482910 ", hash1));
        Assert.False(UnlockPasscodeHasher.Verify("482911", hash1));
        Assert.False(UnlockPasscodeHasher.Verify("482910", "invalid-format"));
    }

    [Fact]
    public void UnlockRateLimiter_LocksOutAfterMaxFailures_And_ResetsAfterExpiryOrSuccess()
    {
        var now = new DateTimeOffset(2026, 12, 9, 7, 0, 0, TimeSpan.Zero);
        var limiter = new UnlockRateLimiter(
            maxFailures: 3,
            window: TimeSpan.FromMinutes(10),
            lockoutDuration: TimeSpan.FromMinutes(15),
            utcNowProvider: () => now);

        Assert.True(limiter.CheckAllowed().Allowed);

        var r1 = limiter.RecordFailure();
        Assert.False(r1.JustLockedOut);
        Assert.Equal(2, r1.RemainingAttempts);

        var r2 = limiter.RecordFailure();
        Assert.False(r2.JustLockedOut);
        Assert.Equal(1, r2.RemainingAttempts);

        var r3 = limiter.RecordFailure();
        Assert.True(r3.JustLockedOut);
        Assert.Equal(0, r3.RemainingAttempts);
        Assert.False(limiter.CheckAllowed().Allowed);

        now = now.AddMinutes(16);
        Assert.True(limiter.CheckAllowed().Allowed);

        limiter.RecordFailure();
        limiter.Reset();
        var afterReset = limiter.RecordFailure();
        Assert.Equal(2, afterReset.RemainingAttempts);
    }

    [Fact]
    public void LsaSecretStore_ParseUsernameAndDomain_And_EntropyDpapiRoundTrip()
    {
        Assert.Equal(("TestUser", string.Empty), LsaSecretStore.ParseUsernameAndDomain("TestUser", null));
        Assert.Equal(("TestUser", string.Empty), LsaSecretStore.ParseUsernameAndDomain(@".\TestUser", null));
        Assert.Equal(("TestUser", "CORP"), LsaSecretStore.ParseUsernameAndDomain(@"CORP\TestUser", null));
        Assert.Equal(("user@outlook.com", "MicrosoftAccount"), LsaSecretStore.ParseUsernameAndDomain(@"MicrosoftAccount\user@outlook.com", null));

        byte[] entropy = new byte[] { 1, 2, 3, 4, 5, 6, 7, 8 };
        byte[] wrongEntropy = new byte[] { 9, 9, 9, 9, 9, 9, 9, 9 };
        string cipher = LsaSecretStore.ProtectWithEntropy("MySecretPass!", entropy);
        Assert.DoesNotContain("MySecretPass!", cipher);
        Assert.Equal("MySecretPass!", LsaSecretStore.UnprotectWithEntropy(cipher, entropy));
        Assert.ThrowsAny<Exception>(() => LsaSecretStore.UnprotectWithEntropy(cipher, wrongEntropy));
    }

    [Fact]
    public void WtsSessionInspector_MatchesUser_FindsActiveRdpAndConsoleUnlocked()
    {
        var sessions = new[]
        {
            new WtsSessionSnapshot(1, "Console", "TestUser", "MYPC", WtsConnectState.Connected, SessionLockState.Locked),
            new WtsSessionSnapshot(2, "RDP-Tcp#0", "TestUser", "MYPC", WtsConnectState.Active, SessionLockState.Unlocked)
        };

        var rdp = WtsSessionInspector.FindActiveRdpSession(sessions, @"MicrosoftAccount\user@outlook.com", string.Empty, fallbackLocalUserName: "TestUser");
        Assert.NotNull(rdp);
        Assert.Equal((uint)2, rdp!.SessionId);
        Assert.False(WtsSessionInspector.IsConsoleUnlockedForUser(sessions, "TestUser", string.Empty));

        var unlockedSessions = new[]
        {
            new WtsSessionSnapshot(1, "Console", "TestUser", "MYPC", WtsConnectState.Active, SessionLockState.Unlocked)
        };
        Assert.True(WtsSessionInspector.IsConsoleUnlockedForUser(unlockedSessions, "TestUser", string.Empty));
    }

    [Fact]
    public void ConfigService_ExportToFile_StripsRemoteUnlockSecrets()
    {
        string cfgPath = Path.Combine(_tempDir, "config-unlock.json");
        var service = new ConfigService(cfgPath);

        var config = new AppConfig();
        config.RemoteUnlock.Enabled = true;
        config.RemoteUnlock.Username = "TestUser";
        config.RemoteUnlock.CredentialsStoredInLsa = true;
        config.RemoteUnlock.PasscodeHash = UnlockPasscodeHasher.Hash("987654");

        string exportPath = Path.Combine(_tempDir, "export-unlock.json");
        service.ExportToFile(config, exportPath, includeSecrets: false);

        var exported = service.ImportFromFile(exportPath);
        Assert.False(exported.RemoteUnlock.Enabled);
        Assert.False(exported.RemoteUnlock.CredentialsStoredInLsa);
        Assert.Equal(string.Empty, exported.RemoteUnlock.PasscodeHash);
    }

    [Fact]
    public void WindowsUninstallService_NeedsAdminCleanup_DetectsStoredLsaCredentials()
    {
        string appDataDir = Path.Combine(_tempDir, "appdata-lsa");
        Directory.CreateDirectory(appDataDir);
        var cfgService = new ConfigService(Path.Combine(appDataDir, "config.json"));
        var cfg = new AppConfig();
        cfg.RemoteUnlock.CredentialsStoredInLsa = true;
        cfgService.Save(cfg);

        var taskService = new WindowsScheduledTaskService();
        Assert.True(WindowsUninstallService.NeedsAdminCleanup(taskService, appDataDir));
    }

    [Fact]
    public async Task TelegramCommandListener_Unlock_EnforcesSecurityAndExecutesOnValidPasscode()
    {
        var requests = new List<(string Uri, string Body)>();
        var handler = new StubHttpHandler(async req =>
        {
            string body = req.Content is not null ? await req.Content.ReadAsStringAsync() : string.Empty;
            requests.Add((req.RequestUri?.ToString() ?? string.Empty, body));
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("{\"ok\":true,\"result\":{\"message_id\":1}}", Encoding.UTF8, "application/json")
            };
        });

        var logger = new ActivityLogger(Path.Combine(_tempDir, "logs-unlock"));
        var cfgService = new ConfigService(Path.Combine(_tempDir, "cfg-unlock.json"));
        var http = new HttpClient(handler);
        var orchestrator = new AutomationOrchestrator(cfgService, new AppLauncherService(logger), new TelegramNotificationService(http, logger), logger);
        var fakeSys = new FakeRemoteSystemController();

        var config = new AppConfig();
        config.Telegram.Enabled = true;
        config.Telegram.BotToken = "123:tok";
        config.Telegram.ChatIds = "777";
        config.Telegram.EnableRemoteCommands = true;
        config.RemoteUnlock.Enabled = true;
        config.RemoteUnlock.PasscodeHash = UnlockPasscodeHasher.Hash("654321");

        var limiter = new UnlockRateLimiter(maxFailures: 2, window: TimeSpan.FromMinutes(10), lockoutDuration: TimeSpan.FromMinutes(15));
        using var listener = new TelegramCommandListener(
            () => config,
            orchestrator,
            logger,
            http,
            systemController: fakeSys,
            unlockRateLimiter: limiter);

        static string ExtractText(string body)
        {
            using var doc = JsonDocument.Parse(body);
            string raw = doc.RootElement.TryGetProperty("text", out var t) ? (t.GetString() ?? string.Empty) : string.Empty;
            return WebUtility.HtmlDecode(raw);
        }

        // 1. Group chat blocked + message deleted
        const string groupUpdate = """
        {
          "ok": true,
          "result": [
            { "update_id": 1, "message": { "message_id": 101, "chat": { "id": 777, "type": "supergroup" }, "text": "/unlock 654321" } }
          ]
        }
        """;
        await listener.ProcessUpdateJsonAsync(groupUpdate, config);
        Assert.Contains(requests, r => r.Uri.EndsWith("/deleteMessage") && r.Body.Contains("101"));
        Assert.Contains(requests, r => r.Uri.EndsWith("/sendMessage") && ExtractText(r.Body).Contains("Private Chat"));
        Assert.Empty(fakeSys.UnlockCalls);

        requests.Clear();

        // 2. Wrong passcode triggers delete + failure count + lockout on 2nd failure
        const string wrongPassUpdate = """
        {
          "ok": true,
          "result": [
            { "update_id": 2, "message": { "message_id": 102, "chat": { "id": 777, "type": "private" }, "text": "/unlock 000000" } },
            { "update_id": 3, "message": { "message_id": 103, "chat": { "id": 777, "type": "private" }, "text": "/unlock 111111" } }
          ]
        }
        """;
        await listener.ProcessUpdateJsonAsync(wrongPassUpdate, config);
        Assert.Contains(requests, r => r.Uri.EndsWith("/deleteMessage") && r.Body.Contains("102"));
        Assert.Contains(requests, r => r.Uri.EndsWith("/deleteMessage") && r.Body.Contains("103"));
        Assert.Contains(requests, r => r.Uri.EndsWith("/sendMessage") && ExtractText(r.Body).Contains("tạm khóa"));
        Assert.Empty(fakeSys.UnlockCalls);

        // 3. Reset limiter and send valid passcode in private chat
        limiter.Reset();
        requests.Clear();
        const string validUpdate = """
        {
          "ok": true,
          "result": [
            { "update_id": 4, "message": { "message_id": 104, "chat": { "id": 777, "type": "private" }, "text": "/unlock 654321" } }
          ]
        }
        """;
        await listener.ProcessUpdateJsonAsync(validUpdate, config);
        Assert.Contains(requests, r => r.Uri.EndsWith("/deleteMessage") && r.Body.Contains("104"));
        Assert.Single(fakeSys.UnlockCalls);
        Assert.Equal("654321", fakeSys.UnlockCalls[0]);
        Assert.Contains(requests, r => r.Uri.EndsWith("/sendMessage") && ExtractText(r.Body).Contains("Đã mở khóa thành công"));
    }

    [Fact]
    public async Task TelegramCommandListener_ControlPanelUnlockButton_PromptsForceReply_And_UnlocksOnPasscodeReply()
    {
        var requests = new List<(string Uri, string Body)>();
        var handler = new StubHttpHandler(async req =>
        {
            string body = req.Content is not null ? await req.Content.ReadAsStringAsync() : string.Empty;
            requests.Add((req.RequestUri?.ToString() ?? string.Empty, body));
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("{\"ok\":true,\"result\":{\"message_id\":1}}", Encoding.UTF8, "application/json")
            };
        });

        var logger = new ActivityLogger(Path.Combine(_tempDir, "logs-unlock-menu"));
        var cfgService = new ConfigService(Path.Combine(_tempDir, "cfg-unlock-menu.json"));
        var http = new HttpClient(handler);
        var orchestrator = new AutomationOrchestrator(cfgService, new AppLauncherService(logger), new TelegramNotificationService(http, logger), logger);
        var fakeSys = new FakeRemoteSystemController();

        var config = new AppConfig();
        config.Telegram.Enabled = true;
        config.Telegram.BotToken = "123:tok";
        config.Telegram.ChatIds = "777";
        config.Telegram.EnableRemoteCommands = true;
        config.RemoteUnlock.Enabled = true;
        config.RemoteUnlock.PasscodeHash = UnlockPasscodeHasher.Hash("654321");

        using var listener = new TelegramCommandListener(
            () => config,
            orchestrator,
            logger,
            http,
            systemController: fakeSys);

        static string ExtractText(string body)
        {
            using var doc = JsonDocument.Parse(body);
            string raw = doc.RootElement.TryGetProperty("text", out var t) ? (t.GetString() ?? string.Empty) : string.Empty;
            return WebUtility.HtmlDecode(raw);
        }

        // 1. /pc includes wp:unlock button
        const string pcUpdate = """
        {
          "ok": true,
          "result": [
            { "update_id": 10, "message": { "message_id": 200, "chat": { "id": 777, "type": "private" }, "text": "/pc" } }
          ]
        }
        """;
        await listener.ProcessUpdateJsonAsync(pcUpdate, config);
        Assert.Contains(requests, r => r.Uri.EndsWith("/sendMessage") && r.Body.Contains("wp:unlock"));

        requests.Clear();

        // 2. wp:unlock in group chat is rejected and does NOT arm pending unlock
        const string groupCbUpdate = """
        {
          "ok": true,
          "result": [
            {
              "update_id": 11,
              "callback_query": {
                "id": "cb-group",
                "data": "wp:unlock",
                "message": { "message_id": 201, "chat": { "id": 777, "type": "supergroup" } }
              }
            },
            { "update_id": 12, "message": { "message_id": 202, "chat": { "id": 777, "type": "supergroup" }, "text": "654321" } }
          ]
        }
        """;
        await listener.ProcessUpdateJsonAsync(groupCbUpdate, config);
        Assert.Contains(requests, r => r.Uri.EndsWith("/sendMessage") && ExtractText(r.Body).Contains("Private Chat"));
        Assert.DoesNotContain(requests, r => r.Uri.EndsWith("/deleteMessage"));
        Assert.Empty(fakeSys.UnlockCalls);

        requests.Clear();

        // 3. wp:unlock in private chat sends ForceReply, then plain passcode deletes message & unlocks
        const string privateCbAndReply = """
        {
          "ok": true,
          "result": [
            {
              "update_id": 13,
              "callback_query": {
                "id": "cb-priv",
                "data": "wp:unlock",
                "message": { "message_id": 203, "chat": { "id": 777, "type": "private" } }
              }
            },
            { "update_id": 14, "message": { "message_id": 204, "chat": { "id": 777, "type": "private" }, "text": "654321" } }
          ]
        }
        """;
        await listener.ProcessUpdateJsonAsync(privateCbAndReply, config);
        Assert.Contains(requests, r => r.Uri.EndsWith("/sendMessage") && r.Body.Contains("\"force_reply\":true"));
        Assert.Contains(requests, r => r.Uri.EndsWith("/deleteMessage") && r.Body.Contains("204"));
        Assert.Single(fakeSys.UnlockCalls);
        Assert.Equal("654321", fakeSys.UnlockCalls[0]);
        Assert.Contains(requests, r => r.Uri.EndsWith("/sendMessage") && ExtractText(r.Body).Contains("Đã mở khóa thành công"));
    }

    [Fact]
    public async Task TelegramCommandListener_DetectsPrivateChatConflict_And_CapturesPrivateChatId()
    {
        var requests = new List<(string Uri, string Body)>();
        var handler = new StubHttpHandler(async req =>
        {
            string body = req.Content is not null ? await req.Content.ReadAsStringAsync() : string.Empty;
            requests.Add((req.RequestUri?.ToString() ?? string.Empty, body));
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("{\"ok\":true,\"result\":{\"message_id\":1}}", Encoding.UTF8, "application/json")
            };
        });

        var logger = new ActivityLogger(Path.Combine(_tempDir, "logs-conflict"));
        var cfgService = new ConfigService(Path.Combine(_tempDir, "cfg-conflict.json"));
        var http = new HttpClient(handler);
        var orchestrator = new AutomationOrchestrator(cfgService, new AppLauncherService(logger), new TelegramNotificationService(http, logger), logger);

        var config = new AppConfig();
        config.Telegram.Enabled = true;
        config.Telegram.BotToken = "123:tok";
        config.Telegram.DestinationType = TelegramDestinationType.ForumTopic;
        config.Telegram.ForumChatId = "-1001234567890";
        config.Telegram.TopicId = "2";
        config.Telegram.EnableRemoteCommands = true;
        config.RemoteUnlock.Enabled = true;
        config.RemoteUnlock.AllowInGroupChats = false;
        config.RemoteUnlock.PasscodeHash = UnlockPasscodeHasher.Hash("654321");

        using var listener = new TelegramCommandListener(
            () => config,
            orchestrator,
            logger,
            http,
            systemController: new FakeRemoteSystemController());

        static string ExtractText(string body)
        {
            using var doc = JsonDocument.Parse(body);
            string raw = doc.RootElement.TryGetProperty("text", out var t) ? (t.GetString() ?? string.Empty) : string.Empty;
            return WebUtility.HtmlDecode(raw);
        }

        // 1. Group /unlock when only group ID is authorized explains the conflict and records sender's user ID
        const string groupUnlock = """
        {
          "ok": true,
          "result": [
            {
              "update_id": 1,
              "message": {
                "message_id": 300,
                "from": { "id": 1122334455 },
                "chat": { "id": -1001234567890, "type": "supergroup" },
                "text": "/unlock"
              }
            }
          ]
        }
        """;
        await listener.ProcessUpdateJsonAsync(groupUnlock, config);
        Assert.Equal("1122334455", listener.LastDetectedPrivateChatId);
        Assert.Contains(requests, r =>
            r.Uri.EndsWith("/sendMessage") &&
            ExtractText(r.Body).Contains("1122334455") &&
            ExtractText(r.Body).Contains("Chat ID cá nhân"));

        // 2. Unauthorized private /start also records private chat ID
        const string privateStart = """
        {
          "ok": true,
          "result": [
            {
              "update_id": 2,
              "message": {
                "message_id": 301,
                "from": { "id": 99887766 },
                "chat": { "id": 99887766, "type": "private" },
                "text": "/start"
              }
            }
          ]
        }
        """;
        await listener.ProcessUpdateJsonAsync(privateStart, config);
        Assert.Equal("99887766", listener.LastDetectedPrivateChatId);

        // 3. Setting RemoteUnlock.PrivateChatId authorizes private chat alongside Forum group without touching AllowedCommandChatIds
        config.RemoteUnlock.PrivateChatId = "1122334455";
        var authorized = TelegramCommandListener.GetAuthorizedChatIds(config.Telegram, config.RemoteUnlock);
        Assert.Contains("-1001234567890", authorized);
        Assert.Contains("1122334455", authorized);
        Assert.Equal(string.Empty, config.Telegram.AllowedCommandChatIds);

        requests.Clear();
        const string authorizedPrivatePc = """
        {
          "ok": true,
          "result": [
            {
              "update_id": 3,
              "message": {
                "message_id": 302,
                "from": { "id": 1122334455 },
                "chat": { "id": 1122334455, "type": "private" },
                "text": "/pc"
              }
            }
          ]
        }
        """;
        await listener.ProcessUpdateJsonAsync(authorizedPrivatePc, config);
        Assert.Contains(requests, r => r.Uri.EndsWith("/sendMessage") && r.Body.Contains("wp:unlock"));
    }

    private sealed class FakeRemoteSystemController : IRemoteSystemController
    {
        public SystemMetrics Metrics { get; set; } = new(10, 4096, 16384, 25, 90, new[] { new DriveMetric("C:", 100.0, 500.0) });
        public byte[]? ScreenshotBytes { get; set; }
        public int LockCount { get; private set; }
        public int SleepCount { get; private set; }
        public List<(bool Restart, int DelaySeconds)> ScheduledPowerCalls { get; } = new();
        public int CancelPowerCount { get; private set; }
        public List<string> UnlockCalls { get; } = new();
        public (bool Success, string Detail) UnlockResult { get; set; } = (true, "🔓 Đã mở khóa thành công");

        public SystemMetrics GetSystemMetrics() => Metrics;

        public (bool Success, string Detail) LockWorkstation()
        {
            LockCount++;
            return (true, "Đã khóa màn hình");
        }

        public (bool Success, string Detail) Sleep()
        {
            SleepCount++;
            return (true, "Sleep");
        }

        public (bool Success, string Detail) SchedulePowerAction(bool restart, int delaySeconds)
        {
            ScheduledPowerCalls.Add((restart, delaySeconds));
            return (true, $"Scheduled {(restart ? "restart" : "shutdown")} in {delaySeconds}s");
        }

        public (bool Success, string Detail) CancelScheduledPowerAction()
        {
            CancelPowerCount++;
            return (true, "Cancelled");
        }

        public byte[]? CaptureScreenPng() => ScreenshotBytes;

        public Task<(bool Success, string Detail)> UnlockWorkstationAsync(string passcode, CancellationToken ct = default)
        {
            UnlockCalls.Add(passcode);
            return Task.FromResult(UnlockResult);
        }
    }

    [Fact]
    public void OfflineEventJournal_PersistsDeduplicatesBootSession_AndFormatsDigest()
    {
        string journalPath = Path.Combine(_tempDir, "unsent-events.json");
        var journal = new OfflineEventJournal(journalPath);

        var t1 = new DateTimeOffset(2026, 12, 9, 8, 0, 0, TimeSpan.FromHours(7));
        var first = journal.RecordAttempt(isStartup: true, "Khởi động máy", t1, bootSessionId: "evt27:100");
        var dup = journal.RecordAttempt(isStartup: true, "Khởi động máy", t1.AddSeconds(15), bootSessionId: "evt27:100");

        Assert.Equal(first.Id, dup.Id);
        Assert.Equal(t1, dup.OccurredAt);
        Assert.Single(new OfflineEventJournal(journalPath).LoadAll());

        var htmlEntry = journal.RecordAttempt(
            isStartup: false,
            "Tắt máy <Test> & Co",
            t1.AddMinutes(5),
            initialReason: "Lỗi <DNS> & Timeout");

        var prior = journal.LoadPriorUnsent(excludeId: "other", excludeBootSessionId: "evt27:999");
        Assert.Equal(2, prior.Count);

        string htmlDigest = OfflineEventJournal.AppendUnsentDigest("<b>Hiện tại</b>", prior, "HTML");
        Assert.Contains("Nhật ký sự kiện trước đó chưa gửi được (2)", htmlDigest);
        Assert.Contains("Tắt máy &lt;Test&gt; &amp; Co", htmlDigest);
        Assert.Contains("Lỗi &lt;DNS&gt; &amp; Timeout", htmlDigest);

        string plainDigest = OfflineEventJournal.AppendUnsentDigest("Hiện tại", prior, "");
        Assert.Contains("Tắt máy <Test> & Co", plainDigest);
        Assert.Contains("(Lỗi <DNS> & Timeout)", plainDigest);

        // Cap at MaxStoredEntries and verify truncation under maxTotalLength.
        for (int i = 0; i < 35; i++)
        {
            journal.RecordAttempt(isStartup: false, $"Sự kiện #{i}", t1.AddMinutes(10 + i));
        }

        var reloaded = new OfflineEventJournal(journalPath).LoadAll();
        Assert.Equal(OfflineEventJournal.MaxStoredEntries, reloaded.Count);

        string capped = OfflineEventJournal.AppendUnsentDigest("<b>Boot</b>", reloaded, "HTML", maxTotalLength: 600);
        Assert.True(capped.Length <= 600);
        Assert.Contains("sự kiện cũ hơn trước đó", capped);
        Assert.DoesNotContain(htmlEntry.EventLabel, capped);
    }

    [Fact]
    public async Task AutomationOrchestrator_StartupCancelledBeforeRetryCompletes_PersistsJournalAndAttachesNextBoot()
    {
        bool failRequests = true;
        var sentMessages = new List<string>();
        var handler = new StubHttpHandler(async (req, ct) =>
        {
            if (failRequests)
            {
                await Task.Delay(50, ct);
                throw new HttpRequestException("Offline");
            }

            string raw = await req.Content!.ReadAsStringAsync(ct);
            using var doc = JsonDocument.Parse(raw);
            sentMessages.Add(doc.RootElement.GetProperty("text").GetString() ?? string.Empty);
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("{\"ok\":true}", Encoding.UTF8, "application/json")
            };
        });

        var logger = new ActivityLogger(Path.Combine(_tempDir, "logs"));
        var cfgService = new ConfigService(Path.Combine(_tempDir, "config.json"));
        var pendingStore = new PendingNotificationStore(Path.Combine(_tempDir, "pending-notifications.json"));
        var journal = new OfflineEventJournal(Path.Combine(_tempDir, "unsent-events.json"));
        var orchestrator = new AutomationOrchestrator(
            cfgService,
            new AppLauncherService(logger),
            new TelegramNotificationService(new HttpClient(handler), logger),
            logger,
            pendingStore: pendingStore,
            offlineJournal: journal,
            uncleanShutdownProvider: () => null);

        var config = new AppConfig();
        config.Telegram.Enabled = true;
        config.Telegram.BotToken = "tok";
        config.Telegram.ChatIds = "123";

        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(20));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            orchestrator.SendStartupTelegramAsync(
                config,
                Array.Empty<string>(),
                cts.Token,
                scheduleOfflineRecovery: false,
                networkWaitTimeoutOverrideSeconds: 10,
                bootSessionId: "evt27:201"));

        Assert.Empty(pendingStore.LoadAll());
        var missed = Assert.Single(journal.LoadAll());
        Assert.Equal("Khởi động máy", missed.EventLabel);
        Assert.Equal("evt27:201", missed.BootSessionId);

        failRequests = false;
        var nextRes = await orchestrator.SendStartupTelegramAsync(
            config,
            Array.Empty<string>(),
            scheduleOfflineRecovery: false,
            networkWaitTimeoutOverrideSeconds: 0,
            bootSessionId: "evt27:202");

        Assert.True(nextRes.AllSucceeded);
        string body = Assert.Single(sentMessages);
        Assert.Contains("Nhật ký sự kiện trước đó chưa gửi được", body);
        Assert.Contains("Khởi động máy", body);
        Assert.Empty(journal.LoadAll());
    }

    [Fact]
    public async Task AutomationOrchestrator_OfflineShutdownAndLock_AttachedInOrderToNextStartup()
    {
        bool failRequests = true;
        var sentTexts = new List<string>();
        var handler = new StubHttpHandler(async req =>
        {
            if (failRequests)
            {
                throw new HttpRequestException("No internet");
            }

            string raw = await req.Content!.ReadAsStringAsync();
            using var doc = JsonDocument.Parse(raw);
            sentTexts.Add(doc.RootElement.GetProperty("text").GetString() ?? string.Empty);
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("{\"ok\":true}", Encoding.UTF8, "application/json")
            };
        });

        var logger = new ActivityLogger(Path.Combine(_tempDir, "logs"));
        var cfgService = new ConfigService(Path.Combine(_tempDir, "config.json"));
        var journal = new OfflineEventJournal(Path.Combine(_tempDir, "unsent-events.json"));
        var orchestrator = new AutomationOrchestrator(
            cfgService,
            new AppLauncherService(logger),
            new TelegramNotificationService(new HttpClient(handler), logger),
            logger,
            pendingStore: new PendingNotificationStore(Path.Combine(_tempDir, "pending-notifications.json")),
            offlineJournal: journal,
            uncleanShutdownProvider: () => null);

        var config = new AppConfig();
        config.Telegram.Enabled = true;
        config.Telegram.BotToken = "tok";
        config.Telegram.ChatIds = "123";
        config.Telegram.NotifyOnLock = true;
        config.Telegram.NotifyOnShutdown = true;

        var lockRes = orchestrator.ExecuteShutdownNotificationSync(config, ShutdownEventKind.Lock);
        await Task.Delay(25);
        var shutdownRes = orchestrator.ExecuteShutdownNotificationSync(config, ShutdownEventKind.ShutdownOrRestart);

        Assert.NotNull(lockRes);
        Assert.False(lockRes!.AllSucceeded);
        Assert.NotNull(shutdownRes);
        Assert.False(shutdownRes!.AllSucceeded);
        Assert.Equal(2, journal.LoadAll().Count);

        failRequests = false;
        var bootRes = await orchestrator.SendStartupTelegramAsync(
            config,
            Array.Empty<string>(),
            scheduleOfflineRecovery: false,
            networkWaitTimeoutOverrideSeconds: 0,
            bootSessionId: "evt27:250");

        Assert.True(bootRes.AllSucceeded);
        string msg = Assert.Single(sentTexts);
        int lockIdx = msg.IndexOf("Màn hình đã bị khóa (Lock)", StringComparison.Ordinal);
        int shutdownIdx = msg.IndexOf("Tắt máy / Khởi động lại", StringComparison.Ordinal);
        Assert.True(lockIdx > 0 && shutdownIdx > lockIdx);
        Assert.Empty(journal.LoadAll());
    }

    [Fact]
    public async Task AutomationOrchestrator_NextBootAttachesMissedEvent_ClearsPendingStoreWithoutDuplicateFlush()
    {
        bool failRequests = true;
        int sendCalls = 0;
        var sentTexts = new List<string>();
        var handler = new StubHttpHandler(async req =>
        {
            Interlocked.Increment(ref sendCalls);
            if (failRequests)
            {
                throw new HttpRequestException("Offline");
            }

            string raw = await req.Content!.ReadAsStringAsync();
            using var doc = JsonDocument.Parse(raw);
            sentTexts.Add(doc.RootElement.GetProperty("text").GetString() ?? string.Empty);
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("{\"ok\":true}", Encoding.UTF8, "application/json")
            };
        });

        var logger = new ActivityLogger(Path.Combine(_tempDir, "logs"));
        var cfgService = new ConfigService(Path.Combine(_tempDir, "config.json"));
        var pendingStore = new PendingNotificationStore(Path.Combine(_tempDir, "pending-notifications.json"));
        var journal = new OfflineEventJournal(Path.Combine(_tempDir, "unsent-events.json"));
        var orchestrator = new AutomationOrchestrator(
            cfgService,
            new AppLauncherService(logger),
            new TelegramNotificationService(new HttpClient(handler), logger),
            logger,
            pendingStore: pendingStore,
            offlineJournal: journal,
            uncleanShutdownProvider: () => null);

        var config = new AppConfig();
        config.Telegram.Enabled = true;
        config.Telegram.BotToken = "tok";
        config.Telegram.ChatIds = "123";

        var boot1 = await orchestrator.SendStartupTelegramAsync(
            config,
            Array.Empty<string>(),
            scheduleOfflineRecovery: false,
            networkWaitTimeoutOverrideSeconds: 0,
            bootSessionId: "evt27:301");

        Assert.False(boot1.AllSucceeded);
        Assert.Single(journal.LoadAll());
        Assert.Single(pendingStore.LoadAll());

        failRequests = false;
        var boot2 = await orchestrator.SendStartupTelegramAsync(
            config,
            Array.Empty<string>(),
            scheduleOfflineRecovery: false,
            networkWaitTimeoutOverrideSeconds: 0,
            bootSessionId: "evt27:302");

        Assert.True(boot2.AllSucceeded);
        int callsAfterBoot2 = sendCalls;
        string boot2Text = Assert.Single(sentTexts);
        Assert.Contains("Nhật ký sự kiện trước đó chưa gửi được (1)", boot2Text);

        await orchestrator.FlushPendingNotificationsAsync(config);
        Assert.Equal(callsAfterBoot2, sendCalls);
        Assert.Empty(pendingStore.LoadAll());
        Assert.Empty(journal.LoadAll());
    }

    [Fact]
    public async Task AutomationOrchestrator_SimulatedAndTestNotifications_DoNotPolluteOrConsumeJournal()
    {
        bool failRequests = true;
        var sentTexts = new List<string>();
        var handler = new StubHttpHandler(async req =>
        {
            if (failRequests)
            {
                throw new HttpRequestException("Offline");
            }

            string raw = await req.Content!.ReadAsStringAsync();
            using var doc = JsonDocument.Parse(raw);
            sentTexts.Add(doc.RootElement.GetProperty("text").GetString() ?? string.Empty);
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("{\"ok\":true}", Encoding.UTF8, "application/json")
            };
        });

        var logger = new ActivityLogger(Path.Combine(_tempDir, "logs"));
        var cfgService = new ConfigService(Path.Combine(_tempDir, "config.json"));
        var journal = new OfflineEventJournal(Path.Combine(_tempDir, "unsent-events.json"));
        var realEntry = journal.RecordAttempt(
            isStartup: true,
            "Khởi động máy",
            new DateTimeOffset(2026, 12, 9, 7, 30, 0, TimeSpan.FromHours(7)),
            bootSessionId: "evt27:350");

        var orchestrator = new AutomationOrchestrator(
            cfgService,
            new AppLauncherService(logger),
            new TelegramNotificationService(new HttpClient(handler), logger),
            logger,
            pendingStore: new PendingNotificationStore(Path.Combine(_tempDir, "pending-notifications.json")),
            offlineJournal: journal,
            uncleanShutdownProvider: () => null);

        var config = new AppConfig();
        config.Telegram.Enabled = true;
        config.Telegram.BotToken = "tok";
        config.Telegram.ChatIds = "123";
        config.Telegram.NotifyOnShutdown = true;

        var simRes = orchestrator.ExecuteShutdownNotificationSync(config, ShutdownEventKind.Simulated);
        Assert.NotNull(simRes);
        Assert.False(simRes!.AllSucceeded);
        var onlyEntry = Assert.Single(journal.LoadAll());
        Assert.Equal(realEntry.Id, onlyEntry.Id);

        failRequests = false;
        var testRes = await orchestrator.SendStartupTelegramAsync(
            config,
            Array.Empty<string>(),
            scheduleOfflineRecovery: false,
            networkWaitTimeoutOverrideSeconds: 0,
            recordOfflineJournal: false);

        Assert.True(testRes.AllSucceeded);
        string testMsg = Assert.Single(sentTexts);
        Assert.DoesNotContain("Nhật ký sự kiện trước đó chưa gửi được", testMsg);
        Assert.Single(journal.LoadAll());
    }

    [Fact]
    public async Task AutomationOrchestrator_ConsecutiveOfflineBoots_KeepAllEntriesUntilSuccess()
    {
        bool failRequests = true;
        var sentTexts = new List<string>();
        var handler = new StubHttpHandler(async req =>
        {
            if (failRequests)
            {
                throw new HttpRequestException("Offline");
            }

            string raw = await req.Content!.ReadAsStringAsync();
            using var doc = JsonDocument.Parse(raw);
            sentTexts.Add(doc.RootElement.GetProperty("text").GetString() ?? string.Empty);
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("{\"ok\":true}", Encoding.UTF8, "application/json")
            };
        });

        var logger = new ActivityLogger(Path.Combine(_tempDir, "logs"));
        var cfgService = new ConfigService(Path.Combine(_tempDir, "config.json"));
        var journal = new OfflineEventJournal(Path.Combine(_tempDir, "unsent-events.json"));
        var orchestrator = new AutomationOrchestrator(
            cfgService,
            new AppLauncherService(logger),
            new TelegramNotificationService(new HttpClient(handler), logger),
            logger,
            pendingStore: new PendingNotificationStore(Path.Combine(_tempDir, "pending-notifications.json")),
            offlineJournal: journal,
            uncleanShutdownProvider: () => null);

        var config = new AppConfig();
        config.Telegram.Enabled = true;
        config.Telegram.BotToken = "tok";
        config.Telegram.ChatIds = "123";

        await orchestrator.SendStartupTelegramAsync(
            config, Array.Empty<string>(), scheduleOfflineRecovery: false, networkWaitTimeoutOverrideSeconds: 0, bootSessionId: "evt27:401");
        await orchestrator.SendStartupTelegramAsync(
            config, Array.Empty<string>(), scheduleOfflineRecovery: false, networkWaitTimeoutOverrideSeconds: 0, bootSessionId: "evt27:402");

        Assert.Equal(2, journal.LoadAll().Count);

        failRequests = false;
        var boot3 = await orchestrator.SendStartupTelegramAsync(
            config, Array.Empty<string>(), scheduleOfflineRecovery: false, networkWaitTimeoutOverrideSeconds: 0, bootSessionId: "evt27:403");

        Assert.True(boot3.AllSucceeded);
        string boot3Text = Assert.Single(sentTexts);
        Assert.Contains("Nhật ký sự kiện trước đó chưa gửi được (2)", boot3Text);
        Assert.Empty(journal.LoadAll());
    }

    [Fact]
    public void ActivityLogger_PruneOldLogs_DeletesOnlyFilesOlderThanRetentionDays()
    {
        string logsDir = Path.Combine(_tempDir, "logs-prune");
        Directory.CreateDirectory(logsDir);

        DateTime refDate = new(2026, 12, 9);
        string tooOld = Path.Combine(logsDir, "winpilot-2026-11-24.log");   // 15 days old (< cutoff 2026-11-25)
        string boundary = Path.Combine(logsDir, "winpilot-2026-11-25.log"); // 14 days old (keep)
        string recent = Path.Combine(logsDir, "winpilot-2026-12-08.log");   // 1 day old (keep)
        string unrelated = Path.Combine(logsDir, "other.txt");

        File.WriteAllText(tooOld, "old");
        File.WriteAllText(boundary, "boundary");
        File.WriteAllText(recent, "recent");
        File.WriteAllText(unrelated, "keep me");

        var logger = new ActivityLogger(logsDir);

        // retentionDays = 0 disables auto-deletion.
        Assert.Equal(0, logger.PruneOldLogs(retentionDaysOverride: 0, referenceDate: refDate));
        Assert.True(File.Exists(tooOld));

        // retentionDays = 14 deletes only strictly older than 14 days.
        int deleted = logger.PruneOldLogs(retentionDaysOverride: 14, referenceDate: refDate);
        Assert.Equal(1, deleted);
        Assert.False(File.Exists(tooOld));
        Assert.True(File.Exists(boundary));
        Assert.True(File.Exists(recent));
        Assert.True(File.Exists(unrelated));
    }

    [Fact]
    public void ActivityLogger_DeleteAllLogFiles_ClearsMemoryAndDiskLogsOnly()
    {
        string logsDir = Path.Combine(_tempDir, "logs-delete");
        Directory.CreateDirectory(logsDir);

        var logger = new ActivityLogger(logsDir);
        logger.Info(LogCategory.System, "Log line 1");
        string extraOldLog = Path.Combine(logsDir, "winpilot-2026-01-01.log");
        string unrelated = Path.Combine(logsDir, "notes.txt");
        File.WriteAllText(extraOldLog, "old-content");
        File.WriteAllText(unrelated, "unrelated");

        var statsBefore = logger.GetDiskLogStats();
        Assert.Equal(2, statsBefore.FileCount);
        Assert.True(statsBefore.TotalBytes > 0);
        Assert.Single(logger.GetSnapshot());

        int deleted = logger.DeleteAllLogFiles();
        Assert.Equal(2, deleted);
        Assert.Empty(logger.GetSnapshot());

        var statsAfter = logger.GetDiskLogStats();
        Assert.Equal(0, statsAfter.FileCount);
        Assert.Equal(0, statsAfter.TotalBytes);
        Assert.True(File.Exists(unrelated));
    }

    [Fact]
    public void ConfigService_LogRetentionDays_DefaultsTo14_And_PersistsCustomValue()
    {
        string cfgPath = Path.Combine(_tempDir, "config-retention.json");
        var service = new ConfigService(cfgPath);

        var defaultCfg = service.Load();
        Assert.Equal(14, defaultCfg.General.LogRetentionDays);

        defaultCfg.General.LogRetentionDays = 7;
        service.Save(defaultCfg);
        Assert.Equal(7, service.Load().General.LogRetentionDays);

        defaultCfg.General.LogRetentionDays = 0;
        service.Save(defaultCfg);
        Assert.Equal(0, service.Load().General.LogRetentionDays);
    }

    [Fact]
    public void UncleanShutdownDetector_ParsesEvent41Xml_DetectsBsodAndPowerLoss_AndFiltersOldEvents()
    {
        const string powerLossXml = """
            <Event xmlns='http://schemas.microsoft.com/win/2004/08/events/event'>
              <System>
                <Provider Name='Microsoft-Windows-Kernel-Power' />
                <EventID>41</EventID>
                <TimeCreated SystemTime='2026-12-09T03:00:00.0000000Z'/>
                <EventRecordID>50886</EventRecordID>
              </System>
              <EventData>
                <Data Name='BugcheckCode'>0</Data>
                <Data Name='PowerButtonTimestamp'>0</Data>
                <Data Name='LongPowerButtonPressDetected'>false</Data>
              </EventData>
            </Event>
            """;

        var info = UncleanShutdownDetector.ParseKernelPowerEvent41Xml(powerLossXml);
        Assert.NotNull(info);
        Assert.Equal(50886, info!.RecordId);
        Assert.Equal("Mất điện / Sập nguồn đột ngột", info.CauseSummary);

        const string bsodXml = """
            <Event xmlns='http://schemas.microsoft.com/win/2004/08/events/event'>
              <System>
                <Provider Name='Microsoft-Windows-Kernel-Power' />
                <EventID>41</EventID>
                <TimeCreated SystemTime='2026-12-09T03:00:00.0000000Z'/>
                <EventRecordID>50890</EventRecordID>
              </System>
              <EventData>
                <Data Name='BugcheckCode'>239</Data>
                <Data Name='PowerButtonTimestamp'>0</Data>
                <Data Name='LongPowerButtonPressDetected'>false</Data>
              </EventData>
            </Event>
            """;

        var bsodInfo = UncleanShutdownDetector.ParseKernelPowerEvent41Xml(bsodXml);
        Assert.NotNull(bsodInfo);
        Assert.Contains("BSOD", bsodInfo!.CauseSummary);
        Assert.Contains("0x000000EF", bsodInfo.CauseSummary);

        DateTimeOffset bootTime = new(2026, 12, 9, 2, 59, 50, TimeSpan.Zero);
        Assert.True(UncleanShutdownDetector.IsForCurrentBoot(info, bootTime));
        Assert.False(UncleanShutdownDetector.IsForCurrentBoot(info, bootTime.AddMinutes(10)));

        string detectDir = Path.Combine(_tempDir, "unclean-detect");
        var detected = UncleanShutdownDetector.DetectCurrentBootUncleanShutdown(
            detectDir,
            () => powerLossXml,
            bootTime);
        Assert.NotNull(detected);

        UncleanShutdownDetector.MarkReported(detectDir, 50886);
        Assert.True(UncleanShutdownDetector.WasReported(detectDir, 50886));
        Assert.Null(UncleanShutdownDetector.DetectCurrentBootUncleanShutdown(detectDir, () => powerLossXml, bootTime));
    }

    [Fact]
    public async Task AutomationOrchestrator_UncleanShutdownDetected_AttachesWarningAndMarksReportedOnce()
    {
        var sentTexts = new List<string>();
        var handler = new StubHttpHandler(async req =>
        {
            string raw = await req.Content!.ReadAsStringAsync();
            using var doc = JsonDocument.Parse(raw);
            sentTexts.Add(doc.RootElement.GetProperty("text").GetString() ?? string.Empty);
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("{\"ok\":true}", Encoding.UTF8, "application/json")
            };
        });

        string cfgDir = Path.Combine(_tempDir, "unclean-online");
        Directory.CreateDirectory(cfgDir);
        var logger = new ActivityLogger(Path.Combine(cfgDir, "logs"));
        var cfgService = new ConfigService(Path.Combine(cfgDir, "config.json"));
        var unclean = new UncleanShutdownInfo(777, DateTimeOffset.UtcNow, 0, false, 0);

        var orchestrator = new AutomationOrchestrator(
            cfgService,
            new AppLauncherService(logger),
            new TelegramNotificationService(new HttpClient(handler), logger),
            logger,
            uncleanShutdownProvider: () => UncleanShutdownDetector.WasReported(cfgDir, unclean.RecordId) ? null : unclean);

        var config = new AppConfig();
        config.Telegram.Enabled = true;
        config.Telegram.BotToken = "tok";
        config.Telegram.ChatIds = "123";
        config.Telegram.NotifyOnUncleanShutdown = true;

        var first = await orchestrator.SendStartupTelegramAsync(
            config,
            Array.Empty<string>(),
            scheduleOfflineRecovery: false,
            networkWaitTimeoutOverrideSeconds: 0,
            bootSessionId: "evt27:801");

        Assert.True(first.AllSucceeded);
        Assert.True(UncleanShutdownDetector.WasReported(cfgDir, 777));
        string firstMsg = Assert.Single(sentTexts);
        Assert.Contains("Phiên trước máy tắt đột ngột", firstMsg);
        Assert.Contains("Kernel-Power Event 41", firstMsg);

        sentTexts.Clear();
        var second = await orchestrator.SendStartupTelegramAsync(
            config,
            Array.Empty<string>(),
            scheduleOfflineRecovery: false,
            networkWaitTimeoutOverrideSeconds: 0,
            bootSessionId: "evt27:802");

        Assert.True(second.AllSucceeded);
        string secondMsg = Assert.Single(sentTexts);
        Assert.DoesNotContain("Phiên trước máy tắt đột ngột", secondMsg);
    }

    [Fact]
    public async Task AutomationOrchestrator_UncleanShutdownOffline_PersistsToJournalAndAttachesWhenOnline()
    {
        bool failRequests = true;
        var sentTexts = new List<string>();
        var handler = new StubHttpHandler(async req =>
        {
            if (failRequests)
            {
                throw new HttpRequestException("Offline");
            }

            string raw = await req.Content!.ReadAsStringAsync();
            using var doc = JsonDocument.Parse(raw);
            sentTexts.Add(doc.RootElement.GetProperty("text").GetString() ?? string.Empty);
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("{\"ok\":true}", Encoding.UTF8, "application/json")
            };
        });

        string cfgDir = Path.Combine(_tempDir, "unclean-offline");
        Directory.CreateDirectory(cfgDir);
        var logger = new ActivityLogger(Path.Combine(cfgDir, "logs"));
        var cfgService = new ConfigService(Path.Combine(cfgDir, "config.json"));
        var journal = new OfflineEventJournal(Path.Combine(cfgDir, "unsent-events.json"));
        var unclean = new UncleanShutdownInfo(888, DateTimeOffset.UtcNow.AddMinutes(-2), 0x1A, false, 0);

        var orchestrator = new AutomationOrchestrator(
            cfgService,
            new AppLauncherService(logger),
            new TelegramNotificationService(new HttpClient(handler), logger),
            logger,
            pendingStore: new PendingNotificationStore(Path.Combine(cfgDir, "pending.json")),
            offlineJournal: journal,
            uncleanShutdownProvider: () => UncleanShutdownDetector.WasReported(cfgDir, unclean.RecordId) ? null : unclean);

        var config = new AppConfig();
        config.Telegram.Enabled = true;
        config.Telegram.BotToken = "tok";
        config.Telegram.ChatIds = "123";
        config.Telegram.NotifyOnUncleanShutdown = true;

        var offlineRes = await orchestrator.SendStartupTelegramAsync(
            config,
            Array.Empty<string>(),
            scheduleOfflineRecovery: false,
            networkWaitTimeoutOverrideSeconds: 0,
            bootSessionId: "evt27:901");

        Assert.False(offlineRes.AllSucceeded);
        Assert.True(UncleanShutdownDetector.WasReported(cfgDir, 888));
        var entries = journal.LoadAll();
        Assert.Equal(2, entries.Count);
        Assert.Contains(entries, e => e.EventLabel.Contains("Phiên trước máy tắt đột ngột", StringComparison.Ordinal));

        failRequests = false;
        var nextRes = await orchestrator.SendStartupTelegramAsync(
            config,
            Array.Empty<string>(),
            scheduleOfflineRecovery: false,
            networkWaitTimeoutOverrideSeconds: 0,
            bootSessionId: "evt27:902");

        Assert.True(nextRes.AllSucceeded);
        string body = Assert.Single(sentTexts);
        Assert.Contains("Phiên trước máy tắt đột ngột", body);
        Assert.Contains("BSOD", body);
        Assert.Empty(journal.LoadAll());
    }

    [Fact]
    public void SystemResourceMonitor_SustainedCpuAndRamAlerts_RespectDurationResetAndCooldown()
    {
        var cfgService = new ConfigService(Path.Combine(_tempDir, "cfg-res1.json"));
        var logger = new ActivityLogger(Path.Combine(_tempDir, "logs-res1"));
        var orchestrator = new AutomationOrchestrator(
            cfgService,
            new AppLauncherService(logger),
            new TelegramNotificationService(new HttpClient(new StubHttpHandler(_ => new HttpResponseMessage(HttpStatusCode.OK))), logger),
            logger);

        var monitor = new SystemResourceMonitor(
            () => new AppConfig(),
            new FakeRemoteSystemController(),
            orchestrator,
            logger);

        var settings = new ResourceAlertSettings
        {
            Enabled = true,
            DiskAlertEnabled = false,
            CpuAlertEnabled = true,
            CpuThresholdPercent = 90,
            RamAlertEnabled = true,
            RamThresholdPercent = 90,
            SustainedMinutes = 3,
            CooldownMinutes = 30
        };

        var t0 = new DateTimeOffset(2026, 12, 9, 10, 0, 0, TimeSpan.Zero);
        var high = new SystemMetrics(95, 15000, 16000, 94, 120, Array.Empty<DriveMetric>());
        var normal = new SystemMetrics(40, 8000, 16000, 50, 120, Array.Empty<DriveMetric>());

        // First high sample starts window; below sustained duration -> no alert.
        Assert.Empty(monitor.EvaluateSample(high, settings, t0));
        Assert.Empty(monitor.EvaluateSample(high, settings, t0.AddMinutes(2)));

        // Drop below threshold resets sustained timer.
        Assert.Empty(monitor.EvaluateSample(normal, settings, t0.AddMinutes(2.5)));
        Assert.Empty(monitor.EvaluateSample(high, settings, t0.AddMinutes(3)));
        Assert.Empty(monitor.EvaluateSample(high, settings, t0.AddMinutes(5)));

        // Reaches full 3 minutes from t0+3 -> fires CPU & RAM alerts.
        var fired = monitor.EvaluateSample(high, settings, t0.AddMinutes(6));
        Assert.Equal(2, fired.Count);
        Assert.Contains(fired, a => a.Kind == ResourceAlertKind.HighCpu && a.HtmlMessage.Contains("95%"));
        Assert.Contains(fired, a => a.Kind == ResourceAlertKind.HighRam && a.HtmlMessage.Contains("94%"));

        // Suppressed during 30m cooldown.
        Assert.Empty(monitor.EvaluateSample(high, settings, t0.AddMinutes(20)));

        // Fires again after 30m cooldown expires.
        var refired = monitor.EvaluateSample(high, settings, t0.AddMinutes(36));
        Assert.Equal(2, refired.Count);
    }

    [Fact]
    public void SystemResourceMonitor_LowDiskSpaceAlert_RespectsDriveFilterAndPerDriveCooldown()
    {
        var cfgService = new ConfigService(Path.Combine(_tempDir, "cfg-res2.json"));
        var logger = new ActivityLogger(Path.Combine(_tempDir, "logs-res2"));
        var orchestrator = new AutomationOrchestrator(
            cfgService,
            new AppLauncherService(logger),
            new TelegramNotificationService(new HttpClient(new StubHttpHandler(_ => new HttpResponseMessage(HttpStatusCode.OK))), logger),
            logger);

        var monitor = new SystemResourceMonitor(
            () => new AppConfig(),
            new FakeRemoteSystemController(),
            orchestrator,
            logger,
            systemDriveProvider: () => "C:");

        var drives = new[]
        {
            new DriveMetric("C:", 18.5, 250.0),
            new DriveMetric("D:", 6.2, 500.0)
        };
        var metrics = new SystemMetrics(15, 4000, 16000, 25, 80, drives);
        var t0 = new DateTimeOffset(2026, 12, 9, 10, 0, 0, TimeSpan.Zero);

        // DiskSystemDriveOnly = true ignores D: when C: is healthy.
        var sysOnlySettings = new ResourceAlertSettings
        {
            Enabled = true,
            DiskAlertEnabled = true,
            DiskMinFreeGb = 10,
            DiskSystemDriveOnly = true,
            CpuAlertEnabled = false,
            RamAlertEnabled = false,
            CooldownMinutes = 30
        };
        Assert.Empty(monitor.EvaluateSample(metrics, sysOnlySettings, t0));

        // DiskSystemDriveOnly = false detects D: below 10 GB.
        var allDrivesSettings = new ResourceAlertSettings
        {
            Enabled = true,
            DiskAlertEnabled = true,
            DiskMinFreeGb = 10,
            DiskSystemDriveOnly = false,
            CpuAlertEnabled = false,
            RamAlertEnabled = false,
            CooldownMinutes = 30
        };
        var first = monitor.EvaluateSample(metrics, allDrivesSettings, t0);
        var diskAlert = Assert.Single(first);
        Assert.Equal(ResourceAlertKind.LowDiskSpace, diskAlert.Kind);
        Assert.Contains("D:", diskAlert.HtmlMessage);
        Assert.Contains("6.2 GB", diskAlert.HtmlMessage);

        // D: suppressed during cooldown, while C: dropping below 10 GB alerts immediately.
        var cAlsoLow = new SystemMetrics(15, 4000, 16000, 25, 80, new[]
        {
            new DriveMetric("C:", 8.0, 250.0),
            new DriveMetric("D:", 6.0, 500.0)
        });
        var second = monitor.EvaluateSample(cAlsoLow, allDrivesSettings, t0.AddMinutes(10));
        var cAlert = Assert.Single(second);
        Assert.Contains("C:", cAlert.HtmlMessage);
        Assert.DoesNotContain("D:", cAlert.HtmlMessage);
    }

    [Fact]
    public void ConfigService_ResourceAlertsAndUncleanShutdown_RoundTripDefaultsAndCustomValues()
    {
        string cfgPath = Path.Combine(_tempDir, "config-alerts.json");
        var service = new ConfigService(cfgPath);

        var defaults = service.Load();
        Assert.True(defaults.Telegram.NotifyOnUncleanShutdown);
        Assert.False(defaults.ResourceAlerts.Enabled);
        Assert.Equal(10, defaults.ResourceAlerts.DiskMinFreeGb);
        Assert.Equal(90, defaults.ResourceAlerts.CpuThresholdPercent);
        Assert.Equal(90, defaults.ResourceAlerts.RamThresholdPercent);
        Assert.Equal(3, defaults.ResourceAlerts.SustainedMinutes);
        Assert.Equal(30, defaults.ResourceAlerts.CooldownMinutes);

        defaults.Telegram.NotifyOnUncleanShutdown = false;
        defaults.ResourceAlerts.Enabled = true;
        defaults.ResourceAlerts.DiskMinFreeGb = 15;
        defaults.ResourceAlerts.CpuThresholdPercent = 85;
        defaults.ResourceAlerts.RamThresholdPercent = 88;
        defaults.ResourceAlerts.SustainedMinutes = 5;
        defaults.ResourceAlerts.CooldownMinutes = 45;
        defaults.ResourceAlerts.DiskSystemDriveOnly = true;

        service.Save(defaults);
        var loaded = service.Load();

        Assert.False(loaded.Telegram.NotifyOnUncleanShutdown);
        Assert.True(loaded.ResourceAlerts.Enabled);
        Assert.Equal(15, loaded.ResourceAlerts.DiskMinFreeGb);
        Assert.Equal(85, loaded.ResourceAlerts.CpuThresholdPercent);
        Assert.Equal(88, loaded.ResourceAlerts.RamThresholdPercent);
        Assert.Equal(5, loaded.ResourceAlerts.SustainedMinutes);
        Assert.Equal(45, loaded.ResourceAlerts.CooldownMinutes);
        Assert.True(loaded.ResourceAlerts.DiskSystemDriveOnly);
    }

    private sealed class StubHttpHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> _responder;

        public StubHttpHandler(Func<HttpRequestMessage, HttpResponseMessage> responder)
        {
            _responder = (req, _) => Task.FromResult(responder(req));
        }

        public StubHttpHandler(Func<HttpRequestMessage, Task<HttpResponseMessage>> responder)
        {
            _responder = (req, _) => responder(req);
        }

        public StubHttpHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> responder)
        {
            _responder = responder;
        }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            return _responder(request, cancellationToken);
        }
    }
}
