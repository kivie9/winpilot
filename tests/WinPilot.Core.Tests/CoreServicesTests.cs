using System.Net;
using System.Text;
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
            ForumChatId = "-1005807555189",
            TopicId = "5"
        };

        Assert.Equal("123456, -100999", tg.GetEffectiveChatIds());
        Assert.Null(tg.GetEffectiveTopicId());

        tg.DestinationType = TelegramDestinationType.ForumTopic;
        Assert.Equal("-1005807555189", tg.GetEffectiveChatIds());
        Assert.Equal("5", tg.GetEffectiveTopicId());

        tg.DestinationType = TelegramDestinationType.Standard;
        Assert.Equal("123456, -100999", tg.GetEffectiveChatIds());
        Assert.Null(tg.GetEffectiveTopicId());
    }

    private sealed class StubHttpHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, Task<HttpResponseMessage>> _responder;

        public StubHttpHandler(Func<HttpRequestMessage, HttpResponseMessage> responder)
        {
            _responder = req => Task.FromResult(responder(req));
        }

        public StubHttpHandler(Func<HttpRequestMessage, Task<HttpResponseMessage>> responder)
        {
            _responder = responder;
        }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            return _responder(request);
        }
    }
}
