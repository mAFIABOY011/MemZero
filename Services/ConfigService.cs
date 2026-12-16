using System.IO;
using System.Text.Json;
using MemZero.Models;

namespace MemZero.Services;

public class ConfigService
{
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };
    private readonly string _configPath;
    private readonly string _backupPath;
    private readonly object _syncLock = new();

    public AppConfig Config { get; private set; }
    public DebloatBackupState BackupState { get; private set; }

    public ConfigService()
    {
        string baseDir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
            "MemZero");
        Directory.CreateDirectory(baseDir);

        _configPath = Path.Combine(baseDir, "config.json");
        _backupPath = Path.Combine(baseDir, "debloat_backup.json");
        Config = LoadConfig();
        BackupState = LoadBackup();
    }

    private AppConfig LoadConfig()
    {
        try
        {
            if (File.Exists(_configPath))
            {
                string json = File.ReadAllText(_configPath);
                var cfg = JsonSerializer.Deserialize<AppConfig>(json);
                if (cfg != null) return cfg;
            }
        }
        catch
        {
            try
            {
                if (File.Exists(_configPath))
                    File.Copy(_configPath, _configPath + ".corrupt.bak", overwrite: true);
            }
            catch { }
        }
        var defaultConfig = new AppConfig();
        SaveConfig(defaultConfig);
        return defaultConfig;
    }

    public void SaveConfig(AppConfig? config = null)
    {
        lock (_syncLock)
        {
            if (config != null) Config = config;
            AtomicWrite(_configPath, JsonSerializer.Serialize(Config, JsonOptions));
        }
    }

    private DebloatBackupState LoadBackup()
    {
        try
        {
            if (File.Exists(_backupPath))
            {
                string json = File.ReadAllText(_backupPath);
                var state = JsonSerializer.Deserialize<DebloatBackupState>(json);
                if (state != null) return state;
            }
        }
        catch { }
        return new DebloatBackupState();
    }

    public void SaveBackup()
    {
        lock (_syncLock)
        {
            AtomicWrite(_backupPath, JsonSerializer.Serialize(BackupState, JsonOptions));
        }
    }

    public void WithBackupLock(Action<DebloatBackupState> action)
    {
        lock (_syncLock)
        {
            action(BackupState);
            AtomicWrite(_backupPath, JsonSerializer.Serialize(BackupState, JsonOptions));
        }
    }

    public bool IsExcluded(string processName)
    {
        string normalized = NormalizeName(processName);
        lock (_syncLock)
        {
            return Config.ExclusionList.Any(x =>
                string.Equals(NormalizeName(x), normalized, StringComparison.OrdinalIgnoreCase));
        }
    }

    public void AddExclusion(string processName)
    {
        string normalized = NormalizeName(processName);
        lock (_syncLock)
        {
            if (!Config.ExclusionList.Any(x =>
                string.Equals(NormalizeName(x), normalized, StringComparison.OrdinalIgnoreCase)))
            {
                Config.ExclusionList.Add(normalized);
                AtomicWrite(_configPath, JsonSerializer.Serialize(Config, JsonOptions));
            }
        }
    }

    public void RemoveExclusion(string processName)
    {
        string normalized = NormalizeName(processName);
        lock (_syncLock)
        {
            Config.ExclusionList.RemoveAll(x =>
                string.Equals(NormalizeName(x), normalized, StringComparison.OrdinalIgnoreCase));
            AtomicWrite(_configPath, JsonSerializer.Serialize(Config, JsonOptions));
        }
    }

    public static string NormalizeName(string name)
    {
        name = name.Trim();
        return name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? name : $"{name}.exe";
    }

    private static void AtomicWrite(string targetPath, string content)
    {
        try
        {
            string tmpPath = targetPath + ".tmp";
            File.WriteAllText(tmpPath, content);
            File.Move(tmpPath, targetPath, overwrite: true);
        }
        catch { }
    }
}
