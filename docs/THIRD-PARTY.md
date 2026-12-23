# Thành phần đi kèm DBI.SoftPLC

Danh mục chính xác được tạo theo bản publish. Mở `Desktop\THIRD-PARTY-NOTICES.txt` và `Runtime\THIRD-PARTY-NOTICES.txt` để xem tên gói, phiên bản, tác giả và thông tin giấy phép. Ứng dụng PLC xuất ra có thông báo của Runtime trong thư mục chạy. Giữ các tệp này cùng `LICENSE.txt` khi phân phối lại.

| Thành phần | Vai trò và nguồn |
| --- | --- |
| .NET và WPF | Studio và Panel dùng WPF, các tiến trình đều tự chứa môi trường .NET win-x64. Giấy phép và thông báo từ runtime pack Microsoft tương ứng |
| Roslyn, RoslynPad và các gói NuGet của Studio | Soạn thảo, phân tích và biên dịch C#. Phiên bản lấy từ `*.deps.json` sau publish |
| [Codicons](https://github.com/microsoft/vscode-codicons/blob/main/LICENSE) | Bộ biểu tượng Microsoft theo CC BY 4.0. Giấy phép kèm thông báo Desktop |
| [Sharp7](https://github.com/fbarresi/Sharp7/blob/master/LICENSE) | Thư viện MIT cho kết nối Siemens thông qua DBI.Drivers.Siemens |
| [Inno Setup](https://jrsoftware.org/isinfo.php) | Công cụ tạo bộ cài trên máy build. Kiểm tra điều khoản áp dụng cho đơn vị sử dụng. Bộ SDK không kèm trình biên dịch ISCC |
| DBI.Drivers | Tám DLL DBI cung cấp từ repo riêng. Bản hiện hành lấy từ commit `efc89e0af2be67c15d5020296b1c4bfbeb4e32da`, nhận diện bản hiện hành bằng `libs\SHA256SUMS.txt` |
| Nhận diện DBI | Tệp nguồn `web/public/logo.svg` trong repo DBI, bản `b965433`. PNG và ICO hiệu chỉnh nền và góc tròn theo mẫu nhận diện được cung cấp |

`scripts\write-notices.ps1` đối chiếu các gói được publish với NuGet cache và các tệp lưu trong `build\notices`. Khi nâng cấp dependency, xem lại thông báo, điều khoản phân phối và kết quả build. Danh mục này không cấp quyền phân phối mã hoặc tài sản riêng của DBI.
