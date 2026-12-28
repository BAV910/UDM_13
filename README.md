# UDM_13 – Download file có Pause/Resume

## 1. Thông tin dự án

| Mục | Nội dung |
|---|---|
| **Mã đề tài** | UDM_13 |
| **Tên đề tài** | Download file có Pause/Resume |
| **Ngôn ngữ lập trình** | C#  |
| **Giao diện** | Windows Forms (WinForms) |
| **Mô hình** | Client – Server (TCP socket) |
| **Repository** | UDM_13 |
| **Video demo** |  |

## 2. Giới thiệu dự án

Ứng dụng GUI cho phép người dùng chọn và tải một file từ Server về máy Client. Ứng dụng hỗ trợ **Start, Stop, Pause, Resume** và có khả năng **phục hồi sau khi mất kết nối**: tiếp tục tải từ vị trí (offset) đã tải, không tải lại từ đầu.

Client và Server là **hai chương trình (tiến trình) riêng biệt**, giao tiếp qua mạng bằng TCP.

## 3. Chức năng chính

**Chọn file từ Server**: Client lấy danh sách file mà Server chia sẻ và cho người dùng chọn.

**Start**: bắt đầu tải file từ Server.

**Pause**: tạm dừng, giữ file tạm (`.part`) và offset đã tải (`.meta`).

**Resume**: tiếp tục tải từ offset đã lưu, không tải lại từ đầu.

**Stop**: hủy phiên tải, hỏi người dùng giữ hay xóa file tạm.

**Tự nối lại**: khi mất kết nối tạm thời, Client tự kết nối lại và tiếp tục phiên trong thời gian giới hạn do nhóm quy định.

**Không ghi đè file đã tồn tại** khi chưa có xác nhận của người dùng.

**Kiểm tra toàn vẹn**: khi tải xong, Client và Server cùng kiểm tra kích thước và checksum (SHA-256).

**Hiển thị trạng thái**: thanh tiến trình (Progress Bar), tốc độ tải, trạng thái (Connecting, Downloading, Paused, Reconnecting, Done, Failed).

**Xử lý lỗi**: Client hoặc Server ngắt kết nối đột ngột, dữ liệu không hợp lệ, timeout; một Client lỗi không làm Server hay Client khác dừng.

**Server log**: ghi thời gian, kết nối, ngắt kết nối, lỗi và thao tác chính (không ghi dữ liệu bí mật).



## 4. Kiến trúc và protocol
### 4.1. Kiến trúc hệ thống
UDM_13 được xây dựng theo mô hình Client–Server. Client và Server là hai tiến trình chạy độc lập, giao tiếp qua mạng thông qua TCP Socket trên nền tảng thống nhất C# (.NET 10). Cấu trúc mã nguồn được tách thành 4 thành phần chính nhằm phân tách trách nhiệm và hạn chế xung đột khi làm việc nhóm:

| Thành phần | Loại ứng dụng / Target | Trách nhiệm chính |
|---|---|---|
| `Code/Client` | Windows Forms (`net10.0-windows`) | Giao diện Desktop, hiển thị danh sách file và thực hiện Start, Pause, Resume, Stop. |
| `Code/Server` | Console App (`net10.0`) | Quản lý nhiều Client, Session, danh sách file, truyền dữ liệu, xác thực SHA-256 và ghi log. |
| `Code/Shared` | Class Library (`net10.0`) | Chứa MessageType, ProtocolMessage, FileItemDto, ErrorCode và FrameIO dùng chung. |
| `Code/LoadTester` | Console App (`net10.0`) | Giả lập nhiều Client để kiểm thử Stress Test và Performance Test. |

### 4.2. Communication Protocol

**Quy ước truyền thông**

| Thành phần | Quy ước thống nhất |
|---|---|
| Nền tảng phát triển | C# / .NET 10 |
| Giao thức vận chuyển | TCP Socket |
| Default Server IP | `127.0.0.1` |
| Default Server Port | `9000` |
| Control Message | JSON mã hóa UTF-8 |
| File Data | Binary (`byte[]`), không sử dụng Base64 |
| Kiểm tra toàn vẹn | FileSize và SHA-256 |

**Tham số cấu hình mặc định**

