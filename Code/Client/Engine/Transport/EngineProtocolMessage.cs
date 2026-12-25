namespace UDM13.Client.Engine.Transport;

/// <summary>
/// Gói tin tầng Engine độc lập với định dạng đóng gói dây truyền (binary framing hoặc JSON line) của Code/Shared.
/// Khi tích hợp ở T4.1, chỉ cần một Adapter chuyển đổi giữa Shared ProtocolMessage và lớp này.
/// </summary>
public sealed class EngineProtocolMessage
{
    public EngineMessageType Type { get; init; }
    public string SessionId { get; init; } = string.Empty;
    public string FileName { get; init; } = string.Empty;
    public long Offset { get; init; }
    public long FileSize { get; init; }
    public int ChunkSize { get; init; }
    public ReadOnlyMemory<byte> Payload { get; init; } = ReadOnlyMemory<byte>.Empty;
    public string Sha256 { get; init; } = string.Empty;
    public bool IsValid { get; init; }
    public string ErrorCode { get; init; } = string.Empty;
    public string Message { get; init; } = string.Empty;
    public int SessionTtlSeconds { get; init; }

    public static EngineProtocolMessage CreateStart(string fileName, long offset = 0) => new()
    {
        Type = EngineMessageType.Start,
        FileName = fileName,
        Offset = offset
    };

    public static EngineProtocolMessage CreatePause(string sessionId, long offset) => new()
    {
        Type = EngineMessageType.Pause,
        SessionId = sessionId,
        Offset = offset
    };

    public static EngineProtocolMessage CreateResume(string sessionId, string fileName, long offset) => new()
    {
        Type = EngineMessageType.Resume,
        SessionId = sessionId,
        FileName = fileName,
        Offset = offset
    };

    public static EngineProtocolMessage CreateStop(string sessionId, string reason = "UserStopped") => new()
    {
        Type = EngineMessageType.Stop,
        SessionId = sessionId,
        Message = reason
    };

    public static EngineProtocolMessage CreateVerify(string sessionId, string fileName, long clientSize, string clientSha256) => new()
    {
        Type = EngineMessageType.Verify,
        SessionId = sessionId,
        FileName = fileName,
        FileSize = clientSize,
        Sha256 = clientSha256
    };

    public static EngineProtocolMessage CreateSession(string sessionId, int sessionTtlSeconds) => new()
    {
        Type = EngineMessageType.Session,
        SessionId = sessionId,
        SessionTtlSeconds = sessionTtlSeconds
    };

    public static EngineProtocolMessage CreateFileInfo(string sessionId, string fileName, long fileSize, int chunkSize = 0, string sha256 = "") => new()
    {
        Type = EngineMessageType.FileInfo,
        SessionId = sessionId,
        FileName = fileName,
        FileSize = fileSize,
        ChunkSize = chunkSize,
        Sha256 = sha256
    };

    public static EngineProtocolMessage CreateData(string sessionId, long offset, ReadOnlyMemory<byte> payload) => new()
    {
        Type = EngineMessageType.Data,
        SessionId = sessionId,
        Offset = offset,
        ChunkSize = payload.Length,
        Payload = payload
    };

    public static EngineProtocolMessage CreateDone(string sessionId, long totalBytes, string serverSha256 = "") => new()
    {
        Type = EngineMessageType.Done,
        SessionId = sessionId,
        FileSize = totalBytes,
        Sha256 = serverSha256
    };

    public static EngineProtocolMessage CreateVerifyResponse(string sessionId, bool isValid, long serverSize, string serverSha256, string message = "") => new()
    {
        Type = EngineMessageType.Verify,
        SessionId = sessionId,
        IsValid = isValid,
        FileSize = serverSize,
        Sha256 = serverSha256,
        Message = message
    };

    public static EngineProtocolMessage CreateError(string errorCode, string message, string sessionId = "") => new()
    {
        Type = EngineMessageType.Error,
        SessionId = sessionId,
        ErrorCode = errorCode,
        Message = message
    };
}
