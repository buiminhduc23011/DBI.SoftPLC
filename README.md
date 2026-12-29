<p align="center">
  <img src="docs/images/hero.svg" alt="DBI.SoftPLC" width="100%">
</p>

<p align="center"><img alt="WPF · .NET 10" src="https://img.shields.io/badge/WPF%20·%20.NET%2010-512BD4?style=for-the-badge&logo=dotnet&logoColor=white"> <img alt="Windows x64" src="https://img.shields.io/badge/Windows%20x64-0078D4?style=for-the-badge&logo=windows&logoColor=white"> <img alt="C# SoftPLC" src="https://img.shields.io/badge/C#%20SoftPLC-0B1F4B?style=for-the-badge"> <img alt="Modbus · S7 · MC" src="https://img.shields.io/badge/Modbus%20·%20S7%20·%20MC-F59E0B?style=for-the-badge"></p>

---

# DBI.SoftPLC

**Bộ công cụ SoftPLC trên Windows: lập trình điều khiển bằng C#, chạy chu kỳ quét thời gian thực mềm, quan sát I/O trực tiếp và đóng gói chương trình bàn giao cho máy vận hành.**

DBI.SoftPLC gồm bốn thành phần phối hợp:

- **Studio** (WPF) — IDE kỹ thuật với cây dự án, bảng tag, trình soạn C# có IntelliSense, Toolbox khối lệnh, build và nạp xuống Runtime.
- **Runtime** — tiến trình chạy độc lập, thực thi chương trình theo chu kỳ, giao tiếp thiết bị, lưu dữ liệu và phục vụ Panel/Studio qua Named Pipe cục bộ.
- **Builder** — xuất dự án thành gói bàn giao (ZIP, bộ cài EXE, chương trình `.dbiplc`, bộ nguồn `.dbisrc`).
- **Panel** — giao diện vận hành gọn nhẹ cho ứng dụng đã xuất: RUN/STOP, tín hiệu, thiết bị, nhật ký.

## Giao diện

<p align="center"><img src="docs/images/softplc-editor.png" alt="DBI.SoftPLC Studio — trình soạn C# và bảng tag" width="100%"></p>

<p align="center"><em>DBI.SoftPLC Studio — trình soạn C# và bảng tag</em></p>

<p align="center"><img src="docs/images/softplc-dashboard.png" alt="DBI.SoftPLC Panel — bảng vận hành" width="100%"></p>

<p align="center"><em>DBI.SoftPLC Panel — bảng vận hành</em></p>

<p align="center"><img src="docs/images/softplc-panel.png" alt="DBI.SoftPLC — đồ thị tín hiệu và nhật ký" width="100%"></p>

<p align="center"><em>DBI.SoftPLC — đồ thị tín hiệu và nhật ký</em></p>

## Tính năng nổi bật

### Lập trình và chẩn đoán trong Studio

- Dự án `.dbiproj` gồm khối chương trình C# kế thừa `ControllerProgram` (`OnStart`, `Execute`, `OnStop`), bảng tag sinh `IO.g.cs`, IntelliSense và Roslyn compiler.
- **Toolbox khối lệnh**: TON, TOF, TP, CTU, CTD, CTUD, R_TRIG, F_TRIG, RS, SR — sinh khai báo và lời gọi C# tự động.
- Hiển thị tag ngay tại dòng mã, phân tích chu kỳ quét khi Build, đối chiếu bản Build với Runtime trước khi nạp (`F7`).
- Nhập/xuất bảng tag CSV có xem trước thay đổi; sao lưu và khôi phục bộ nguồn kỹ thuật; báo cáo chẩn đoán sau sự cố.

### Runtime và mô phỏng

- Chu kỳ quét cấu hình theo ms (mẫu mặc định 20 ms), hỗ trợ nhiều task; lịch sử chu kỳ, thống kê jitter, phát hiện quá hạn.
- Chế độ **Simulation** chạy không cần PLC; Panel chỉ đổi được input Bool khi gói đang RUN; ghi/Force kỹ thuật thực hiện qua Studio.
- **RUN / STOP** an toàn: STOP đưa ngõ ra về 0, xóa Force, giữ hoặc khôi phục RETAIN theo cấu hình; khóa bảo trì ngăn ghi từ nhiều Runtime.
- **Đồ thị tín hiệu**, Watch table, Force I/O, báo cáo chẩn đoán và hồ sơ chạy.
- Kiểm tra SHA-256 tệp phát hành và DLL trước khi khởi động; từ chối bộ dữ liệu hoặc DLL bị thay đổi.

