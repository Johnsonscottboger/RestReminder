using System;
using System.IO;
using System.Text.Json;

namespace RestReminder.Core;

public static class SettingsStore
{
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };

    public static string ConfigDirectory => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
        "RestReminder");

    public static string ConfigPath => Path.Combine(ConfigDirectory, "settings.json");

    public static ReminderSettings Load()
    {
        try
        {
            if (!File.Exists(ConfigPath))
                return new ReminderSettings().Validate();

            string json = File.ReadAllText(ConfigPath);
            var settings = JsonSerializer.Deserialize<ReminderSettings>(json, JsonOptions);
            return (settings ?? new ReminderSettings()).Validate();
        }
        catch
        {
            // 配置损坏时回落到默认值，不让托盘程序起不来
            return new ReminderSettings().Validate();
        }
    }

    public static void Save(ReminderSettings settings)
    {
        Directory.CreateDirectory(ConfigDirectory);
        string temp = ConfigPath + ".tmp";
        File.WriteAllText(temp, JsonSerializer.Serialize(settings.Validate(), JsonOptions));
        File.Move(temp, ConfigPath, true); // 原子替换，避免写一半被读
    }
}
