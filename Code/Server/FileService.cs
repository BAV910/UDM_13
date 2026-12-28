using System;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using UDM13.Shared.Protocol;

namespace UDM13.Server.Services
{
    public class FileService
    {
        private readonly string _sharedFolder;
        private readonly Validator _validator;

        public FileService(string sharedFolder)
        {
            if (string.IsNullOrWhiteSpace(sharedFolder))
                throw new ArgumentException("Thư mục chia sẻ không hợp lệ.");

            _sharedFolder = Path.GetFullPath(sharedFolder);
            _validator = new Validator();

            // Nếu chưa có thư mục thì tự tạo
            Directory.CreateDirectory(_sharedFolder);
        }

        // Lấy danh sách file trong thư mục chia sẻ
        public List<FileItemDto> GetFileList()
        {
            List<FileItemDto> files = new List<FileItemDto>();

            string[] filePaths = Directory.GetFiles(
                _sharedFolder,
                "*",
                SearchOption.TopDirectoryOnly);

            foreach (string filePath in filePaths)
            {
                FileInfo info = new FileInfo(filePath);

                FileItemDto file = new FileItemDto
                {
                    FileName = info.Name,
                    FileSize = info.Length
                };

                files.Add(file);
            }

            return files;
        }

        // Lấy thông tin của một file
        public FileInfo GetFileInfo(string fileName)
        {
            string filePath = GetSafeFilePath(fileName);

            FileInfo info = new FileInfo(filePath);

            if (!info.Exists)
                throw new FileNotFoundException(
                    "Không tìm thấy file: " + fileName);

            return info;
        }

        // Đọc một đoạn dữ liệu từ vị trí Offset
        public async Task<byte[]> ReadFileChunkAsync(
            string fileName,
            long offset,
            int chunkSize,
            CancellationToken cancellationToken = default)
        {
            if (offset < 0)
                throw new ArgumentException("Offset không được âm.");

            if (chunkSize <= 0 || chunkSize > 4 * 1024 * 1024)
                throw new ArgumentException("ChunkSize không hợp lệ.");

            string filePath = GetSafeFilePath(fileName);

            using (FileStream stream = new FileStream(
                filePath,
                FileMode.Open,
                FileAccess.Read,
                FileShare.Read,
                65536,
                FileOptions.Asynchronous))
            {
                if (offset > stream.Length)
                    throw new ArgumentException("Offset lớn hơn kích thước file.");

                // Di chuyển đến vị trí cần đọc
                stream.Position = offset;

                // Tính số byte cần đọc
                int bytesToRead = (int)Math.Min(
                    chunkSize,
                    stream.Length - offset);

                byte[] buffer = new byte[bytesToRead];

                if (bytesToRead > 0)
                {
                    await stream.ReadExactlyAsync(
                        buffer,
                        cancellationToken);
                }

                return buffer;
            }
        }

        // Tính mã SHA-256 của file gốc
        public async Task<string> CalculateSha256Async(
            string fileName,
            CancellationToken cancellationToken = default)
        {
            string filePath = GetSafeFilePath(fileName);

            using (FileStream stream = new FileStream(
                filePath,
                FileMode.Open,
                FileAccess.Read,
                FileShare.Read,
                65536,
                FileOptions.Asynchronous))
            {
                byte[] hash = await SHA256.HashDataAsync(
                    stream,
                    cancellationToken);

                return Convert.ToHexString(hash);
            }
        }

        // Kiểm tra đường dẫn trước khi truy cập file
        private string GetSafeFilePath(string fileName)
        {
            if (!_validator.IsValidFileName(fileName))
                throw new UnauthorizedAccessException(
                    "Tên file không hợp lệ.");

            string filePath = Path.GetFullPath(
                Path.Combine(_sharedFolder, fileName));

            string folderPath = _sharedFolder.TrimEnd(
                Path.DirectorySeparatorChar,
                Path.AltDirectorySeparatorChar)
                + Path.DirectorySeparatorChar;

            if (!filePath.StartsWith(
                folderPath,
                StringComparison.OrdinalIgnoreCase))
            {
                throw new UnauthorizedAccessException(
                    "Không được truy cập file bên ngoài thư mục chia sẻ.");
            }

            return filePath;
        }
    }
}
