
using System;
using System.IO;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Tasks;
using Shared.Messages;
using Shared.Protocol;

namespace Server
{
    public class ClientHandler
    {
        private readonly TcpClient client;
        private readonly FileService fileService;

        private const int CHUNK_SIZE = 48 * 1024;

        public ClientHandler(TcpClient client)
        {
            this.client = client;
            fileService = new FileService();
        }

        public async Task HandleAsync()
        {
            using (client)
            using (NetworkStream networkStream = client.GetStream())
            using (StreamReader reader = new StreamReader(
                networkStream, Encoding.UTF8, false, 1024, true))
            using (StreamWriter writer = new StreamWriter(
                networkStream, Encoding.UTF8, 1024, true))
            {
                try
                {
                    while (true)
                    {
                        Message? message =
                            await ProtocolHelper.ReceiveAsync(reader);

                        if (message == null)
                        {
                            break;
                        }

                        if (message.Type == "LIST")
                        {
                            await SendFileListAsync(writer);
                        }
                        else if (message.Type == "DOWNLOAD")
                        {
                            await SendFileAsync(writer, message);
                        }
                        else
                        {
                            await SendErrorAsync(
                                writer, "Yeu cau khong hop le.");
                        }
                    }
                }
                catch (Exception ex)
                {
                    Console.WriteLine("Loi Client: " + ex.Message);
                }
            }

            Console.WriteLine("Client da ngat ket noi.");
        }

        // Gui danh sach file cho Client
        private async Task SendFileListAsync(StreamWriter writer)
        {
            Message response = new Message
            {
                Type = "LIST_RESPONSE",
                Files = fileService.GetFileList(),
                Success = true
            };

            await ProtocolHelper.SendAsync(writer, response);

            Console.WriteLine("Da gui danh sach file.");
        }

        // Gui file cho Client
        private async Task SendFileAsync(
            StreamWriter writer, Message request)
        {
            string fileName = request.FileName;

            if (!Validator.IsValidFileName(fileName))
            {
                await SendErrorAsync(writer, "Ten file khong hop le.");
                return;
            }

            if (!fileService.FileExists(fileName))
            {
                await SendErrorAsync(writer, "Khong tim thay file.");
                return;
            }

            using (FileStream fileStream = fileService.OpenFile(fileName))
            {
                long fileSize = fileStream.Length;
                long offset = request.Offset;

                if (!Validator.IsValidOffset(offset, fileSize))
                {
                    await SendErrorAsync(
                        writer, "Vi tri tai file khong hop le.");
                    return;
                }

                string sha256 = Convert.ToHexString(
                    await SHA256.HashDataAsync(fileStream));

                fileStream.Position = offset;

                Message fileInfo = new Message
                {
                    Type = "FILE_INFO",
                    FileName = fileName,
                    FileSize = fileSize,
                    Offset = offset,
                    ChunkSize = CHUNK_SIZE,
                    Sha256 = sha256,
                    Success = true
                };

                await ProtocolHelper.SendAsync(writer, fileInfo);

                byte[] buffer = new byte[CHUNK_SIZE];

                while (true)
                {
                    int bytesRead = await fileStream.ReadAsync(
                        buffer, 0, buffer.Length);

                    if (bytesRead == 0)
                    {
                        break;
                    }

                    byte[] data = new byte[bytesRead];

                    Array.Copy(buffer, data, bytesRead);

                    Message chunk = new Message
                    {
                        Type = "FILE_CHUNK",
                        FileName = fileName,
                        Offset = fileStream.Position - bytesRead,
                        Data = Convert.ToBase64String(data)
                    };

                    await ProtocolHelper.SendAsync(writer, chunk);
                }

                Message complete = new Message
                {
                    Type = "DOWNLOAD_COMPLETE",
                    FileName = fileName,
                    FileSize = fileSize,
                    Sha256 = sha256,
                    Success = true
                };

                await ProtocolHelper.SendAsync(writer, complete);

                Console.WriteLine("Da gui file: " + fileName);
            }
        }

        // Gui thong bao loi
        private async Task SendErrorAsync(
            StreamWriter writer, string error)
        {
            Message response = new Message
            {
                Type = "ERROR",
                Error = error,
                Success = false
            };

            await ProtocolHelper.SendAsync(writer, response);

            Console.WriteLine("Loi: " + error);
        }
    }
}