| Tham số cấu hình | Giá trị mặc định | Ý nghĩa |
|---|---:|---|
| `ConnectTimeoutMs` | 5000 ms | Thời gian chờ thiết lập kết nối TCP |
| `RecvTimeoutMs` | 10000 ms | Thời gian chờ nhận dữ liệu |
| `ReconnectMaxDurationSeconds` | 60 giây | Thời gian tối đa thử kết nối lại |
| `ReconnectIntervalSeconds` | 3 giây | Khoảng nghỉ giữa các lần thử kết nối |
| `SessionTtlSeconds` | 120 giây | Thời gian Server giữ trạng thái Session |
| `FileBufferSizeBytes / ChunkSize` | 65536 bytes (64 KB) | Kích thước khối đọc, ghi và truyền dữ liệu |
| `MetadataFlushIntervalBytes` | 1048576 bytes (1 MB) | Chu kỳ cập nhật Offset vào file `.meta` |
| `ProgressReportIntervalMs` | 150 ms | Chu kỳ cập nhật tiến trình và tốc độ tải lên GUI |

### 4.3. Message Types

**Danh sách Message Type**

| STT | Message Type | Hướng gửi | Mục đích |
|---:|---|---|---|
| 1 | `List` | Client ↔ Server | Client yêu cầu danh sách file; Server trả về danh sách file. |
| 2 | `Start` | Client → Server | Bắt đầu tải file theo FileName và Offset. |
| 3 | `Session` | Server → Client | Server cấp SessionId và thời gian giữ phiên. |
| 4 | `FileInfo` | Server → Client | Gửi thông tin FileName, FileSize, ChunkSize và Sha256. |
| 5 | `Data` | Server → Client | Truyền từng khối dữ liệu Binary kèm Offset. |
| 6 | `Pause` | Client → Server | Thông báo tạm dừng phiên tải kèm Offset đã lưu. |
| 7 | `Resume` | Client → Server | Yêu cầu tiếp tục tải từ Offset đã lưu. |
| 8 | `Stop` | Client → Server | Hủy phiên tải hiện tại. |
| 9 | `Done` | Server → Client | Thông báo đã truyền xong dữ liệu file. |
| 10 | `Verify` | Client ↔ Server | Kiểm tra tính toàn vẹn bằng FileSize và SHA-256. |
| 11 | `Error` | Server → Client | Thông báo lỗi kèm ErrorCode và Message. |

### 4.4. Message Structure

**Cấu trúc Protocol Message**

| STT | Field | Data Type | Mô tả |
|---:|---|---|---|
| 1 | `Type` | `EngineMessageType` | Loại Message. |
| 2 | `SessionId` | `string` | Mã định danh phiên tải. |
| 3 | `FileName` | `string` | Tên file trên Server. |
| 4 | `Offset` | `long` | Vị trí byte bắt đầu đọc hoặc ghi trong file. |
| 5 | `FileSize` | `long` | Tổng kích thước file. |
| 6 | `ChunkSize` | `int` | Kích thước khối dữ liệu. |
| 7 | `Payload` | `byte[]` | Nội dung dữ liệu Binary của gói Data. |
| 8 | `Sha256` | `string` | Giá trị băm SHA-256. |
| 9 | `IsValid` | `bool` | Kết quả kiểm tra tính toàn vẹn. |
| 10 | `ErrorCode` | `string` | Mã lỗi chuẩn hóa. |
| 11 | `Message` | `string` | Nội dung thông báo. |
| 12 | `SessionTtlSeconds` | `int` | Thời gian tồn tại của Session. |
| 13 | `Files` | `List<FileItemDto>` | Danh sách file trả về khi thực hiện lệnh List. |

**Cấu trúc FileItemDto**

| Field | Data Type | Mô tả |
|---|---|---|
| `FileName` | `string` | Tên file. |
| `FileSize` | `long` | Kích thước file tính bằng byte. |

### 4.5. Bộ mã lỗi chuẩn (ErrorCode)

**Danh sách mã lỗi**

| STT | ErrorCode | Điều kiện phát sinh và cách xử lý |
|---:|---|---|
| 1 | `FILE_NOT_FOUND` | File yêu cầu không tồn tại trong thư mục chia sẻ của Server. |
| 2 | `INVALID_PATH` | Tên file không hợp lệ hoặc cố tình truy cập ngoài thư mục chia sẻ. |
| 3 | `INVALID_OFFSET` | Offset âm hoặc lớn hơn kích thước file trên Server. |
| 4 | `INVALID_COMMAND` | Lệnh không hợp lệ, JSON sai định dạng hoặc Frame vượt kích thước cho phép. |
| 5 | `SESSION_EXPIRED` | Session đã hết thời gian tồn tại. Client có thể gửi Start với Offset đã lưu để tiếp tục tải. |
| 6 | `SESSION_NOT_FOUND` | Không tìm thấy Session tương ứng trên Server. |
| 7 | `CHECKSUM_MISMATCH` | Giá trị SHA-256 giữa Client và Server không khớp. |
| 8 | `SIZE_MISMATCH` | Kích thước file tạm `.part` không khớp với file gốc. |
| 9 | `SERVER_ERROR` | Lỗi xử lý nội bộ phía Server, không làm dừng toàn bộ Server hoặc ảnh hưởng Client khác. |