### Giao tiếp thiết bị

- **Modbus TCP/RTU** (bao gồm kết nối tới Factory I/O), **Siemens S7**, **Mitsubishi FX5U** (MC Protocol), **Keyence KV-8000**, **Omron**, **Delta.PLC** và driver **Simulation**.
- Adapter dùng chung thư viện `DBI.Drivers` (Core, Modbus, Delta.PLC, Omron, Siemens, McProtocol, Mitsubishi, Keyence); có thể đồng bộ DLL từ repo DBI.Drivers.

### Đóng gói và bàn giao

- Xuất ZIP portable, bộ cài Inno Setup, tệp `.dbiplc` cho Runtime tương thích và `.dbisrc` để khôi phục mã nguồn.
- Ứng dụng mẫu **DemoProject** (băng tải mô phỏng) kèm sẵn bộ cài, ZIP chạy ngay và mã nguồn.
- Panel hỗ trợ toàn màn hình (`F11`, `--kiosk`), tùy chọn `--no-autostart`; đóng cửa sổ vẫn để Runtime chạy nếu chưa STOP/Thoát Runtime.

## Chạy nhanh ứng dụng mẫu

Giải nén `DemoProject-PLC.zip` rồi mở **DemoProject-PLC.exe**, hoặc cài `DemoProject-PLC-Setup.exe`. Ứng dụng mở ở trạng thái STOP; chọn RUN và dùng tab **Tín hiệu** để thử các nút mô phỏng băng tải. Muốn kết thúc: chọn STOP, kiểm tra ngõ ra rồi chọn **Thoát Runtime**.

Với Studio: mở `DBI.SoftPLC-Setup-1.0.1.exe` hoặc giải nén bản ZIP rồi chạy `Desktop\DBI.Controller.Studio.exe`, chọn dự án mẫu **DemoProject**, build bằng `Ctrl+Shift+B`, kết nối Runtime và nạp bằng `F5`.

## Build từ mã nguồn

Yêu cầu Windows x64, .NET SDK hỗ trợ `net10.0-windows` và solution `.slnx`, PowerShell, quyền khôi phục NuGet; Inno Setup 6/7 nếu cần tạo bộ cài (hoặc đặt `DBI_ISCC`).

```powershell
dotnet build DBI.Controller.slnx -c Release -warnaserror -m:4
dotnet test tests/DBI.Controller.Tests -c Release --no-build
dotnet run --project tests/DBI.Controller.VisualChecks -c Release
.\scripts\start-studio.ps1
```

Xuất đầy đủ SDK, Studio portable, bộ cài và các gói DemoProject:

```powershell
.\scripts\build-studio-installer.ps1
# Máy không cài Inno Setup
.\scripts\build-studio-installer.ps1 -PortableOnly
```

Các tệp bàn giao nằm trong `artifacts\releases` (bản portable ghi vào `artifacts\portable`):

| Tệp | Mục đích |
| --- | --- |
| `DBI.SoftPLC-Setup-1.0.1.exe` | Cài Studio, Runtime, Builder, mẫu và tài liệu theo người dùng |
| `DBI.SoftPLC-1.0.1-win-x64.zip` | Giải nén chạy trực tiếp Studio |
| `DemoProject-PLC-Setup.exe` | Cài cửa sổ vận hành, Runtime và mẫu băng tải |
| `DemoProject-PLC.zip` | Gói chạy ngay của ứng dụng mẫu |
| `DemoProject.dbisrc` / `DemoProject.dbiplc` | Nguồn khôi phục và chương trình đã biên dịch |
| `SHA256SUMS.txt` | Băm SHA-256 của từng tệp phát hành |

## Tài liệu

- [Hướng dẫn sử dụng Studio](docs/STUDIO-USER-GUIDE.md)
- [Vận hành trên Windows](docs/OPERATIONS.md)
- [Nghiên cứu nền tảng điều khiển](docs/PLATFORM-RESEARCH.md)
- [Thành phần bên thứ ba](docs/THIRD-PARTY.md)

> **Lưu ý an toàn:** đây là bộ điều khiển thời gian thực mềm; Windows có thể trễ chu kỳ. Sản phẩm chưa có chứng nhận an toàn chức năng và không thay thế mạch bảo vệ, dừng khẩn hay liên động an toàn độc lập. Chỉ nạp mã và DLL đã tin cậy.

---

<p align="center"><img src="docs/images/dbi-logo.png" alt="DBI" height="36"> <strong>DBI</strong> · <a href="https://dbivn.com">dbivn.com</a></p>
