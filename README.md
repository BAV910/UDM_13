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
| **Video demo** | _(chưa có, cập nhật link YouTube Public/Unlisted tại đây)_ |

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

## 4. Công nghệ sử dụng

| Công nghệ | Vai trò |
|---|---|
| C# | Ngôn ngữ lập trình chính |
| Windows Forms | Giao diện người dùng (Client) |
| TCP socket (`System.Net.Sockets`) | Giao tiếp mạng Client – Server |
| `System.Text.Json` | Mã hóa message (header JSON) |
| `System.Security.Cryptography` | Tính SHA-256 kiểm tra toàn vẹn |
| GitHub | Quản lý mã nguồn và làm việc nhóm |

## 5. Kiến trúc và protocol

**Mô hình**: Client – Server qua TCP. Server xử lý nhiều Client cùng lúc (mỗi Client một tác vụ riêng). IP, port và các tham số mạng được đọc từ file cấu hình, không hard-code.

**Cấu trúc message**: 4 byte độ dài (big-endian) + JSON header, sau đó là dữ liệu nhị phân nếu có.

| Message | Hướng | Ý nghĩa |
|---|---|---|
| `LIST` | Client → Server | Lấy danh sách file |
| `START {file, offset}` | Client → Server | Bắt đầu hoặc tiếp tục tải từ `offset` |
| `PAUSE` / `RESUME` / `STOP` | Client → Server | Điều khiển phiên tải |
| `FILE_INFO {size, sha256}` | Server → Client | Thông tin file |
| `DATA` | Server → Client | Từng khối dữ liệu của file |
| `VERIFY` | Hai chiều | Xác nhận kích thước/checksum khi hoàn tất |
| `SESSION {sessionId}` | Server → Client | Mã phiên để nối lại sau khi mất kết nối |
| `DONE` / `ERROR {code, msg}` | Server → Client | Kết thúc hoặc báo lỗi |

Server kiểm tra dữ liệu nhận từ Client trước khi xử lý (tên file hợp lệ, chống path traversal, `offset` không vượt quá kích thước file, lệnh hợp lệ) và trả về `ERROR` rõ ràng khi dữ liệu không hợp lệ.

Mô tả chi tiết quy trình thiết lập, duy trì và kết thúc kết nối xem trong báo cáo ở thư mục `DOCX/`.

## 6. Cấu trúc dự án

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

## 7. Thành viên nhóm

| STT   |   Họ và tên   |   GitHub(username)   |   MSSV   | 

| 1 | Vũ Bảo Anh | BAV910 | 070206012044 |

| 2 | Hà Huỳnh Gia Huy | huyhhg6995-droid | 079206036995 | 

| 3 | Mai Xuân Phong | phongmx5764-pixel | 038206025764 | 

| 4 | Lương Hữu Quốc | quocdh827748-creator | 082207007748 | 

| 5 | Hà Anh Tú | tuha0617-eng | 067206000617 | 

| 6 | Nguyễn Mạnh Tường | tuongramos | 086205008776 | 

Phân công chi tiết xem trong báo cáo ở thư mục `DOCX/`.

## 8. Tiến độ thực hiện

- [x] Tạo repository GitHub
- [x] Mời thành viên tham gia repository
- [ ] Phân tích yêu cầu đề tài
- [ ] Chốt protocol (message, port, định dạng)
- [ ] Thiết kế giao diện WinForms
- [ ] Xây dựng chức năng Server
- [ ] Xây dựng chức năng Client
- [ ] Triển khai Start/Stop/Pause/Resume
- [ ] Nối lại sau mất kết nối và kiểm tra toàn vẹn
- [ ] Kiểm thử và xử lý lỗi (functional test, stress test)
- [ ] Hoàn thiện báo cáo và slide thuyết trình
- [ ] Quay video demo và cập nhật link

## 9. Yêu cầu môi trường

Hệ điều hành: Windows 10/11
Visual Studio 2022 (workload **.NET desktop development**)
Hai chương trình có thể chạy trên cùng một máy (hai tiến trình riêng) hoặc trên hai máy trong cùng mạng

## 10. Cấu hình




## 11. Hướng dẫn chạy chương trình



## 12. Kiểm thử



## 13. Hạn chế của sản phẩm

