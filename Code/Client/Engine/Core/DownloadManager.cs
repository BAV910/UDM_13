using UDM13.Client.Engine.Config;
using UDM13.Client.Engine.Contracts;
using UDM13.Client.Engine.Integrity;
using UDM13.Client.Engine.Storage;
using UDM13.Client.Engine.Transport;

namespace UDM13.Client.Engine.Core;

/// <summary>
/// Khung lõi Client Download Engine (STT 3) triển khai IDownloadManager:
/// - Đồng bộ lệnh an toàn đa luồng (SemaphoreSlim) không gây deadlock với tác vụ nền và GUI WinForms.
/// - Kiểm soát chuyển trạng thái qua DownloadStateMachine.
/// - Tính tốc độ & giới hạn tần suất sự kiện tiến trình qua DownloadSpeedTracker.
/// - Độc lập với protocol cụ thể nhờ abstraction IDownloadConnection.
/// </summary>
public class DownloadManager : IDownloadManager
{
    protected enum TransferControlAction
    {
        None,
        Pause,
        Stop,
        Dispose
    }

    private readonly SemaphoreSlim _commandGate = new(1, 1);
    private CancellationTokenSource? _transferCts;
    private Task? _activeTransferTask;
    private int _disposedFlag;
    private int _pendingControlAction;
    private string? _activeSessionId;

    public DownloadManager(
        IDownloadConnection connection,
        DownloadConfig? config = null,
        DownloadMetadataStore? metadataStore = null,
        DownloadFileHandler? fileHandler = null,
        IntegrityChecker? integrityChecker = null,
        TimeProvider? timeProvider = null)
    {
        Connection = connection ?? throw new ArgumentNullException(nameof(connection));
        Config = config ?? new DownloadConfig();
        Config.Validate();

        MetadataStore = metadataStore ?? new DownloadMetadataStore();
        FileHandler = fileHandler ?? new DownloadFileHandler(MetadataStore);
        IntegrityChecker = integrityChecker ?? new IntegrityChecker();
        StateMachine = new DownloadStateMachine(DownloadState.Idle);
        SpeedTracker = new DownloadSpeedTracker(
            reportIntervalMs: Config.ProgressReportIntervalMs,
            timeProvider: timeProvider);
    }

    protected IDownloadConnection Connection { get; }
    protected DownloadConfig Config { get; }
    protected DownloadMetadataStore MetadataStore { get; }
    protected DownloadFileHandler FileHandler { get; }
    protected IntegrityChecker IntegrityChecker { get; }
    protected DownloadStateMachine StateMachine { get; }
    protected DownloadSpeedTracker SpeedTracker { get; }

    private FileStream? _activePartStream;

    protected DownloadMetadata? ActiveMetadata { get; set; }
    protected string? ActiveMetaFilePath { get; set; }
    protected FileStream? ActivePartStream => Volatile.Read(ref _activePartStream);

    protected TransferControlAction PendingControlAction => (TransferControlAction)Volatile.Read(ref _pendingControlAction);

    public DownloadState CurrentState => StateMachine.CurrentState;

    public string? ActiveSessionId
    {
        get => Volatile.Read(ref _activeSessionId);
        protected set => Volatile.Write(ref _activeSessionId, value);
    }

    public bool CanStart => !IsDisposed && StateMachine.CanStart;
    public bool CanPause => !IsDisposed && StateMachine.CanPause;
    public bool CanResume => !IsDisposed && StateMachine.CanResume;
    public bool CanStop => !IsDisposed && StateMachine.CanStop;

    private bool IsDisposed => Volatile.Read(ref _disposedFlag) != 0;

    public event EventHandler<DownloadStateChangedEventArgs>? StateChanged;
    public event EventHandler<DownloadProgressInfo>? ProgressChanged;
    public event EventHandler<DownloadErrorInfo>? ErrorOccurred;

    public Task<IReadOnlyList<ResumableDownloadInfo>> GetResumableDownloadsAsync(
        string saveDirectory,
        CancellationToken ct = default)
    {
        ThrowIfDisposed();
        return MetadataStore.ScanResumableDownloadsAsync(saveDirectory, ct);
    }

