# DBI.SoftPLC

Bộ công cụ Windows x64 để viết chương trình điều khiển C#, chạy theo chu kỳ và quan sát I/O. **Studio** dùng WPF, **Runtime** chạy trong tiến trình riêng, **Builder** xuất chương trình bàn giao và **Panel** là giao diện vận hành của EXE đã xuất. Studio và Runtime giao tiếp qua Named Pipe cục bộ phiên bản 2 trong cùng tài khoản và cùng mức nâng quyền Windows.

> Đây là bộ điều khiển thời gian thực mềm. Windows có thể trễ chu kỳ. Chưa có chứng nhận an toàn chức năng. Bài thử mô phỏng và loopback không thay thế nghiệm thu trên thiết bị, liên động hoặc hệ thống dừng khẩn độc lập. Chỉ nạp mã và DLL đã tin cậy.

## Chạy ngay ứng dụng mẫu

Giải nén toàn bộ `DemoProject-PLC.zip` rồi mở **DemoProject-PLC.exe** hoặc cài **DemoProject-PLC-Setup.exe**. Trên máy chưa có dữ liệu, ứng dụng mở tại STOP. Chọn RUN và dùng tab **Tín hiệu** để thử các nút mô phỏng. F11 bật toàn màn hình, Esc trở lại cửa sổ. **Đóng cửa sổ vẫn để Runtime hoạt động.** Muốn kết thúc, chọn STOP, kiểm tra đầu ra rồi chọn **Thoát Runtime**.

Panel có thể dùng đồng thời với một Studio. Nếu cùng máy, mở gói PLC trước khi kết nối Studio. Nếu Studio đã mở Runtime dùng chung trên `DBI.Demo`, STOP và thoát hẳn Runtime đó trước. Hai phiên dùng cùng pipe nhưng có thư mục lưu dữ liệu riêng.

## Thử trên máy kỹ thuật

