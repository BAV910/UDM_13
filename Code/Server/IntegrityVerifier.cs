using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using UDM13.Shared.Protocol;

namespace UDM13.Server.Services
{
    public class IntegrityVerifier
    {
        private readonly FileService _fileService;
        private readonly ServerLogger _logger;

        public IntegrityVerifier(
            FileService fileService,
            ServerLogger logger)
        {
            _fileService = fileService;
            _logger = logger;
        }

        public async Task<ProtocolMessage> VerifyAsync(
            ProtocolMessage clientMessage,
            string clientAddress,
            CancellationToken cancellationToken = default)
        {
            string sessionId = clientMessage.SessionId;
            string fileName = clientMessage.FileName;

            try
            {
                // Lấy thông tin file gốc trên Server
                FileInfo serverFile = _fileService.GetFileInfo(fileName);

                // Tính SHA-256 của file gốc
                string serverSha256 =
                    await _fileService.CalculateSha256Async(
                        fileName,
                        cancellationToken);

                // So sánh kích thước
                if (clientMessage.FileSize != serverFile.Length)
                {
                    await _logger.WriteLogAsync(
                        "VERIFY",
                        "Kích thước file không khớp.",
                        clientAddress,
                        sessionId,
                        fileName,
                        cancellationToken);

                    return new ProtocolMessage
                    {
                        Type = MessageType.Verify,
                        SessionId = sessionId,
                        FileName = fileName,
                        FileSize = serverFile.Length,
                        Sha256 = serverSha256,
                        IsValid = false,
                        ErrorCode = ErrorCode.SizeMismatch,
                        Message = "Kích thước file Client và Server không khớp."
                    };
                }

                // So sánh SHA-256
                bool hashMatched = string.Equals(
                    clientMessage.Sha256,
                    serverSha256,
                    StringComparison.OrdinalIgnoreCase);

                if (!hashMatched)
                {
                    await _logger.WriteLogAsync(
                        "VERIFY",
                        "SHA-256 không khớp.",
                        clientAddress,
                        sessionId,
                        fileName,
                        cancellationToken);

                    return new ProtocolMessage
                    {
                        Type = MessageType.Verify,
                        SessionId = sessionId,
                        FileName = fileName,
                        FileSize = serverFile.Length,
                        Sha256 = serverSha256,
                        IsValid = false,
                        ErrorCode = ErrorCode.ChecksumMismatch,
                        Message = "Mã SHA-256 của hai file không khớp."
                    };
                }

                // Cả kích thước và SHA-256 đều khớp
                await _logger.WriteLogAsync(
                    "VERIFY",
                    "Xác thực file thành công.",
                    clientAddress,
                    sessionId,
                    fileName,
                    cancellationToken);

                return new ProtocolMessage
                {
                    Type = MessageType.Verify,
                    SessionId = sessionId,
                    FileName = fileName,
                    FileSize = serverFile.Length,
                    Sha256 = serverSha256,
                    IsValid = true,
                    Message = "File hợp lệ. Xác thực thành công."
                };
            }
            catch (FileNotFoundException ex)
            {
                await _logger.WriteErrorAsync(
                    "Không tìm thấy file khi xác thực.",
                    ex,
                    clientAddress,
                    sessionId);

                return new ProtocolMessage
                {
                    Type = MessageType.Error,
                    SessionId = sessionId,
                    ErrorCode = ErrorCode.FileNotFound,
                    Message = "Không tìm thấy file trên Server."
                };
            }
            catch (UnauthorizedAccessException ex)
            {
                await _logger.WriteErrorAsync(
                    "Đường dẫn file không hợp lệ.",
                    ex,
                    clientAddress,
                    sessionId);

                return new ProtocolMessage
                {
                    Type = MessageType.Error,
                    SessionId = sessionId,
                    ErrorCode = ErrorCode.InvalidPath,
                    Message = "Không được phép truy cập file này."
                };
            }
        }
    }
}