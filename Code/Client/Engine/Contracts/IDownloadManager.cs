namespace UDM13.Client.Engine.Contracts;

/// <summary>
/// Giao diện chính mà Client Download Engine (STT 3) cung cấp cho WinForms GUI (STT 5).
/// </summary>
public interface IDownloadManager : IAsyncDisposable, IDisposable
{
    DownloadState CurrentState { get; }
    string? ActiveSessionId { get; }

    /// <summary>
    /// Sự kiện thay đổi trạng thái phiên tải (bắn từ worker thread; GUI cần Invoke/BeginInvoke).
    /// </summary>
    event EventHandler<DownloadStateChangedEventArgs>? StateChanged;

    /// <summary>
    /// Sự kiện cập nhật tiến trình và tốc độ tải (bắn từ worker thread; GUI cần Invoke/BeginInvoke).
    /// </summary>
    event EventHandler<DownloadProgressInfo>? ProgressChanged;

    /// <summary>
    /// Sự kiện báo lỗi thân thiện cho GUI hiển thị mà không gây crash ứng dụng.
    /// </summary>
    event EventHandler<DownloadErrorInfo>? ErrorOccurred;

    /// <summary>
    /// Quét các file .meta/.part còn dang dở trong thư mục tải để hỗ trợ Resume sau khi mở lại app.
    /// </summary>
    Task<IReadOnlyList<ResumableDownloadInfo>> GetResumableDownloadsAsync(
        string saveDirectory,
        CancellationToken ct = default);

    /// <summary>
    /// Bắt đầu tải file (GET). Nếu file đích đã tồn tại, Engine gọi callback để GUI xác nhận trước khi ghi.
    /// </summary>
    Task StartAsync(
        DownloadRequest request,
        Func<ExistingFileConflictInfo, Task<ExistingFileAction>> resolveExistingFileAsync,
        CancellationToken ct = default);

    /// <summary>
    /// Tạm dừng phiên tải hiện tại, giữ nguyên file tạm .part và lưu offset vào .meta.
    /// </summary>
    Task PauseAsync(CancellationToken ct = default);

    /// <summary>
    /// Tiếp tục tải từ phiên đang Paused hoặc từ thông tin .meta đã lưu trước đó.
    /// </summary>
    Task ResumeAsync(
        ResumableDownloadInfo? resumable = null,
        CancellationToken ct = default);

    /// <summary>
    /// Hủy phiên tải và giữ hoặc xóa file tạm (.part, .meta) theo lựa chọn của người dùng.
    /// </summary>
    Task StopAsync(
        StopTempFileAction tempFileAction,
        CancellationToken ct = default);
}
