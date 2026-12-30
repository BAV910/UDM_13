using System.Text.Json.Serialization;

namespace UDM13.Shared.Protocol;

// Các loại thông điệp trao đổi giữa Client và Server.
public enum MessageType
{
	List,
	Start,
	Session,
	FileInfo,
	Data,
	Pause,
	Resume,
	Stop,
	Done,
	Verify,
	Error
}

// Thông tin một file trong danh sách Server gửi cho Client.
public class FileItemDto
{
	public string FileName { get; set; } = string.Empty;

	public long FileSize { get; set; }
}

// Mã lỗi dùng chung trong toàn bộ chương trình.
public static class ErrorCode
{
	public const string FileNotFound = "FILE_NOT_FOUND";
	public const string InvalidPath = "INVALID_PATH";
	public const string InvalidOffset = "INVALID_OFFSET";
	public const string InvalidCommand = "INVALID_COMMAND";
	public const string SessionExpired = "SESSION_EXPIRED";
	public const string SessionNotFound = "SESSION_NOT_FOUND";
	public const string ChecksumMismatch = "CHECKSUM_MISMATCH";
	public const string SizeMismatch = "SIZE_MISMATCH";
	public const string ServerError = "SERVER_ERROR";
}

// Nội dung thông điệp trao đổi giữa Client và Server.
public class ProtocolMessage
{
	public MessageType Type { get; set; }

	public string? SessionId { get; set; }

	public string? FileName { get; set; }

	public long Offset { get; set; }

	public long FileSize { get; set; }

	public int ChunkSize { get; set; }

	// Payload là dữ liệu nhị phân.
	// Không đưa Payload vào JSON vì nó được truyền riêng trong khung TCP.
	[JsonIgnore]
	public byte[] Payload { get; set; } = Array.Empty<byte>();

	public string? Sha256 { get; set; }

	public bool IsValid { get; set; }

	public string? ErrorCode { get; set; }

	public string? Message { get; set; }

	public int SessionTtlSeconds { get; set; }

	public List<FileItemDto>? Files { get; set; }
}