1. Mở `DBI.SoftPLC-Setup-1.0.1.exe` hoặc giải nén toàn bộ `DBI.SoftPLC-1.0.1-win-x64.zip` rồi mở `Desktop\DBI.Controller.Studio.exe`. Bản phát hành mang sẵn .NET. Giữ thư mục Runtime ngay cạnh Desktop.
2. Chọn dự án mẫu **DemoProject** trên trang đầu. Mẫu dùng Simulation, chu kỳ 20 ms, pipe `DBI.Demo`. Không cần nối PLC thật.
3. Build bằng **Ctrl+Shift+B**, kết nối Runtime, nhấn **F5** và kiểm tra STOP. Nhấn **F7** để [đối chiếu bản Build với Runtime](docs/STUDIO-USER-GUIDE.md#đối-chiếu-trước-khi-nạp). Chuyển RUN rồi thử `StartButton` và `SensorPart` theo [hướng dẫn Studio](docs/STUDIO-USER-GUIDE.md).
4. Dừng Runtime, xác nhận các ngõ ra rồi thoát. Đọc [quy trình vận hành](docs/OPERATIONS.md) trước khi cấu hình thiết bị thật.

### Lập trình và chẩn đoán

[Toolbox](docs/STUDIO-USER-GUIDE.md#dùng-khối-lệnh-trong-toolbox) hỗ trợ TON, TOF, TP, CTU, CTD, CTUD, R_TRIG, F_TRIG, RS và SR. Studio sinh khai báo và lời gọi C#, hiển thị tag tại dòng mã và [phân tích chu kỳ quét](docs/STUDIO-USER-GUIDE.md#kiểm-tra-mã-chu-kỳ-quét) khi Build. Nâng cấp dự án có truyền `deltaTimeMs` vào `Ton.Update` cần kiểm tra lại thời gian mô phỏng. Muốn dùng đồng hồ thực, gọi `_ton.Update(input)` trên thể hiện của timer.

## Build từ mã nguồn

Dùng Windows x64, .NET SDK có hỗ trợ `net10.0-windows` và định dạng solution `.slnx`, PowerShell và quyền khôi phục gói NuGet. Cài Inno Setup 6 hoặc 7 nếu muốn tạo bộ cài. Có thể đặt `DBI_ISCC` trỏ đến `ISCC.exe`. Bản đã build chạy độc lập với SDK.

```powershell
dotnet build DBI.Controller.slnx -c Release -warnaserror -m:4
dotnet test tests/DBI.Controller.Tests -c Release --no-build
dotnet run --project tests/DBI.Controller.VisualChecks -c Release
.\scripts\start-studio.ps1
```

```powershell
# Xuất SDK, Studio portable, bộ cài và các gói chạy và bản nguồn của DemoProject
.\scripts\build-studio-installer.ps1

# Máy không cài Inno Setup
.\scripts\build-studio-installer.ps1 -PortableOnly
```

`scripts\build-sdk.ps1` tạo riêng `artifacts\sdk`. Để tái sử dụng SDK đã build, thêm `-SdkDir .\artifacts\sdk` khi gọi script tạo bộ cài. Các tệp bàn giao nằm trong `artifacts\releases`. Bản `-PortableOnly` được ghi riêng vào `artifacts\portable`.

| Tệp | Mục đích |
| --- | --- |
| `DBI.SoftPLC-Setup-1.0.1.exe` | Cài Studio, Runtime, Builder, mẫu và tài liệu theo người dùng |
| `DBI.SoftPLC-1.0.1-win-x64.zip` | Giải nén và chạy trực tiếp Studio |
| `DemoProject-PLC-Setup.exe` | Cài cửa sổ vận hành, Runtime và mẫu băng tải trên máy chạy |
| `DemoProject-PLC.zip` | Giải nén cả gói rồi mở `DemoProject-PLC.exe` |
| `DemoProject.dbisrc` | Mã nguồn C# và cấu hình để khôi phục lại mẫu bằng Studio hoặc Builder |
| `DemoProject.dbiplc` | Chương trình đã biên dịch và cấu hình khởi tạo cho Runtime tương thích |
| `SHA256SUMS.txt` | SHA-256 của từng tệp phát hành |

Kiểm tra trọn gói sau khi build. Script đối chiếu bản băm, giải nén, chạy bộ cài ở chế độ thử tách biệt, mở Studio, build lại dự án và chạy ứng dụng mô phỏng trên kênh riêng. Trong thư mục thử, script còn kiểm tra việc từ chối DLL sai phiên bản, nối lại Panel, RETAIN, khóa bảo trì và đường truyền Modbus TCP tới PLC giả lập trên 127.0.0.1. Kịch bản kiểm tra xác nhận lệnh ghi 0 của hai ngõ ra sau STOP và sau khi PLC từ chối đọc cảm biến. Kịch bản còn mở một Runtime khác để kiểm tra [quyền ghi thiết bị](docs/OPERATIONS.md#quyền-ghi-thiết-bị) và xác minh dữ liệu chẩn đoán sau STOP. Báo cáo và ảnh được ghi dưới `artifacts`.

```powershell
.\scripts\test-release.ps1 -SoakSeconds 300
```

### Khai báo hàng loạt

Trong bảng tag, chọn **Xuất CSV** để lấy mẫu UTF-8. **Nhập CSV** kiểm tra địa chỉ trong toàn dự án và hiển thị thay đổi trước khi áp dụng vào bảng đang mở. Xem [hướng dẫn CSV](docs/STUDIO-USER-GUIDE.md#nhập-và-xuất-bảng-tag-csv).

### Xuất ứng dụng khác bằng Builder

```powershell
$base = (Resolve-Path .\artifacts\sdk).Path
& "$base\Desktop\DBI.Controller.Builder.exe" `
  "$base\Samples\DemoProject\DemoProject.dbiproj" "$base\Runtime" `
  .\day-chuyen.zip .\day-chuyen-setup.exe .\day-chuyen.dbiplc .\day-chuyen.dbisrc

# Khôi phục nguồn vào thư mục chưa tồn tại
& "$base\Desktop\DBI.Controller.Builder.exe" --restore .\day-chuyen.dbisrc .\day-chuyen-restored
```

Có thể chỉ định một hoặc nhiều đầu ra. Chỉ đầu ra bộ cài `.exe` cần Inno Setup. EXE trong ZIP dùng các DLL và `boot.dbiplc` đi kèm. Không tách riêng EXE khi bàn giao. Dùng **Ctrl+Shift+S** để [sao lưu bộ nguồn kỹ thuật](docs/STUDIO-USER-GUIDE.md#sao-lưu-và-khôi-phục-mã-nguồn) khi cần sửa mã sau bàn giao. Kiểm soát quyền truy cập tệp `.dbisrc` và sao lưu riêng dữ liệu Runtime.

### Quản lý driver

`libs\` chứa 8 DLL của DBI.Drivers gồm Core, Modbus, Delta.PLC, Omron, Siemens, McProtocol, Mitsubishi và Keyence cùng `SHA256SUMS.txt`. Adapter trong `Drivers\` chỉ tham chiếu DLL nội bộ của repo. Factory I/O dùng DLL Modbus. Mitsubishi FX5U và KEYENCE KV-8000 dùng API thanh ghi của DBI.Drivers, với cổng TCP khai báo theo cấu hình PLC. Simulation hoạt động cục bộ. Khi thay đổi giao thức, build repo DBI.Drivers riêng, chạy `.\scripts\sync-driver-libs.ps1 -Source ..\DBI.Drivers`, kiểm tra DLL và bản băm rồi chạy lại kiểm thử tích hợp. Build thường ngày chỉ cần repo này.

Xem [cơ sở thiết kế và tài liệu hãng](docs/PLATFORM-RESEARCH.md) cùng [thành phần đi kèm](docs/THIRD-PARTY.md). Các tài liệu BRIEF, DESIGN và specs ghi lại thiết kế ban đầu.
