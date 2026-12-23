# Hướng dẫn DBI.SoftPLC Studio

## Chạy mẫu băng tải trong vài phút

1. Mở **DBI.SoftPLC Studio**, chọn **Mở dự án mẫu**. Studio làm việc với bản sao có quyền ghi trong Documents. Dự án `DemoProject` có hai khối C#, bảy tag và thiết bị **Sim**. Kiểm tra tab **Cấu hình** có pipe `DBI.Demo` và tự chạy tắt. Dừng bản mẫu độc lập nếu không muốn kết nối với nó.
2. Chọn **Build**. Nếu có lỗi, mở **Thông tin / Chẩn đoán**, sửa khối được báo và build lại. Mở **Kết nối** để liên kết với Runtime trên cùng máy. Khi chưa có tiến trình phù hợp, Studio có thể khởi chạy Runtime đi kèm trong chế độ chặn tự chạy.
3. Nhấn **F5**, đọc tên dự án và đích trong hộp xác nhận rồi nạp ở STOP. Kiểm tra trạng thái **Đồng bộ**. Chọn **RUN** để bắt đầu thử trên mô phỏng.
4. Mở **Tổng quan → Mô phỏng**. Dùng **Đổi mức** từng tín hiệu theo bảng, đợi giá trị cập nhật sau mỗi thao tác. Luôn nhả nút sau khi thử. Tín hiệu Start có sẵn khi vừa vào RUN sẽ không tự khởi động băng tải.
5. Chọn **STOP**. Kiểm tra đã dừng, Force đã xóa và output về 0. Có thể thoát Runtime từ tab Cấu hình. Ngắt kết nối Studio và dừng Runtime là hai thao tác riêng.

| Thao tác theo thứ tự | Kết quả ở chu kỳ kế tiếp |
| --- | --- |
| Cả ba input là FALSE | `ConveyorRun` và `ClampDown` bằng FALSE |
| Bật `StartButton`, sau đó nhả | `ConveyorRun` bằng TRUE và `SpeedPercent` bằng 65,5 |
| Bật `SensorPart` | Băng tải dừng, `ClampDown` bằng TRUE, `CycleCount` tăng một lần |
| Giữ `SensorPart` | Bộ đếm giữ nguyên |
| Tắt `SensorPart` | Kẹp nhả, băng tải chạy tiếp |
| Bật rồi nhả `StopButton` | Băng tải dừng, kẹp nhả, tốc độ về 0. Cần cạnh lên Start mới |

`StopButton` là tín hiệu quy trình trong mẫu. Nút **STOP** trên thanh công cụ dừng vòng quét. Dừng khẩn và cô lập năng lượng phải thực hiện bằng phương tiện độc lập của máy.

## Tổ chức dự án

