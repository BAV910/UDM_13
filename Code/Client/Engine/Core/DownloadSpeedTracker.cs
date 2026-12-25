using UDM13.Client.Engine.Contracts;

namespace UDM13.Client.Engine.Core;

/// <summary>
/// Tính toán tiến trình (%), tốc độ tải thời gian thực theo cửa sổ trượt (rolling window)
/// và giới hạn tần suất bắn sự kiện (throttle) để không làm nghẽn giao diện WinForms.
/// </summary>
public sealed class DownloadSpeedTracker
{
    private readonly Lock _sync = new();
    private readonly Queue<(long Timestamp, long Bytes)> _samples = new();
    private readonly TimeProvider _timeProvider;
    private readonly TimeSpan _reportInterval;
    private readonly TimeSpan _rollingWindow;

    private string _remoteFileName = string.Empty;
    private long _bytesDownloaded;
    private long _totalBytes;
    private long _windowBytes;
    private long _sessionStartTimestamp;
    private long _lastReportTimestamp;
    private bool _hasEmittedSinceReset;

    public DownloadSpeedTracker(
        int reportIntervalMs = 150,
        int rollingWindowMs = 2000,
        TimeProvider? timeProvider = null)
    {
        if (reportIntervalMs < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(reportIntervalMs), reportIntervalMs, "ReportIntervalMs phải lớn hơn 0.");
        }

        if (rollingWindowMs < 100)
        {
            throw new ArgumentOutOfRangeException(nameof(rollingWindowMs), rollingWindowMs, "RollingWindowMs tối thiểu 100 ms.");
        }

        _reportInterval = TimeSpan.FromMilliseconds(reportIntervalMs);
        _rollingWindow = TimeSpan.FromMilliseconds(rollingWindowMs);
        _timeProvider = timeProvider ?? TimeProvider.System;
        _sessionStartTimestamp = _timeProvider.GetTimestamp();
    }

    public long BytesDownloaded
    {
        get
        {
            lock (_sync)
            {
                return _bytesDownloaded;
            }
        }
    }

    public long TotalBytes
    {
        get
        {
            lock (_sync)
            {
                return _totalBytes;
            }
        }
    }

    /// <summary>
    /// Khởi tạo lại bộ đếm cho phiên Start hoặc Resume tại đúng initialBytesDownloaded
    /// (không tính offset cũ vào tốc độ phiên mới).
    /// </summary>
    public void Reset(string remoteFileName, long initialBytesDownloaded, long totalBytes)
    {
        if (initialBytesDownloaded < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(initialBytesDownloaded), initialBytesDownloaded, "Offset ban đầu không được âm.");
        }

        if (totalBytes < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(totalBytes), totalBytes, "Tổng kích thước không được âm.");
        }

        lock (_sync)
        {
            _remoteFileName = remoteFileName ?? string.Empty;
            _bytesDownloaded = initialBytesDownloaded;
            _totalBytes = totalBytes;
            _samples.Clear();
            _windowBytes = 0;
            _sessionStartTimestamp = _timeProvider.GetTimestamp();
            _lastReportTimestamp = 0;
            _hasEmittedSinceReset = false;
        }
    }

    public void UpdateTotalBytes(long totalBytes)
    {
        if (totalBytes < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(totalBytes), totalBytes, "Tổng kích thước không được âm.");
        }

        lock (_sync)
        {
            _totalBytes = totalBytes;
        }
    }

    /// <summary>
    /// Ghi nhận số byte vừa nhận được; trả về true và snapshot nếu đã qua chu kỳ throttle hoặc forceEmit = true.
    /// </summary>
    public bool RecordBytes(
        long chunkBytes,
        DownloadState currentState,
        out DownloadProgressInfo? progressSnapshot,
        bool forceEmit = false)
    {
        if (chunkBytes < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(chunkBytes), chunkBytes, "Số byte nhận được không được âm.");
        }

        lock (_sync)
        {
            long now = _timeProvider.GetTimestamp();

            if (chunkBytes > 0)
            {
                _bytesDownloaded += chunkBytes;
                _samples.Enqueue((now, chunkBytes));
                _windowBytes += chunkBytes;
            }

            PruneExpiredSamplesLocked(now);

            bool shouldEmit = forceEmit
                || !_hasEmittedSinceReset
                || _timeProvider.GetElapsedTime(_lastReportTimestamp, now) >= _reportInterval;

            if (!shouldEmit)
            {
                progressSnapshot = null;
                return false;
            }

            _lastReportTimestamp = now;
            _hasEmittedSinceReset = true;
            progressSnapshot = BuildSnapshotLocked(currentState, now);
            return true;
        }
    }

    /// <summary>
    /// Tạo snapshot hiện tại ngay lập tức (dùng khi chuyển sang Paused, Reconnecting, Done, Failed...).
    /// </summary>
    public DownloadProgressInfo CreateSnapshot(DownloadState currentState)
    {
        lock (_sync)
        {
            long now = _timeProvider.GetTimestamp();
            PruneExpiredSamplesLocked(now);
            return BuildSnapshotLocked(currentState, now);
        }
    }

    private void PruneExpiredSamplesLocked(long now)
    {
        while (_samples.Count > 0 && _timeProvider.GetElapsedTime(_samples.Peek().Timestamp, now) >= _rollingWindow)
        {
            (_, long expiredBytes) = _samples.Dequeue();
            _windowBytes -= expiredBytes;
        }

        if (_windowBytes < 0)
        {
            _windowBytes = 0;
        }
    }

    private DownloadProgressInfo BuildSnapshotLocked(DownloadState currentState, long now)
    {
        double percentage = _totalBytes > 0
            ? Math.Clamp(_bytesDownloaded * 100.0 / _totalBytes, 0.0, 100.0)
            : 0.0;

        double bytesPerSecond = currentState == DownloadState.Downloading
            ? ComputeBytesPerSecondLocked(now)
            : 0.0;

        return new DownloadProgressInfo(
            RemoteFileName: _remoteFileName,
            BytesDownloaded: _bytesDownloaded,
            TotalBytes: _totalBytes,
            Percentage: Math.Round(percentage, 2),
            BytesPerSecond: Math.Round(bytesPerSecond, 2),
            State: currentState);
    }

    private double ComputeBytesPerSecondLocked(long now)
    {
        if (_windowBytes <= 0)
        {
            return 0.0;
        }

        TimeSpan sessionElapsed = _timeProvider.GetElapsedTime(_sessionStartTimestamp, now);
        if (sessionElapsed.TotalMilliseconds < 1.0)
        {
            return 0.0;
        }

        double effectiveSeconds = Math.Min(sessionElapsed.TotalSeconds, _rollingWindow.TotalSeconds);
        return _windowBytes / effectiveSeconds;
    }
}
