
using System;
using System.IO;

namespace Server
{
    public class Validator
    {
        // Kiem tra ten file co hop le khong
        public static bool IsValidFileName(string fileName)
        {
            if (string.IsNullOrWhiteSpace(fileName))
            {
                return false;
            }

            // Khong cho phep duong dan thu muc
            if (Path.GetFileName(fileName) != fileName)
            {
                return false;
            }

            // Kiem tra ky tu khong hop le
            char[] invalidChars = Path.GetInvalidFileNameChars();

            if (fileName.IndexOfAny(invalidChars) >= 0)
            {
                return false;
            }

            return true;
        }

        // Kiem tra vi tri tiep tuc tai file
        public static bool IsValidOffset(long offset, long fileSize)
        {
            if (offset < 0)
            {
                return false;
            }

            if (offset > fileSize)
            {
                return false;
            }

            return true;
        }
    }
}