- **Dự án** tạo hoặc mở `.dbiproj` của SoftPLC. Giữ tệp này và thư mục `Blocks` cùng nhau. Định dạng cùng đuôi của DBI.Studio HMI/SCADA có cấu trúc khác.
- **Khối chương trình** có một khối chính kế thừa `ControllerProgram`. `OnStart` dùng để khởi tạo, `Execute` được gọi mỗi chu kỳ, `OnStop` dùng cho dọn dẹp. Tránh I/O mạng, chờ khóa, ngủ, cấp phát lớn và vòng lặp thiếu giới hạn trong vòng quét. Đặt mã dùng lại vào các khối C# khác. Khi đổi tên khối, kiểm tra các tham chiếu và build lại. Mã khối bị xóa được chuyển vào `.dbistudio\Trash`.
- **Cấu hình thiết bị** quản lý driver và thông số. Thao tác thử kết nối có thể gửi lưu lượng đến địa chỉ cấu hình. Chỉ thử trên thiết bị được phép. Xem [bảng địa chỉ](OPERATIONS.md#kết-nối-io).
- **Bảng tag PLC** khai báo tên C# duy nhất, kiểu Bool, Int hoặc Real, hướng Input, Output hoặc Memory, thiết bị và địa chỉ. Memory chỉ nằm trong Runtime. **Mã tự sinh** hiển thị mã sinh tự động từ tag. Sửa định nghĩa tại bảng tag để thay đổi mã.
- **Watch và Force** theo dõi các tag đã chọn. Đọc giá trị trong Watch hoặc cạnh biểu thức `IO` ở trình soạn thảo. Với mẫu, mở bảng **Conveyor**. Sau khi sửa mã, thiết bị, tag hoặc cấu hình, lưu và build lại để đối chiếu phiên bản online. Khi chưa khớp bản nạp, các thao tác điều khiển phụ thuộc phiên bản bị khóa.
- **Tổng quan PLC** có các tab Chu kỳ, Trạng thái I/O, Mô phỏng, Nhật ký, Cấu hình. Đổi giao diện sáng/tối trên thanh tiêu đề. Giữ đồ thị chỉ đóng băng màn hình. Runtime vẫn tiếp tục quét. Dùng xuất CSV để lưu các mẫu hoặc sự kiện cần phân tích.

Có thể lọc tab Mô phỏng theo tên, thiết bị hoặc mô tả. Nút Trước và Sau chuyển trang, mỗi trang tối đa 100 tín hiệu. Dấu — cho biết Studio đang chờ mẫu hợp lệ. Sau khi kết nối lại, giá trị cũ trong Watch ở trạng thái mờ cho tới khi nhận dữ liệu mới.

Trong **Thông tin** và **Chẩn đoán**, chọn **Mở dòng**, nhấn Enter hoặc nhấp đúp một lỗi C# có vị trí nguồn. Studio sẽ mở khối và đưa con trỏ đến dòng, cột do Roslyn trả về. Nếu đã sửa mã, nhấn **Ctrl+Shift+B** để cập nhật vị trí.

## Dùng khối lệnh trong Toolbox

1. Trong dự án mô phỏng, mở khối chính. Đặt con trỏ vào dòng trống hoặc đầu một câu lệnh ở thân hàm `Execute`. Trong khối hàm mới, đặt vào thân `Execute(IOContainer IO)`. Mẫu băng tải có hàm `Scan(IOContainer io)`. Hàng trạng thái trên trình soạn thảo cho biết dòng và cột đang chọn.
2. Tìm **TON** trong **Toolbox → Khối lệnh** rồi nhấp một lần. Studio tạo trường `_ton` ở cấp lớp, chèn `_ton.Update(false);` trong hàm và chọn sẵn `false`. Khi tên đã dùng, Studio thêm số thứ tự.
3. Xóa nội dung tìm kiếm ở Toolbox, nhấp `SensorPart` hoặc kéo thả tín hiệu vào trình soạn thảo. Trong `Execute` kết quả là `_ton.Update(IO.SensorPart);`. Với `Scan(IOContainer io)`, kết quả là `_ton.Update(io.SensorPart);`. Nếu hàm nhận nhiều tham số `IOContainer`, tự nhập tham số cần dùng.
4. Chỉnh thời gian đặt ở trường vừa tạo. Đọc `_ton.Q` sau khi gọi `Update`. Muốn xem kết quả, tạo tag Memory kiểu Bool tên `PartStable` và thêm dòng `IO.PartStable = _ton.Q;` vào khối chính. Build, nạp vào Simulation, thêm `PartStable` vào Watch. Giữ `SensorPart` liên tục ít nhất 1 giây với giá trị đặt mặc định, sau đó nhả.
5. Trong trình soạn thảo, **Ctrl+Z** lần đầu sau bước 3 gỡ tham chiếu tag, lần kế tiếp gỡ đồng thời trường và lời gọi. **Ctrl+Y** làm lại từng thao tác.

Giữ một thể hiện riêng cho từng bộ định thời, bộ đếm hoặc chốt. Gọi một lần trong mỗi chu kỳ, kể cả khi điều kiện ở mức thấp. Các thể hiện nằm trong bộ nhớ của chương trình đang nạp. Khi STOP rồi RUN trên cùng thể hiện, chủ động gọi `Reset()` trong `OnStart` nếu cần bắt đầu lại. Với timer đang tính theo đồng hồ thực, thời gian dừng có thể được tính vào khoảng đã trôi qua. Muốn giữ dữ liệu khi tắt Runtime, dùng [tag Memory có RETAIN](#giữ-bộ-đếm-qua-stop).

| Lệnh | Lớp trong SDK | Hành vi |
| --- | --- | --- |
| TON, TOF | `Ton`, `Tof` | Trễ bật hoặc trễ tắt. `PtMs` là thời gian đặt, `EtMs` là thời gian đã đếm và `Q` là đầu ra. |
| TP | `Tp` | Phát một xung ở cạnh lên. Cạnh mới trong xung không kéo dài xung. |
| R_TRIG, F_TRIG | `RisingEdge`, `FallingEdge` | `Q` đúng một lần cập nhật ở cạnh lên hoặc cạnh xuống. Dùng `Reset(mứcHiệnTại)` để đồng bộ mức ban đầu. |
| CTU | `CounterUp` | Đếm cạnh lên. `Q` bật khi `Value >= PresetValue`, vẫn đếm đến giới hạn `Int32.MaxValue`. |
| CTD | `CounterDown` | `load` nạp giá trị đặt. Mỗi cạnh lên giảm một, `Q` bật ở 0. |
| CTUD | `CounterUpDown` | `reset` ưu tiên hơn `load`. Hai cạnh đồng thời giữ nguyên. `QU` báo đạt ngưỡng, `QD` báo về 0. |
| RS, SR | `ResetDominantLatch`, `SetDominantLatch` | Khi cả hai tín hiệu cùng đúng, RS ưu tiên xóa, SR ưu tiên đặt. |

**Lưu ý khi nâng cấp dự án cũ.** Để timer đếm theo đồng hồ thực, gọi `Update(tínHiệu)` hoặc gán `In` mỗi chu kỳ. Bản cũ của `Ton` bỏ qua đối số thời gian. Bản này dùng `Update(tínHiệu, deltaTimeMs)` cho mô phỏng từng bước. Bước có cạnh bắt đầu ở 0 ms, từ lần sau cộng đúng giá trị truyền vào. Tránh trộn hai chế độ. Giá trị âm gây ngoại lệ. Khi đặt 0 ms, TON và TOF đáp ứng ngay, TP không phát xung. CTU lấy mẫu đầu vào cả khi reset để tránh đếm thêm một cạnh khi nhả reset. Kiểm tra lại các tình huống này trước khi nạp.

## Kiểm tra mã chu kỳ quét

| Mã | Kết quả khi Build | Hướng xử lý |
| --- | --- | --- |
| DBI003 | Lỗi | Chuyển callback vòng đời và hàm `async void` được gọi trong chu kỳ về xử lý đồng bộ, có giới hạn thời gian. |
| DBI101 | Cảnh báo | Bỏ chờ khóa, ngủ hoặc chờ `Task` trong đường thực thi của `Execute`. Dùng trạng thái và timer. |
| DBI102 | Cảnh báo | Tách đọc ghi tệp, mạng và console khỏi chu kỳ. Giao tiếp thiết bị qua driver và bảng tag. |
| DBI103 | Cảnh báo | Đưa biến khối có trạng thái lên cấp lớp để giữ giá trị giữa các lần quét. |
| DBI104 | Cảnh báo | Kiểm tra tác vụ nền có thể tiếp tục ghi sau khi chu kỳ kết thúc. |

Dùng **Mở dòng** để kiểm tra chỗ được báo. Studio lần theo các lời gọi C# xác định được từ `Execute`. Các lời gọi gián tiếp, DLL bên ngoài và mã động có thể nằm ngoài phạm vi phân tích. Cần kiểm tra logic, liên động và thời gian quét cả khi Build không có cảnh báo. Runtime kiểm tra thêm các callback vòng đời `async void` trong DLL ngay lúc nạp.

## Đối chiếu trước khi nạp

1. Kết nối đúng Runtime. Nhấn **F7** hoặc chọn **Runtime → Đối chiếu với Runtime**. Studio lưu và Build dự án rồi lấy cấu hình của lượt hiện tại. Có thể đối chiếu khi RUN mà không nạp, không đổi trạng thái hoặc ghi I/O.
2. Xem tên hai dự án, kênh, mã phiên bản và SHA-256 DLL. Bộ lọc **Thay đổi** gồm các dòng thêm, đổi hoặc bỏ. Chọn **Mọi Output** hoặc **Mọi RETAIN** để xem cả các ánh xạ giữ nguyên. Tìm theo tên, IP, thiết bị hoặc địa chỉ. Trỏ chuột lên ô rút gọn để xem toàn bộ. Đổi IP, cổng, rack/slot hoặc ID trạm cũng làm thay đổi các ánh xạ liên quan.
3. **Xuất CSV** ghi mọi dòng thay đổi và mọi Output, RETAIN, gồm cả dòng bị ẩn bởi bộ lọc. Lưu báo cáo ở nơi bảo vệ thông số mạng của máy. Cấu hình giống nhau vẫn có thể đi kèm mã DLL khác. Kiểm tra mã nguồn, liên động và kịch bản thử riêng.
4. Khi nhấn **F5** hoặc **Ctrl+F5**, Studio dùng chính màn hình này để xác nhận nạp. Nút **STOP** vẫn có thể dừng Runtime đang RUN. Khi thấy cảnh báo đổi phiên, thay đổi số Force, trạng thái bảo trì hoặc mất kết nối, đóng hộp thoại và kiểm tra lại. **Hủy** giữ nguyên chương trình đang nạp trên máy.

### Lưu thay đổi

Dấu * trên tab cho biết còn thay đổi chưa lưu. Nếu không thể ghi tệp dự án, giải quyết lỗi quyền hoặc tệp đang bị khóa rồi nhấn **Ctrl+S** lần nữa. Thay đổi của tab chưa ghi vẫn có thể bỏ bằng cách đóng tab và xác nhận. Mỗi tệp khối C# được lưu riêng. Kiểm tra cả mã khối và cấu hình sau một lần lưu lỗi trước khi Build.

## Nhập và xuất bảng tag CSV

Mở một **Bảng tag PLC** rồi chọn **Xuất CSV** để lấy tệp mẫu. Studio xuất toàn bộ bảng hiện tại kể cả khi đang lọc. Dùng ô **Lọc** để tìm theo tên, kiểu, hướng, thiết bị, địa chỉ, ghi chú hoặc từ khóa `RETAIN`.

```csv
Name,DataType,Direction,Device,Address,Retain,Comment
Entry,Bool,Input,Sim,Input_10,FALSE,Cảm biến vào
Enable,Bool,Output,Sim,Output_10,FALSE,Cho phép
PartCount,Int,Memory,,,TRUE,Số sản phẩm
```

1. Khai báo thiết bị trước khi nhập. Ví dụ trên dùng thiết bị Simulation tên `Sim`. Mỗi tag chiếm một dòng. Giữ đúng thứ tự bảy cột, lưu UTF-8. Tệp xuất dùng dấu phân cách danh sách của Windows nếu là dấu phẩy hoặc chấm phẩy. Studio nhận cả hai. Bọc ô có dấu phân cách, xuống dòng hoặc nháy kép trong cặp nháy kép, viết hai nháy kép liền nhau trong ô để biểu diễn một dấu nháy.
2. Chọn **Nhập CSV**. Tag trùng tên trong bảng sẽ được cập nhật. Tag mới được thêm vào cuối bảng. Không dùng CSV để đổi tên hoặc xóa. Tag không có trong tệp được giữ nguyên. Khi có lỗi, kiểm tra số dòng, thiết bị, tên, địa chỉ, kiểu và trùng vùng ghi. Cả lô được kiểm tra trước khi thay đổi.
3. So sánh cột **Hiện tại** và **Sau khi nhập**, chọn từng dòng để xem ghi chú. Kiểm tra kỹ các thay đổi Output và RETAIN. **Áp dụng vào bảng** chỉ sửa bản nháp. Có thể đóng tab và bỏ thay đổi trước khi lưu. Kiểm tra logic C#, lưu và Build. Khi nạp, tuân theo quy trình của máy.

Hai cột Device và Address của Memory phải trống. Retain nhận TRUE, FALSE, 1 hoặc 0. Giới hạn 16 MiB mỗi tệp CSV và mỗi tệp dự án, tổng 10.000 tag, tối đa 512 tag RETAIN. Cột dữ liệu dễ bị bảng tính nhận là công thức được đặt dấu nháy đơn phía trước khi xuất. Khi nhập lại hãy kiểm tra các giá trị bị phần mềm bảng tính tự đổi như địa chỉ có số 0 đầu.

## Giữ bộ đếm qua STOP

Chọn **RETAIN** trên dòng Memory trong **Bảng tag PLC**, sau đó lưu, build và nạp. Với DemoProject, chỉ `CycleCount` được chọn sẵn. Khi STOP hoàn tất, xem Watch để xác nhận số sản phẩm vẫn giữ nguyên và `SpeedPercent` đã về 0. Mở lại Runtime, kết nối Studio và build để so phiên bản. Chọn **RUN** nếu đã sẵn sàng. Nhấn **F5** sẽ nạp lại và xóa giá trị RETAIN, kể cả khi mã chưa thay đổi.

RETAIN phù hợp với dữ liệu như bộ đếm. Tránh lưu bit khởi động, liên động hoặc lệnh cho cơ cấu. Kiểm tra trạng thái máy độc lập sau sự cố. Xem [quy tắc lưu và phục hồi](OPERATIONS.md#retain).

## Ghi và Force

**Ghi** đặt giá trị một lần vào Output hoặc Memory ở đầu vòng quét kế tiếp. Logic trong chính vòng quét đó có thể ghi đè giá trị. **Đổi mức** thay đổi input mô phỏng. **Force** giữ giá trị cưỡng bức, có thể bỏ qua điều kiện trong mã điều khiển. Chỉ thử trên mô phỏng hoặc theo quy trình thử có kiểm soát và người có thẩm quyền. Kiểm tra đúng pipe, phiên bản, tag, chiều I/O và trạng thái thực tế trước khi xác nhận ô cảnh báo. Xóa Force ngay sau kiểm tra, mở lại **Bảng Force** và xác nhận danh sách rỗng. Không dựa vào việc đóng tab hay mất kết nối để xóa Force.

Gỡ từng tag tại **Bảng Force** hoặc chọn **Gỡ tất cả** sau khi đã kiểm tra từng tín hiệu. Lệnh được áp dụng đồng thời ở đầu một chu kỳ. Runtime từ chối nếu lượt RUN hoặc tập Force, gồm cả giá trị, đã thay đổi. Khi đó đọc lại bảng và xác minh nguyên nhân trước khi thao tác tiếp.

## Đồ thị tín hiệu

1. Khi DemoProject đang RUN và băng tải đã chạy, giữ `SensorPart` ở FALSE. Chọn **Ctrl+Shift+T** và chọn bốn kênh `SensorPart`, `ConveyorRun`, `ClampDown` và `CycleCount`.
2. Chọn **Cạnh lên** của `SensorPart`, đặt 25 mẫu trước kích hoạt và tổng cộng 100 mẫu. Nhấn **Ghi mới**. Khi đã có 25 mẫu, bật `SensorPart` từ Mô phỏng. Trở về đồ thị và đợi hoàn tất.
3. Chọn điểm ở vạch kích hoạt. Dùng ← và → để so với vòng quét trước. Băng tải ngừng, kẹp đóng và bộ đếm tăng một ở chu kỳ đầu tiên đọc được tín hiệu. Xem dấu Force của từng kênh trước khi kết luận.
4. Chọn **Xuất CSV**. Dữ liệu gồm thời điểm UTC, số chu kỳ, dấu kích hoạt, lượt chạy, mã chương trình, giá trị và cờ `_forced` cho từng tag. Chọn **Đọc lại** nếu đã đóng tab. Lưu bản ghi trước khi ghi mới, thay chương trình hoặc thoát Runtime.

Mỗi bản ghi có 1–8 kênh và 2–4.096 mẫu. **Ghi ngay** bắt đầu từ chu kỳ kế tiếp. Với kích hoạt theo cạnh, số mẫu trước kích hoạt từ 0 đến tổng số mẫu trừ một. Nếu cạnh đến sớm, chỉ có số mẫu trước cạnh thực tế đã ghi. Giá trị đi từ dưới ngưỡng lên bằng hoặc trên ngưỡng tạo cạnh lên. Chiều ngược lại tạo cạnh xuống. Với Bool, FALSE tương ứng 0, TRUE tương ứng 1 và ngưỡng là 0,5. **Dừng ghi** kết thúc bản ghi đang chờ hoặc đang lấy mẫu, Runtime vẫn chạy.

## Báo cáo chẩn đoán

Kết nối Studio với đúng Runtime, mở **Tổng quan PLC → Nhật ký → Báo cáo ZIP**. Có thể lấy báo cáo ở RUN, STOP hoặc FAULT. Studio yêu cầu dữ liệu mới từ Runtime, kể cả khi đã giữ đồ thị. Khi trạng thái hoặc lượt chạy đổi trước lúc lấy dữ liệu, thử lại sau khi trạng thái ổn định. Không cần nạp hay khởi động lại chương trình.

- Mở `BAO-CAO.txt` để xem nhanh, `status.json` để đối chiếu pipe thực tế, mã bản nạp, phiên quét, lỗi, RETAIN và thông số thời gian.
- `cycles.csv` chứa tối đa 2.048 chu kỳ đã xử lý gần nhất. `devices.csv` ghi trạng thái, độ tuổi dữ liệu và số lần trao đổi của mỗi thiết bị. Đây là dữ liệu đọc tuần tự từ các bộ đệm. Số chu kỳ trong trạng thái tổng hợp có thể cao hơn mẫu cuối.
- `events.csv` chứa tối đa 500 sự kiện, có thể gồm nhiều lượt chạy. Mặc định nội dung lỗi và thông báo được ẩn, tên thiết bị, kênh và dự án vẫn hiện. Chỉ bật **Kèm nội dung lỗi và nhật ký trong ZIP** nếu được phép chia sẻ cả đường dẫn, tham số, tên tag hoặc giá trị ghi có trong thông báo. Kiểm tra nội dung trước khi gửi.
- `SHA256SUMS.txt` giúp phát hiện thay đổi từng tệp. ZIP chỉ được lưu tại đường dẫn đã chọn. Báo cáo không mang DLL, mã nguồn, danh sách định tuyến hay bản sao bộ nhớ Runtime.

## Sao lưu và khôi phục mã nguồn

1. Chọn **Build** rồi **Dự án → Sao lưu mã nguồn** hoặc **Ctrl+Shift+S**. Bản sao `.dbisrc` gồm tệp dự án, các khối C# đã khai báo và danh mục SHA-256. Kết quả Build khớp nguồn sẽ được ghi kèm mã phiên bản. Khi sao lưu trong lúc sửa, Studio đề nghị lưu thay đổi và có thể tạo bản nháp chưa Build.
2. Bảo quản gói nguồn ở nơi dành cho người có quyền truy cập cấu hình thiết bị và mã C#. Tệp này không mã hóa. Các tệp chưa thêm vào cây dự án, layout, thùng rác, mã tự sinh, DLL, bản ghi tín hiệu và dữ liệu Runtime như checkpoint RETAIN được để ngoài gói. Lưu riêng bản SDK đã sử dụng và dữ liệu vận hành cần giữ.
3. Từ trang đầu chọn **Khôi phục** hoặc chọn **Dự án → Khôi phục mã nguồn**. Chọn `.dbisrc` và thư mục cha. Studio chỉ tạo thư mục mới sau khi kiểm tra danh mục, kích thước, đường dẫn và SHA-256 của từng tệp. Thư mục cũ được giữ nguyên. Tối đa 2.048 khối, 4 MiB mỗi khối, 16 MiB cho `.dbiproj` và tổng 128 MiB trước nén.
4. Chỉ mở bản sao tin cậy. Sau khôi phục, kiểm tra chu kỳ, kênh IPC, AutoStart và mapping thiết bị trước khi kết nối. Build bằng cùng SDK và đối chiếu mã chương trình với bản đã bàn giao. Khôi phục nguồn không gửi lệnh nạp hay RUN.

## Bàn giao

Nhấn **Ctrl+Shift+E**, chọn tệp đích. Studio biên dịch lại và kiểm tra dự án. Chọn ZIP để chuyển EXE vận hành cùng Runtime x64, EXE để tạo bộ cài theo tài khoản Windows, hoặc DBIPLC để dùng với bản Runtime đã chuẩn bị. Máy tạo EXE cần Inno Setup. Máy chạy gói không cần Inno Setup hay .NET SDK. Giữ bản nguồn và mã băm của gói đã nghiệm thu. Xem [quy trình đổi bản và khôi phục](OPERATIONS.md#đổi-bản-và-khôi-phục).

| Phím | Hành động |
| --- | --- |
| Ctrl+N / Ctrl+O / Ctrl+S | Tạo / mở / lưu dự án |
| Ctrl+Shift+S | Sao lưu mã nguồn và cấu hình |
| Ctrl+Shift+B | Build và xem lỗi |
| F7 | Đối chiếu với Runtime đã kết nối |
| F5 | Nạp ở STOP |
| Ctrl+F5 | Nạp và yêu cầu chạy sau xác nhận |
| Ctrl+Shift+D | Mở tổng quan và chẩn đoán |
| Ctrl+Shift+T | Ghi và phân tích tín hiệu |
| Ctrl+Shift+E | Xuất gói |
| Ctrl+T / Ctrl+F4 | Tìm trong Toolbox / đóng tài liệu |
