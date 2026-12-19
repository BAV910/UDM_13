using System.Text.Json;

namespace UDM13.Client.Engine.Config;

/// <summary>
/// Đọc và lưu cấu hình Client từ file JSON (không hard-code).
/// </summary>
public static class DownloadConfigLoader
{
    public const string DefaultConfigFileName = "client.config.json";

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
        WriteIndented = true
    };

    public static DownloadConfig LoadFromFile(string configPath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(configPath);

        if (!File.Exists(configPath))
        {
            throw new FileNotFoundException($"Không tìm thấy file cấu hình Client: {configPath}", configPath);
        }

        try
        {
            string json = File.ReadAllText(configPath);
            DownloadConfig? config = JsonSerializer.Deserialize<DownloadConfig>(json, JsonOptions);
            if (config is null)
            {
                throw new InvalidDataException($"File cấu hình rỗng hoặc không hợp lệ: {configPath}");
            }

            config.Validate();
            return config;
        }
        catch (JsonException ex)
        {
            throw new InvalidDataException($"Lỗi định dạng JSON trong file cấu hình '{configPath}': {ex.Message}", ex);
        }
    }

    public static DownloadConfig LoadOrDefault(string? configPath = null)
    {
        string resolvedPath = string.IsNullOrWhiteSpace(configPath)
            ? Path.Combine(AppContext.BaseDirectory, DefaultConfigFileName)
            : configPath;

        if (!File.Exists(resolvedPath))
        {
            DownloadConfig fallback = new();
            fallback.Validate();
            return fallback;
        }

        return LoadFromFile(resolvedPath);
    }

    public static void SaveToFile(string configPath, DownloadConfig config)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(configPath);
        ArgumentNullException.ThrowIfNull(config);

        config.Validate();

        string? directory = Path.GetDirectoryName(Path.GetFullPath(configPath));
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }

        string tempPath = configPath + ".tmp";
        string json = JsonSerializer.Serialize(config, JsonOptions);

        using (FileStream fs = new(tempPath, FileMode.Create, FileAccess.Write, FileShare.None))
        using (StreamWriter writer = new(fs))
        {
            writer.Write(json);
            writer.Flush();
            fs.Flush(flushToDisk: true);
        }

        File.Move(tempPath, configPath, overwrite: true);
    }
}
