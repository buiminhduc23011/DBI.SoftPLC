# Vận hành DBI.SoftPLC trên Windows x64

## Trước khi đưa lên máy

Chỉ sử dụng trong phạm vi hiệu năng và mức rủi ro đã được kỹ sư phụ trách máy thẩm định. Runtime là ứng dụng người dùng trên Windows, chạy thời gian thực mềm. Không dùng ứng dụng làm chức năng bảo vệ con người, dừng khẩn hay duy trì an toàn khi mất điện. Thiết kế mạch bảo vệ, ngắt năng lượng, giám sát truyền thông và hành vi khi mất điều khiển độc lập với PC. Việc gửi giá trị 0 có thể không đưa máy về trạng thái an toàn.

- Phân tích rủi ro của từng máy. Nghiệm thu liên động, vùng bảo vệ, phản ứng khi mất tín hiệu, khóa năng lượng và khởi động lại theo yêu cầu hiện trường. Tham khảo nguyên tắc [bảo vệ máy](https://www.osha.gov/machine-guarding) và [kiểm soát năng lượng nguy hiểm](https://www.osha.gov/control-hazardous-energy) của OSHA cùng quy định áp dụng tại nhà máy.
- Chỉ chạy một Runtime có quyền ghi cho mỗi thiết bị. [Khóa đầu ra](#quyền-ghi-thiết-bị) giữa các Runtime trên cùng máy chỉ bao phủ những đích ghi có cùng định danh. Tách mạng điều khiển, giới hạn quyền Windows và quyền ghi vào chương trình, DLL, thư mục dữ liệu. Dùng cùng tài khoản và mức nâng quyền cho Studio và Runtime theo [PipeOptions.CurrentUserOnly](https://learn.microsoft.com/en-us/dotnet/api/system.io.pipes.pipeoptions?view=net-10.0).
- Chỉ nạp dự án và DLL từ nguồn tin cậy. Mã C# chạy với quyền của tiến trình. [AssemblyLoadContext](https://learn.microsoft.com/en-us/dotnet/core/dependency-loading/understanding-assemblyloadcontext) phục vụ việc nạp và dỡ assembly, không cách ly mã độc. SHA-256 phát hiện hỏng dữ liệu khi có bản băm tin cậy để so sánh. Phân phối bản băm bằng kênh đã xác thực, áp dụng ký mã theo quy trình của đơn vị. Không mở IPC ra mạng.
- Sao lưu bộ nguồn, file xuất, mã phiên bản, các tham số, cấu hình PC và bản đã nghiệm thu trước. Dừng Runtime và kiểm tra trạng thái ngõ ra thực tế trước khi thay đổi cài đặt. Không sửa nội dung các tệp dữ liệu khi tiến trình đang chạy.

## Khởi động

Khi khởi động Runtime từ bộ cài hoặc ZIP, ứng dụng đối chiếu các tệp đã xuất với `SHA256SUMS.txt` của gói PLC hoặc `sdk.sha256` của Runtime SDK. Kiểm tra diễn ra trước khi khôi phục chương trình và mở I/O. Nếu thấy lỗi băm, thiếu tệp hoặc DLL ngoài danh sách, giữ nguyên bộ dữ liệu, xác minh nguồn phát hành rồi cài lại vào thư mục sạch. Không tự sửa danh sách băm để bỏ qua cảnh báo. Khi Runtime đã chạy, Panel và Studio vẫn có thể nối lại để theo dõi và STOP. Với SDK, chỉ định tệp chạy ở thư mục riêng bằng `--boot`.

1. Kiểm tra SHA-256 trên máy nhận bằng `Get-FileHash -Algorithm SHA256 .\DemoProject-PLC.zip`. Giải nén đầy đủ hoặc dùng bộ cài của dự án. Bộ cài không tạo dịch vụ Windows hay tác vụ tự chạy lúc đăng nhập.
2. Mở **`<tên>-PLC.exe`**. Cửa sổ vận hành mở tiến trình Runtime riêng nếu cần. Lần đầu Runtime khởi tạo từ `boot.dbiplc` ở STOP. Với dữ liệu đã tồn tại, Runtime ưu tiên bản nạp đã lưu. Nếu mã phiên bản đã lưu khác gói, Runtime chặn tự chạy. Kiểm tra bản nạp trong Studio. Cài lại ứng dụng vẫn giữ dữ liệu cũ.
3. Xem tên dự án, pipe, mã phiên bản, thư mục dữ liệu, tình trạng Force, cảnh báo và kết nối thiết bị. Chọn **RUN** khi đủ điều kiện. Bốn tab gồm Tổng quan, Tín hiệu, Thiết bị và Nhật ký. Tab Tín hiệu có bộ lọc và phân trang. Panel chỉ đổi được Input Bool của Simulation khi khớp gói đang RUN. Mọi lệnh nạp, ghi và Force kỹ thuật phải qua Studio.
4. Để xem đồng thời, mở đúng bộ nguồn trong Studio, kết nối cùng pipe và build để đối chiếu. Mỗi ứng dụng độc lập có một kênh Studio và một kênh Panel riêng. Nếu Runtime dùng chung do Studio mở trước đang giữ pipe, STOP và thoát hẳn Runtime đó trước khi mở gói PLC. Kiểm tra có thiết bị nào vẫn đang do một Runtime khác điều khiển.
5. Khi có lỗi, xác minh cơ cấu ở trạng thái cho phép tiếp cận theo quy trình của máy. Ghi lại mã chương trình, lỗi, trạng thái driver và thời gian. Nếu có Studio, [lấy báo cáo chẩn đoán](STUDIO-USER-GUIDE.md#báo-cáo-chẩn-đoán) trước khi Reset. Xử lý nguyên nhân trước **Reset**. Nếu luồng PLC hoặc I/O cũ không thoát, không tạo thêm Runtime. Cô lập máy và khởi động lại tiến trình có kiểm soát ở STOP.
6. Để kết thúc, **STOP**, kiểm tra máy và ngõ ra, sau đó chọn **Thoát Runtime**. Đóng Panel hay Studio có thể để hệ thống tiếp tục RUN. Có thể mở lại cùng EXE để xem tiến trình vẫn đang chạy. Khi mất kết nối giao diện, kiểm tra tại máy trước khi thao tác tiếp.

F11 bật/tắt toàn màn hình, Esc trở lại cửa sổ. `--kiosk` mở toàn màn hình và vẫn cho phép thoát. `--no-autostart` chặn tự chạy cho lần **mở tiến trình mới**. Tham số này không dừng một tiến trình đã chạy.

### Khởi chạy thủ công cho thử nghiệm tách biệt

Ví dụ chỉ dùng với gói **Simulation** đi kèm. Chọn thư mục dữ liệu thử trống và pipe riêng. Nêu rõ thư mục để không nạp lại bản của lần thử khác.

```powershell
$data = Join-Path $env:TEMP ("SoftPLC-" + [guid]::NewGuid().ToString("N"))
& .\artifacts\sdk\Runtime\DBI.Controller.Runtime.exe --boot .\artifacts\releases\DemoProject.dbiplc --data $data --pipe DBI.Bench --no-autostart
```

Nếu cần console, chạy `DBI.Controller.Runtime.exe` cùng các tham số tường minh như trên. Dùng **I** xem trạng thái, **R** rồi gõ **RUN** và Enter để chạy, **S** để dừng, **A** để reset lỗi, **Q** dừng và thoát. Trong gói đã giải nén có thể dùng đường dẫn `.\boot.dbiplc`. Không chạy console thứ hai trên cùng pipe.

`--headless` bỏ vòng đọc phím, chỉ dùng khi đã chuẩn bị phương thức giám sát và dừng. `--scan` đặt chu kỳ dự phòng, cấu hình trong gói được ưu tiên. Xem `--help`. Dự án kết nối từ Studio cần đặt đúng pipe của phiên thử.

## Dữ liệu và khóa bảo trì

| Mục | Vị trí hoặc hành vi |
| --- | --- |
| Runtime dùng chung | `%LOCALAPPDATA%\DBI.SoftPLC\Runtime\<pipe>\last-deploy` |
| Ứng dụng độc lập | `%LOCALAPPDATA%\DBI.SoftPLC\Standalone\<16 ký tự đầu revision gói>\<pipe>\last-deploy` |
| Bản đang nạp | `program.dll`, `program.sha256`, `manifest.json`. Sao lưu cả thư mục khi đã dừng và thoát |
| Bản trước | `previous.dbiplc` khi có bản hợp lệ trước lần nạp |
| Nhật ký | `events.jsonl`, luân chuyển khoảng 2 MiB sang `events.jsonl.1`. Studio hiển thị tối đa 500 sự kiện gần nhất |
| Khóa vận hành | `.norun` trong thư mục dữ liệu. Chặn khởi động và lệnh RUN khi hiện diện |
| Cờ nội bộ | `.inhibit` chặn tự chạy khi dừng, lỗi hoặc quá trình lưu bị gián đoạn. Không tự xóa cờ này |

Trước khi kết nối thiết bị, Runtime kiểm tra lại `program.dll`, `program.sha256` và toàn bộ manifest đang dùng, kể cả lần nạp và dữ liệu RETAIN. Runtime kiểm tra lại khi hoàn tất `OnStart` trước lần quét đầu. Nếu phát hiện thay đổi ngay từ đầu, Runtime giữ STOP và ghi lỗi lưu trữ. Nếu phát hiện khi đang dừng, Runtime báo FAULT và giữ khóa tự chạy. Khi Reset phát hiện manifest bị thay thế hoặc hỏng, Runtime bỏ chương trình trong bộ nhớ. Kiểm tra nhật ký, xác minh bộ tệp và nạp lại bản đã duyệt ở STOP. Không chỉnh tệp triển khai khi tiến trình đang hoạt động.

Muốn bảo trì, dừng và kiểm tra trạng thái máy, đặt tệp rỗng `.norun` tại đường dẫn dữ liệu trên Panel hoặc console và xác nhận trạng thái khóa. Việc tạo tệp khi đang RUN không thực hiện STOP. Khóa phần mềm không thay thế việc cô lập năng lượng. Sau khi kết thúc bảo trì theo quy trình, bỏ tệp khóa rồi kiểm tra lại trước RUN.

**AutoStart** mặc định tắt. Khi bật, Runtime có thể tự khởi động chương trình từng ở RUN nếu dữ liệu hợp lệ, không có cờ chặn và không yêu cầu `--no-autostart`. Sau khi người dùng STOP bình thường, bản ghi STOP ngăn tự chạy. Nếu tiến trình bị ngắt lúc RUN, lần mở sau có khả năng chạy lại. Chỉ bật sau khi đánh giá tình huống mất nguồn và tái khởi động. Studio yêu cầu `--no-autostart` khi tự mở tiến trình mới. Kết nối vào tiến trình đã chạy không thay đổi trạng thái đó.

## RETAIN

RETAIN lưu tối đa 512 tag Memory được chọn rõ ràng, gồm Bool, Int và Real. Sau khi quét dừng, Runtime đọc vùng giá trị đã chốt trước `OnStop` và bỏ lớp Force. Sau khi xác nhận xả output, dừng chương trình và ghi thành công, số liệu nằm trong `manifest.json` cùng trạng thái STOP và mã kiểm tra. Khi PLC báo lỗi ở lượt đọc hoặc ghi đang chờ lúc STOP, Runtime vẫn thử xả ngõ ra, chuyển sang FAULT và giữ lần lưu thành công trước đó. Không ghi đĩa trong luồng quét. Tham số của chương trình, giá trị đã Force, Input và Output không thuộc bản lưu. Thử nghiệm mô phỏng hoặc Force vẫn có thể ảnh hưởng gián tiếp đến bộ đếm qua logic của chương trình. Tách dữ liệu thử khỏi dữ liệu chạy máy.

| Tình huống | Hành vi |
| --- | --- |
| STOP thành công, sau đó RUN hoặc mở lại cùng bản nạp | Nạp lại các biến đã chọn trước `OnStart`. Chương trình có thể đặt lại chúng khi khởi tạo |
| Mất điện, tiến trình bị ngắt, lỗi khi chạy | Có thể mất thay đổi kể từ STOP thành công gần nhất. Nếu có RETAIN, Runtime giữ STOP dù cấu hình AutoStart bật. Xem cảnh báo, kiểm tra giá trị và giờ lưu trước khi RUN thủ công |
| Chưa có lần lưu nào | Giá trị mặc định bằng 0 hoặc FALSE |
| FAULT rồi Reset | Không dùng dữ liệu từ chu kỳ đang lỗi. Trở về lần lưu hoàn tất gần nhất nếu có |
| Nạp lại, kể cả cùng phiên bản, hoặc khôi phục bản trước | Khởi tạo mới. Gói chương trình không mang theo số liệu chạy máy |
| Tệp lưu không qua kiểm tra | Chặn phục hồi, giữ trạng thái chưa nạp. Bảo toàn bản hỏng để chẩn đoán và phục hồi có kiểm soát |

RETAIN trên Windows không bảo đảm lưu từng thay đổi khi mất nguồn. Với sản lượng cần đối soát, dùng thiết bị đếm có bộ nhớ chuyên dụng hoặc hệ thống lưu trữ đã được thẩm định. Cần sao lưu dữ liệu và mã nguồn trước khi nâng cấp.

## Chu kỳ và chẩn đoán

- Chu kỳ mục tiêu mặc định **20 ms**. Scan đo từ khi xử lý I/O và logic tới khi công bố yêu cầu output. Jitter là trị tuyệt đối của sai lệch giữa hai thời điểm bắt đầu liên tiếp so với chu kỳ đặt. Số mốc bị lỡ cho biết tác vụ đã bỏ qua bao nhiêu hạn quét. P95 tính trên cửa sổ mẫu quan sát. Kiểm tra cả đỉnh, số mốc lỡ và đồ thị dưới tải.
- Watchdog mặc định **100 ms**, độ nhạy **3**. Ba chu kỳ liên tiếp quá 100 ms hoặc một chu kỳ quá 300 ms có thể gây FAULT. Runtime còn báo FAULT nếu không bắt đầu chu kỳ mới trong thời gian lớn hơn giữa hai chu kỳ danh định và watchdog nhân độ nhạy, mặc định là 300 ms. Chính luồng quét kiểm tra lại thời hạn này trước khi tiếp tục. Ngưỡng này khác với hạn chu kỳ 20 ms. Luồng giám sát cũng chịu trễ của Windows. Khi cả hệ điều hành bị treo, phần mềm không thể gửi lệnh dừng. Cần giám sát độc lập.
- Hạn I/O mặc định **1.000 ms**, tối thiểu một chu kỳ. Mỗi thiết bị thật trao đổi ngoài luồng quét. PLC có thể đọc lại cùng mẫu trong nhiều chu kỳ và thiết bị có thể chỉ nhận giá trị output mới nhất. Tránh dùng ngõ ra PLC phần mềm để phát xung ngắn cần thời điểm chính xác. Kiểm tra tuổi dữ liệu và lỗi thiết bị ở tab **Trạng thái I/O**.
- Số lượt của thiết bị thật tính các lần hoàn tất đọc đầu vào và các lần trao đổi gồm ghi rồi đọc. Simulation đo riêng thời gian sao chép Input cục bộ, gồm lần lấy mẫu trước `OnStart`. Cả hai bộ đếm bắt đầu lại khi RUN. Khi STOP, cột tuổi dữ liệu để trống. Số lượt I/O có thể khác số chu kỳ quét.
- Khi dừng hoặc lỗi, Runtime xóa Force, đưa ảnh output về 0 và cố gửi 0 đến thiết bị đã được điều khiển. Nếu đứt cáp, driver bị treo hoặc PC tắt, ngõ ra vật lý có thể vẫn giữ giá trị trước. Phải kiểm chứng độc lập tại máy.

**Watch và đồ thị tín hiệu** dùng cho hai nhu cầu khác nhau. Watch hiển thị mẫu gần nhất mà Studio nhận được và đánh dấu dữ liệu cũ khi mất kết nối. Runtime chỉ gửi thay đổi sau lần đồng bộ. Giờ trên một dòng cho biết lần cập nhật gần nhất của dòng đó. Dùng **Ctrl+Shift+T** để thu mẫu từng chu kỳ khi cần phân tích xung ngắn. Mỗi mẫu được chốt sau logic, trước khi driver truyền giá trị đi. Không dùng bản ghi phần mềm để xác nhận thời điểm tiếp điểm vật lý đóng hay mở. Xuất CSV trước khi thay bản ghi, nạp lại hoặc thoát Runtime. Xem [hướng dẫn thu tín hiệu](STUDIO-USER-GUIDE.md#đồ-thị-tín-hiệu).

## Quyền ghi thiết bị

Trước khi kết nối I/O, Runtime giữ quyền ghi cho tất cả thiết bị có tag Output. Khóa dùng chung trên máy Windows, độc lập với tên dự án, kênh và thư mục dữ liệu. Tên thiết bị khác nhau vẫn nhận diện cùng đích. Dự án chỉ đọc và Simulation không chiếm khóa.

| Driver | Định danh dùng để kiểm tra |
| --- | --- |
| Modbus, Factory I/O và Delta DVP | Cùng nhóm theo IPv4, cổng và Slave ID |
| Siemens | IPv4, Rack và Slot |
| Omron | IPv4 và cổng FINS |
| Mitsubishi FX5U, KEYENCE KV-8000 | Dòng thiết bị, IPv4 và cổng TCP |

Nếu một đích đã có Runtime khác quản lý, lệnh RUN bị từ chối trước khi kết nối. Runtime đang chạy tiếp tục làm việc. Runtime mới giữ STOP và ghi sự kiện `OutputBusy`. Kiểm tra đúng máy và chương trình hiện hành. Chỉ chuyển quyền sau khi người phụ trách xác nhận đủ điều kiện, dừng Runtime trước và kiểm tra ngõ ra. Khi FAULT, xử lý nguyên nhân và Reset để nhả khóa. Không dùng việc kết thúc tiến trình để chuyển quyền.

Giới hạn của cách nhận diện này gồm cùng một PLC xuất hiện ở nhiều địa chỉ hoặc giao thức, nhiều Slave ID trỏ về một thiết bị, Runtime phiên bản cũ, PC khác hoặc phần mềm khác. Khóa không phân xử các trường hợp đó. Khi tiến trình bị tắt cưỡng bức, Windows có thể giải phóng khóa trước khi xác nhận PLC đã nhận lệnh dừng. Kiểm tra độc lập trạng thái máy trước khi RUN.

## Kết nối I/O

Giới hạn cấu hình mỗi Runtime là 64 thiết bị và 10.000 tag. Đây là giới hạn tài nguyên phần mềm. Số tag có thể trao đổi trong chu kỳ yêu cầu phụ thuộc thiết bị, tải và tốc độ mạng, cần đo tại máy. Đặt IPv4 đích rõ ràng. Kiểm tra sơ đồ vùng nhớ của model, firmware, quyền ghi, thứ tự byte/word và chỉ số bắt đầu bằng dữ liệu chuẩn trước RUN. Các ví dụ dưới đây thể hiện cú pháp của adapter. Tránh ghi chồng vùng dữ liệu, kể cả khi khai báo hai tên thiết bị cùng trỏ vào một PLC.

| Driver | Bool | Int / Real | Ghi chú |
| --- | --- | --- | --- |
| Simulation | `Input_0`, `Output_0` | Tag mô phỏng | Dùng để thử offline với Runtime cục bộ |
| Modbus TCP | `DI:0`, `Coil:0` | `HR:0`, `IR:4` | Offset tính từ 0. DI và IR chỉ đọc. Int 16 bit có dấu, Real hai thanh ghi, word cao trước |
| Factory I/O | `Input_0`, `Output_0` | `Input_2`, `Output_4` | Qua Modbus. Bool dùng DI và Coil, số dùng HR. Phân bổ vùng ghi riêng |
| Delta PLC | `X0`, `Y0`, `M0` | `D100` | X chỉ đọc. Int và Real chiếm hai word. Xác nhận ánh xạ DVP với model |
| Omron | `CIO10.0`, `WR5.2`, `HR2.1` | `DM100` | FINS, bit trong word 0–15, số chiếm hai word |
| Siemens | `I0.0`, `Q0.1`, `M1.2`, `DB1.DBX0.0` | `DB1.DBW2`, `DB1.DBD4` | Rack và Slot theo CPU. W là Int 16 bit, D là Int 32 bit hoặc Real. V ánh xạ DB1 |
| Mitsubishi FX5U | `X10`, `Y1F`, `M10`, `L10`, `B1F` | `D100`, `W10`, `R100` | SLMP TCP 3E binary. X chỉ đọc. X, Y, B, W dùng hệ 16, các vùng còn lại dùng hệ 10 |
| KEYENCE KV-8000 | `MR115`, `LR1.0`, `R10`, `CR0.0` | `DM100`, `EM200`, `FM0` | Host Link TCP. R và CR chỉ đọc. MR115 tương đương MR1.15, bit từ 0 đến 15. FM dùng bank đang chọn |

**FX5U và KV-8000** cần nhập cổng TCP theo cấu hình đã kiểm tra trên PLC. Int có dấu và Real IEEE 754 dùng hai word liên tiếp, word thấp ở địa chỉ thấp. Với FX5U, `X10` là điểm 16 trong gói 3E binary, cần quy đổi khi tài liệu điện ghi số bát phân. Với KV-8000, kiểm tra bank FM, kiểu và thứ tự word bằng dữ liệu chuẩn, giữ bank cố định trong suốt phiên. Xác nhận dải thanh ghi thực tế đã được cấp cho CPU.

Hai driver này gộp địa chỉ đọc liền kề trong từng lô tối đa 256 tag. Mỗi Output cần xác nhận riêng. Cấu hình quá nhiều lệnh trên một kết nối có thể vượt hạn I/O. `Rejected` là PLC từ chối lệnh. `Unknown` cho biết đã mất xác nhận và PLC có thể đã thực hiện ghi. Dừng theo quy trình tại máy, kiểm tra ngõ ra vật lý, trạng thái kết nối và nhật ký trước khi Reset. Runtime không tự lặp lại lệnh ghi bị mất xác nhận. Lần gửi 0 khi dừng là lệnh độc lập và cũng cần kiểm chứng.

## Đổi bản và khôi phục

1. Dừng và xác minh thiết bị. Lưu bản sao nguồn, gói đã duyệt và thư mục dữ liệu. Xác nhận pipe, phiên bản, tham số thời gian và trạng thái Force.
2. Nạp bằng **F5** tại STOP. Nếu đổi gói chạy độc lập, kiểm tra đường dẫn dữ liệu theo revision mới. Cùng gói đã có dữ liệu sẽ dùng lần nạp gần nhất. Không chép đè DLL hoặc thay riêng `manifest.json`.
3. Build và so phiên bản. Kiểm tra mapping từng kênh với cơ cấu đã cách ly. Chỉ thử RUN khi đủ điều kiện. Lưu kết quả chu kỳ, I/O và nhật ký.
4. Khi cần quay lại, STOP rồi chọn **Khôi phục bản trước** trong Tổng quan. Bản khôi phục ở STOP. Kiểm tra lại mã nguồn tương ứng trước RUN. Nếu bản lưu hỏng, giữ lại bằng chứng, mở chương trình đã xác minh với thư mục dữ liệu sạch và khóa tự chạy, hoặc nạp lại từ bộ nguồn đã duyệt.

Bộ cài kiểm tra tệp đang được sử dụng trước khi ghi. Nếu báo tệp bị khóa, xác minh đúng máy, dừng quy trình theo hướng dẫn hiện trường, kiểm tra đầu ra rồi chọn **Thoát Runtime** và đóng cửa sổ Studio, Panel cùng Builder. Trình cài đặt không tự dừng vòng quét. Xem [cơ chế kiểm tra trước khi cài của Inno Setup](https://jrsoftware.org/inno-setup/documentation/topic_scriptevents.htm).

## Biên bản nghiệm thu tối thiểu

Lưu danh tính máy, phiên bản Windows, phần cứng, gói và SHA-256, phiên bản PLC/driver, địa chỉ, ngưỡng và người duyệt. Kiểm thử khi tải cực đại, chạy dài, trễ thiết bị, rút cáp, mất điện và khởi động lại trong điều kiện kiểm soát. Đo độ trễ đầu vào tới ngõ ra thật, jitter cực đại, tỉ lệ mốc lỡ và thời gian phản ứng khi mất liên lạc. Xác minh độc lập liên động, đường dừng, ngắt năng lượng, chống tự chạy lại, khôi phục và quy trình bàn giao ca. Chỉ đưa vào vận hành khi kết quả nằm trong giới hạn đã phê duyệt cho máy đó.
