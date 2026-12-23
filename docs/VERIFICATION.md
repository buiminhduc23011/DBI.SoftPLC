# DBI.SoftPLC 1.0.0 · Biên bản kiểm tra phần mềm

Ngày 23/12/2026 trên máy phát triển Windows x64 10.0.26300, .NET SDK 11.0.101, đích .NET 10. Chương trình DemoProject có mã `DAF31651D38817072DD1FFBED5AC69FD8B1A0A36D823329B1DF095B3B2329D2F`. Mã này đại diện chương trình và cấu hình. Dùng SHA-256 của từng tệp trong `artifacts/releases/SHA256SUMS.txt` để nhận diện đúng bản Studio và Panel đã sửa thanh menu.

## Kết quả

- Build Debug và Release với `-warnaserror`, 0 lỗi và 0 cảnh báo. Bản sao tách biệt có 280 tệp đầu vào, gồm 8 DLL trong `libs`, build thành công và chạy 586/586 kiểm thử. Trong quá trình kiểm tra, đã sửa bài thử giám sát song song để chờ luồng quan sát xác nhận đủ 8 lượt RUN trước khi kết thúc từng lượt.
- 87 bước kiểm tra WPF, tệp ghi lỗi binding rỗng. Kiểm tra biểu tượng trên thanh tiêu đề, hàng menu bắt đầu bằng Dự án, giao diện sáng và tối, nạp, so sánh phiên bản, đồ thị, Force, mô phỏng, CSV, khôi phục dự án, chèn lệnh từ Toolbox, Undo và Redo.
- Hai bộ cài Inno Setup chạy ở chế độ thử trong thư mục tạm. Kiểm tra dữ liệu cài và ZIP theo cùng danh sách SHA-256 gồm 1.096 tệp SDK và 271 tệp chương trình, chưa tính bản kê. Thử từ chối thay thế tệp thực thi đang được dùng. Chưa thử nâng cấp hồ sơ người dùng ở nhà máy.
- Studio đã đóng gói mở mẫu và Build. Builder khôi phục `DemoProject.dbisrc` và tạo `.dbiplc` khớp từng byte. Panel và Runtime từ chối bộ thử có DLL bị thay đổi. Khi chạy bình thường, thử mở đồng thời Studio và Panel, nối lại, STOP, RETAIN, khởi động lại, khóa `.norun` và báo cáo 2.048 chu kỳ có ẩn nội dung nhật ký.
- Kiểm thử client sử dụng các DLL thật với dữ liệu mẫu và giao thức trên máy cục bộ. Hai tiến trình Runtime đã phát hành cùng trỏ đến một PLC Modbus TCP mô phỏng trên 127.0.0.1. Runtime thứ hai bị chặn trước khi mở TCP. PLC mô phỏng xác nhận hai ngõ ra về 0 sau STOP và sau khi trả về lỗi đọc. Reset trả Runtime về STOP.
- Bài đo riêng 60 giây với truy vấn trạng thái, thay đổi tín hiệu và đẩy dữ liệu đồng thời đạt ngưỡng jitter trung bình dưới 2 ms và tối đa dưới 20 ms trong lần thử đó.

## Đo chu kỳ Simulation

| Gói | Giây | Số mẫu | Đổi mức | Quét max (ms) | Jitter P99 (ms) | Jitter max (ms) | Quá hạn | Mốc lỡ |
| --- | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: |
| Bản bàn giao | 120,6 | 6.025 | 30 | 0,484 | 0,692 | 10,148 | 0 | 0 |
| Trước khi sửa thanh menu | 360,5 | 18.019 | 90 | 0,741 | 0,234 | 75,386 | 0 | 3 |
| Trước khi cập nhật SDK và khóa ghi | 3.600,5 | 180.018 | 900 | 1,928 | 0,514 | 26,924 | 0 | 2 |

Ba lượt độc lập đặt chu kỳ 20 ms, với tải nền khác nhau. Hai lượt đầu dùng cùng chương trình và Runtime. Trong gói Demo, chỉ `DBI.Controller.Panel.dll` và bản kê băm khác nhau giữa hai lượt đó. Lượt một giờ ở bản trước dùng chương trình `D6AF9B1C085E`. Thời gian quét đo phần xử lý. Jitter là độ lệch khoảng cách giữa hai mốc bắt đầu so với 20 ms. Windows có thể lên lịch muộn dù thời gian xử lý nhỏ. Các số đo không xác nhận độ trễ I/O vật lý hay giới hạn thời gian cho máy khác.

## Tái kiểm tra

Chạy từ thư mục gốc theo [hướng dẫn build](../README.md#build-từ-mã-nguồn). Kiểm tra bản vừa đóng gói bằng `.\scripts\test-release.ps1 -SoakSeconds 120`. Có thể tăng lên 3.600 giây hoặc thời lượng phù hợp máy đích. Script dùng cổng cục bộ ngẫu nhiên cho Modbus, dữ liệu thử riêng và không kết nối thiết bị nhà máy. Lưu riêng `artifacts/verification/soak.json` và ảnh `artifacts/screenshots` trước khi chạy lượt mới.

## Điều kiện đưa lên máy

Các EXE chưa ký Authenticode. Phân phối từ nguồn có kiểm soát và xác minh bản băm. Đây là phần mềm thời gian thực mềm trên Windows, chưa được chứng nhận an toàn chức năng. Chưa thử PLC thật, mất nguồn thực, thời gian đáp ứng cơ cấu, mạch dừng khẩn hoặc liên động của máy. Thực hiện [kiểm tra tại hiện trường](OPERATIONS.md#biên-bản-nghiệm-thu-tối-thiểu) trước khi quyết định vận hành.
