using System.Collections.Concurrent;
using System.Net.Sockets;
using UDM13.Server.Services;
using UDM13.Shared.Protocol;

namespace UDM13.Server;

public class ClientHandler
{
    private const int ChunkSize = 65536;
    private const int SessionTtlSeconds = 120;

    private readonly TcpClient _client;
    private readonly FileService _fileService;
    private readonly ServerLogger _logger;
    private readonly IntegrityVerifier _integrityVerifier;

    // Lưu các phiên tải để Client có thể Resume.
    private static readonly ConcurrentDictionary<string, DownloadSession>
        Sessions = new();

    public ClientHandler(
        TcpClient client,
        FileService fileService,
        ServerLogger logger,
        IntegrityVerifier integrityVerifier)
    {
        _client = client;
        _fileService = fileService;
        _logger = logger;
        _integrityVerifier = integrityVerifier;
    }

    // Xử lý một Client.
    public async Task HandleAsync(
        CancellationToken cancellationToken = default)
    {
        string clientAddress =
            _client.Client.RemoteEndPoint?.ToString() ?? "Unknown";

        try
        {
            using NetworkStream stream = _client.GetStream();

            await _logger.WriteLogAsync(
                "CONNECT",
                clientAddress,
                null,
                null,
                "Client connected");

            while (_client.Connected && !cancellationToken.IsCancellationRequested)
            {
                ProtocolMessage? request =
                    await ProtocolHelper.ReceiveAsync(
                        stream,
                        cancellationToken);

                if (request == null)
                    break;

                // Kiểm tra lệnh trước khi xử lý.
                var validation = Validator.ValidateMessage(request);

                if (!validation.IsValid)
                {
                    await SendErrorAsync(
                        stream,
                        validation.ErrorCode,
                        validation.Message,
                        cancellationToken);

                    continue;
                }

                switch (request.Type)
                {
                    case MessageType.List:
                        await HandleListAsync(stream, clientAddress, cancellationToken);
                        break;

                    case MessageType.Start:
                        await HandleStartAsync(stream, request, clientAddress, cancellationToken);
                        break;

                    case MessageType.Resume:
                        await HandleResumeAsync(stream, request, clientAddress, cancellationToken);
                        break;

                    case MessageType.Pause:
                        await HandlePauseAsync(stream, request, clientAddress, cancellationToken);
                        break;

                    case MessageType.Stop:
                        await HandleStopAsync(stream, request, clientAddress, cancellationToken);
                        break;

                    case MessageType.Verify:
                        await HandleVerifyAsync(stream, request, clientAddress, cancellationToken);
                        break;

                    default:
                        await SendErrorAsync(
                            stream,
                            ErrorCode.InvalidCommand,
                            "Lenh khong duoc ho tro.",
                            cancellationToken);
                        break;
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Client bị hủy kết nối hoặc Server đang dừng.
        }
        catch (IOException ex)
        {
            await _logger.WriteErrorAsync(
                "CLIENT_IO_ERROR",
                clientAddress,
                null,
                null,
                ex.Message);
        }
        catch (SocketException ex)
        {
            await _logger.WriteErrorAsync(
                "CLIENT_SOCKET_ERROR",
                clientAddress,
                null,
                null,
                ex.Message);
        }
        catch (Exception ex)
        {
            await _logger.WriteErrorAsync(
                "CLIENT_ERROR",
                clientAddress,
                null,
                null,
                ex.Message);
        }
        finally
        {
            _client.Close();

            await _logger.WriteLogAsync(
                "DISCONNECT",
                clientAddress,
                null,
                null,
                "Client disconnected");
        }
    }

    // Client yêu cầu danh sách file.
    private async Task HandleListAsync(
        NetworkStream stream,
        string clientAddress,
        CancellationToken cancellationToken)
    {
        var files = _fileService.GetFileList();

        var response = new ProtocolMessage
        {
            Type = MessageType.List,
            Files = files
        };

        await ProtocolHelper.SendAsync(
            stream,
            response,
            cancellationToken);

        await _logger.WriteLogAsync(
            "LIST",
            clientAddress,
            null,
            null,
            "Client requested file list");
    }

    // Client bắt đầu tải file.
    private async Task HandleStartAsync(
        NetworkStream stream,
        ProtocolMessage request,
        string clientAddress,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(request.FileName))
        {
            await SendErrorAsync(
                stream,
                ErrorCode.InvalidPath,
                "Ten file khong hop le.",
                cancellationToken);
            return;
        }

        var fileInfo = _fileService.GetFileInfo(request.FileName);

        if (fileInfo == null)
        {
            await SendErrorAsync(
                stream,
                ErrorCode.FileNotFound,
                "Khong tim thay file.",
                cancellationToken);
            return;
        }

        if (!Validator.IsValidOffset(request.Offset, fileInfo.Length))
        {
            await SendErrorAsync(
                stream,
                ErrorCode.InvalidOffset,
                "Vi tri tai file khong hop le.",
                cancellationToken);
            return;
        }

        string sessionId = Guid.NewGuid().ToString();

        var session = new DownloadSession
        {
            SessionId = sessionId,
            FileName = request.FileName,
            Offset = request.Offset,
            LastActivityUtc = DateTime.UtcNow
        };

        Sessions[sessionId] = session;

        // Gửi mã phiên cho Client.
        await ProtocolHelper.SendAsync(
            stream,
            new ProtocolMessage
            {
                Type = MessageType.Session,
                SessionId = sessionId,
                SessionTtlSeconds = SessionTtlSeconds
            },
            cancellationToken);

        // Gửi thông tin file.
        await ProtocolHelper.SendAsync(
            stream,
            new ProtocolMessage
            {
                Type = MessageType.FileInfo,
                SessionId = sessionId,
                FileName = request.FileName,
                FileSize = fileInfo.Length,
                ChunkSize = ChunkSize
            },
            cancellationToken);

        await _logger.WriteLogAsync(
            "START",
            clientAddress,
            sessionId,
            request.FileName,
            "Download started");

        await SendFileDataAsync(
            stream,
            session,
            fileInfo.Length,
            clientAddress,
            cancellationToken);
    }

    // Client tiếp tục phiên tải cũ.
    private async Task HandleResumeAsync(
        NetworkStream stream,
        ProtocolMessage request,
        string clientAddress,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(request.SessionId) ||
            !Sessions.TryGetValue(request.SessionId, out var session))
        {
            await SendErrorAsync(
                stream,
                ErrorCode.SessionNotFound,
                "Phien tai khong ton tai.",
                cancellationToken);
            return;
        }

        if (DateTime.UtcNow - session.LastActivityUtc >
            TimeSpan.FromSeconds(SessionTtlSeconds))
        {
            Sessions.TryRemove(session.SessionId, out _);

            await SendErrorAsync(
                stream,
                ErrorCode.SessionExpired,
                "Phien tai da het han.",
                cancellationToken);
            return;
        }

        var fileInfo = _fileService.GetFileInfo(session.FileName);

        if (fileInfo == null)
        {
            await SendErrorAsync(
                stream,
                ErrorCode.FileNotFound,
                "Khong tim thay file.",
                cancellationToken);
            return;
        }

        session.Offset = request.Offset;
        session.LastActivityUtc = DateTime.UtcNow;

        await ProtocolHelper.SendAsync(
            stream,
            new ProtocolMessage
            {
                Type = MessageType.FileInfo,
                SessionId = session.SessionId,
                FileName = session.FileName,
                FileSize = fileInfo.Length,
                ChunkSize = ChunkSize
            },
            cancellationToken);

        await _logger.WriteLogAsync(
            "RESUME",
            clientAddress,
            session.SessionId,
            session.FileName,
            $"Resume from offset {request.Offset}");

        await SendFileDataAsync(
            stream,
            session,
            fileInfo.Length,
            clientAddress,
            cancellationToken);
    }

