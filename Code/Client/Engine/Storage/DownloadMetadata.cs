using System.Text.Json.Serialization;
using UDM13.Client.Engine.Contracts;

namespace UDM13.Client.Engine.Storage;

/// <summary>
/// Dữ liệu trạng thái của phiên tải được lưu xuống file .meta để phục vụ Pause/Resume và khôi phục sau khi tắt mở lại app.
/// </summary>
public sealed class DownloadMetadata
{
    public string SessionId { get; set; } = string.Empty;
    public string RemoteFileName { get; set; } = string.Empty;
    public string DestinationPath { get; set; } = string.Empty;
    public string TempPartPath { get; set; } = string.Empty;
    public long TotalBytes { get; set; }
    public long DownloadedOffset { get; set; }
    public string? ExpectedSha256 { get; set; }
    public string ServerHost { get; set; } = string.Empty;
    public int ServerPort { get; set; }
    public bool OverwriteConfirmed { get; set; }

    [JsonConverter(typeof(JsonStringEnumConverter))]
    public DownloadState LastState { get; set; } = DownloadState.Idle;

    public DateTime UpdatedAtUtc { get; set; } = DateTime.UtcNow;

    public void Validate()
    {
        if (string.IsNullOrWhiteSpace(RemoteFileName))
        {
            throw new InvalidDataException("Metadata thiếu RemoteFileName.");
        }

        if (string.IsNullOrWhiteSpace(DestinationPath))
        {
            throw new InvalidDataException("Metadata thiếu DestinationPath.");
        }

        if (string.IsNullOrWhiteSpace(TempPartPath))
        {
            throw new InvalidDataException("Metadata thiếu TempPartPath.");
        }

        if (TotalBytes < 0)
        {
            throw new InvalidDataException($"TotalBytes không hợp lệ: {TotalBytes}.");
        }

        if (DownloadedOffset < 0)
        {
            throw new InvalidDataException($"DownloadedOffset không hợp lệ: {DownloadedOffset}.");
        }

        if (ServerPort is < 0 or > 65535)
        {
            throw new InvalidDataException($"ServerPort không hợp lệ: {ServerPort}.");
        }
    }
}
