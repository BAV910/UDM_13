using UDM13.Client.Engine.Contracts;

namespace UDM13.Client.Engine.Storage;

/// <summary>
/// Quản lý đường dẫn đích an toàn, kiểm tra chống ghi đè, mở luồng ghi .part theo offset và chốt file sau khi verify.
/// </summary>
public sealed class DownloadFileHandler
{
    private readonly DownloadMetadataStore _metadataStore;

    public DownloadFileHandler(DownloadMetadataStore? metadataStore = null)
    {
        _metadataStore = metadataStore ?? new DownloadMetadataStore();
    }

    /// <summary>
    /// Kiểm tra tên file hợp lệ và ngăn path traversal (../, \, /).
    /// </summary>
    public string SanitizeFileName(string fileName)
    {
        if (string.IsNullOrWhiteSpace(fileName))
        {
            throw new ArgumentException("Tên file không được để trống.", nameof(fileName));
        }

        string trimmed = fileName.Trim();
        if (trimmed is "." or ".."
            || trimmed.Contains("..", StringComparison.Ordinal)
            || trimmed.Contains('/')
            || trimmed.Contains('\\')
            || trimmed.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0
            || !string.Equals(Path.GetFileName(trimmed), trimmed, StringComparison.Ordinal))
        {
            throw new ArgumentException($"Tên file không hợp lệ hoặc chứa ký tự đường dẫn nguy hiểm: '{fileName}'.", nameof(fileName));
        }

        return trimmed;
    }

    public string BuildDestinationPath(string saveDirectory, string remoteFileName, string? localFileName = null)
    {
        if (string.IsNullOrWhiteSpace(saveDirectory))
        {
            throw new ArgumentException("Thư mục lưu file không được để trống.", nameof(saveDirectory));
        }

        string safeName = SanitizeFileName(string.IsNullOrWhiteSpace(localFileName) ? remoteFileName : localFileName);
        string fullDirectory = Path.GetFullPath(saveDirectory);
        string combined = Path.GetFullPath(Path.Combine(fullDirectory, safeName));

        string directoryWithSep = fullDirectory.EndsWith(Path.DirectorySeparatorChar)
            ? fullDirectory
            : fullDirectory + Path.DirectorySeparatorChar;

        if (!combined.StartsWith(directoryWithSep, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException("Đường dẫn đích nằm ngoài thư mục lưu cho phép.");
        }

        return combined;
    }

    public ExistingFileConflictInfo? CheckDestinationConflict(string destinationPath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(destinationPath);

        if (!File.Exists(destinationPath))
        {
            return null;
        }

        FileInfo existingInfo = new(destinationPath);
        string suggestedRenamed = GenerateUniqueFilePath(destinationPath);

        return new ExistingFileConflictInfo(
            DestinationPath: Path.GetFullPath(destinationPath),
            SuggestedRenamedPath: suggestedRenamed,
            ExistingFileSizeBytes: existingInfo.Length);
    }

    public string GenerateUniqueFilePath(string destinationPath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(destinationPath);

        string fullPath = Path.GetFullPath(destinationPath);
        string directory = Path.GetDirectoryName(fullPath)
            ?? throw new InvalidOperationException($"Không xác định được thư mục chứa file: {destinationPath}");
        string nameWithoutExt = Path.GetFileNameWithoutExtension(fullPath);
        string extension = Path.GetExtension(fullPath);

        int counter = 1;
        while (true)
        {
            string candidate = Path.Combine(directory, $"{nameWithoutExt} ({counter}){extension}");
            string candidatePart = DownloadMetadataStore.GetTempPartPath(candidate);
            string candidateMeta = DownloadMetadataStore.GetMetaFilePath(candidate);

            if (!File.Exists(candidate) && !File.Exists(candidatePart) && !File.Exists(candidateMeta))
            {
                return candidate;
            }

            counter++;
        }
    }

    /// <summary>
    /// Kiểm tra trùng file đích và bắt buộc gọi callback xác nhận của người dùng trước khi cho phép ghi đè.
    /// </summary>
    public async Task<DestinationResolutionResult> ResolveDestinationPathAsync(
        string initialDestinationPath,
        Func<ExistingFileConflictInfo, Task<ExistingFileAction>>? resolveExistingFileAsync,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(initialDestinationPath);
        ct.ThrowIfCancellationRequested();

        string fullDestination = Path.GetFullPath(initialDestinationPath);
        ExistingFileConflictInfo? conflict = CheckDestinationConflict(fullDestination);

        if (conflict is null)
        {
            return new DestinationResolutionResult(
                IsApproved: true,
                FinalDestinationPath: fullDestination,
                OverwriteConfirmed: false,
                SelectedAction: null);
        }

        if (resolveExistingFileAsync is null)
        {
            throw new InvalidOperationException(
                $"File đích đã tồn tại ('{fullDestination}') và chưa có xác nhận từ người dùng. Không được phép tự ý ghi đè.");
        }

        ExistingFileAction action = await resolveExistingFileAsync(conflict).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();

        return action switch
        {
            ExistingFileAction.Overwrite => new DestinationResolutionResult(
                IsApproved: true,
                FinalDestinationPath: fullDestination,
                OverwriteConfirmed: true,
                SelectedAction: ExistingFileAction.Overwrite),

            ExistingFileAction.Rename => new DestinationResolutionResult(
                IsApproved: true,
                FinalDestinationPath: GenerateUniqueFilePath(fullDestination),
                OverwriteConfirmed: false,
                SelectedAction: ExistingFileAction.Rename),

            ExistingFileAction.Cancel => new DestinationResolutionResult(
                IsApproved: false,
                FinalDestinationPath: fullDestination,
                OverwriteConfirmed: false,
                SelectedAction: ExistingFileAction.Cancel),

            _ => throw new ArgumentOutOfRangeException(nameof(resolveExistingFileAsync), action, "Hành động xử lý trùng file không hợp lệ.")
        };
    }

    /// <summary>
    /// Mở file tạm .part để ghi tại đúng vị trí offset (Seek). Caller có trách nhiệm đóng/dispose FileStream trả về.
    /// </summary>
    public FileStream OpenPartStreamForWrite(string tempPartPath, long offset, int bufferSize = 65536)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(tempPartPath);
        if (offset < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(offset), offset, "Offset không được âm.");
        }

