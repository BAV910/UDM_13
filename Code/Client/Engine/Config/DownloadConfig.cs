namespace UDM13.Client.Engine.Config;

/// <summary>
/// Cấu hình Client Download Engine đọc từ client.config.json (không hard-code tham số mạng/timeout).
/// </summary>
public sealed class DownloadConfig
{
    public string DefaultServerHost { get; set; } = "127.0.0.1";
    public int DefaultServerPort { get; set; } = 9000;
    public int ConnectTimeoutMs { get; set; } = 5000;
    public int RecvTimeoutMs { get; set; } = 10000;
    public int ReconnectMaxDurationSeconds { get; set; } = 60;
    public int ReconnectIntervalSeconds { get; set; } = 3;
    public int FileBufferSizeBytes { get; set; } = 65536;
    public int ProgressReportIntervalMs { get; set; } = 150;
    public long MetadataFlushIntervalBytes { get; set; } = 1048576;
    public string DefaultDownloadDirectory { get; set; } = "Downloads";

    public void Validate()
    {
        if (string.IsNullOrWhiteSpace(DefaultServerHost))
        {
            throw new InvalidDataException("DefaultServerHost không được để trống.");
        }

        if (DefaultServerPort is < 1 or > 65535)
        {
            throw new InvalidDataException($"DefaultServerPort phải nằm trong khoảng 1..65535 (hiện tại: {DefaultServerPort}).");
        }

        if (ConnectTimeoutMs is < 500 or > 120_000)
        {
            throw new InvalidDataException($"ConnectTimeoutMs phải nằm trong khoảng 500..120000 ms (hiện tại: {ConnectTimeoutMs}).");
        }

        if (RecvTimeoutMs is < 500 or > 300_000)
        {
            throw new InvalidDataException($"RecvTimeoutMs phải nằm trong khoảng 500..300000 ms (hiện tại: {RecvTimeoutMs}).");
        }

        if (ReconnectMaxDurationSeconds is < 1 or > 3600)
        {
            throw new InvalidDataException($"ReconnectMaxDurationSeconds phải nằm trong khoảng 1..3600 giây (hiện tại: {ReconnectMaxDurationSeconds}).");
        }

        if (ReconnectIntervalSeconds is < 1 or > 60)
        {
            throw new InvalidDataException($"ReconnectIntervalSeconds phải nằm trong khoảng 1..60 giây (hiện tại: {ReconnectIntervalSeconds}).");
        }

        if (ReconnectIntervalSeconds > ReconnectMaxDurationSeconds)
        {
            throw new InvalidDataException(
                $"ReconnectIntervalSeconds ({ReconnectIntervalSeconds}s) không được lớn hơn ReconnectMaxDurationSeconds ({ReconnectMaxDurationSeconds}s).");
        }

        if (FileBufferSizeBytes is < 4096 or > 4_194_304)
        {
            throw new InvalidDataException($"FileBufferSizeBytes phải nằm trong khoảng 4096..4194304 bytes (hiện tại: {FileBufferSizeBytes}).");
        }

        if (ProgressReportIntervalMs is < 50 or > 5000)
        {
            throw new InvalidDataException($"ProgressReportIntervalMs phải nằm trong khoảng 50..5000 ms (hiện tại: {ProgressReportIntervalMs}).");
        }

        if (MetadataFlushIntervalBytes is < 4096 or > 104_857_600)
        {
            throw new InvalidDataException($"MetadataFlushIntervalBytes phải nằm trong khoảng 4096..104857600 bytes (hiện tại: {MetadataFlushIntervalBytes}).");
        }

        if (string.IsNullOrWhiteSpace(DefaultDownloadDirectory))
        {
            throw new InvalidDataException("DefaultDownloadDirectory không được để trống.");
        }
    }

    public string ResolveDownloadDirectory(string? baseDirectory = null)
    {
        if (Path.IsPathRooted(DefaultDownloadDirectory))
        {
            return Path.GetFullPath(DefaultDownloadDirectory);
        }

        string root = string.IsNullOrWhiteSpace(baseDirectory)
            ? AppContext.BaseDirectory
            : baseDirectory;

        return Path.GetFullPath(Path.Combine(root, DefaultDownloadDirectory));
    }
}
