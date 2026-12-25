namespace UDM13.Client.Engine.Transport;

/// <summary>
/// Lớp trừu tượng cho kết nối mạng phía Client (tách biệt để test độc lập và gắn ClientConnection của STT 4 ở T4.1).
/// </summary>
public interface IDownloadConnection : IAsyncDisposable
{
    bool IsConnected { get; }

    Task ConnectAsync(
        string host,
        int port,
        int connectTimeoutMs,
        CancellationToken ct = default);

    Task SendAsync(
        EngineProtocolMessage message,
        CancellationToken ct = default);

    /// <summary>
    /// Nhận 1 message có áp dụng recvTimeoutMs. Trả về null nếu phía Server đóng kết nối sạch;
    /// ném TimeoutException nếu hết thời gian chờ đọc.
    /// </summary>
    Task<EngineProtocolMessage?> ReceiveAsync(
        int recvTimeoutMs,
        CancellationToken ct = default);

    /// <summary>
    /// Thử nối lại trong thời hạn cấu hình (vd: 60 giây, thử mỗi 3 giây). Trả về true nếu kết nối lại thành công.
    /// </summary>
    Task<bool> TryReconnectAsync(
        string host,
        int port,
        int maxDurationSeconds,
        int intervalSeconds,
        Action<int, TimeSpan>? onRetryAttempt = null,
        CancellationToken ct = default);

    Task DisconnectAsync(CancellationToken ct = default);
}
