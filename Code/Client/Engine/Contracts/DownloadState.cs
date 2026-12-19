namespace UDM13.Client.Engine.Contracts;

/// <summary>
/// Vòng đời trạng thái phiên tải của Client Download Engine.
/// </summary>
public enum DownloadState
{
    Idle,
    Connecting,
    Downloading,
    Paused,
    Reconnecting,
    Verifying,
    Done,
    Failed
}

/// <summary>
/// Quyết định của người dùng khi file đích đã tồn tại trên đĩa.
/// </summary>
public enum ExistingFileAction
{
    Overwrite,
    Rename,
    Cancel
}

/// <summary>
/// Quyết định của người dùng khi bấm Stop đối với file tạm (.part và .meta).
/// </summary>
public enum StopTempFileAction
{
    KeepTempFiles,
    DeleteTempFiles
}