### 4.6. TCP Frame Format

**Cấu trúc Frame TCP**

| Thành phần | Kích thước | Mô tả |
|---|---:|---|
| `HeaderJsonLength` | 4 bytes | Độ dài phần Header JSON. |
| `PayloadBinaryLength` | 4 bytes | Độ dài phần Binary Payload. |
| `Header JSON` | Variable | Metadata điều khiển, mã hóa UTF-8. |
| `Binary Payload` | Variable | Dữ liệu file dạng Binary, chỉ có khi Type = Data. |

**Quy định giới hạn Frame**

| Thành phần | Quy định |
|---|---|
| Byte Order | Big-Endian |
| Header JSON | Không vượt quá 64 KB |
| Binary Payload | Không âm và không vượt quá 4 MB |
| Đọc dữ liệu | Sử dụng `Stream.ReadExactlyAsync` |
| Timeout | Áp dụng `RecvTimeoutMs` |
| Control Message | JSON UTF-8 |
| File Data | Binary thô (`byte[]`) |
### 4.7. Hiện trạng triển khai và Kế hoạch tích hợp
Hiện trạng thực tế trong mã nguồn: Phần Client Download Engine (STT 3 trong Code/Client/Engine/) đã hoàn thiện đầy đủ DownloadManager, DownloadStateMachine, DownloadSpeedTracker, DownloadConfig, DownloadMetadataStore, DownloadFileHandler, IntegrityChecker, IDownloadManager, IDownloadConnection, EngineProtocolMessage và EngineMessageType trên .NET 10 (build 0 warning, 40/40 kiểm thử tự động đạt). Các thành phần Code/Shared (ProtocolMessage, FileItemDto, FrameIO theo cấu trúc 2-Length-Prefix ở Mục 4.5), ClientConnection (STT 4), Code/Server (STT 1–2) và WinForms GUI trong Code/Client/UI/ (STT 5) sẽ bám sát tài liệu thống nhất này để triển khai và tích hợp ở Giai đoạn 4.


## 5. Cấu trúc dự án

```
UDM_13/
├── Code/
│   ├── Server/        # Chương trình Server (Console)
│   ├── Client/        # Chương trình Client (WinForms)
│   ├── Shared/        # Protocol, Messages, FrameIO dùng chung
│   └── LoadTester/    # Công cụ giả lập nhiều Client để stress test
├── DOCX/              # Báo cáo (Word)
├── Extra/
│   ├── Images/        # Ảnh minh chứng
│   ├── TestResults/   # Kết quả kiểm thử, log
│   └── Demo/          # Tài liệu, log liên quan demo
├── PPTX/              # Slide thuyết trình
├── .gitignore
└── README.md
```

## 6. Thành viên nhóm

| STT   |   Họ và tên   |   GitHub(username)   |   MSSV   | 

| 1 | Vũ Bảo Anh | BAV910 | 070206012044 |

| 2 | Hà Huỳnh Gia Huy | huyhhg6995-droid | 079206036995 | 

| 3 | Mai Xuân Phong | phongmx5764-pixel | 038206025764 | 

| 4 | Lương Hữu Quốc | quocdh827748-creator | 082207007748 | 

| 5 | Hà Anh Tú | tuha0617-eng | 067206000617 | 

| 6 | Nguyễn Mạnh Tường | tuongramos | 086205008776 | 


## 7. Tiến độ thực hiện

- [x] Tạo repository GitHub
- [x] Mời thành viên tham gia repository
- [x] Phân tích yêu cầu đề tài
- [x] Chốt protocol (message, port, định dạng)
- [ ] Thiết kế giao diện WinForms
- [ ] Xây dựng chức năng Server
- [ ] Xây dựng chức năng Client
- [ ] Triển khai Start/Stop/Pause/Resume
- [ ] Nối lại sau mất kết nối và kiểm tra toàn vẹn
- [ ] Kiểm thử và xử lý lỗi (functional test, stress test)
- [ ] Hoàn thiện báo cáo và slide thuyết trình
- [ ] Quay video demo và cập nhật link

## 8. Yêu cầu môi trường



## 9. Cấu hình




## 10. Hướng dẫn chạy chương trình



## 11. Kiểm thử




