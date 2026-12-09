using System.Text.Json;
using System.Text.Json.Serialization;
using WinPilot.Core.Models;
using WinPilot.Core.Security;

namespace WinPilot.Core.Services;

/// <summary>
/// Persists AppConfig atomically in AppData and protects secrets with DPAPI.
/// </summary>
public sealed class ConfigService
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true,
        Converters = { new JsonStringEnumConverter() }
    };

    private readonly ISecretProtector _protector;
    private readonly bool _preserveExistingUserSecrets;
    private readonly object _fileLock = new();

    public string ConfigFilePath { get; }
    public string ConfigDirectory => Path.GetDirectoryName(ConfigFilePath)!;

    public ConfigService(
        string? configFilePath = null,
        ISecretProtector? protector = null,
        bool preserveExistingUserSecrets = false)
    {
        _protector = protector ?? new DpapiSecretProtector();
        _preserveExistingUserSecrets = preserveExistingUserSecrets;
        ConfigFilePath = configFilePath ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            "WinPilot",
            "config.json");
    }

    public AppConfig Load()
    {
        lock (_fileLock)
        {
            if (!File.Exists(ConfigFilePath))
            {
                return new AppConfig();
            }

            try
            {
                string json = File.ReadAllText(ConfigFilePath);
                var config = JsonSerializer.Deserialize<AppConfig>(json, JsonOptions) ?? new AppConfig();
                config.General ??= new GeneralSettings();
                config.Profiles ??= new List<AppProfile>();
                if (config.Profiles.Count == 0)
                {
                    config.Profiles.Add(new AppProfile { Id = "default", Name = "Mặc định" });
                }
                if (string.IsNullOrWhiteSpace(config.ActiveProfileId) ||
                    !config.Profiles.Any(p => p.Id == config.ActiveProfileId))
                {
                    config.ActiveProfileId = config.Profiles[0].Id;
                }
                config.StartupApps ??= new List<StartupAppEntry>();
                foreach (var app in config.StartupApps)
                {
                    if (string.IsNullOrWhiteSpace(app.ProfileId)) app.ProfileId = "default";
                }
                config.Conditions ??= new StartupConditions();
                config.Telegram ??= new TelegramSettings();
                config.ExtraWebhooks ??= new List<CustomWebhookChannel>();
                config.Vmware ??= new VmwareSettings();
                config.Vmware.Vms ??= new List<VmwareVmEntry>();
                config.WakeSchedule ??= new WakeScheduleSettings();
                config.WakeSchedule.DaysOfWeek ??= new List<int> { 1, 2, 3, 4, 5, 6, 0 };
                config.RemoteUnlock ??= new RemoteUnlockSettings();
                config.ResourceAlerts ??= new ResourceAlertSettings();
                config.Stats ??= new RuntimeStats();

                string token = _protector.Unprotect(config.Telegram.EncryptedBotToken);
                if (string.IsNullOrWhiteSpace(token) && !string.IsNullOrWhiteSpace(config.Telegram.BootNotifyEncryptedBotToken))
                {
                    token = _protector.Unprotect(config.Telegram.BootNotifyEncryptedBotToken);
                }
                config.Telegram.BotToken = token;
                NormalizeOrder(config.StartupApps);
                NormalizeVmOrder(config.Vmware.Vms);
                return config;
            }
            catch
            {
                TryBackupCorruptConfig();
                return new AppConfig();
            }
        }
    }

    public void Save(AppConfig config)
    {
        lock (_fileLock)
        {
            Directory.CreateDirectory(ConfigDirectory);
            NormalizeOrder(config.StartupApps);
            if (config.Vmware?.Vms is not null)
            {
                NormalizeVmOrder(config.Vmware.Vms);
            }
            if (!_preserveExistingUserSecrets)
            {
                string trimmedToken = config.Telegram.BotToken.Trim();
                bool needsLocalMachineSecret =
                    config.General.PreLogonBootNotifyEnabled || config.Telegram.EnablePreLogonRemoteCommands;
                config.Telegram.EncryptedBotToken = _protector.Protect(trimmedToken);
                config.Telegram.BootNotifyEncryptedBotToken = needsLocalMachineSecret
                    ? _protector.ProtectForLocalMachine(trimmedToken)
                    : string.Empty;
                if (!string.IsNullOrWhiteSpace(Environment.UserName))
                {
                    config.General.OwnerUserName = Environment.UserName;
                }
            }

            string json = JsonSerializer.Serialize(config, JsonOptions);
            string tempPath = $"{ConfigFilePath}.{Environment.ProcessId}.{Guid.NewGuid():N}.tmp";
            try
            {
                File.WriteAllText(tempPath, json);
                for (int attempt = 0; attempt < 3; attempt++)
                {
                    try
                    {
                        File.Move(tempPath, ConfigFilePath, overwrite: true);
                        break;
                    }
                    catch (IOException) when (attempt < 2)
                    {
                        Thread.Sleep(100);
                    }
                }
            }
            finally
            {
                try
                {
                    if (File.Exists(tempPath)) File.Delete(tempPath);
                }
                catch
                {
                    // Ignore temp cleanup failure.
                }
            }
        }
    }

    public void ExportToFile(AppConfig config, string destinationPath, bool includeSecrets = false)
    {
        var clone = JsonSerializer.Deserialize<AppConfig>(
            JsonSerializer.Serialize(config, JsonOptions), JsonOptions) ?? new AppConfig();

        if (!includeSecrets)
        {
            clone.Telegram.EncryptedBotToken = string.Empty;
            clone.Telegram.BootNotifyEncryptedBotToken = string.Empty;
            clone.RemoteUnlock.PasscodeHash = string.Empty;
            clone.RemoteUnlock.CredentialsStoredInLsa = false;
            clone.RemoteUnlock.Enabled = false;
        }
        else
        {
            string trimmedToken = config.Telegram.BotToken.Trim();
            bool needsLocalMachineSecret =
                config.General.PreLogonBootNotifyEnabled || config.Telegram.EnablePreLogonRemoteCommands;
            clone.Telegram.EncryptedBotToken = _protector.Protect(trimmedToken);
            clone.Telegram.BootNotifyEncryptedBotToken = needsLocalMachineSecret
                ? _protector.ProtectForLocalMachine(trimmedToken)
                : string.Empty;
        }

        string json = JsonSerializer.Serialize(clone, JsonOptions);
        File.WriteAllText(destinationPath, json);
    }

    public AppConfig ImportFromFile(string sourcePath)
    {
        string json = File.ReadAllText(sourcePath);
        var imported = JsonSerializer.Deserialize<AppConfig>(json, JsonOptions)
            ?? throw new InvalidDataException("File cấu hình không hợp lệ.");

        imported.General ??= new GeneralSettings();
        imported.StartupApps ??= new List<StartupAppEntry>();
        imported.Telegram ??= new TelegramSettings();
        imported.ExtraWebhooks ??= new List<CustomWebhookChannel>();
        imported.Vmware ??= new VmwareSettings();
        imported.Vmware.Vms ??= new List<VmwareVmEntry>();
        imported.WakeSchedule ??= new WakeScheduleSettings();
        imported.WakeSchedule.DaysOfWeek ??= new List<int> { 1, 2, 3, 4, 5, 6, 0 };
        imported.RemoteUnlock ??= new RemoteUnlockSettings();
        imported.ResourceAlerts ??= new ResourceAlertSettings();
        imported.Stats ??= new RuntimeStats();

        string token = _protector.Unprotect(imported.Telegram.EncryptedBotToken);
        if (string.IsNullOrWhiteSpace(token) && !string.IsNullOrWhiteSpace(imported.Telegram.BootNotifyEncryptedBotToken))
        {
            token = _protector.Unprotect(imported.Telegram.BootNotifyEncryptedBotToken);
        }
        imported.Telegram.BotToken = token;
        NormalizeOrder(imported.StartupApps);
        NormalizeVmOrder(imported.Vmware.Vms);
        return imported;
    }

    private static void NormalizeOrder(List<StartupAppEntry> apps)
    {
        for (int i = 0; i < apps.Count; i++)
        {
            apps[i].Order = i;
        }
    }

    private static void NormalizeVmOrder(List<VmwareVmEntry> vms)
    {
        for (int i = 0; i < vms.Count; i++)
        {
            vms[i].Order = i;
        }
    }

    private void TryBackupCorruptConfig()
    {
        try
        {
            string backupPath = ConfigFilePath + $".corrupt-{DateTime.Now:yyyyMMddHHmmss}";
            File.Copy(ConfigFilePath, backupPath, overwrite: true);
        }
        catch
        {
            // Best-effort backup only.
        }
    }
}
