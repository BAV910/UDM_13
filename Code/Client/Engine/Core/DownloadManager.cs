using System.Net.Sockets;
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
    private readonly TimeProvider _timeProvider;
    private CancellationTokenSource? _transferCts;
    private Task? _activeTransferTask;
    private int _disposedFlag;
    private int _pendingControlAction;
    private string? _activeSessionId;
    private Func<ExistingFileConflictInfo, Task<ExistingFileAction>>? _activeOverwriteResolver;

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

        _timeProvider = timeProvider ?? TimeProvider.System;
        MetadataStore = metadataStore ?? new DownloadMetadataStore();
        FileHandler = fileHandler ?? new DownloadFileHandler(MetadataStore);
        IntegrityChecker = integrityChecker ?? new IntegrityChecker();
        StateMachine = new DownloadStateMachine(DownloadState.Idle);
        SpeedTracker = new DownloadSpeedTracker(
            reportIntervalMs: Config.ProgressReportIntervalMs,
            timeProvider: _timeProvider);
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

    public IntegrityVerificationResult? LastVerificationResult { get; protected set; }
    public string? LastCompletedFilePath { get; protected set; }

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

            // Nếu tác vụ nền vừa kịp chuyển sang Verifying/Done/Failed trước khi nhận hủy thì không ghi đè thành Paused
            if (!StateMachine.CanPause)
            {
                return;
            }

            await OnPauseCoreAsync(ct).ConfigureAwait(false);

            long pausedOffset = ActiveMetadata?.DownloadedOffset ?? SpeedTracker.BytesDownloaded;
            string pauseMessage = $"Đã tạm dừng phiên tải tại offset {pausedOffset:N0} bytes.";

            if (StateMachine.TryTransitionTo(DownloadState.Paused, out pausedArgs, pauseMessage))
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

            // Nếu tác vụ nền vừa kịp chuyển sang Verifying/Done trước khi nhận lệnh Stop thì không phá hủy file
            if (!StateMachine.CanStop)
            {
                return;
            }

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

    private const int MaxConsecutiveZeroProgressReconnects = 3;

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposedFlag, 1) != 0)
        {
            return;
        }

        Volatile.Write(ref _pendingControlAction, (int)TransferControlAction.Dispose);
        CancelActiveTransferLocked();

        bool gateAcquired = false;
        try
        {
            gateAcquired = _commandGate.Wait(TimeSpan.FromSeconds(2));

            Task? runningTask = _activeTransferTask;
            if (runningTask is { IsCompleted: false })
            {
                try
                {
                    runningTask.Wait(TimeSpan.FromSeconds(2));
                }
                catch
                {
                    // Tác vụ nền kết thúc bằng OperationCanceledException khi hủy
                }
            }

            _activeTransferTask = null;
            ReleaseActivePartStreamSync();
            SaveActiveProgressCheckpointSync(DownloadState.Paused);
            DisposeTransferCtsLocked();

            try
            {
                ValueTask disposeConn = Connection.DisposeAsync();
                if (!disposeConn.IsCompleted)
                {
                    disposeConn.AsTask().Wait(TimeSpan.FromSeconds(2));
                }
            }
            catch
            {
                // Bỏ qua lỗi khi đóng socket trong quá trình giải phóng đồng bộ
            }
        }
        finally
        {
            if (gateAcquired)
            {
                _commandGate.Release();
            }

            try
            {
                _commandGate.Dispose();
            }
            catch
            {
                // Bỏ qua nếu đang có luồng chờ đã thoát
            }
        }

        GC.SuppressFinalize(this);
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
            if (ActiveMetadata is not null && StateMachine.CurrentState is DownloadState.Downloading or DownloadState.Reconnecting or DownloadState.Paused)
            {
                await SaveActiveProgressCheckpointSilentlyAsync(DownloadState.Paused).ConfigureAwait(false);
            }

            DisposeTransferCtsLocked();

            try
            {
                await Connection.DisposeAsync().ConfigureAwait(false);
            }
            catch
            {
                // Bỏ qua lỗi phụ khi đóng kết nối trong DisposeAsync
            }
        }
        finally
        {
            _commandGate.Release();
            _commandGate.Dispose();
        }

        GC.SuppressFinalize(this);
    }

    protected Func<ExistingFileConflictInfo, Task<ExistingFileAction>>? ActiveOverwriteResolver
    {
        get => _activeOverwriteResolver;
        set => _activeOverwriteResolver = value;
    }

    protected TimeProvider TimeProvider => _timeProvider;

    /// <summary>
    /// Luồng Start (GET) và vòng nhận DATA (T3.2):
    /// 1. Kiểm tra tên file & trùng file đích (bắt buộc xác nhận trước khi ghi đè).
    /// 2. Kết nối tới Server (connect timeout) và gửi lệnh START (GET).
    /// 3. Xử lý SESSION / FILE_INFO, khởi tạo file tạm .part và .meta.
    /// 4. Vòng nhận DATA có recv timeout từ config, ghi tuần tự vào .part, lưu .meta định kỳ.
    /// 5. Xử lý gói ERROR và mọi lỗi ngoại lệ gọn gàng (không để unhandled exception).
    /// </summary>
    protected virtual async Task OnStartCoreAsync(
        DownloadRequest request,
        Func<ExistingFileConflictInfo, Task<ExistingFileAction>> resolveExistingFileAsync,
        CancellationToken ct)
    {
        ActiveMetadata = null;
        ActiveMetaFilePath = null;
        ActiveSessionId = null;
        ActiveOverwriteResolver = resolveExistingFileAsync;
        LastVerificationResult = null;
        LastCompletedFilePath = null;

        try
        {
            // Bước 1: Kiểm tra tên file an toàn và chống ghi đè file đích trước khi kết nối tải
            string safeRemoteFileName = FileHandler.SanitizeFileName(request.RemoteFileName);
            string initialDestination = FileHandler.BuildDestinationPath(
                request.SaveDirectory,
                safeRemoteFileName,
                request.LocalFileName);

            DestinationResolutionResult resolution = await FileHandler.ResolveDestinationPathAsync(
                initialDestination,
                resolveExistingFileAsync,
                ct).ConfigureAwait(false);

            if (!resolution.IsApproved)
            {
                TryTransitionStateAndNotify(
                    DownloadState.Idle,
                    "Đã hủy tải vì file đích đã tồn tại và người dùng chọn Hủy.");
                return;
            }

            string finalDestination = resolution.FinalDestinationPath;
            string tempPartPath = DownloadMetadataStore.GetTempPartPath(finalDestination);
            string metaFilePath = DownloadMetadataStore.GetMetaFilePath(finalDestination);

            // Bước 2: Kết nối tới Server có connectTimeoutMs và gửi START (GET) từ offset 0
            if (Connection.IsConnected)
            {
                await DisconnectSilentlyAsync().ConfigureAwait(false);
            }

            await ConnectWithTimeoutAsync(request.ServerHost, request.ServerPort, ct).ConfigureAwait(false);
            await Connection.SendAsync(EngineProtocolMessage.CreateStart(safeRemoteFileName, offset: 0), ct)
                .ConfigureAwait(false);

            // Bước 3: Nhận SESSION (tùy chọn) và FILE_INFO với recvTimeoutMs
            HandshakeResult handshake = await ReceiveStartHandshakeAsync(ct).ConfigureAwait(false);
            if (!handshake.IsSuccess || handshake.FileInfo is null)
            {
                await FailTransferAsync(
                    handshake.ErrorCode,
                    handshake.ErrorMessage,
                    preserveTempFiles: false).ConfigureAwait(false);
                return;
            }

            EngineProtocolMessage fileInfo = handshake.FileInfo;
            if (fileInfo.FileSize < 0)
            {
                await FailTransferAsync(
                    "INVALID_FILE_INFO",
                    $"Kích thước file từ Server không hợp lệ: {fileInfo.FileSize} bytes.",
                    preserveTempFiles: false).ConfigureAwait(false);
                return;
            }

            string sessionId = handshake.SessionId;
            ActiveSessionId = string.IsNullOrWhiteSpace(sessionId) ? null : sessionId;

            DownloadMetadata metadata = new()
            {
                SessionId = sessionId,
                RemoteFileName = safeRemoteFileName,
                DestinationPath = finalDestination,
                TempPartPath = tempPartPath,
                TotalBytes = fileInfo.FileSize,
                DownloadedOffset = 0,
                ExpectedSha256 = string.IsNullOrWhiteSpace(fileInfo.Sha256) ? null : fileInfo.Sha256,
                ServerHost = request.ServerHost,
                ServerPort = request.ServerPort,
                OverwriteConfirmed = resolution.OverwriteConfirmed,
                LastState = DownloadState.Downloading,
                UpdatedAtUtc = DateTime.UtcNow
            };

            ActiveMetadata = metadata;
            ActiveMetaFilePath = metaFilePath;

            // Khởi tạo file tạm .part tại offset 0 và lưu .meta ban đầu
            FileStream partStream = FileHandler.OpenPartStreamForWrite(
                tempPartPath,
                offset: 0,
                bufferSize: Config.FileBufferSizeBytes);
            SetActivePartStream(partStream);

            await PersistMetadataAsync(metadata, metaFilePath, DownloadState.Downloading, ct).ConfigureAwait(false);

            SpeedTracker.Reset(safeRemoteFileName, initialBytesDownloaded: 0, totalBytes: fileInfo.FileSize);
            TransitionStateAndNotify(
                DownloadState.Downloading,
                $"Đang tải '{safeRemoteFileName}' ({fileInfo.FileSize:N0} bytes)...");
            ReportProgressBytes(0, forceEmit: true);

            // Bước 4: Vòng nhận các gói DATA có recv timeout
            await RunReceiveDataLoopAsync(metadata, metaFilePath, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (IsUserControlCancellation())
        {
            // Người dùng bấm Pause / Stop / Dispose -> giải phóng luồng ghi trước;
            // nếu là Dispose thì ghi checkpoint .meta để mở lại app vẫn Resume được (Pause/Stop sẽ xử lý chi tiết trong hook tương ứng)
            await ReleaseActivePartStreamAsync().ConfigureAwait(false);
            if (PendingControlAction == TransferControlAction.Dispose)
            {
                await SaveActiveProgressCheckpointSilentlyAsync(DownloadState.Paused).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
            // Hủy bằng CancellationToken bên ngoài
            bool hasTempData = ActiveMetadata is not null && File.Exists(ActiveMetadata.TempPartPath);
            if (hasTempData)
            {
                await SaveActiveProgressCheckpointSilentlyAsync(DownloadState.Failed).ConfigureAwait(false);
            }

            await ReleaseActivePartStreamAsync().ConfigureAwait(false);
            await DisconnectSilentlyAsync().ConfigureAwait(false);
            TryTransitionStateAndNotify(DownloadState.Idle, "Phiên tải đã bị hủy.");
        }
        catch (TimeoutException ex)
        {
            string code = StateMachine.CurrentState == DownloadState.Connecting ? "CONNECT_OR_RECV_TIMEOUT" : "RECV_TIMEOUT";
            await HandleConnectionInterruptionAsync(code, ex.Message, ct).ConfigureAwait(false);
        }
        catch (ArgumentException ex)
        {
            await FailTransferAsync("INVALID_REQUEST", ex.Message, preserveTempFiles: false).ConfigureAwait(false);
        }
        catch (IOException ex)
        {
            await HandleConnectionInterruptionAsync("IO_OR_NETWORK_ERROR", ex.Message, ct).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            bool preserveTemp = ActiveMetadata is not null && File.Exists(ActiveMetadata.TempPartPath);
            if (preserveTemp)
            {
                await SaveActiveProgressCheckpointSilentlyAsync(DownloadState.Failed).ConfigureAwait(false);
            }

            await FailTransferAsync("DOWNLOAD_ERROR", $"Lỗi khi tải file: {ex.Message}", preserveTemp).ConfigureAwait(false);
        }
        finally
        {
            await ReleaseActivePartStreamAsync().ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Vòng nhận tuần tự các gói DATA với recv timeout từ config, ghi vào .part, lưu .meta định kỳ
    /// và tự động phục hồi sau mất kết nối tạm thời (T3.7) mà không đệ quy sâu.
    /// Dùng chung cho cả Start (T3.2) và Resume (T3.4).
    /// </summary>
    protected async Task RunReceiveDataLoopAsync(
        DownloadMetadata metadata,
        string metaFilePath,
        CancellationToken ct,
        EngineProtocolMessage? firstIncomingMessage = null)
    {
        long bytesSinceLastMetaFlush = 0;
        EngineProtocolMessage? pendingFirst = firstIncomingMessage;
        int consecutiveZeroProgressReconnects = 0;

        while (!ct.IsCancellationRequested)
        {
            EngineProtocolMessage? incoming;
            string? interruptionCode = null;
            string? interruptionMessage = null;

            if (pendingFirst is not null)
            {
                incoming = pendingFirst;
                pendingFirst = null;
            }
            else
            {
                try
                {
                    incoming = await ReceiveWithTimeoutAsync(ct).ConfigureAwait(false);
                    if (incoming is null)
                    {
                        interruptionCode = "CONNECTION_CLOSED";
                        interruptionMessage = "Server đã đóng kết nối đột ngột trước khi hoàn tất truyền file.";
                    }
                }
                catch (TimeoutException ex) when (!ct.IsCancellationRequested)
                {
                    incoming = null;
                    interruptionCode = "RECV_TIMEOUT";
                    interruptionMessage = ex.Message;
                }
                catch (Exception ex) when (IsRecoverableNetworkException(ex, ct))
                {
                    incoming = null;
                    interruptionCode = "IO_OR_NETWORK_ERROR";
                    interruptionMessage = ex.Message;
                }
            }

            if (interruptionCode is not null)
            {
                consecutiveZeroProgressReconnects++;
                if (consecutiveZeroProgressReconnects > MaxConsecutiveZeroProgressReconnects)
                {
                    await SaveActiveProgressCheckpointSilentlyAsync(DownloadState.Failed).ConfigureAwait(false);
                    await FailTransferAsync(
                        interruptionCode,
                        $"{interruptionMessage} Kết nối bị ngắt liên tiếp {MaxConsecutiveZeroProgressReconnects} lần không nhận thêm được dữ liệu (giữ nguyên .part và .meta).",
                        preserveTempFiles: true).ConfigureAwait(false);
                    return;
                }

                ReconnectRecoveryResult recovery = await TryRecoverAndResumeInPlaceAsync(
                    metadata,
                    metaFilePath,
                    interruptionCode,
                    interruptionMessage!,
                    ct).ConfigureAwait(false);

                if (!recovery.IsRecovered)
                {
                    return;
                }

                pendingFirst = recovery.FirstIncomingMessage;
                bytesSinceLastMetaFlush = 0;
                continue;
            }

            switch (incoming!.Type)
            {
                case EngineMessageType.Data:
                {
                    if (incoming.Offset < 0 || incoming.Offset != metadata.DownloadedOffset)
                    {
                        await SaveActiveProgressCheckpointSilentlyAsync(DownloadState.Failed).ConfigureAwait(false);
                        await FailTransferAsync(
                            "OFFSET_MISMATCH",
                            $"Offset gói DATA không khớp (nhận: {incoming.Offset}, kỳ vọng: {metadata.DownloadedOffset}).",
                            preserveTempFiles: true).ConfigureAwait(false);
                        return;
                    }

                    int chunkLength = incoming.Payload.Length;
                    if (metadata.TotalBytes > 0 && metadata.DownloadedOffset + chunkLength > metadata.TotalBytes)
                    {
                        await SaveActiveProgressCheckpointSilentlyAsync(DownloadState.Failed).ConfigureAwait(false);
                        await FailTransferAsync(
                            "DATA_OVERFLOW",
                            $"Dữ liệu nhận vượt quá kích thước khai báo ({metadata.DownloadedOffset + chunkLength} > {metadata.TotalBytes} bytes).",
                            preserveTempFiles: true).ConfigureAwait(false);
                        return;
                    }

                    FileStream partStream = ActivePartStream
                        ?? throw new InvalidOperationException("Luồng ghi file tạm .part không ở trạng thái mở.");

                    if (chunkLength > 0)
                    {
                        await partStream.WriteAsync(incoming.Payload, ct).ConfigureAwait(false);
                        metadata.DownloadedOffset += chunkLength;
                        bytesSinceLastMetaFlush += chunkLength;
                        consecutiveZeroProgressReconnects = 0;
                        ReportProgressBytes(chunkLength);

                        if (bytesSinceLastMetaFlush >= Config.MetadataFlushIntervalBytes)
                        {
                            await partStream.FlushAsync(ct).ConfigureAwait(false);
                            await PersistMetadataAsync(metadata, metaFilePath, DownloadState.Downloading, ct)
                                .ConfigureAwait(false);
                            bytesSinceLastMetaFlush = 0;
                        }
                    }

                    break;
                }

                case EngineMessageType.Done:
                {
                    if (!string.IsNullOrWhiteSpace(incoming.Sha256))
                    {
                        metadata.ExpectedSha256 = incoming.Sha256;
                    }

                    if (incoming.FileSize > 0 && metadata.TotalBytes == 0)
                    {
                        metadata.TotalBytes = incoming.FileSize;
                        SpeedTracker.UpdateTotalBytes(incoming.FileSize);
                    }

                    await ReleaseActivePartStreamAsync().ConfigureAwait(false);
                    await PersistMetadataAsync(metadata, metaFilePath, DownloadState.Verifying, ct)
                        .ConfigureAwait(false);
                    ReportProgressBytes(0, forceEmit: true);

                    await OnTransferDataCompletedAsync(metadata, metaFilePath, incoming, ct)
                        .ConfigureAwait(false);
                    return;
                }

                case EngineMessageType.Error:
                {
                    bool preserveTemp = metadata.DownloadedOffset > 0 && File.Exists(metadata.TempPartPath);
                    if (preserveTemp)
                    {
                        await SaveActiveProgressCheckpointSilentlyAsync(DownloadState.Failed).ConfigureAwait(false);
                    }

                    string errorCode = string.IsNullOrWhiteSpace(incoming.ErrorCode) ? "SERVER_ERROR" : incoming.ErrorCode;
                    string errorMessage = string.IsNullOrWhiteSpace(incoming.Message)
                        ? "Server trả về lỗi trong quá trình tải file."
                        : incoming.Message;

                    await FailTransferAsync(errorCode, errorMessage, preserveTemp).ConfigureAwait(false);
                    return;
                }

                default:
                {
                    bool preserveTemp = metadata.DownloadedOffset > 0 && File.Exists(metadata.TempPartPath);
                    if (preserveTemp)
                    {
                        await SaveActiveProgressCheckpointSilentlyAsync(DownloadState.Failed).ConfigureAwait(false);
                    }

                    await FailTransferAsync(
                        "PROTOCOL_ERROR",
                        $"Nhận được gói tin không mong đợi '{incoming.Type}' trong quá trình nhận DATA.",
                        preserveTemp).ConfigureAwait(false);
                    return;
                }
            }
        }
    }

    /// <summary>
    /// Luồng hoàn tất & kiểm tra toàn vẹn SHA-256 hai phía (T3.6):
    /// 1. Đảm bảo đã đóng FileStream .part và chuyển trạng thái Verifying.
    /// 2. Tính SHA-256 dạng streaming của .part bằng IntegrityChecker (tối ưu RAM cho file lớn).
    /// 3. Gửi VERIFY(sessionId, fileName, clientSize, clientSha256) để Server đối chiếu & ghi log kết quả.
    /// 4. Xác thực khớp cả size & SHA-256 ở hai phía:
    ///    - Khớp hoàn toàn: chốt file (kiểm tra chống ghi đè, đổi .part -> file đích, xóa .meta), chuyển Done.
    ///    - Sai size/SHA-256 hoặc Server từ chối: không công nhận hoàn tất (không đổi tên), chuyển Failed.
    /// </summary>
    protected virtual async Task OnTransferDataCompletedAsync(
        DownloadMetadata metadata,
        string metaFilePath,
        EngineProtocolMessage doneMessage,
        CancellationToken ct)
    {
        await ReleaseActivePartStreamAsync().ConfigureAwait(false);

        TransitionStateAndNotify(
            DownloadState.Verifying,
            $"Đã nhận xong dữ liệu, đang tính SHA-256 và xác thực toàn vẹn với Server cho '{metadata.RemoteFileName}'...");
        EmitCurrentProgressSnapshot();

        if (!File.Exists(metadata.TempPartPath))
        {
            await PersistMetadataAsync(metadata, metaFilePath, DownloadState.Failed, ct).ConfigureAwait(false);
            await FailTransferAsync(
                "TEMP_PART_MISSING",
                $"Không tìm thấy file tạm '{metadata.TempPartPath}' để kiểm tra toàn vẹn.",
                preserveTempFiles: false).ConfigureAwait(false);
            return;
        }

        // Tính kích thước và mã băm SHA-256 dạng streaming (an toàn cho file lớn, có hỗ trợ hủy)
        FileHashInfo localHash = await IntegrityChecker.ComputeSha256Async(
            metadata.TempPartPath,
            bufferSize: Config.FileBufferSizeBytes,
            ct: ct).ConfigureAwait(false);

        // Luôn gửi VERIFY lên Server để phía Server (STT 2) xác nhận và ghi log kết quả (thành công/thất bại)
        await Connection.SendAsync(
            EngineProtocolMessage.CreateVerify(
                metadata.SessionId,
                metadata.RemoteFileName,
                localHash.FileSizeBytes,
                localHash.Sha256Hex),
            ct).ConfigureAwait(false);

        EngineProtocolMessage? verifyResp = await ReceiveWithTimeoutAsync(ct).ConfigureAwait(false);
        if (verifyResp is null)
        {
            await PersistMetadataAsync(metadata, metaFilePath, DownloadState.Failed, ct).ConfigureAwait(false);
            await FailTransferAsync(
                "VERIFY_CONNECTION_CLOSED",
                "Server đã đóng kết nối trước khi gửi kết quả xác thực VERIFY.",
                preserveTempFiles: true).ConfigureAwait(false);
            return;
        }

        if (verifyResp.Type == EngineMessageType.Error)
        {
            string errCode = string.IsNullOrWhiteSpace(verifyResp.ErrorCode) ? "CHECKSUM_MISMATCH" : verifyResp.ErrorCode;
            string errMsg = string.IsNullOrWhiteSpace(verifyResp.Message)
                ? "Server từ chối xác nhận toàn vẹn dữ liệu."
                : verifyResp.Message;

            LastVerificationResult = new IntegrityVerificationResult(
                IsValid: false,
                SizeMatches: false,
                ChecksumMatches: false,
                ActualSizeBytes: localHash.FileSizeBytes,
                ExpectedSizeBytes: doneMessage.FileSize > 0 ? doneMessage.FileSize : metadata.TotalBytes,
                ActualSha256: localHash.Sha256Hex,
                ExpectedSha256: metadata.ExpectedSha256 ?? string.Empty,
                Message: errMsg);

            await PersistMetadataAsync(metadata, metaFilePath, DownloadState.Failed, ct).ConfigureAwait(false);
            await FailTransferAsync(errCode, errMsg, preserveTempFiles: true).ConfigureAwait(false);
            return;
        }

        if (verifyResp.Type != EngineMessageType.Verify)
        {
            await PersistMetadataAsync(metadata, metaFilePath, DownloadState.Failed, ct).ConfigureAwait(false);
            await FailTransferAsync(
                "PROTOCOL_ERROR",
                $"Nhận được gói tin không mong đợi '{verifyResp.Type}' khi đang chờ phản hồi VERIFY.",
                preserveTempFiles: true).ConfigureAwait(false);
            return;
        }

        long expectedSize = verifyResp.FileSize > 0
            ? verifyResp.FileSize
            : (doneMessage.FileSize > 0 ? doneMessage.FileSize : metadata.TotalBytes);

        string expectedSha256 = !string.IsNullOrWhiteSpace(verifyResp.Sha256)
            ? verifyResp.Sha256
            : (metadata.ExpectedSha256 ?? string.Empty);

        IntegrityVerificationResult verificationResult;
        if (!string.IsNullOrWhiteSpace(expectedSha256))
        {
            IntegrityVerificationResult clientCheck = IntegrityChecker.CompareIntegrity(
                localHash.FileSizeBytes,
                expectedSize,
                localHash.Sha256Hex,
                expectedSha256);

            bool overallValid = verifyResp.IsValid && clientCheck.IsValid;
            string combinedMessage = overallValid
                ? clientCheck.Message
                : (!string.IsNullOrWhiteSpace(verifyResp.Message) && !verifyResp.IsValid
                    ? $"{verifyResp.Message} ({clientCheck.Message})"
                    : clientCheck.Message);

            verificationResult = new IntegrityVerificationResult(
                IsValid: overallValid,
                SizeMatches: clientCheck.SizeMatches,
                ChecksumMatches: verifyResp.IsValid && clientCheck.ChecksumMatches,
                ActualSizeBytes: localHash.FileSizeBytes,
                ExpectedSizeBytes: expectedSize,
                ActualSha256: localHash.Sha256Hex,
                ExpectedSha256: clientCheck.ExpectedSha256,
                Message: combinedMessage);
        }
        else
        {
            bool sizeMatches = localHash.FileSizeBytes == expectedSize;
            bool overallValid = verifyResp.IsValid && sizeMatches;
            string message = overallValid
                ? "Xác thực toàn vẹn hai phía thành công."
                : (!sizeMatches
                    ? $"Sai kích thước file (thực tế: {localHash.FileSizeBytes} bytes, kỳ vọng: {expectedSize} bytes)."
                    : (string.IsNullOrWhiteSpace(verifyResp.Message)
                        ? "Server xác nhận mã kiểm tra SHA-256 không khớp."
                        : verifyResp.Message));

            verificationResult = new IntegrityVerificationResult(
                IsValid: overallValid,
                SizeMatches: sizeMatches,
                ChecksumMatches: verifyResp.IsValid,
                ActualSizeBytes: localHash.FileSizeBytes,
                ExpectedSizeBytes: expectedSize,
                ActualSha256: localHash.Sha256Hex,
                ExpectedSha256: string.Empty,
                Message: message);
        }

        LastVerificationResult = verificationResult;

        if (!verificationResult.IsValid)
        {
            string errorCode = !verificationResult.SizeMatches ? "SIZE_MISMATCH" : "CHECKSUM_MISMATCH";
            await PersistMetadataAsync(metadata, metaFilePath, DownloadState.Failed, ct).ConfigureAwait(false);
            await FailTransferAsync(errorCode, verificationResult.Message, preserveTempFiles: true).ConfigureAwait(false);
            return;
        }

        // Chỉ đổi tên .part -> file đích và xóa .meta sau khi xác thực size & SHA-256 thành công ở cả 2 phía
        DestinationResolutionResult finalizeResult;
        try
        {
            finalizeResult = await FileHandler.FinalizePartFileAsync(
                metadata.TempPartPath,
                metadata.DestinationPath,
                metadata.OverwriteConfirmed,
                ActiveOverwriteResolver,
                ct).ConfigureAwait(false);
        }
        catch (InvalidOperationException ex)
        {
            await PersistMetadataAsync(metadata, metaFilePath, DownloadState.Failed, ct).ConfigureAwait(false);
            await FailTransferAsync("OVERWRITE_NOT_CONFIRMED", ex.Message, preserveTempFiles: true).ConfigureAwait(false);
            return;
        }

        if (!finalizeResult.IsApproved)
        {
            await PersistMetadataAsync(metadata, metaFilePath, DownloadState.Idle, ct).ConfigureAwait(false);
            await DisconnectSilentlyAsync().ConfigureAwait(false);
            ActiveSessionId = null;

            TryTransitionStateAndNotify(
                DownloadState.Idle,
                "Đã xác thực SHA-256 thành công nhưng người dùng hủy ghi đè file đích (giữ nguyên file tạm).");
            EmitCurrentProgressSnapshot();
            return;
        }

        MetadataStore.DeleteMeta(metaFilePath);
        await DisconnectSilentlyAsync().ConfigureAwait(false);

        LastCompletedFilePath = finalizeResult.FinalDestinationPath;
        ActiveSessionId = null;
        ActiveMetadata = null;
        ActiveMetaFilePath = null;
        ActiveOverwriteResolver = null;

        TransitionStateAndNotify(
            DownloadState.Done,
            $"Hoàn tất tải '{Path.GetFileName(finalizeResult.FinalDestinationPath)}' ({localHash.FileSizeBytes:N0} bytes, SHA-256: {localHash.Sha256Hex}).");
        EmitCurrentProgressSnapshot();
    }

    protected sealed record ReconnectRecoveryResult(
        bool IsRecovered,
        EngineProtocolMessage? FirstIncomingMessage = null);

    /// <summary>
    /// Phục hồi sau mất kết nối / recv timeout trong khi đang Downloading (T3.7):
    /// 1. Flush & đóng .part, đối chiếu offset và lưu .meta ngay lập tức để không mất byte nào.
    /// 2. Chuyển trạng thái Reconnecting và phối hợp Connection.TryReconnectAsync trong thời hạn cấu hình.
    /// 3. Nếu nối lại thành công -> tự gửi RESUME (hoặc fallback START từ safeOffset), mở lại .part tại Seek(safeOffset) và chuyển Downloading.
    /// 4. Nếu quá hạn nối lại -> giữ nguyên .part và .meta, chuyển Failed và báo lỗi rõ ràng.
    /// </summary>
    protected virtual async Task<ReconnectRecoveryResult> TryRecoverAndResumeInPlaceAsync(
        DownloadMetadata metadata,
        string metaFilePath,
        string errorCode,
        string errorMessage,
        CancellationToken ct)
    {
        // Bước 1: Giải phóng luồng ghi .part, chuẩn hóa offset và lưu .meta ngay
        await ReleaseActivePartStreamAsync().ConfigureAwait(false);

        long safeOffset = MetadataStore.ReconcileSafeOffset(metadata);
        metadata.DownloadedOffset = safeOffset;
        await PersistMetadataAsync(metadata, metaFilePath, DownloadState.Reconnecting, ct).ConfigureAwait(false);
        await DisconnectSilentlyAsync().ConfigureAwait(false);

        // Bước 2: Chuyển sang Reconnecting và gọi Connection.TryReconnectAsync trong thời hạn cấu hình
        TryTransitionStateAndNotify(
            DownloadState.Reconnecting,
            $"Mất kết nối ({errorMessage}). Đang tự nối lại tối đa {Config.ReconnectMaxDurationSeconds}s (mỗi {Config.ReconnectIntervalSeconds}s)...");
        SpeedTracker.Reset(metadata.RemoteFileName, safeOffset, metadata.TotalBytes);
        EmitCurrentProgressSnapshot();

        bool reconnected;
        try
        {
            reconnected = await Connection.TryReconnectAsync(
                metadata.ServerHost,
                metadata.ServerPort,
                Config.ReconnectMaxDurationSeconds,
                Config.ReconnectIntervalSeconds,
                onRetryAttempt: null,
                ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // Người dùng bấm Pause / Stop / Dispose trong lúc đang Reconnecting -> để luồng hủy xử lý
            throw;
        }
        catch
        {
            reconnected = false;
        }

        if (!reconnected)
        {
            await PersistMetadataAsync(metadata, metaFilePath, DownloadState.Failed, ct).ConfigureAwait(false);
            await FailTransferAsync(
                errorCode,
                $"{errorMessage} Không thể kết nối lại sau thời gian quy định ({Config.ReconnectMaxDurationSeconds} giây). Đã giữ lại .part và .meta tại offset {safeOffset:N0} bytes.",
                preserveTempFiles: true).ConfigureAwait(false);
            return new ReconnectRecoveryResult(false);
        }

        // Bước 3: Nối lại thành công -> gửi RESUME từ đúng safeOffset (tự fallback START(safeOffset) nếu session hết TTL)
        try
        {
            await Connection.SendAsync(
                EngineProtocolMessage.CreateResume(metadata.SessionId, metadata.RemoteFileName, safeOffset),
                ct).ConfigureAwait(false);

            ResumeHandshakeResult handshake = await ReceiveResumeHandshakeAsync(metadata.SessionId, ct)
                .ConfigureAwait(false);

            if (!handshake.IsSuccess && IsSessionExpiredError(handshake.ErrorCode))
            {
                if (!Connection.IsConnected)
                {
                    await ConnectWithTimeoutAsync(metadata.ServerHost, metadata.ServerPort, ct).ConfigureAwait(false);
                }

                await Connection.SendAsync(
                    EngineProtocolMessage.CreateStart(metadata.RemoteFileName, safeOffset),
                    ct).ConfigureAwait(false);

                HandshakeResult fallback = await ReceiveStartHandshakeAsync(ct).ConfigureAwait(false);
                handshake = new ResumeHandshakeResult(
                    fallback.IsSuccess,
                    fallback.SessionId,
                    fallback.FileInfo,
                    FirstDataOrDoneMessage: null,
                    fallback.ErrorCode,
                    fallback.ErrorMessage);
            }

            if (!handshake.IsSuccess)
            {
                await PersistMetadataAsync(metadata, metaFilePath, DownloadState.Failed, ct).ConfigureAwait(false);
                await FailTransferAsync(
                    handshake.ErrorCode,
                    $"Đã nối lại kết nối nhưng Server từ chối tiếp tục phiên: {handshake.ErrorMessage}",
                    preserveTempFiles: true).ConfigureAwait(false);
                return new ReconnectRecoveryResult(false);
            }

            if (!string.IsNullOrWhiteSpace(handshake.SessionId))
            {
                metadata.SessionId = handshake.SessionId;
                ActiveSessionId = handshake.SessionId;
            }

            if (handshake.FileInfo is not null)
            {
                if (metadata.TotalBytes > 0
                    && handshake.FileInfo.FileSize > 0
                    && handshake.FileInfo.FileSize != metadata.TotalBytes)
                {
                    await PersistMetadataAsync(metadata, metaFilePath, DownloadState.Failed, ct).ConfigureAwait(false);
                    await FailTransferAsync(
                        "FILE_CHANGED_ON_SERVER",
                        $"File trên Server đã thay đổi kích thước sau khi nối lại (cũ: {metadata.TotalBytes:N0}, mới: {handshake.FileInfo.FileSize:N0}).",
                        preserveTempFiles: true).ConfigureAwait(false);
                    return new ReconnectRecoveryResult(false);
                }

                if (!string.IsNullOrWhiteSpace(handshake.FileInfo.Sha256))
                {
                    metadata.ExpectedSha256 = handshake.FileInfo.Sha256;
                }
            }

            FileStream reopenedStream = FileHandler.OpenPartStreamForWrite(
                metadata.TempPartPath,
                offset: safeOffset,
                bufferSize: Config.FileBufferSizeBytes);
            SetActivePartStream(reopenedStream);

            await PersistMetadataAsync(metadata, metaFilePath, DownloadState.Downloading, ct).ConfigureAwait(false);

            SpeedTracker.Reset(metadata.RemoteFileName, safeOffset, metadata.TotalBytes);
            TransitionStateAndNotify(
                DownloadState.Downloading,
                $"Đã nối lại thành công, tiếp tục tải '{metadata.RemoteFileName}' từ offset {safeOffset:N0} bytes...");
            ReportProgressBytes(0, forceEmit: true);

            return new ReconnectRecoveryResult(true, handshake.FirstDataOrDoneMessage);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            await ReleaseActivePartStreamAsync().ConfigureAwait(false);
            await PersistMetadataAsync(metadata, metaFilePath, DownloadState.Failed, ct).ConfigureAwait(false);
            await FailTransferAsync(
                ex is TimeoutException ? "RECV_TIMEOUT" : "RECONNECT_RESUME_ERROR",
                $"Đã nối lại socket nhưng không thể tiếp tục phiên tải: {ex.Message}",
                preserveTempFiles: true).ConfigureAwait(false);
            return new ReconnectRecoveryResult(false);
        }
    }

    private static bool IsRecoverableNetworkException(Exception ex, CancellationToken ct) =>
        !ct.IsCancellationRequested && ex is IOException or SocketException;

    /// <summary>
    /// Hook xử lý lỗi kết nối xảy ra ngoài vòng DATA (ví dụ lúc Connecting hoặc Verifying).
    /// </summary>
    protected virtual async Task HandleConnectionInterruptionAsync(
        string errorCode,
        string errorMessage,
        CancellationToken ct)
    {
        bool preserveTemp = ActiveMetadata is not null && File.Exists(ActiveMetadata.TempPartPath);
        if (preserveTemp)
        {
            await SaveActiveProgressCheckpointSilentlyAsync(DownloadState.Failed).ConfigureAwait(false);
        }

        await FailTransferAsync(errorCode, errorMessage, preserveTemp).ConfigureAwait(false);
    }

    protected async Task ConnectWithTimeoutAsync(string host, int port, CancellationToken ct)
    {
        using CancellationTokenSource timeoutCts = new(TimeSpan.FromMilliseconds(Config.ConnectTimeoutMs), _timeProvider);
        using CancellationTokenSource linkedCts = CancellationTokenSource.CreateLinkedTokenSource(ct, timeoutCts.Token);

        try
        {
            await Connection.ConnectAsync(host, port, Config.ConnectTimeoutMs, linkedCts.Token)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (timeoutCts.IsCancellationRequested && !ct.IsCancellationRequested)
        {
            throw new TimeoutException($"Hết thời gian kết nối tới Server {host}:{port} ({Config.ConnectTimeoutMs} ms).");
        }
    }

    protected async Task<EngineProtocolMessage?> ReceiveWithTimeoutAsync(CancellationToken ct)
    {
        using CancellationTokenSource timeoutCts = new(TimeSpan.FromMilliseconds(Config.RecvTimeoutMs), _timeProvider);
        using CancellationTokenSource linkedCts = CancellationTokenSource.CreateLinkedTokenSource(ct, timeoutCts.Token);

        try
        {
            return await Connection.ReceiveAsync(Config.RecvTimeoutMs, linkedCts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (timeoutCts.IsCancellationRequested && !ct.IsCancellationRequested)
        {
            throw new TimeoutException($"Quá thời gian chờ nhận dữ liệu từ Server ({Config.RecvTimeoutMs} ms).");
        }
    }

    protected async Task PersistMetadataAsync(
        DownloadMetadata metadata,
        string metaFilePath,
        DownloadState state,
        CancellationToken ct = default)
    {
        metadata.LastState = state;
        metadata.UpdatedAtUtc = DateTime.UtcNow;
        await MetadataStore.SaveAsync(metaFilePath, metadata, ct).ConfigureAwait(false);
    }

    protected async Task SaveActiveProgressCheckpointSilentlyAsync(DownloadState state)
    {
        DownloadMetadata? metadata = ActiveMetadata;
        string? metaPath = ActiveMetaFilePath;
        if (metadata is null || string.IsNullOrWhiteSpace(metaPath))
        {
            return;
        }

        try
        {
            FileStream? stream = ActivePartStream;
            if (stream is not null)
            {
                await stream.FlushAsync().ConfigureAwait(false);
            }

            await PersistMetadataAsync(metadata, metaPath, state).ConfigureAwait(false);
        }
        catch
        {
            // Bỏ qua lỗi phụ khi đang ghi checkpoint trong luồng xử lý lỗi/hủy
        }
    }

    protected async Task FailTransferAsync(string errorCode, string message, bool preserveTempFiles)
    {
        await ReleaseActivePartStreamAsync().ConfigureAwait(false);
        await DisconnectSilentlyAsync().ConfigureAwait(false);

        TryTransitionStateAndNotify(DownloadState.Failed, message);
        EmitCurrentProgressSnapshot();
        RaiseErrorOccurred(errorCode, message, preserveTempFiles);
    }

    protected async Task<bool> SendControlMessageBestEffortAsync(
        EngineProtocolMessage message,
        CancellationToken ct = default)
    {
        if (!Connection.IsConnected)
        {
            return false;
        }

        int controlTimeoutMs = Math.Min(Config.ConnectTimeoutMs, 3000);
        using CancellationTokenSource timeoutCts = new(TimeSpan.FromMilliseconds(controlTimeoutMs), _timeProvider);
        using CancellationTokenSource linkedCts = CancellationTokenSource.CreateLinkedTokenSource(ct, timeoutCts.Token);

        try
        {
            await Connection.SendAsync(message, linkedCts.Token).ConfigureAwait(false);
            return true;
        }
        catch
        {
            // Best-effort: không để lỗi mạng làm treo hoặc lỗi thao tác Pause/Stop
            return false;
        }
    }

    protected async Task DisconnectSilentlyAsync()
    {
        try
        {
            if (Connection.IsConnected)
            {
                await Connection.DisconnectAsync().ConfigureAwait(false);
            }
        }
        catch
        {
            // Bỏ qua lỗi khi đóng kết nối đã ngắt
        }
    }

    protected bool IsUserControlCancellation() =>
        PendingControlAction is TransferControlAction.Pause or TransferControlAction.Stop or TransferControlAction.Dispose;

    private sealed record HandshakeResult(
        bool IsSuccess,
        string SessionId,
        EngineProtocolMessage? FileInfo,
        string ErrorCode,
        string ErrorMessage);

    private async Task<HandshakeResult> ReceiveStartHandshakeAsync(CancellationToken ct)
    {
        string sessionId = string.Empty;

        // Cho phép nhận tối đa 1 gói SESSION trước FILE_INFO, hoặc nhận thẳng FILE_INFO
        for (int attempt = 0; attempt < 2; attempt++)
        {
            EngineProtocolMessage? response = await ReceiveWithTimeoutAsync(ct).ConfigureAwait(false);
            if (response is null)
            {
                return new HandshakeResult(
                    false,
                    sessionId,
                    null,
                    "CONNECTION_CLOSED",
                    "Server đã đóng kết nối trước khi gửi thông tin file.");
            }

            switch (response.Type)
            {
                case EngineMessageType.Session:
                    if (!string.IsNullOrWhiteSpace(response.SessionId))
                    {
                        sessionId = response.SessionId;
                    }
                    break;

                case EngineMessageType.FileInfo:
                    if (!string.IsNullOrWhiteSpace(response.SessionId))
                    {
                        sessionId = response.SessionId;
                    }
                    return new HandshakeResult(true, sessionId, response, string.Empty, string.Empty);

                case EngineMessageType.Error:
                    return new HandshakeResult(
                        false,
                        sessionId,
                        null,
                        string.IsNullOrWhiteSpace(response.ErrorCode) ? "SERVER_ERROR" : response.ErrorCode,
                        string.IsNullOrWhiteSpace(response.Message) ? "Server từ chối yêu cầu tải file." : response.Message);

                default:
                    return new HandshakeResult(
                        false,
                        sessionId,
                        null,
                        "PROTOCOL_ERROR",
                        $"Nhận được gói tin không mong đợi '{response.Type}' khi đang chờ FILE_INFO/SESSION.");
            }
        }

        return new HandshakeResult(
            false,
            sessionId,
            null,
            "PROTOCOL_ERROR",
            "Không nhận được gói FILE_INFO từ Server sau khi nhận SESSION.");
    }

    /// <summary>
    /// Luồng Pause (T3.3):
    /// 1. Flush và đóng FileStream của file tạm .part để giải phóng handle.
    /// 2. Đối chiếu chính xác offset thực tế của .part trên đĩa và lưu atomic vào .meta (trạng thái Paused).
    /// 3. Gửi lệnh PAUSE (sessionId, offset) lên Server theo cơ chế best-effort có timeout ngắn.
    /// 4. Đóng kết nối socket phiên tải hiện tại để giải phóng tài nguyên (giữ nguyên .part và .meta).
    /// </summary>
    protected virtual async Task OnPauseCoreAsync(CancellationToken ct)
    {
        await ReleaseActivePartStreamAsync().ConfigureAwait(false);

        DownloadMetadata? metadata = ActiveMetadata;
        string? metaPath = ActiveMetaFilePath;

        long exactOffset;
        string sessionId;

        if (metadata is not null && !string.IsNullOrWhiteSpace(metaPath))
        {
            exactOffset = MetadataStore.ReconcileSafeOffset(metadata);
            metadata.DownloadedOffset = exactOffset;
            sessionId = metadata.SessionId;

            // Lưu .meta trước khi gửi lệnh mạng để đảm bảo không bao giờ mất offset nếu mạng gặp sự cố
            await PersistMetadataAsync(metadata, metaPath, DownloadState.Paused, ct).ConfigureAwait(false);
            SpeedTracker.Reset(metadata.RemoteFileName, exactOffset, metadata.TotalBytes);
        }
        else
        {
            exactOffset = SpeedTracker.BytesDownloaded;
            sessionId = ActiveSessionId ?? string.Empty;
        }

        if (Connection.IsConnected && !string.IsNullOrWhiteSpace(sessionId))
        {
            await SendControlMessageBestEffortAsync(
                EngineProtocolMessage.CreatePause(sessionId, exactOffset),
                ct).ConfigureAwait(false);
        }

        await DisconnectSilentlyAsync().ConfigureAwait(false);
    }

    /// <summary>
    /// Luồng Resume từ đúng offset (T3.4) — hỗ trợ cả Resume trong phiên Paused lẫn sau khi tắt mở lại app:
    /// 1. Đọc .meta và kiểm tra kích thước thực tế của .part, chuẩn hóa safeOffset = min(metaOffset, partLength).
    /// 2. Kết nối lại Server và gửi RESUME(sessionId, fileName, safeOffset); nếu session cũ đã hết hạn TTL thì tự động fallback GET/START từ safeOffset.
    /// 3. Mở .part tại Seek(safeOffset) (cắt bỏ phần dư chưa checkpoint nếu có) và ghi nối tiếp — không tải lại từ byte 0.
    /// </summary>
    protected virtual async Task OnResumeCoreAsync(
        ResumableDownloadInfo? resumable,
        CancellationToken ct)
    {
        LastVerificationResult = null;
        LastCompletedFilePath = null;

        try
        {
            (DownloadMetadata? metadata, string? metaFilePath, string? loadErrorCode, string? loadErrorMessage) =
                await ResolveResumeMetadataAsync(resumable, ct).ConfigureAwait(false);

            if (metadata is null || string.IsNullOrWhiteSpace(metaFilePath))
            {
                await FailTransferAsync(
                    loadErrorCode ?? "NO_RESUMABLE_SESSION",
                    loadErrorMessage ?? "Không tìm thấy thông tin phiên tải dang dở (.meta) để Resume.",
                    preserveTempFiles: false).ConfigureAwait(false);
                return;
            }

            string safeRemoteFileName = FileHandler.SanitizeFileName(metadata.RemoteFileName);
            metadata.RemoteFileName = safeRemoteFileName;

            if (string.IsNullOrWhiteSpace(metadata.ServerHost) || metadata.ServerPort is < 1 or > 65535)
            {
                await FailTransferAsync(
                    "INVALID_METADATA",
                    "Thông tin ServerHost/ServerPort trong file .meta không hợp lệ.",
                    preserveTempFiles: File.Exists(metadata.TempPartPath)).ConfigureAwait(false);
                return;
            }

            if (metadata.DownloadedOffset > 0 && !File.Exists(metadata.TempPartPath))
            {
                await FailTransferAsync(
                    "TEMP_PART_MISSING",
                    $"Không tìm thấy file tạm '{metadata.TempPartPath}' để tiếp tục tải từ offset {metadata.DownloadedOffset:N0}.",
                    preserveTempFiles: false).ConfigureAwait(false);
                return;
            }

            // Chuẩn hóa offset an toàn: min(metaOffset, actualPartLength)
            long safeOffset = MetadataStore.ReconcileSafeOffset(metadata);
            metadata.DownloadedOffset = safeOffset;

            ActiveMetadata = metadata;
            ActiveMetaFilePath = metaFilePath;
            ActiveSessionId = string.IsNullOrWhiteSpace(metadata.SessionId) ? null : metadata.SessionId;

            // Kết nối lại tới Server và gửi RESUME(sessionId, fileName, safeOffset)
            if (Connection.IsConnected)
            {
                await DisconnectSilentlyAsync().ConfigureAwait(false);
            }

            await ConnectWithTimeoutAsync(metadata.ServerHost, metadata.ServerPort, ct).ConfigureAwait(false);
            await Connection.SendAsync(
                EngineProtocolMessage.CreateResume(metadata.SessionId, safeRemoteFileName, safeOffset),
                ct).ConfigureAwait(false);

            ResumeHandshakeResult handshake = await ReceiveResumeHandshakeAsync(metadata.SessionId, ct)
                .ConfigureAwait(false);

            // Nếu tắt app lâu quá TTL phiên trên Server (SESSION_EXPIRED / SESSION_NOT_FOUND),
            // tự động fallback gửi START (GET) tại đúng safeOffset để tiếp tục không tải lại từ byte 0
            if (!handshake.IsSuccess && IsSessionExpiredError(handshake.ErrorCode))
            {
                if (!Connection.IsConnected)
                {
                    await ConnectWithTimeoutAsync(metadata.ServerHost, metadata.ServerPort, ct).ConfigureAwait(false);
                }

                await Connection.SendAsync(
                    EngineProtocolMessage.CreateStart(safeRemoteFileName, safeOffset),
                    ct).ConfigureAwait(false);

                HandshakeResult fallback = await ReceiveStartHandshakeAsync(ct).ConfigureAwait(false);
                handshake = new ResumeHandshakeResult(
                    fallback.IsSuccess,
                    fallback.SessionId,
                    fallback.FileInfo,
                    FirstDataOrDoneMessage: null,
                    fallback.ErrorCode,
                    fallback.ErrorMessage);
            }

            if (!handshake.IsSuccess)
            {
                await PersistMetadataAsync(metadata, metaFilePath, DownloadState.Failed, ct).ConfigureAwait(false);
                await FailTransferAsync(
                    handshake.ErrorCode,
                    handshake.ErrorMessage,
                    preserveTempFiles: File.Exists(metadata.TempPartPath)).ConfigureAwait(false);
                return;
            }

            if (!string.IsNullOrWhiteSpace(handshake.SessionId))
            {
                metadata.SessionId = handshake.SessionId;
                ActiveSessionId = handshake.SessionId;
            }

            if (handshake.FileInfo is not null)
            {
                if (handshake.FileInfo.FileSize < 0)
                {
                    await FailTransferAsync(
                        "INVALID_FILE_INFO",
                        $"Kích thước file từ Server không hợp lệ: {handshake.FileInfo.FileSize} bytes.",
                        preserveTempFiles: true).ConfigureAwait(false);
                    return;
                }

                if (metadata.TotalBytes > 0
                    && handshake.FileInfo.FileSize > 0
                    && handshake.FileInfo.FileSize != metadata.TotalBytes)
                {
                    await FailTransferAsync(
                        "FILE_CHANGED_ON_SERVER",
                        $"File trên Server đã thay đổi kích thước (cũ: {metadata.TotalBytes:N0} bytes, mới: {handshake.FileInfo.FileSize:N0} bytes). Không thể Resume an toàn.",
                        preserveTempFiles: true).ConfigureAwait(false);
                    return;
                }

                if (metadata.TotalBytes == 0 && handshake.FileInfo.FileSize > 0)
                {
                    metadata.TotalBytes = handshake.FileInfo.FileSize;
                }

                if (!string.IsNullOrWhiteSpace(handshake.FileInfo.Sha256))
                {
                    metadata.ExpectedSha256 = handshake.FileInfo.Sha256;
                }
            }

            // Mở .part tại đúng Seek(safeOffset) — giữ nguyên phần đã tải, chỉ ghi tiếp phần còn lại
            FileStream partStream = FileHandler.OpenPartStreamForWrite(
                metadata.TempPartPath,
                offset: safeOffset,
                bufferSize: Config.FileBufferSizeBytes);
            SetActivePartStream(partStream);

            await PersistMetadataAsync(metadata, metaFilePath, DownloadState.Downloading, ct).ConfigureAwait(false);

            SpeedTracker.Reset(metadata.RemoteFileName, initialBytesDownloaded: safeOffset, totalBytes: metadata.TotalBytes);
            TransitionStateAndNotify(
                DownloadState.Downloading,
                $"Đang tiếp tục tải '{metadata.RemoteFileName}' từ offset {safeOffset:N0} / {metadata.TotalBytes:N0} bytes...");
            ReportProgressBytes(0, forceEmit: true);

            await RunReceiveDataLoopAsync(
                metadata,
                metaFilePath,
                ct,
                firstIncomingMessage: handshake.FirstDataOrDoneMessage).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (IsUserControlCancellation())
        {
            await ReleaseActivePartStreamAsync().ConfigureAwait(false);
            if (PendingControlAction == TransferControlAction.Dispose)
            {
                await SaveActiveProgressCheckpointSilentlyAsync(DownloadState.Paused).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
            bool hasTempData = ActiveMetadata is not null && File.Exists(ActiveMetadata.TempPartPath);
            if (hasTempData)
            {
                await SaveActiveProgressCheckpointSilentlyAsync(DownloadState.Failed).ConfigureAwait(false);
            }

            await ReleaseActivePartStreamAsync().ConfigureAwait(false);
            await DisconnectSilentlyAsync().ConfigureAwait(false);
            TryTransitionStateAndNotify(DownloadState.Idle, "Phiên tải đã bị hủy.");
        }
        catch (TimeoutException ex)
        {
            string code = StateMachine.CurrentState == DownloadState.Connecting ? "CONNECT_OR_RECV_TIMEOUT" : "RECV_TIMEOUT";
            await HandleConnectionInterruptionAsync(code, ex.Message, ct).ConfigureAwait(false);
        }
        catch (ArgumentException ex)
        {
            bool preserveTemp = ActiveMetadata is not null && File.Exists(ActiveMetadata.TempPartPath);
            await FailTransferAsync("INVALID_RESUME_REQUEST", ex.Message, preserveTemp).ConfigureAwait(false);
        }
        catch (IOException ex)
        {
            await HandleConnectionInterruptionAsync("IO_OR_NETWORK_ERROR", ex.Message, ct).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            bool preserveTemp = ActiveMetadata is not null && File.Exists(ActiveMetadata.TempPartPath);
            if (preserveTemp)
            {
                await SaveActiveProgressCheckpointSilentlyAsync(DownloadState.Failed).ConfigureAwait(false);
            }

            await FailTransferAsync("RESUME_ERROR", $"Lỗi khi tiếp tục tải file: {ex.Message}", preserveTemp)
                .ConfigureAwait(false);
        }
        finally
        {
            await ReleaseActivePartStreamAsync().ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Luồng Stop (T3.5):
    /// 1. Đóng và giải phóng FileStream (.part) trước tiên để không bị khóa file.
    /// 2. Gửi lệnh STOP lên Server theo cơ chế best-effort có timeout ngắn rồi đóng socket.
    /// 3. Xử lý file tạm (.part và .meta) theo lựa chọn của người dùng (Xóa sạch hoặc Giữ lại tại offset cuối).
    /// </summary>
    protected virtual async Task OnStopCoreAsync(
        StopTempFileAction tempFileAction,
        CancellationToken ct)
    {
        // Bước 1: Đóng FileStream trước để giải phóng handle trên .part
        await ReleaseActivePartStreamAsync().ConfigureAwait(false);

        DownloadMetadata? metadata = ActiveMetadata;
        string? metaPath = ActiveMetaFilePath;
        string sessionId = metadata?.SessionId ?? ActiveSessionId ?? string.Empty;

        // Bước 2: Gửi STOP best-effort có timeout ngắn rồi ngắt kết nối socket
        if (Connection.IsConnected && !string.IsNullOrWhiteSpace(sessionId))
        {
            await SendControlMessageBestEffortAsync(
                EngineProtocolMessage.CreateStop(sessionId),
                ct).ConfigureAwait(false);
        }

        await DisconnectSilentlyAsync().ConfigureAwait(false);

        // Bước 3: Giữ hoặc xóa file tạm theo lựa chọn người dùng
        if (metadata is not null)
        {
            if (tempFileAction == StopTempFileAction.DeleteTempFiles)
            {
                FileHandler.DeleteTempFiles(metadata.TempPartPath, metaPath);
                SpeedTracker.Reset(metadata.RemoteFileName, initialBytesDownloaded: 0, totalBytes: 0);
            }
            else
            {
                long exactOffset = MetadataStore.ReconcileSafeOffset(metadata);
                metadata.DownloadedOffset = exactOffset;

                if (!string.IsNullOrWhiteSpace(metaPath) && File.Exists(metadata.TempPartPath))
                {
                    await PersistMetadataAsync(metadata, metaPath, DownloadState.Idle, ct).ConfigureAwait(false);
                }

                SpeedTracker.Reset(metadata.RemoteFileName, initialBytesDownloaded: exactOffset, totalBytes: metadata.TotalBytes);
            }
        }
        else if (tempFileAction == StopTempFileAction.DeleteTempFiles)
        {
            SpeedTracker.Reset(string.Empty, initialBytesDownloaded: 0, totalBytes: 0);
        }

        ActiveMetadata = null;
        ActiveMetaFilePath = null;
        ActiveOverwriteResolver = null;
    }

    private sealed record ResumeHandshakeResult(
        bool IsSuccess,
        string SessionId,
        EngineProtocolMessage? FileInfo,
        EngineProtocolMessage? FirstDataOrDoneMessage,
        string ErrorCode,
        string ErrorMessage);

    private async Task<(DownloadMetadata? Metadata, string? MetaPath, string? ErrorCode, string? ErrorMessage)>
        ResolveResumeMetadataAsync(ResumableDownloadInfo? resumable, CancellationToken ct)
    {
        if (resumable is not null)
        {
            string metaPath = !string.IsNullOrWhiteSpace(resumable.MetaFilePath)
                ? resumable.MetaFilePath
                : DownloadMetadataStore.GetMetaFilePath(resumable.DestinationPath);

            if (File.Exists(metaPath))
            {
                try
                {
                    DownloadMetadata loaded = await MetadataStore.LoadAsync(metaPath, ct).ConfigureAwait(false);
                    return (loaded, Path.GetFullPath(metaPath), null, null);
                }
                catch (Exception ex) when (ex is InvalidDataException or IOException)
                {
                    return (null, null, "META_INVALID", $"Không thể đọc file trạng thái .meta: {ex.Message}");
                }
            }

            // Nếu truyền ResumableDownloadInfo hợp lệ nhưng .meta chưa tồn tại thì dựng metadata từ DTO
            DownloadMetadata fromDto = new()
            {
                SessionId = resumable.SessionId,
                RemoteFileName = resumable.RemoteFileName,
                DestinationPath = resumable.DestinationPath,
                TempPartPath = resumable.TempPartPath,
                TotalBytes = resumable.TotalBytes,
                DownloadedOffset = resumable.DownloadedOffset,
                ServerHost = resumable.ServerHost,
                ServerPort = resumable.ServerPort,
                LastState = DownloadState.Paused,
                UpdatedAtUtc = resumable.UpdatedAtUtc
            };
            fromDto.Validate();
            return (fromDto, Path.GetFullPath(metaPath), null, null);
        }

        // Resume từ phiên đang Paused trong bộ nhớ
        if (ActiveMetadata is not null && !string.IsNullOrWhiteSpace(ActiveMetaFilePath))
        {
            if (File.Exists(ActiveMetaFilePath))
            {
                DownloadMetadata? reloaded = await MetadataStore.TryLoadAsync(ActiveMetaFilePath, ct)
                    .ConfigureAwait(false);
                if (reloaded is not null)
                {
                    return (reloaded, ActiveMetaFilePath, null, null);
                }
            }

            return (ActiveMetadata, ActiveMetaFilePath, null, null);
        }

        return (null, null, "NO_RESUMABLE_SESSION", "Không có phiên tải đang tạm dừng hoặc file .meta hợp lệ để Resume.");
    }

    private async Task<ResumeHandshakeResult> ReceiveResumeHandshakeAsync(string currentSessionId, CancellationToken ct)
    {
        string sessionId = currentSessionId;

        // Hỗ trợ các biến thể phản hồi RESUME:
        // (1) SESSION -> FILE_INFO, (2) FILE_INFO trực tiếp, hoặc (3) DATA/DONE trực tiếp
        for (int attempt = 0; attempt < 2; attempt++)
        {
            EngineProtocolMessage? response = await ReceiveWithTimeoutAsync(ct).ConfigureAwait(false);
            if (response is null)
            {
                return new ResumeHandshakeResult(
                    false,
                    sessionId,
                    null,
                    null,
                    "CONNECTION_CLOSED",
                    "Server đã đóng kết nối khi đang chờ phản hồi RESUME.");
            }

            switch (response.Type)
            {
                case EngineMessageType.Session:
                    if (!string.IsNullOrWhiteSpace(response.SessionId))
                    {
                        sessionId = response.SessionId;
                    }
                    break;

                case EngineMessageType.FileInfo:
                    if (!string.IsNullOrWhiteSpace(response.SessionId))
                    {
                        sessionId = response.SessionId;
                    }
                    return new ResumeHandshakeResult(true, sessionId, response, null, string.Empty, string.Empty);

                case EngineMessageType.Data:
                case EngineMessageType.Done:
                    if (!string.IsNullOrWhiteSpace(response.SessionId))
                    {
                        sessionId = response.SessionId;
                    }
                    return new ResumeHandshakeResult(true, sessionId, null, response, string.Empty, string.Empty);

                case EngineMessageType.Error:
                    return new ResumeHandshakeResult(
                        false,
                        sessionId,
                        null,
                        null,
                        string.IsNullOrWhiteSpace(response.ErrorCode) ? "SERVER_ERROR" : response.ErrorCode,
                        string.IsNullOrWhiteSpace(response.Message) ? "Server từ chối yêu cầu RESUME." : response.Message);

                default:
                    return new ResumeHandshakeResult(
                        false,
                        sessionId,
                        null,
                        null,
                        "PROTOCOL_ERROR",
                        $"Nhận được gói tin không mong đợi '{response.Type}' khi đang chờ phản hồi RESUME.");
            }
        }

        return new ResumeHandshakeResult(
            false,
            sessionId,
            null,
            null,
            "PROTOCOL_ERROR",
            "Không nhận được gói FILE_INFO hoặc DATA từ Server sau khi nhận SESSION.");
    }

    private static bool IsSessionExpiredError(string errorCode) =>
        string.Equals(errorCode, "SESSION_EXPIRED", StringComparison.OrdinalIgnoreCase)
        || string.Equals(errorCode, "SESSION_NOT_FOUND", StringComparison.OrdinalIgnoreCase);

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
            stream.Flush(flushToDisk: true);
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

    private void ReleaseActivePartStreamSync()
    {
        FileStream? stream = Interlocked.Exchange(ref _activePartStream, null);
        if (stream is null)
        {
            return;
        }

        try
        {
            stream.Flush(flushToDisk: true);
        }
        catch
        {
            // Bỏ qua lỗi flush khi đóng ứng dụng đột ngột
        }
        finally
        {
            stream.Dispose();
        }
    }

    private void SaveActiveProgressCheckpointSync(DownloadState state)
    {
        DownloadMetadata? metadata = ActiveMetadata;
        string? metaPath = ActiveMetaFilePath;
        if (metadata is null || string.IsNullOrWhiteSpace(metaPath) || !File.Exists(metadata.TempPartPath))
        {
            return;
        }

        try
        {
            metadata.DownloadedOffset = MetadataStore.ReconcileSafeOffset(metadata);
            PersistMetadataAsync(metadata, metaPath, state).GetAwaiter().GetResult();
        }
        catch
        {
            // Bỏ qua lỗi phụ khi đang giải phóng đồng bộ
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
