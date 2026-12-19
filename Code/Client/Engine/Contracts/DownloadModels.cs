namespace UDM13.Client.Engine.Contracts;

public sealed record DownloadRequest(
    string ServerHost,
    int ServerPort,
    string RemoteFileName,
    string SaveDirectory,
    string? LocalFileName = null);

public sealed record ExistingFileConflictInfo(
    string DestinationPath,
    string SuggestedRenamedPath,
    long ExistingFileSizeBytes);

public sealed record DestinationResolutionResult(
    bool IsApproved,
    string FinalDestinationPath,
    bool OverwriteConfirmed,
    ExistingFileAction? SelectedAction);

public sealed record DownloadProgressInfo(
    string RemoteFileName,
    long BytesDownloaded,
    long TotalBytes,
    double Percentage,
    double BytesPerSecond,
    DownloadState State);

public sealed record ResumableDownloadInfo(
    string SessionId,
    string RemoteFileName,
    string DestinationPath,
    string TempPartPath,
    string MetaFilePath,
    long DownloadedOffset,
    long TotalBytes,
    string ServerHost,
    int ServerPort,
    DateTime UpdatedAtUtc);

public sealed record DownloadStateChangedEventArgs(
    DownloadState OldState,
    DownloadState NewState,
    string? Message = null);

public sealed record DownloadErrorInfo(
    string ErrorCode,
    string Message,
    bool TempFilesPreserved);

public sealed record FileHashInfo(
    string FilePath,
    long FileSizeBytes,
    string Sha256Hex);

public sealed record IntegrityVerificationResult(
    bool IsValid,
    bool SizeMatches,
    bool ChecksumMatches,
    long ActualSizeBytes,
    long ExpectedSizeBytes,
    string ActualSha256,
    string ExpectedSha256,
    string Message);
