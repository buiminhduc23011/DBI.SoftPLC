# DBI.Drivers

Các DLL Release `net8.0` được build từ [DBI.Drivers tại efc89e0](https://github.com/buiminhduc23011/DBI.Drivers/tree/efc89e0af2be67c15d5020296b1c4bfbeb4e32da) của DBI. Adapter tham chiếu các tệp này và đóng gói chúng cùng Runtime. NuGet phục hồi `System.IO.Ports` cho Modbus và Delta, `Sharp7` cho Siemens.

| DLL trong `libs` | Sử dụng |
| --- | --- |
| `DBI.Drivers.Modbus.dll` | Modbus TCP và Factory I/O |
| `DBI.Drivers.Delta.PLC.dll` | Delta PLC |
| `DBI.Drivers.Omron.dll` | Omron FINS TCP |
| `DBI.Drivers.Siemens.dll` | Siemens S7 |
| `DBI.Drivers.Core.dll` | API thanh ghi chung |
| `DBI.Drivers.McProtocol.dll`, `DBI.Drivers.Mitsubishi.dll` | Mitsubishi FX5U, SLMP 3E binary TCP |
| `DBI.Drivers.Keyence.dll` | KEYENCE KV-8000, Host Link TCP |

Để cập nhật, chạy `.\scripts\sync-driver-libs.ps1 -Source ..\DBI.Drivers`, ghi nhận phiên bản nguồn ở đây, kiểm tra thay đổi API, chạy bộ kiểm thử và lưu cả DLL lẫn `SHA256SUMS.txt`. Build, cài và sử dụng SoftPLC đều độc lập với repo driver.
