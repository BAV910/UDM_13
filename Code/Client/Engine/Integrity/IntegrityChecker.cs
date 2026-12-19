using System.Buffers;
using System.Security.Cryptography;
using UDM13.Client.Engine.Contracts;

namespace UDM13.Client.Engine.Integrity;

/// <summary>
/// Tính toán và đối chiếu kích thước cùng mã băm SHA-256 theo cơ chế streaming (tối ưu bộ nhớ cho file lớn).
/// </summary>
public sealed class IntegrityChecker
{
    public const int DefaultBufferSizeBytes = 65536;

    public async Task<FileHashInfo> ComputeSha256Async(
        string filePath,
        int bufferSize = DefaultBufferSizeBytes,
        IProgress<long>? bytesProcessedProgress = null,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(filePath);
        if (bufferSize < 4096)
        {
            throw new ArgumentOutOfRangeException(nameof(bufferSize), bufferSize, "BufferSize tối thiểu 4096 bytes.");
        }

        string fullPath = Path.GetFullPath(filePath);
        if (!File.Exists(fullPath))
        {
            throw new FileNotFoundException($"Không tìm thấy file để tính SHA-256: {fullPath}", fullPath);
        }

        byte[] buffer = ArrayPool<byte>.Shared.Rent(bufferSize);
        long totalBytesRead = 0;

        try
        {
            using IncrementalHash hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            await using FileStream stream = new(
                fullPath,
                FileMode.Open,
                FileAccess.Read,
                FileShare.Read,
                bufferSize: bufferSize,
                options: FileOptions.Asynchronous | FileOptions.SequentialScan);

            int bytesRead;
            while ((bytesRead = await stream.ReadAsync(buffer.AsMemory(0, bufferSize), ct).ConfigureAwait(false)) > 0)
            {
                ct.ThrowIfCancellationRequested();
                hasher.AppendData(buffer, 0, bytesRead);
                totalBytesRead += bytesRead;
                bytesProcessedProgress?.Report(totalBytesRead);
            }

            byte[] hashBytes = hasher.GetCurrentHash();
            string sha256Hex = Convert.ToHexStringLower(hashBytes);

            return new FileHashInfo(
                FilePath: fullPath,
                FileSizeBytes: totalBytesRead,
                Sha256Hex: sha256Hex);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    public IntegrityVerificationResult CompareIntegrity(
        long actualSizeBytes,
        long expectedSizeBytes,
        string actualSha256,
        string expectedSha256)
    {
        string normalizedActual = (actualSha256 ?? string.Empty).Trim().ToLowerInvariant();
        string normalizedExpected = (expectedSha256 ?? string.Empty).Trim().ToLowerInvariant();

        bool sizeMatches = actualSizeBytes == expectedSizeBytes;
        bool checksumMatches = !string.IsNullOrEmpty(normalizedExpected)
            && string.Equals(normalizedActual, normalizedExpected, StringComparison.OrdinalIgnoreCase);

        bool isValid = sizeMatches && checksumMatches;

        string message = (sizeMatches, checksumMatches) switch
        {
            (true, true) => "Xác thực toàn vẹn thành công (khớp kích thước và SHA-256).",
            (false, true) => $"Sai kích thước file (thực tế: {actualSizeBytes} bytes, kỳ vọng: {expectedSizeBytes} bytes).",
            (true, false) => $"Sai mã kiểm tra SHA-256 (Client: {normalizedActual}, Server: {normalizedExpected}).",
            (false, false) => $"Sai cả kích thước ({actualSizeBytes} != {expectedSizeBytes}) và mã kiểm tra SHA-256."
        };

        return new IntegrityVerificationResult(
            IsValid: isValid,
            SizeMatches: sizeMatches,
            ChecksumMatches: checksumMatches,
            ActualSizeBytes: actualSizeBytes,
            ExpectedSizeBytes: expectedSizeBytes,
            ActualSha256: normalizedActual,
            ExpectedSha256: normalizedExpected,
            Message: message);
    }

    public async Task<IntegrityVerificationResult> VerifyFileAsync(
        string filePath,
        long expectedSizeBytes,
        string expectedSha256,
        int bufferSize = DefaultBufferSizeBytes,
        IProgress<long>? bytesProcessedProgress = null,
        CancellationToken ct = default)
    {
        FileHashInfo fileHash = await ComputeSha256Async(
            filePath,
            bufferSize,
            bytesProcessedProgress,
            ct).ConfigureAwait(false);

        return CompareIntegrity(
            actualSizeBytes: fileHash.FileSizeBytes,
            expectedSizeBytes: expectedSizeBytes,
            actualSha256: fileHash.Sha256Hex,
            expectedSha256: expectedSha256);
    }
}
