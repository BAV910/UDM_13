using System;
using System.IO;
using System.Linq;
using UDM13.Shared.Protocol;

namespace UDM13.Server.Services
{
    public class Validator
    {
        // Kiểm tra tên file có hợp lệ không
        public bool IsValidFileName(string fileName)
        {
            if (string.IsNullOrWhiteSpace(fileName))
                return false;

            // Không cho phép . hoặc ..
            if (fileName == "." || fileName == "..")
                return false;

            // Không cho phép đường dẫn thư mục
            if (fileName.Contains("/") || fileName.Contains("\\"))
                return false;

            // Không cho phép tên file có ký tự không hợp lệ
            if (fileName.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
                return false;

            // Không cho phép tên file chứa ..
            if (fileName.Contains(".."))
                return false;

            return true;
        }

        // Kiểm tra Offset
        public bool IsValidOffset(long offset, long fileSize)
        {
            return offset >= 0 && offset <= fileSize;
        }

        // Kiểm tra lệnh Client gửi lên Server
        public ValidationResult ValidateMessage(ProtocolMessage message)
        {
            if (message == null)
            {
                return ValidationResult.Invalid(
                    ErrorCode.InvalidCommand,
                    "Message không được để trống.");
            }

            switch (message.Type)
            {
                case MessageType.List:
                    return ValidationResult.Valid();

                case MessageType.Start:
                    if (!IsValidFileName(message.FileName))
                    {
                        return ValidationResult.Invalid(
                            ErrorCode.InvalidPath,
                            "Tên file không hợp lệ.");
                    }

                    if (message.Offset < 0)
                    {
                        return ValidationResult.Invalid(
                            ErrorCode.InvalidOffset,
                            "Offset không được nhỏ hơn 0.");
                    }

                    return ValidationResult.Valid();

                case MessageType.Resume:
                    if (string.IsNullOrWhiteSpace(message.SessionId))
                    {
                        return ValidationResult.Invalid(
                            ErrorCode.SessionNotFound,
                            "Không tìm thấy SessionId.");
                    }

                    if (!IsValidFileName(message.FileName))
                    {
                        return ValidationResult.Invalid(
                            ErrorCode.InvalidPath,
                            "Tên file không hợp lệ.");
                    }

                    if (message.Offset < 0)
                    {
                        return ValidationResult.Invalid(
                            ErrorCode.InvalidOffset,
                            "Offset không hợp lệ.");
                    }

                    return ValidationResult.Valid();

                case MessageType.Pause:
                case MessageType.Stop:
                    if (string.IsNullOrWhiteSpace(message.SessionId))
                    {
                        return ValidationResult.Invalid(
                            ErrorCode.SessionNotFound,
                            "SessionId không được để trống.");
                    }

                    if (message.Offset < 0)
                    {
                        return ValidationResult.Invalid(
                            ErrorCode.InvalidOffset,
                            "Offset không hợp lệ.");
                    }

                    return ValidationResult.Valid();

                case MessageType.Verify:
                    if (string.IsNullOrWhiteSpace(message.SessionId))
                    {
                        return ValidationResult.Invalid(
                            ErrorCode.SessionNotFound,
                            "SessionId không hợp lệ.");
                    }

                    if (message.FileSize < 0)
                    {
                        return ValidationResult.Invalid(
                            ErrorCode.SizeMismatch,
                            "Kích thước file không hợp lệ.");
                    }

                    if (string.IsNullOrWhiteSpace(message.Sha256) ||
                        message.Sha256.Length != 64 ||
                        !message.Sha256.All(Uri.IsHexDigit))
                    {
                        return ValidationResult.Invalid(
                            ErrorCode.InvalidCommand,
                            "Mã SHA-256 không hợp lệ.");
                    }

                    return ValidationResult.Valid();

                default:
                    return ValidationResult.Invalid(
                        ErrorCode.InvalidCommand,
                        "Lệnh không được hỗ trợ.");
            }
        }
    }

    public class ValidationResult
    {
        public bool IsValid { get; set; }
        public string ErrorCode { get; set; }
        public string Message { get; set; }

        public ValidationResult(bool isValid, string errorCode, string message)
        {
            IsValid = isValid;
            ErrorCode = errorCode;
            Message = message;
        }

        public static ValidationResult Valid()
        {
            return new ValidationResult(true, "", "");
        }

        public static ValidationResult Invalid(string errorCode, string message)
        {
            return new ValidationResult(false, errorCode, message);
        }
    }
}
