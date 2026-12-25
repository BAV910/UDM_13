namespace UDM13.Client.Engine.Transport;

/// <summary>
/// 11 loại message chuẩn khớp bảng phân công giao thức của nhóm UDM_13.
/// </summary>
public enum EngineMessageType
{
    List,
    Start,
    Pause,
    Resume,
    Stop,
    FileInfo,
    Data,
    Done,
    Verify,
    Error,
    Session
}