    // Gửi dữ liệu file theo từng khối 64 KB.
    private async Task SendFileDataAsync(
        NetworkStream stream,
        DownloadSession session,
        long fileSize,
        string clientAddress,
        CancellationToken cancellationToken)
    {
        long offset = session.Offset;

        while (offset < fileSize)
        {
            int currentChunkSize = (int)Math.Min(
                ChunkSize,
                fileSize - offset);

            byte[] data = await _fileService.ReadFileChunkAsync(
                session.FileName,
                offset,
                currentChunkSize,
                cancellationToken);

            if (data.Length == 0)
                break;

            await ProtocolHelper.SendAsync(
                stream,
                new ProtocolMessage
                {
                    Type = MessageType.Data,
                    SessionId = session.SessionId,
                    FileName = session.FileName,
                    Offset = offset,
                    Payload = data
                },
                cancellationToken);

            offset += data.Length;

            session.Offset = offset;
            session.LastActivityUtc = DateTime.UtcNow;
        }

        if (offset >= fileSize)
        {
            string sha256 = await _fileService.CalculateSha256Async(
                session.FileName,
                cancellationToken);

            await ProtocolHelper.SendAsync(
                stream,
                new ProtocolMessage
                {
                    Type = MessageType.Done,
                    SessionId = session.SessionId,
                    FileName = session.FileName,
                    FileSize = fileSize,
                    Sha256 = sha256
                },
                cancellationToken);

            await _logger.WriteLogAsync(
                "DONE",
                clientAddress,
                session.SessionId,
                session.FileName,
                "File sent successfully");
        }
    }

