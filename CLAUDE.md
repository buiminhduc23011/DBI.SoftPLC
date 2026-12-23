# DBI.SoftPLC — Hướng dẫn cho AI agent

**Soft PLC Runtime viết bằng C#/.NET** — thay Ladder/ST bằng C# thuần, chu kỳ quét mặc định 20 ms, thời gian thực mềm trên Windows.

---

## 🚦 Bắt đầu phiên làm việc mới — đọc theo thứ tự này

1. **`.claude/rules/session.json`** — đang làm tới đâu
2. **`plans/260726-2316-dbi-studio-tia-ide/plan.md`** — kế hoạch đang chạy (DBI.Studio)
3. Phase file tương ứng `phase-XX-*.md` — chỉ đọc phase đang làm, đừng nạp hết
4. `.claude/rules/session_log.txt` — 20 dòng cuối

Tài liệu nền (chỉ đọc khi cần): [docs/BRIEF.md](docs/BRIEF.md) · [docs/DESIGN.md](docs/DESIGN.md) · [docs/BRIEF-STUDIO.md](docs/BRIEF-STUDIO.md) · [docs/DESIGN-STUDIO.md](docs/DESIGN-STUDIO.md)

---

## ⚙️ Điều kiện tiên quyết — kiểm tra TRƯỚC khi code

```powershell
Get-Content .\libs\SHA256SUMS.txt
dotnet build DBI.Controller.slnx -c Release -warnaserror -m:4
dotnet test tests/DBI.Controller.Tests -c Release --no-build
```

Các adapter dùng DLL trong `libs\`. Chỉ cần repo DBI.Drivers khi thay đổi client giao thức. Dùng `.\scripts\sync-driver-libs.ps1 -Source ..\DBI.Drivers` để cập nhật DLL và SHA-256. Xem [README](README.md) và [vận hành](docs/OPERATIONS.md).

---

## Cấu trúc

Mặc định **net10.0**. Studio, Panel và các bài kiểm thử WPF dùng **net10.0-windows**.

| Project | Vai trò |
|---|---|
| `DBI.Controller.Core` | `IMemoryImage`, `IDriver`, `MemorySnapshot`, `TagRoute`, `DeviceSpec` |
| `DBI.Controller.SDK` | `ControllerProgram`, `IOContainer`, Primitives (Ton/Tof/Tp/CTU/CTD/Edge) |
| `DBI.Controller.Protocol` | Contract IPC Studio ↔ Runtime. **Không** tham chiếu Runtime/Studio |
| `DBI.Controller.Builder` | CLI để build, khôi phục nguồn và xuất ZIP, gói boot, EXE cài đặt |
| `DBI.Controller.Panel` | Giao diện vận hành độc lập trong ZIP/EXE xuất ra. Kết nối kênh IPC giới hạn, vòng quét chạy trong tiến trình Runtime |
| `DBI.Controller.Runtime` | `RuntimeHost`, `IpcServer`, `ScanEngine`, `DriverManager`, `SafetyCatch` |
| `DBI.Controller.Studio.Core` | Mô hình project, `ProjectService`, validation — **không** phụ thuộc WPF |
| `DBI.Controller.Studio` | WPF IDE kiểu TIA Portal |
| `Drivers/*` | Adapter bọc `DBI.Drivers` |

---

## Quy tắc bất di bất dịch

1. **Driver chỉ được bọc core client từ `DBI.Drivers`.** Cần giao thức mới → viết ở repo `DBI.Drivers` trước, **không** viết giao thức trong repo này.
2. **Không làm gì phá chu kỳ scan 20ms.** Không chạy việc nặng trên scan thread. Không để UI/GC ảnh hưởng Runtime.
3. **Runtime chạy tiến trình riêng** (ADR-001). Studio **không** được `ProjectReference` tới `DBI.Controller.Runtime` sau phase-03.
4. **Đóng gói:** driver DLL đi kèm **Runtime**, không phải Studio.
5. **Roslyn ghim 5.3.0** — `RoslynPad` phụ thuộc đúng version này. Nâng lên sẽ sinh cảnh báo NU1608 và nạp assembly lệch nhau.

---

## ⚠️ Bẫy đã biết trong code hiện tại

| # | Bẫy | Trạng thái |
|---|---|---|
| B-1 | `IOContainer : DynamicObject`, `TryGetMember` **luôn** gọi `GetBool` | ✅ phase-00 gỡ. `IOContainer` là `partial class`, phase-06 sinh property mạnh kiểu. |
| B-2 | 5 driver ép kiểu `is not MemorySnapshot` rồi **im lặng return** khi hỏng | ✅ phase-00 gỡ. API thô lên `IMemoryImage`; test quét metadata canh không tái phát. |
| B-3 | `_intValues`/`_floatValues` **không** double-buffer | ✅ phase-00 gỡ. |
| B-4 | `Program.Main` **không bao giờ** gọi `SetProgram()`/`Start()` | ✅ phase-02 gỡ. `RuntimeHost` + `IpcServer`. |
| B-5 | Không có bảng định tuyến tag→device | ✅ phase-02 gỡ. `TagRoutingTable`, mỗi driver chỉ nhận route của mình. |
| B-6 | Bool, Int và Real | Đã bổ sung theo từng vùng nhớ. Xem bảng địa chỉ trong [OPERATIONS](docs/OPERATIONS.md). |

### Ba điều dễ vấp, đã có test canh

1. **Output không được hoán đổi tham chiếu.** Chỉ input double-buffer bằng `Interlocked.Exchange`. Output là trạng thái *giữ* (latch) — hoán đổi sẽ làm băng tải tự tắt sau một chu kỳ.
2. **`ProtocolJson` phải là camelCase.** Client phân biệt response với push bằng cách dò `requestId` trên `JsonDocument`, phép dò đó phân biệt hoa/thường. Đổi chính sách đặt tên là **mọi lệnh treo vô hạn, không exception**.
3. **`HighResolutionTimerScope` phải bọc vòng scan.** Không có nó, `Thread.Sleep` bị chặn ở độ phân giải timer ~15.6ms của Windows và jitter lên ~6ms.

---

## An toàn máy móc — không thoả hiệp

Đây là phần mềm điều khiển máy công nghiệp. Hai chỗ có thể gây tai nạn vật lý:

- **Force I/O** (phase-11) — ghi đè tín hiệu thật. Dialog xác nhận có checkbox bắt buộc, **không** có "đừng hỏi lại". Fault → xoá sạch force. Ghi hoặc Force thực hiện ở ranh giới vòng quét. Giữ kiểm tra RunId và mã phiên bản khi thay đổi IPC.
- **Autostart** (ADR-005) — máy tự chạy sau mất điện. Hai chốt chặn: không tự chạy sau Fault; tệp phanh tay `.norun`.

Khi sửa hai vùng này: **an toàn thắng tiện lợi**, luôn luôn.

---

## Lệnh hay dùng

```powershell
dotnet build DBI.Controller.slnx --nologo
dotnet test  DBI.Controller.slnx --nologo
dotnet run --project src\DBI.Controller.Studio
dotnet run --project src\DBI.Controller.Runtime
```
