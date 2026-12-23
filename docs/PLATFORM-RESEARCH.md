# Nghiên cứu nền tảng điều khiển và lựa chọn cho DBI.SoftPLC

Mục tiêu là giúp người vận hành trả lời bốn câu hỏi khi bàn giao máy. Chương trình nào đang chạy, chu kỳ có trễ không, dữ liệu I/O còn mới không và làm sao quay lại bản trước khi có sự cố?

## Beckhoff TwinCAT 3

[TwinCAT 3 PLC TC1200](https://www.beckhoff.com/en-en/products/automation/twincat/tcxxxx-twincat-3-base/tc1200.html) hỗ trợ quy trình lập trình PLC theo IEC 61131-3. [Cấu hình Task](https://infosys.beckhoff.com/content/1033/tc3_system/5210416139.html) cho phép đặt chu kỳ và cảnh báo quá thời gian. [TE1010 Realtime Monitor](https://www.beckhoff.com/en-en/products/automation/twincat/texxxx-twincat-3-engineering/te1010.html) cung cấp góc nhìn theo thời gian khi phân tích hoạt động hệ thống.

**Quyết định**. Duy trì một tác vụ C# tuần hoàn. Runtime tính mốc bắt đầu kế tiếp từ lịch tuyệt đối, đếm số mốc đã bỏ qua và đo độ lệch giữa hai lần bắt đầu. Bộ đệm vòng lưu 2.048 chu kỳ hoàn tất. Studio có thể lấy lại nhiều mẫu sau một lần vẽ, tạm dừng đồ thị, xem P95, xuất CSV và đối chiếu mốc trễ với nhật ký. Xem `ScanEngine`, `CycleHistory` và `ControllerDashboardViewModel`.

[TE1300 TwinCAT 3 Scope View Professional](https://www.beckhoff.com/en-en/products/automation/twincat/texxxx-twincat-3-engineering/te1300.html) có ghi tín hiệu theo điều kiện kích hoạt. Trong DBI.SoftPLC, `SignalRecorder` thu đồng bộ với một tác vụ quét, có bộ đệm giới hạn, chế độ cạnh lên hoặc cạnh xuống và phần dữ liệu trước kích hoạt. Studio đọc lại nhiều mẫu cùng lúc để tách nhịp vẽ khỏi nhịp quét. Dấu Force và số chu kỳ trong CSV giúp tái hiện nguyên nhân chuyển trạng thái ở băng tải mẫu.

Trên Windows hỗ trợ, vòng quét dùng [CreateWaitableTimerExW](https://learn.microsoft.com/en-us/windows/win32/api/synchapi/nf-synchapi-createwaitabletimerexw) với cờ độ phân giải cao, đặt hạn từng lần bằng [SetWaitableTimerEx](https://learn.microsoft.com/en-us/windows/win32/api/synchapi/nf-synchapi-setwaitabletimerex). Luồng có thể thức ngay khi STOP và chỉ bận chờ ở cuối khoảng thời gian. Khi hệ thống không cấp timer, dùng cơ chế chờ dự phòng. Microsoft ghi nhận [timeBeginPeriod](https://learn.microsoft.com/en-us/windows/win32/api/timeapi/nf-timeapi-timebeginperiod) có giới hạn khi tiến trình ở nền.

**Phạm vi**. Cửa sổ thống kê ở 20 ms tương ứng khoảng 41 giây nếu không trễ. Khi cần phân tích sự cố dài hơn, lưu CSV và nhật ký trước khi mất mẫu. Số đo này phản ánh tác vụ SoftPLC, chưa bao gồm toàn bộ độ trễ thiết bị đến cơ cấu chấp hành. Chưa hỗ trợ điều phối đa tác vụ thời gian thực, EtherCAT Distributed Clocks hoặc môi trường IEC 61131-3 của TwinCAT.

## CODESYS Control

[CODESYS Control Win SL](https://store.codesys.com/en/codesys-control-win-sl-1.html) phân loại Runtime Windows ở mức thời gian thực mềm. Tài liệu [Task](https://content.helpme-codesys.com/en/CODESYS%20Development%20System/_cds_f_reference_task.html) mô tả việc theo dõi thời gian thực thi và tình huống tác vụ không khởi chạy đúng hạn (Omitted Cycle). [Force Values](https://content.helpme-codesys.com/en/CODESYS%20Development%20System/_cds_cmd_force_values.html) cảnh báo rủi ro khi ép giá trị. [Create Boot Application](https://content.helpme-codesys.com/en/CODESYS%20Development%20System/_cds_cmd_create_boot_application.html) phân biệt chương trình khởi động với mã nguồn đang chỉnh sửa.

Watchdog giám sát cả số chu kỳ liên tiếp vượt ngưỡng và một chu kỳ quá dài. Một luồng độc lập có thể báo lỗi khi `Execute` bị kẹt. Giới hạn chờ bắt đầu lượt kế tiếp bằng giá trị lớn hơn giữa hai chu kỳ danh định và thời gian watchdog nhân độ nhạy. Chính luồng scan kiểm tra lại hạn này trước khi đọc I/O, kể cả khi Windows cho luồng này chạy lại trước luồng watchdog. Studio tách thao tác nạp ở STOP, nạp và chạy, ghi một lần, mô phỏng đầu vào và Force. Gói `.dbiplc` chứa assembly, tuyến tag, danh sách thiết bị, cấu hình và mã kiểm tra. Runtime lưu bản nạp trước để khôi phục ở STOP. Xem `RuntimeHost`, `DeploymentStore`, `DeploymentBundle` và `ControllerPackageBuilder`.

Tài liệu [Write Values](https://content.helpme-codesys.com/en/CODESYS%20Development%20System/_cds_cmd_write_values.html) mô tả thao tác ghi một lần ở đầu chu kỳ kế tiếp. DBI.SoftPLC chốt yêu cầu ghi và Force ở ranh giới này. Gỡ tất cả kiểm tra giá trị đã xác nhận rồi áp dụng đồng thời. Runtime hủy lệnh chưa được nhận nếu phiên dừng.

Tham khảo [Export mappings to CSV](https://content.helpme-codesys.com/en/CODESYS%20Development%20System/_cds_cmd_export_io_mapping_csv.html) và [Import mappings from CSV](https://content.helpme-codesys.com/en/CODESYS%20Development%20System/_cds_cmd_import_io_mapping_csv.html), Studio hỗ trợ tệp CSV dấu phẩy hoặc chấm phẩy cho một bảng tag. DBI dùng lược đồ riêng với xem trước toàn bộ thay đổi, kiểm tra địa chỉ và từ chối cả lô khi lỗi. Vắng mặt trong tệp không dẫn đến xóa tag.

[CODESYS về lưu biến RETAIN](https://content.helpme-codesys.com/en/CODESYS%20Development%20System/_cds_preserve_data_with_retain_variables.html) nêu giới hạn của lưu bằng tệp khi bị ngắt đột ngột. [TwinCAT về RETAIN và PERSISTENT](https://infosys.beckhoff.com/content/1033/tc3_plc_intro/2528803467.html) mô tả vai trò của bộ nhớ NOVRAM và nguồn dự phòng. DBI.SoftPLC chọn ghi riêng các biến Memory đã đánh dấu khi STOP hoàn tất, giữ bản ghi gần nhất và yêu cầu kiểm tra thủ công sau gián đoạn. Nạp lại chương trình khởi tạo lại bộ nhớ này.

**Phạm vi**. Chu kỳ Windows phụ thuộc tải CPU, GC, bộ lập lịch và driver. Một luồng quản lý trong tiến trình có thể bị trễ cùng tác vụ. Nếu mã C# không trả quyền điều khiển, cần xử lý như sự cố hệ thống và có thể phải khởi động lại tiến trình. [Giới hạn dừng luồng của .NET](https://learn.microsoft.com/en-us/dotnet/standard/threading/destroying-threads) giải thích vì sao không ép hủy luồng chạy mã người dùng. Watchdog phần mềm không bảo vệ khi máy tính mất nguồn hoặc toàn hệ điều hành ngừng phản hồi.

## Bosch Rexroth ctrlX AUTOMATION

[ctrlX CORE](https://apps.boschrexroth.com/microsites/ctrlx-automation/en/portfolio/ctrlx-core/) dùng Data Layer làm điểm trao đổi thông tin cho các ứng dụng. [ctrlX PLC](https://apps.boschrexroth.com/microsites/ctrlx-automation/en/portfolio/ctrlx-plc/) đặt chức năng PLC trong kiến trúc mô-đun đó.

**Quyết định**. Tách hợp đồng `DBI.Controller.Core` và `DBI.Controller.Protocol` khỏi WPF và phần giao thức thiết bị. Mỗi adapter phần cứng bọc một client DLL trong `libs`. Mỗi thiết bị chạy giao tiếp riêng ngoài vòng quét. Studio đọc ảnh dữ liệu đã công bố qua IPC có phiên bản, bao gồm trạng thái thiết bị, tag, lần chạy, mã chương trình và sự kiện. Cả Builder và Studio dùng cùng `ProjectBuildService`.

**Phạm vi**. API cục bộ phục vụ một phiên Studio và một Panel vận hành của gói đã xuất. Panel chỉ được xem dữ liệu, thử Input Bool mô phỏng, điều khiển trạng thái và yêu cầu thoát ở STOP. Hai kênh dùng chung Runtime. Chưa có mạng phân phối dữ liệu, SDK tương thích ctrlX Data Layer, phân quyền nhiều trạm hoặc kho ứng dụng. Khi bổ sung giao thức, phát triển và kiểm thử bên DBI.Drivers, sau đó cập nhật DLL, adapter, bảng kiểu dữ liệu và phép thử loopback tại đây.

## Khối lệnh và kiểm tra chương trình

[Thư viện Standard của CODESYS](https://content.helpme-codesys.com/en/libs/Standard/Current/index.html) nhóm lệnh theo timer, bộ đếm, bắt cạnh và chốt. Đối chiếu [TON của TwinCAT](https://infosys.beckhoff.com/content/1033/tcplclib_tc2_standard/74406539.html), [CTU của TwinCAT](https://infosys.beckhoff.com/content/1033/tcplclib_tc2_standard/74400523.html) và [CTUD của CODESYS](https://content.helpme-codesys.com/en/libs/Standard/Current/Counter/CTUD.html), Studio đặt thể hiện ở cấp lớp để giữ trạng thái qua mỗi lần gọi. Kỹ sư có thể tìm theo ký hiệu PLC quen thuộc. DBI định nghĩa API C# riêng với thời gian nguyên theo ms và bộ đếm `Int32`. Các tình huống đồng thời, giới hạn đếm và cách thử theo từng bước được ghi trong [hướng dẫn Toolbox](STUDIO-USER-GUIDE.md#dùng-khối-lệnh-trong-toolbox). Chưa nhập hoặc thực thi mã Structured Text của hãng.

[TE1200 TwinCAT 3 PLC Static Analysis](https://www.beckhoff.com/en-en/products/automation/twincat/texxxx-twincat-3-engineering/te1200.html) và [CODESYS Static Analysis](https://content.helpme-codesys.com/en/CODESYS%20Static%20Analysis/_san_start_page.html) đưa việc kiểm tra mã vào quá trình phát triển. Với C#, [Microsoft mô tả giới hạn của async void](https://learn.microsoft.com/en-us/dotnet/csharp/asynchronous-programming/async-return-types). Bên gọi không thể chờ hàm hoàn tất hay bắt ngoại lệ sau điểm chờ. Runtime có thể chốt đầu ra trước khi mã đó hoàn thành. Vì thế Studio chặn DBI003 và Runtime kiểm tra callback trong DLL cũ. Các mẫu chờ, truy cập I/O và tạo khối trong mỗi chu kỳ có cảnh báo riêng từ Roslyn. Đây là các quy tắc có phạm vi giới hạn, cần kết hợp kiểm tra mã, đo thời gian và thử trên máy đích.

## Bảo vệ quyền ghi đầu ra trên Windows

Cùng máy có thể chạy nhiều Runtime ở các kênh khác nhau. Kiểm tra chồng địa chỉ khi Build chỉ bao phủ một dự án. DBI.SoftPLC áp dụng [không gian tên toàn máy của Windows](https://learn.microsoft.com/en-us/windows/win32/termserv/kernel-object-namespaces) và [mutex có tên](https://learn.microsoft.com/en-us/windows/win32/api/synchapi/nf-synchapi-createmutexw) để giữ một định danh cho mỗi đích ghi giữa các tiến trình. Khóa được tạo trước khi mở kết nối, giữ qua lần xả cuối và qua FAULT đến khi Reset. Xem [phạm vi và giới hạn](OPERATIONS.md#quyền-ghi-thiết-bị). Bài thử mở hai EXE trên hai kênh riêng cùng hướng tới một PLC Modbus mô phỏng và kiểm tra Runtime thứ hai chưa mở kết nối TCP.

## Đối chiếu cấu hình đang chạy

Lệnh [Compare của CODESYS](https://content.helpme-codesys.com/en/CODESYS%20Development%20System/_cds_cmd_project_compare.html) dùng dự án tham chiếu để tìm khác biệt trước khi áp dụng thay đổi. Trong DBI.SoftPLC, nguồn tham chiếu là cấu hình mà Runtime đã nạp trong bộ nhớ. Studio kiểm tra mã DLL, tham số thời gian, thiết bị và từng ánh xạ bằng F7 hoặc trước khi xác nhận nạp. Một thay đổi điểm kết nối làm nổi bật cả các Output vẫn giữ nguyên địa chỉ. Cửa sổ cho phép xuất CSV để lưu cùng hồ sơ nghiệm thu.

Runtime trả về SHA-256 và mô tả những trường cần đối chiếu qua phiên Studio có cùng mã lượt, trạng thái và revision. Panel không có lệnh này. Đối chiếu không cung cấp lại mã nguồn, DLL, thông số tùy ý của driver hoặc giá trị RETAIN. Người kiểm tra vẫn phải xem mã nguồn và thử các tình huống thực tế. Các thay đổi logic có thể ảnh hưởng Output dù ánh xạ không đổi.

## Bàn giao nguồn và chương trình

CODESYS tách quy trình [lưu bản sao dự án](https://content.helpme-codesys.com/en/CODESYS%20Development%20System/_cds_saving_project_archive.html) và [giải nén dự án](https://content.helpme-codesys.com/en/CODESYS%20Development%20System/_cds_cmd_extract_archive.html). SoftPLC có tệp nguồn `.dbisrc` với danh mục khối, SHA-256, thời điểm và mã chương trình khi có Build khớp. Tệp cài/ZIP chạy độc lập chỉ mang chương trình đã biên dịch và cấu hình khởi động. Phép thử phát hành khôi phục bản nguồn từ thư mục riêng bằng Builder đã publish và so sánh từng byte của gói `.dbiplc` được tạo lại.

## Đối chiếu địa chỉ PLC theo model

[MELSEC iQ-F FX5 User’s Manual, SLMP, JY997D56001K, trang 66–67](https://dl.mitsubishielectric.com/dl/fa/document/manual/plcf/jy997d56001/jy997d56001k.pdf) mô tả cách đánh số khác nhau theo chế độ khung. Adapter FX5U cố định TCP 3E binary, X/Y ở hệ 16. Cấu hình ASCII với cách đánh số bát phân cần chuyển đổi và kiểm tra lại trên máy.

Thông số [KEYENCE KV-8000A](https://www.keyence.com/products/controls/plc-building-block-type/kv-8000/models/kv-8000a/) và [profile KV-8000 trong DBI.Drivers](https://github.com/buiminhduc23011/DBI.Drivers/blob/efc89e0af2be67c15d5020296b1c4bfbeb4e32da/DBI.Drivers.Keyence/KeyenceAddress.cs) là cơ sở đối chiếu vùng nhớ. SoftPLC dùng Host Link của cổng tích hợp, giới hạn ghi Bool ở MR và LR, khai báo thứ tự word cho số 32 bit và chuẩn hóa bí danh trước khi kiểm tra trùng Output. Xem [kết nối I/O](OPERATIONS.md#kết-nối-io).

## Tiêu chí kiểm chứng

| Tình huống | Điều phải quan sát | Phép thử |
| --- | --- | --- |
| Mã treo khi khởi tạo hoặc quét | FAULT, không mở vòng quét mới khi luồng cũ chưa thoát | `OperationalRuntimeTests` |
| Đứt kết nối hoặc ảnh I/O cũ | Chẩn đoán lỗi, chặn lệnh tiếp theo, yêu cầu trả ngõ ra về 0 | `OperationalRuntimeTests`, `ModbusIntegrationTests`, `RegisterDriverTests` |
| Đọc, ghi qua DLL và dừng khi đang chờ PLC | Kiểm tra dữ liệu mạng mẫu, chất lượng, mất xác nhận, thứ tự gửi 0 | `DriverClientConformanceTests`, `RegisterDriverTests` |
| Nhập hàng loạt và đổi vùng ghi | Xem trước, phát hiện địa chỉ chồng lấn, hủy không đổi dự án, lưu và mở lại | `TagCsvTests`, `DBI.Controller.VisualChecks` |
| Khôi phục mã nguồn | Không đưa tệp dư, layout hoặc DLL vào bản sao. Mã C# khôi phục biên dịch ra đúng phiên bản. | `ProjectArchiveTests`, `scripts/test-release.ps1` |
| Trộn DLL khác phiên bản vào thư mục đã cài | Panel và Runtime từ chối mở phiên mới. Vẫn cho phép kết nối lại và STOP phiên đang chạy. | `ProjectIntegrityTests` và EXE trong `DBI.Controller.Acceptance` |
| Phân tích sự cố | Xuất thống kê đúng phiên chạy, ẩn nội dung nhạy cảm mặc định và không lấy mã nguồn | `DiagnosticArchiveTests` và giao diện Studio |
| Gói hỏng hoặc dự án khác đang mở | Từ chối nạp không hợp lệ hoặc ghi sai phiên bản | `ProjectIntegrityTests` và các bài thử Runtime |
| Cài trên máy kỹ thuật | Studio mở được mẫu, build, nạp, RUN, Watch và xuất lại | `DBI.Controller.VisualChecks` |
| Máy vận hành không có mã nguồn | Chạy ZIP đã phát hành, thử STOP/RUN, mô phỏng, Force và khởi động lại | `DBI.Controller.Acceptance` |
| Đổi lượt chạy khi tag giữ nguyên | Loại dữ liệu cũ và đồng bộ lại giá trị sau STOP/RUN | `RuntimeClientTests` |
| Xung ngắn và Force | Chụp cạnh theo chu kỳ, xác định kênh bị Force và xác minh CSV | `DBI.Controller.VisualChecks` và các bài thử Runtime |
| Máy thực có tải, mất mạng, mất điện | Đo đặc tính vật lý, đánh giá liên động và phục hồi theo thiết kế từng máy | FAT và SAT tại hiện trường |

Kết quả trên Windows phát triển chỉ có giá trị với cấu hình đã thử. Cần phân tích rủi ro và đo độc lập ở hệ thống đích trước khi chấp nhận một ứng dụng điều khiển.
