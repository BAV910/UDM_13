using System;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace UDM13.Server.Services
{
    public class ServerLogger
    {
        private readonly string _logFolder;
        private readonly SemaphoreSlim _lock = new SemaphoreSlim(1, 1);

        public ServerLogger(string logFolder)
        {
            _logFolder = Path.GetFullPath(logFolder);

            // Tự tạo thư mục Logs nếu chưa tồn tại
            Directory.CreateDirectory(_logFolder);
        }

        public async Task WriteLogAsync(
            string eventName,
            string message,
            string clientAddress = "",
            string sessionId = "",
            string fileName = "",
            CancellationToken cancellationToken = default)
        {
            string logFile = Path.Combine(
                _logFolder,
                "server-" + DateTime.Now.ToString("yyyy-MM-dd") + ".log");

            string logContent =
                "[" + DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss") + "] "
                + "Event: " + eventName
                + " | Client: " + clientAddress
                + " | Session: " + sessionId
                + " | File: " + fileName
                + " | Message: " + message
                + Environment.NewLine;

            // Tránh nhiều Client ghi log cùng lúc gây xung đột
            await _lock.WaitAsync(cancellationToken);

            try
            {
                await File.AppendAllTextAsync(
                    logFile,
                    logContent,
                    Encoding.UTF8,
                    cancellationToken);
            }
            finally
            {
                _lock.Release();
            }
        }

        public Task WriteErrorAsync(
            string message,
            Exception exception,
            string clientAddress = "",
            string sessionId = "")
        {
            string errorMessage =
                message + " | Lỗi: "
                + exception.GetType().Name
                + " - " + exception.Message;

            return WriteLogAsync(
                "ERROR",
                errorMessage,
                clientAddress,
                sessionId);
        }
    }
}