    // Client tạm dừng tải.
    private async Task HandlePauseAsync(
        NetworkStream stream,
        ProtocolMessage request,
        string clientAddress,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(request.SessionId) ||
            !Sessions.TryGetValue(request.SessionId, out var session))
        {
            await SendErrorAsync(
                stream,
                ErrorCode.SessionNotFound,
                "Khong tim thay phien tai.",
                cancellationToken);
            return;
        }

        session.Offset = request.Offset;
        session.LastActivityUtc = DateTime.UtcNow;

        await _logger.WriteLogAsync(
            "PAUSE",
            clientAddress,
            session.SessionId,
            session.FileName,
            $"Paused at offset {request.Offset}");

        // Server giữ session để Client có thể Resume.
    }

    // Client hủy phiên tải.
    private async Task HandleStopAsync(
        NetworkStream stream,
        ProtocolMessage request,
        string clientAddress,
        CancellationToken cancellationToken)
    {
        if (!string.IsNullOrWhiteSpace(request.SessionId))
        {
            if (Sessions.TryRemove(request.SessionId, out var session))
            {
                await _logger.WriteLogAsync(
                    "STOP",
                    clientAddress,
                    session.SessionId,
                    session.FileName,
                    "Download session stopped");
            }
        }
    }

    // Client gửi thông tin để kiểm tra toàn vẹn.
    private async Task HandleVerifyAsync(
        NetworkStream stream,
        ProtocolMessage request,
        string clientAddress,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(request.FileName))
        {
            await SendErrorAsync(
                stream,
                ErrorCode.InvalidPath,
                "Ten file khong hop le.",
                cancellationToken);
            return;
        }

        ProtocolMessage response = await _integrityVerifier.VerifyAsync(
            request,
            request.FileName,
            cancellationToken);

        await ProtocolHelper.SendAsync(
            stream,
            response,
            cancellationToken);

        await _logger.WriteLogAsync(
            "VERIFY",
            clientAddress,
            request.SessionId,
            request.FileName,
            response.IsValid
                ? "Integrity verification successful"
                : "Integrity verification failed");

        if (!string.IsNullOrWhiteSpace(request.SessionId))
        {
            Sessions.TryRemove(request.SessionId, out _);
        }
    }

    // Gửi thông báo lỗi về Client.
    private static async Task SendErrorAsync(
        NetworkStream stream,
        string? errorCode,
        string? message,
        CancellationToken cancellationToken)
    {
        await ProtocolHelper.SendAsync(
            stream,
            new ProtocolMessage
            {
                Type = MessageType.Error,
                ErrorCode = errorCode ?? ErrorCode.ServerError,
                Message = message ?? "Da xay ra loi tren Server."
            },
            cancellationToken);
    }

    // Thông tin phiên tải.
    private class DownloadSession
    {
        public string SessionId { get; set; } = string.Empty;

        public string FileName { get; set; } = string.Empty;

        public long Offset { get; set; }

        public DateTime LastActivityUtc { get; set; }
    }
}