    public async Task StartAsync(
        DownloadRequest request,
        Func<ExistingFileConflictInfo, Task<ExistingFileAction>> resolveExistingFileAsync,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(resolveExistingFileAsync);
        ValidateDownloadRequest(request);
        ThrowIfDisposed();

        DownloadStateChangedEventArgs connectingArgs;
        Task transferTask;
        TaskCompletionSource startGate = new(TaskCreationOptions.RunContinuationsAsynchronously);

        await _commandGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            ThrowIfDisposed();

            if (!StateMachine.CanStart)
            {
                throw new InvalidOperationException(
                    $"Không thể bắt đầu tải mới khi đang ở trạng thái '{StateMachine.CurrentState}'.");
            }

            if (_activeTransferTask is { IsCompleted: false })
            {
                throw new InvalidOperationException("Đang có một tiến trình tải khác hoạt động.");
            }

            DisposeTransferCtsLocked();
            Volatile.Write(ref _pendingControlAction, (int)TransferControlAction.None);

            connectingArgs = StateMachine.TransitionTo(
                DownloadState.Connecting,
                $"Đang kết nối tới {request.ServerHost}:{request.ServerPort} để tải '{request.RemoteFileName}'...");

            CancellationTokenSource linkedCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            _transferCts = linkedCts;

            transferTask = Task.Run(async () =>
            {
                await startGate.Task.ConfigureAwait(false);
                await OnStartCoreAsync(request, resolveExistingFileAsync, linkedCts.Token).ConfigureAwait(false);
            }, CancellationToken.None);

            _activeTransferTask = transferTask;
        }
        finally
        {
            _commandGate.Release();
        }

        // Bắn sự kiện Connecting bên ngoài lock và đảm bảo luôn mở startGate để tác vụ nền không bị treo
        try
        {
            RaiseStateChanged(connectingArgs);
        }
        finally
        {
            startGate.TrySetResult();
        }

