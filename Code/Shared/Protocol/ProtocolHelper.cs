using System.Buffers.Binary;
using System.Net.Sockets;
using System.Text.Json;

namespace UDM13.Shared.Protocol;

public static class ProtocolHelper
{
    // Giới hạn kích thước dữ liệu.
    private const int MaxHeaderSize = 64 * 1024;
    private const int MaxPayloadSize = 4 * 1024 * 1024;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true
    };

    // Gửi một thông điệp qua TCP.
    public static async Task SendAsync(
        NetworkStream stream,
        ProtocolMessage message,
        CancellationToken cancellationToken = default)
    {
        if (stream == null)
            throw new ArgumentNullException(nameof(stream));

        if (message == null)
            throw new ArgumentNullException(nameof(message));

        byte[] headerBytes = JsonSerializer.SerializeToUtf8Bytes(
            message,
            JsonOptions);

        byte[] payload = message.Payload ?? Array.Empty<byte>();

        if (headerBytes.Length > MaxHeaderSize)
            throw new InvalidDataException("Header quá lớn.");

        if (payload.Length > MaxPayloadSize)
            throw new InvalidDataException("Payload quá lớn.");

        // 8 byte đầu:
        // 4 byte độ dài Header (Big-Endian).
        // 4 byte độ dài Payload (Big-Endian).
        byte[] frameHeader = new byte[8];

        BinaryPrimitives.WriteInt32BigEndian(
            frameHeader.AsSpan(0, 4),
            headerBytes.Length);

        BinaryPrimitives.WriteInt32BigEndian(
            frameHeader.AsSpan(4, 4),
            payload.Length);

        // Gửi lần lượt: Frame Header -> JSON Header -> Binary Payload.
        await stream.WriteAsync(frameHeader, cancellationToken);

        await stream.WriteAsync(headerBytes, cancellationToken);

        if (payload.Length > 0)
        {
            await stream.WriteAsync(payload, cancellationToken);
        }

        await stream.FlushAsync(cancellationToken);
    }

    // Nhận một thông điệp từ TCP.
    // Trả về null nếu Client hoặc Server đã đóng kết nối bình thường.
    public static async Task<ProtocolMessage?> ReceiveAsync(
        NetworkStream stream,
        CancellationToken cancellationToken = default)
    {
        if (stream == null)
            throw new ArgumentNullException(nameof(stream));

        byte[] frameHeader = new byte[8];

        bool hasData = await ReadExactlyAsync(
            stream,
            frameHeader,
            allowEndOfStream: true,
            cancellationToken);

        if (!hasData)
            return null;

        int headerLength = BinaryPrimitives.ReadInt32BigEndian(
            frameHeader.AsSpan(0, 4));

        int payloadLength = BinaryPrimitives.ReadInt32BigEndian(
            frameHeader.AsSpan(4, 4));

        if (headerLength <= 0 || headerLength > MaxHeaderSize)
        {
            throw new InvalidDataException("Độ dài Header không hợp lệ.");
        }

        if (payloadLength < 0 || payloadLength > MaxPayloadSize)
        {
            throw new InvalidDataException("Độ dài Payload không hợp lệ.");
        }

        // Đọc phần JSON Header.
        byte[] headerBytes = new byte[headerLength];

        await ReadExactlyAsync(
            stream,
            headerBytes,
            allowEndOfStream: false,
            cancellationToken);

        ProtocolMessage? message =
            JsonSerializer.Deserialize<ProtocolMessage>(
                headerBytes,
                JsonOptions);

        if (message == null)
        {
            throw new InvalidDataException("Không đọc được thông điệp.");
        }

        // Đọc phần Binary Payload.
        if (payloadLength > 0)
        {
            byte[] payload = new byte[payloadLength];

            await ReadExactlyAsync(
                stream,
                payload,
                allowEndOfStream: false,
                cancellationToken);

            message.Payload = payload;
        }
        else
        {
            message.Payload = Array.Empty<byte>();
        }

        return message;
    }

    // Đọc đủ số byte yêu cầu.
    // TCP có thể chia dữ liệu thành nhiều lần nhận nên phải đọc trong vòng lặp.
    private static async Task<bool> ReadExactlyAsync(
        NetworkStream stream,
        byte[] buffer,
        bool allowEndOfStream,
        CancellationToken cancellationToken)
    {
        int totalBytesRead = 0;

        while (totalBytesRead < buffer.Length)
        {
            int bytesRead = await stream.ReadAsync(
                buffer.AsMemory(totalBytesRead),
                cancellationToken);

            if (bytesRead == 0)
            {
                if (allowEndOfStream && totalBytesRead == 0)
                    return false;

                throw new EndOfStreamException(
                    "Kết nối bị đóng khi đang nhận dữ liệu.");
            }

            totalBytesRead += bytesRead;
        }

        return true;
    }
}