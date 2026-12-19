using System.Text.Json;
using System.Text.Json.Serialization;
using UDM13.Client.Engine.Contracts;

namespace UDM13.Client.Engine.Storage;

/// <summary>
/// Quản lý đọc/ghi/xóa file trạng thái .meta an toàn (atomic write) và đối chiếu offset với file tạm .part.
/// </summary>
public sealed class DownloadMetadataStore
{
    public const string PartExtension = ".part";
    public const string MetaExtension = ".meta";
    private const string WritingSuffix = ".writing";

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() }
    };

    public static string GetTempPartPath(string destinationPath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(destinationPath);
        return destinationPath + PartExtension;
    }

    public static string GetMetaFilePath(string destinationPath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(destinationPath);
        return destinationPath + MetaExtension;
    }

    /// <summary>
    /// Lưu file .meta theo cơ chế ghi file tạm rồi thay thế atomic để tránh hỏng dữ liệu khi tắt app đột ngột.
    /// </summary>
    public async Task SaveAsync(
        string metaFilePath,
        DownloadMetadata metadata,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(metaFilePath);
        ArgumentNullException.ThrowIfNull(metadata);

        metadata.Validate();
        metadata.UpdatedAtUtc = DateTime.UtcNow;

        string fullMetaPath = Path.GetFullPath(metaFilePath);
        string? directory = Path.GetDirectoryName(fullMetaPath);
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }

        string tempWritePath = fullMetaPath + WritingSuffix;
        byte[] jsonBytes = JsonSerializer.SerializeToUtf8Bytes(metadata, JsonOptions);

        try
        {
            await using (FileStream fs = new(
                tempWritePath,
                FileMode.Create,
                FileAccess.Write,
                FileShare.None,
                bufferSize: 4096,
                useAsync: true))
            {
                await fs.WriteAsync(jsonBytes, ct).ConfigureAwait(false);
                await fs.FlushAsync(ct).ConfigureAwait(false);
                fs.Flush(flushToDisk: true);
            }

            File.Move(tempWritePath, fullMetaPath, overwrite: true);
        }
        catch
        {
            TryDeleteFileSilently(tempWritePath);
            throw;
        }
    }

    public async Task<DownloadMetadata> LoadAsync(string metaFilePath, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(metaFilePath);

        if (!File.Exists(metaFilePath))
        {
            throw new FileNotFoundException($"Không tìm thấy file trạng thái: {metaFilePath}", metaFilePath);
        }

        await using FileStream fs = new(
            metaFilePath,
            FileMode.Open,
            FileAccess.Read,
            FileShare.Read,
            bufferSize: 4096,
            useAsync: true);

        DownloadMetadata? metadata;
        try
        {
            metadata = await JsonSerializer.DeserializeAsync<DownloadMetadata>(fs, JsonOptions, ct)
                .ConfigureAwait(false);
        }
        catch (JsonException ex)
        {
            throw new InvalidDataException($"File .meta bị hỏng hoặc sai định dạng JSON: {metaFilePath}", ex);
        }

        if (metadata is null)
        {
            throw new InvalidDataException($"File .meta rỗng: {metaFilePath}");
        }

        metadata.Validate();
        return metadata;
    }

    public async Task<DownloadMetadata?> TryLoadAsync(string metaFilePath, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(metaFilePath) || !File.Exists(metaFilePath))
        {
            return null;
        }

        try
        {
            return await LoadAsync(metaFilePath, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is InvalidDataException or IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>
    /// Đối chiếu offset trong .meta với kích thước thực tế của file .part trên đĩa để đảm bảo Resume không bị lệch byte.
    /// </summary>
    public long ReconcileSafeOffset(DownloadMetadata metadata)
    {
        ArgumentNullException.ThrowIfNull(metadata);

        if (string.IsNullOrWhiteSpace(metadata.TempPartPath) || !File.Exists(metadata.TempPartPath))
        {
            return 0;
        }

        long actualPartLength = new FileInfo(metadata.TempPartPath).Length;
        long safeOffset = Math.Min(Math.Max(0, metadata.DownloadedOffset), actualPartLength);

        if (metadata.TotalBytes > 0 && safeOffset > metadata.TotalBytes)
        {
            safeOffset = metadata.TotalBytes;
        }

        return safeOffset;
    }

    /// <summary>
    /// Quét thư mục đích để tìm các phiên tải còn dang dở (.meta + .part) có thể Resume sau khi mở lại ứng dụng.
    /// </summary>
    public async Task<IReadOnlyList<ResumableDownloadInfo>> ScanResumableDownloadsAsync(
        string saveDirectory,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(saveDirectory) || !Directory.Exists(saveDirectory))
        {
            return Array.Empty<ResumableDownloadInfo>();
        }

        List<ResumableDownloadInfo> results = [];
        string[] metaFiles = Directory.GetFiles(saveDirectory, "*" + MetaExtension, SearchOption.TopDirectoryOnly);

        foreach (string metaFile in metaFiles)
        {
            ct.ThrowIfCancellationRequested();

            DownloadMetadata? metadata = await TryLoadAsync(metaFile, ct).ConfigureAwait(false);
            if (metadata is null || metadata.LastState == DownloadState.Done)
            {
                continue;
            }

            if (!File.Exists(metadata.TempPartPath))
            {
                continue;
            }

            long safeOffset = ReconcileSafeOffset(metadata);

            results.Add(new ResumableDownloadInfo(
                SessionId: metadata.SessionId,
                RemoteFileName: metadata.RemoteFileName,
                DestinationPath: metadata.DestinationPath,
                TempPartPath: metadata.TempPartPath,
                MetaFilePath: Path.GetFullPath(metaFile),
                DownloadedOffset: safeOffset,
                TotalBytes: metadata.TotalBytes,
                ServerHost: metadata.ServerHost,
                ServerPort: metadata.ServerPort,
                UpdatedAtUtc: metadata.UpdatedAtUtc));
        }

        return results
            .OrderByDescending(item => item.UpdatedAtUtc)
            .ToArray();
    }

    public void DeleteMeta(string metaFilePath)
    {
        if (string.IsNullOrWhiteSpace(metaFilePath))
        {
            return;
        }

        if (File.Exists(metaFilePath))
        {
            File.Delete(metaFilePath);
        }

        TryDeleteFileSilently(metaFilePath + WritingSuffix);
    }

    private static void TryDeleteFileSilently(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch
        {
            // Bỏ qua lỗi dọn file tạm phụ (.writing)
        }
    }
}