        if (bufferSize < 4096)
        {
            throw new ArgumentOutOfRangeException(nameof(bufferSize), bufferSize, "BufferSize tối thiểu 4096 bytes.");
        }

        string fullPartPath = Path.GetFullPath(tempPartPath);
        string? directory = Path.GetDirectoryName(fullPartPath);
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }

        FileStream? stream = null;
        try
        {
            stream = new FileStream(
                fullPartPath,
                FileMode.OpenOrCreate,
                FileAccess.Write,
                FileShare.Read,
                bufferSize: bufferSize,
                useAsync: true);

            if (offset == 0)
            {
                stream.SetLength(0);
                stream.Seek(0, SeekOrigin.Begin);
            }
            else
            {
                if (stream.Length < offset)
                {
                    throw new InvalidOperationException(
                        $"Không thể Resume tại offset {offset} vì file tạm '{fullPartPath}' chỉ có {stream.Length} bytes.");
                }

                // Cắt bỏ phần dư chưa được checkpoint nếu app từng tắt đột ngột
                if (stream.Length > offset)
                {
                    stream.SetLength(offset);
                }

                stream.Seek(offset, SeekOrigin.Begin);
            }

            return stream;
        }
        catch
        {
            stream?.Dispose();
            throw;
        }
    }

    /// <summary>
    /// Chốt file tạm .part sang file đích sau khi đã xác thực toàn vẹn SHA-256 và đóng FileStream .part.
    /// Kiểm tra lại chống ghi đè một lần nữa để tránh race condition.
    /// </summary>
    public async Task<DestinationResolutionResult> FinalizePartFileAsync(
        string tempPartPath,
        string destinationPath,
        bool overwriteConfirmed,
        Func<ExistingFileConflictInfo, Task<ExistingFileAction>>? resolveExistingFileAsync = null,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(tempPartPath);
        ArgumentException.ThrowIfNullOrWhiteSpace(destinationPath);
        ct.ThrowIfCancellationRequested();

        string fullPartPath = Path.GetFullPath(tempPartPath);
        string fullDestPath = Path.GetFullPath(destinationPath);

        if (!File.Exists(fullPartPath))
        {
            throw new FileNotFoundException($"Không tìm thấy file tạm .part để hoàn tất: {fullPartPath}", fullPartPath);
        }

        string finalDestination = fullDestPath;
        bool allowOverwrite = overwriteConfirmed;
        ExistingFileAction? action = overwriteConfirmed ? ExistingFileAction.Overwrite : null;

        if (File.Exists(finalDestination) && !allowOverwrite)
        {
            DestinationResolutionResult resolution = await ResolveDestinationPathAsync(
                finalDestination,
                resolveExistingFileAsync,
                ct).ConfigureAwait(false);

            if (!resolution.IsApproved)
            {
                return resolution;
            }

            finalDestination = resolution.FinalDestinationPath;
            allowOverwrite = resolution.OverwriteConfirmed;
            action = resolution.SelectedAction;
        }

        string? targetDir = Path.GetDirectoryName(finalDestination);
        if (!string.IsNullOrEmpty(targetDir))
        {
            Directory.CreateDirectory(targetDir);
        }

        File.Move(fullPartPath, finalDestination, overwrite: allowOverwrite);

        return new DestinationResolutionResult(
            IsApproved: true,
            FinalDestinationPath: finalDestination,
            OverwriteConfirmed: allowOverwrite,
            SelectedAction: action);
    }

    /// <summary>
    /// Xóa file tạm .part và file .meta (chỉ gọi sau khi đã đóng toàn bộ FileStream liên quan).
    /// </summary>
    public void DeleteTempFiles(string tempPartPath, string? metaFilePath = null)
    {
        if (!string.IsNullOrWhiteSpace(tempPartPath) && File.Exists(tempPartPath))
        {
            File.Delete(tempPartPath);
        }

        if (!string.IsNullOrWhiteSpace(metaFilePath))
        {
            _metadataStore.DeleteMeta(metaFilePath);
        }
    }
}
