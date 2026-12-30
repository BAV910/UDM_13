
using System;
using System.Collections.Generic;
using System.IO;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Shared.Messages;
using Shared.Protocol;

namespace Client.Services
{
    public class DownloadManager
    {
        private readonly string serverAddress;
        private readonly int serverPort;

        public DownloadManager(string serverAddress, int serverPort)
        {
            this.serverAddress = serverAddress;
            this.serverPort = serverPort;
        }

        // Lay danh sach file tu Server
        public async Task<List<string>> GetFileListAsync()
        {
            using (TcpClient client = new TcpClient())
            {
                await client.ConnectAsync(serverAddress, serverPort);

                using (NetworkStream stream = client.GetStream())
                using (StreamReader reader = new StreamReader(
                    stream, Encoding.UTF8, false, 1024, true))
                using (StreamWriter writer = new StreamWriter(
                    stream, Encoding.UTF8, 1024, true))
                {
                    Message request = new Message
                    {
                        Type = "LIST"
                    };

                    await ProtocolHelper.SendAsync(writer, request);

                    Message? response =
                        await ProtocolHelper.ReceiveAsync(reader);

                    if (response == null || response.Type != "LIST_RESPONSE")
                    {
                        throw new Exception("Khong lay duoc danh sach file.");
                    }

                    return response.Files;
                }
            }
        }

        // Tai file tu Server
        public async Task DownloadAsync(
            string fileName,
            string savePath,
            CancellationToken cancellationToken = default)
        {
            string tempPath = savePath + ".part";

            using (TcpClient client = new TcpClient())
            {
                // Cho phep dung ket noi khi nguoi dung Pause
                using (cancellationToken.Register(() => client.Close()))
                {
                    try
                    {
                        await client.ConnectAsync(
                            serverAddress, serverPort, cancellationToken);

                        using (NetworkStream stream = client.GetStream())
                        using (StreamReader reader = new StreamReader(
                            stream, Encoding.UTF8, false, 1024, true))
                        using (StreamWriter writer = new StreamWriter(
                            stream, Encoding.UTF8, 1024, true))
                        {
                            // Neu da co file .part thi tai tiep tu vi tri cu
                            long offset = 0;

                            if (File.Exists(tempPath))
                            {
                                offset = new FileInfo(tempPath).Length;
                            }

                            Message request = new Message
                            {
                                Type = "DOWNLOAD",
                                FileName = fileName,
                                Offset = offset
                            };

                            await ProtocolHelper.SendAsync(writer, request);

                            Message? fileInfo =
                                await ProtocolHelper.ReceiveAsync(reader);

                            if (fileInfo == null)
                            {
                                throw new Exception("Khong nhan duoc thong tin file.");
                            }

                            if (fileInfo.Type == "ERROR")
                            {
                                throw new Exception(fileInfo.Error);
                            }

                            if (fileInfo.Type != "FILE_INFO")
                            {
                                throw new Exception("Thong tin file khong hop le.");
                            }

                            if (fileInfo.Offset != offset)
                            {
                                throw new Exception("Vi tri tai file khong khop.");
                            }

                            using (FileStream output = new FileStream(
                                tempPath,
                                FileMode.Append,
                                FileAccess.Write,
                                FileShare.None))
                            {
                                while (true)
                                {
                                    cancellationToken.ThrowIfCancellationRequested();

                                    Message? response =
                                        await ProtocolHelper.ReceiveAsync(reader);

                                    if (response == null)
                                    {
                                        throw new Exception("Server da ngat ket noi.");
                                    }

                                    if (response.Type == "ERROR")
                                    {
                                        throw new Exception(response.Error);
                                    }

                                    if (response.Type == "FILE_CHUNK")
                                    {
                                        byte[] data =
                                            Convert.FromBase64String(response.Data);

                                        await output.WriteAsync(
                                            data, cancellationToken);
                                    }
                                    else if (response.Type == "DOWNLOAD_COMPLETE")
                                    {
                                        await output.FlushAsync(
                                            cancellationToken);

                                        break;
                                    }
                                    else
                                    {
                                        throw new Exception(
                                            "Du lieu nhan duoc khong hop le.");
                                    }
                                }
                            }

                            // Kiem tra SHA256 sau khi tai xong
                            cancellationToken.ThrowIfCancellationRequested();

                            using (FileStream file = File.OpenRead(tempPath))
                            {
                                string actualHash = Convert.ToHexString(
                                    await SHA256.HashDataAsync(
                                        file, cancellationToken));

                                if (!actualHash.Equals(
                                    fileInfo.Sha256,
                                    StringComparison.OrdinalIgnoreCase))
                                {
                                    throw new Exception(
                                        "File khong hop le: SHA256 khong khop.");
                                }
                            }

                            // Chuyen file tam thanh file hoan chinh
                            if (File.Exists(savePath))
                            {
                                throw new IOException(
                                    "File dich da ton tai, khong ghi de.");
                            }

                            File.Move(tempPath, savePath);
                        }
                    }
                    catch (Exception) when (cancellationToken.IsCancellationRequested)
                    {
                        // Giu lai file .part de tiep tuc tai sau
                        throw new OperationCanceledException(
                            "Da tam dung tai file.", cancellationToken);
                    }
                }
            }
        }
    }
}
