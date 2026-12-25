using System.IO;
using System.Text.Json;
using System.Threading.Tasks;
using Shared.Messages;

namespace Shared.Protocol
{
    public static class ProtocolHelper
    {
        // Gửi dữ liệu từ Client hoặc Server
        public static async Task SendAsync(
            StreamWriter writer,
            Message message)
        {
            string json = JsonSerializer.Serialize(message);

            await writer.WriteLineAsync(json);
            await writer.FlushAsync();
        }

        // Nhận dữ liệu từ Client hoặc Server
        public static async Task<Message?> ReceiveAsync(
            StreamReader reader)
        {
            string? json = await reader.ReadLineAsync();

            if (json == null)
            {
                return null;
            }

            Message? message = JsonSerializer.Deserialize<Message>(json);

            return message;
        }
    }
}