        await transferTask.ConfigureAwait(false);
    }

    public async Task PauseAsync(CancellationToken ct = default)
    {
        ThrowIfDisposed();

        DownloadStateChangedEventArgs? pausedArgs = null;
        DownloadProgressInfo? pausedSnapshot = null;

        await _commandGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            ThrowIfDisposed();

            if (!StateMachine.CanPause)
            {
                throw new InvalidOperationException(
                    $"Không thể tạm dừng khi đang ở trạng thái '{StateMachine.CurrentState}'.");
            }

            Volatile.Write(ref _pendingControlAction, (int)TransferControlAction.Pause);
            CancelActiveTransferLocked();

            await AwaitActiveTransferSilentlyLocked().ConfigureAwait(false);
            await OnPauseCoreAsync(ct).ConfigureAwait(false);

            if (StateMachine.TryTransitionTo(DownloadState.Paused, out pausedArgs, "Đã tạm dừng phiên tải."))
            {
                pausedSnapshot = SpeedTracker.CreateSnapshot(DownloadState.Paused);
            }
        }
        finally
        {
            _commandGate.Release();
        }

        if (pausedArgs is not null)
        {
            RaiseStateChanged(pausedArgs);
        }

        if (pausedSnapshot is not null)
        {
            RaiseProgressChanged(pausedSnapshot);
        }
    }

    public async Task ResumeAsync(
        ResumableDownloadInfo? resumable = null,
        CancellationToken ct = default)
    {
        ThrowIfDisposed();

        DownloadStateChangedEventArgs connectingArgs;
        Task transferTask;
        TaskCompletionSource startGate = new(TaskCreationOptions.RunContinuationsAsynchronously);

        await _commandGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            ThrowIfDisposed();

            if (!StateMachine.CanResume)
            {
                throw new InvalidOperationException(
                    $"Không thể tiếp tục tải khi đang ở trạng thái '{StateMachine.CurrentState}'.");
            }

            if (StateMachine.CurrentState != DownloadState.Paused && resumable is null)
            {
                throw new InvalidOperationException(
                    "Cần chọn phiên tải dang dở (.meta) để Resume khi chưa có phiên đang tạm dừng.");
            }

            if (_activeTransferTask is { IsCompleted: false })
            {
                throw new InvalidOperationException("Đang có một tiến trình tải khác hoạt động.");
            }

            DisposeTransferCtsLocked();
            Volatile.Write(ref _pendingControlAction, (int)TransferControlAction.None);

            string fileNameLabel = resumable?.RemoteFileName ?? ActiveMetadata?.RemoteFileName ?? string.Empty;
            connectingArgs = StateMachine.TransitionTo(
                DownloadState.Connecting,
                $"Đang kết nối lại để tiếp tục tải '{fileNameLabel}'...");

            CancellationTokenSource linkedCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            _transferCts = linkedCts;

            transferTask = Task.Run(async () =>
            {
                await startGate.Task.ConfigureAwait(false);
                await OnResumeCoreAsync(resumable, linkedCts.Token).ConfigureAwait(false);
            }, CancellationToken.None);

            _activeTransferTask = transferTask;
        }
        finally
        {
            _commandGate.Release();
        }

        try
        {
            RaiseStateChanged(connectingArgs);
        }
        finally
        {
            startGate.TrySetResult();
        }

        await transferTask.ConfigureAwait(false);
    }

    public async Task StopAsync(
        StopTempFileAction tempFileAction,
        CancellationToken ct = default)
    {
        ThrowIfDisposed();

        DownloadStateChangedEventArgs? stoppedArgs = null;
        DownloadProgressInfo? stoppedSnapshot = null;

        await _commandGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            ThrowIfDisposed();

            if (!StateMachine.CanStop)
            {
                throw new InvalidOperationException(
                    $"Không thể hủy phiên tải khi đang ở trạng thái '{StateMachine.CurrentState}'.");
            }

            Volatile.Write(ref _pendingControlAction, (int)TransferControlAction.Stop);
            CancelActiveTransferLocked();

            await AwaitActiveTransferSilentlyLocked().ConfigureAwait(false);
            await OnStopCoreAsync(tempFileAction, ct).ConfigureAwait(false);

            ActiveSessionId = null;

            string stopMessage = tempFileAction == StopTempFileAction.DeleteTempFiles
                ? "Đã hủy phiên tải và xóa file tạm."
                : "Đã hủy phiên tải và giữ lại file tạm.";

            if (StateMachine.TryTransitionTo(DownloadState.Idle, out stoppedArgs, stopMessage))
            {
                stoppedSnapshot = SpeedTracker.CreateSnapshot(DownloadState.Idle);
            }
        }
        finally
        {
            _commandGate.Release();
        }

        if (stoppedArgs is not null)
        {
            RaiseStateChanged(stoppedArgs);
        }

        if (stoppedSnapshot is not null)
        {
            RaiseProgressChanged(stoppedSnapshot);
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposedFlag, 1) != 0)
        {
            return;
        }

        await _commandGate.WaitAsync().ConfigureAwait(false);
        try
        {
            Volatile.Write(ref _pendingControlAction, (int)TransferControlAction.Dispose);
            CancelActiveTransferLocked();
            await AwaitActiveTransferSilentlyLocked().ConfigureAwait(false);

            await ReleaseActivePartStreamAsync().ConfigureAwait(false);
            DisposeTransferCtsLocked();
            await Connection.DisposeAsync().ConfigureAwait(false);
        }
        finally
        {
            _commandGate.Release();
            _commandGate.Dispose();
        }

        GC.SuppressFinalize(this);
    }

    /// <summary>
    /// Hook xử lý luồng Start (GET) và nhận DATA — sẽ hoàn thiện chi tiết ở T3.2.
    /// </summary>
    protected virtual Task OnStartCoreAsync(
        DownloadRequest request,
        Func<ExistingFileConflictInfo, Task<ExistingFileAction>> resolveExistingFileAsync,
        CancellationToken ct)
    {
        throw new NotImplementedException("Luồng Start (GET) và vòng nhận DATA sẽ được triển khai ở T3.2.");
    }

    /// <summary>
    /// Hook xử lý lưu trạng thái Pause (.part/.meta & lệnh PAUSE) — sẽ hoàn thiện chi tiết ở T3.3.
    /// </summary>
    protected virtual Task OnPauseCoreAsync(CancellationToken ct)
    {
        return ReleaseActivePartStreamAsync();
    }

    /// <summary>
    /// Hook xử lý luồng Resume từ offset — sẽ hoàn thiện chi tiết ở T3.4.
    /// </summary>
    protected virtual Task OnResumeCoreAsync(
        ResumableDownloadInfo? resumable,
        CancellationToken ct)
    {
        throw new NotImplementedException("Luồng Resume từ offset sẽ được triển khai ở T3.4.");
    }

    /// <summary>
    /// Hook xử lý Stop (giải phóng handle & giữ/xóa file tạm) — sẽ hoàn thiện chi tiết ở T3.5.
    /// </summary>
    protected virtual async Task OnStopCoreAsync(
        StopTempFileAction tempFileAction,
        CancellationToken ct)
    {
        await ReleaseActivePartStreamAsync().ConfigureAwait(false);
    }

    protected void TransitionStateAndNotify(DownloadState targetState, string? message = null)
    {
        DownloadStateChangedEventArgs args = StateMachine.TransitionTo(targetState, message);
        RaiseStateChanged(args);
    }

    protected bool TryTransitionStateAndNotify(DownloadState targetState, string? message = null)
    {
        if (!StateMachine.TryTransitionTo(targetState, out DownloadStateChangedEventArgs? args, message) || args is null)
        {
            return false;
        }

        RaiseStateChanged(args);
        return true;
    }

    protected void ReportProgressBytes(long chunkBytes, bool forceEmit = false)
    {
        if (SpeedTracker.RecordBytes(chunkBytes, StateMachine.CurrentState, out DownloadProgressInfo? snapshot, forceEmit)
            && snapshot is not null)
        {
            RaiseProgressChanged(snapshot);
        }
    }

    protected void EmitCurrentProgressSnapshot()
    {
        RaiseProgressChanged(SpeedTracker.CreateSnapshot(StateMachine.CurrentState));
    }

    protected void RaiseStateChanged(DownloadStateChangedEventArgs args)
    {
        StateChanged?.Invoke(this, args);
    }

    protected void RaiseProgressChanged(DownloadProgressInfo progress)
    {
        ProgressChanged?.Invoke(this, progress);
    }

    protected void RaiseErrorOccurred(string errorCode, string message, bool tempFilesPreserved)
    {
        ErrorOccurred?.Invoke(this, new DownloadErrorInfo(errorCode, message, tempFilesPreserved));
    }

    protected void SetActivePartStream(FileStream? stream)
    {
        Interlocked.Exchange(ref _activePartStream, stream);
    }

    protected async Task ReleaseActivePartStreamAsync()
    {
        FileStream? stream = Interlocked.Exchange(ref _activePartStream, null);
        if (stream is null)
        {
            return;
        }

        try
        {
            await stream.FlushAsync().ConfigureAwait(false);
        }
        catch
        {
            // Bỏ qua lỗi flush khi đang dọn dẹp sau lỗi I/O hoặc hủy
        }
        finally
        {
            await stream.DisposeAsync().ConfigureAwait(false);
        }
    }

    private void CancelActiveTransferLocked()
    {
        try
        {
            _transferCts?.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // Đã được giải phóng
        }
    }

    private async Task AwaitActiveTransferSilentlyLocked()
    {
        Task? runningTask = _activeTransferTask;
        if (runningTask is null)
        {
            return;
        }

        try
        {
            await runningTask.ConfigureAwait(false);
        }
        catch
        {
            // Tác vụ nền có thể kết thúc bằng OperationCanceledException khi Pause/Stop/Dispose
        }
        finally
        {
            _activeTransferTask = null;
            DisposeTransferCtsLocked();
        }
    }

    private void DisposeTransferCtsLocked()
    {
        _transferCts?.Dispose();
        _transferCts = null;
    }

    private void ThrowIfDisposed()
    {
        ObjectDisposedException.ThrowIf(IsDisposed, this);
    }

    private static void ValidateDownloadRequest(DownloadRequest request)
    {
        if (string.IsNullOrWhiteSpace(request.ServerHost))
        {
            throw new ArgumentException("ServerHost không được để trống.", nameof(request));
        }

        if (request.ServerPort is < 1 or > 65535)
        {
            throw new ArgumentOutOfRangeException(nameof(request), request.ServerPort, "ServerPort phải nằm trong khoảng 1..65535.");
        }

        if (string.IsNullOrWhiteSpace(request.RemoteFileName))
        {
            throw new ArgumentException("RemoteFileName không được để trống.", nameof(request));
        }

        if (string.IsNullOrWhiteSpace(request.SaveDirectory))
        {
            throw new ArgumentException("SaveDirectory không được để trống.", nameof(request));
        }
    }
}
