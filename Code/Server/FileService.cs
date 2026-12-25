
using System;
using System.IO;
using System.Linq;
using System.Collections.Generic;

namespace Server
{
    public class FileService
    {
        private readonly string sharedFolder;

        public FileService()
        {
            sharedFolder = Path.Combine(
                AppDomain.CurrentDomain.BaseDirectory,
                "SharedFiles"
            );

            Directory.CreateDirectory(sharedFolder);
        }

        // Lay danh sach ten file tren Server
        public List<string> GetFileList()
        {
            string[] files = Directory.GetFiles(sharedFolder);

            return files
                .Select(Path.GetFileName)
                .OfType<string>()
                .ToList();
        }

        // Kiem tra file co ton tai khong
        public bool FileExists(string fileName)
        {
            if (string.IsNullOrWhiteSpace(fileName))
            {
                return false;
            }

            if (Path.GetFileName(fileName) != fileName)
            {
                return false;
            }

            string filePath = Path.Combine(sharedFolder, fileName);

            return File.Exists(filePath);
        }

        // Lay duong dan file
        public string GetFilePath(string fileName)
        {
            if (!FileExists(fileName))
            {
                throw new FileNotFoundException(
                    "Khong tim thay file: " + fileName
                );
            }

            return Path.Combine(sharedFolder, fileName);
        }

        // Lay kich thuoc file
        public long GetFileSize(string fileName)
        {
            string filePath = GetFilePath(fileName);

            FileInfo fileInfo = new FileInfo(filePath);

            return fileInfo.Length;
        }

        // Mo file de doc du lieu
        public FileStream OpenFile(string fileName)
        {
            string filePath = GetFilePath(fileName);

            return new FileStream(
                filePath,
                FileMode.Open,
                FileAccess.Read,
                FileShare.Read
            );
        }
    }
}
