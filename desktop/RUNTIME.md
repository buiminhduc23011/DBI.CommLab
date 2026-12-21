# DBI.CommLab 2.0 • Runtime Windows x64

Ứng dụng WPF dùng .NET 10. Mã adapter, parser, bộ gộp yêu cầu và bộ giải mã trong `backend/src/Drivers` được biên dịch cho .NET 10. Chỉ dùng driver trong tiến trình. Không cần chạy backend 1.x hoặc mở REST. Cấu hình đã lưu và cột `connections.status` của SQLite không tạo phiên.

Mỗi lần Start cấp một thế hệ kết nối. Trong lúc mở, Start cùng đích dùng chung kết quả. Đổi đích cần Stop. Một phiên tuần tự hóa thao tác trên driver, hủy hàng chờ trước khi ngắt và đợi lời gọi đồng bộ đang chạy kết thúc. Kết quả đến trễ bị loại. Khi đóng cửa sổ, ứng dụng đợi thu hồi phiên. Nếu xác nhận ghi bị mất, kiểm tra lại giá trị bằng lần đọc chủ động trước khi quyết định ghi tiếp.

| Giao thức | Thư viện | Kiểm tra |
| --- | --- | --- |
| Modbus TCP | DBI.Drivers.Modbus 1.1.1 | TCP loopback, kiểm riêng địa chỉ, unit, số lệnh |
| Siemens S7-1200, S7-1500 | Sharp7 1.1.84 | ISO/TCP loopback, TSAP, bit, Float và mất kết nối |
| Mitsubishi FX3U, FX5U | McpX 0.6.0 | 3E binary loopback, W/D, Float, UInt32 và mất kết nối |
| Delta AS, DVP | DBI.Drivers.Delta.PLC 1.1.2 | Modbus loopback, thứ tự word, station và vùng D |

Chẩn đoán bằng `dotnet test tests/CommLab.Tests/CommLab.Tests.csproj --filter FullyQualifiedName~RuntimeLifecycle` và `dotnet run --project tests/CommLab.DesktopSmoke/CommLab.DesktopSmoke.csproj -- --case startup`. Smoke dùng DB tạm có dòng connected trỏ về listener loopback thuộc harness và kiểm tra cả IPv4 lẫn IPv6 nếu hệ thống hỗ trợ. Không kết nối thiết bị khi mở profile.

Thông tin phiên và lỗi chỉ có hiệu lực trong lúc chạy. Đo chu kỳ gồm thời gian xử lý, không dùng chỉ số này làm độ trễ mạng.

### Quy ước địa chỉ khi truyền

- Modbus đọc số 32 bit theo thứ tự thanh ghi cao trước. Địa chỉ chuẩn có 5 hoặc 6 chữ số. C1 là coil tại offset 0. HR0 và HR40001 đều ánh xạ thanh ghi giữ tại offset 0 theo parser 1.x. Kiểm tra đơn vị, vùng và độ rộng trước khi ghi.
- [Sharp7](https://github.com/fbarresi/Sharp7/blob/master/Sharp7/S7Client.cs) cung cấp mã vùng và độ rộng. DB1.DBX2.7 là bit thứ 23 tính từ 0. Cổng do người dùng chọn. Không ghi I. Kiểu số cần đúng độ rộng với W hoặc D, không mở rộng thao tác byte thành ghi cả word. TSAP mặc định PG có rack 0–7 và slot 0–31. Giá trị khác vẫn giữ trong dữ liệu nhập. Phải sửa trước khi Start.
- [McpX 0.6.0](https://github.com/YudaiKitamura/McpX/blob/24c96d2a32cc47c4e981c39ba349a9d5ed48c64c/McpXLib/Utils/DeviceConverter.cs) dùng hệ 16 cho X/Y/B/W/DX/DY. Dùng 3E binary TCP, word thấp trước. Thư viện chỉ cung cấp [đường trực tiếp](https://github.com/YudaiKitamura/McpX/blob/24c96d2a32cc47c4e981c39ba349a9d5ed48c64c/McpXLib/Builders/RoutePacketBuilder.cs), network 0 và PC 255. Profile có tham số khác vẫn được lưu. Start sẽ báo không tương thích để tránh gửi sai tuyến.
- [DBI.Drivers.Delta.PLC 1.1.2](https://github.com/buiminhduc23011/DBI.Drivers/blob/2e4d91b525f522f282ab5dd721d5c439ef30a982/DBI.Drivers.Delta.PLC/DeltaAddressMap.cs) dùng X/Y hệ 8 cho DVP, hệ 10 cho AS. Dùng word thấp trước cho số 32 bit. Ghi D, M hoặc S trong giới hạn của model. Hãy đối chiếu bảng ánh xạ của PLC trước khi sử dụng.

Kiểm tra cú pháp theo 1.x và kiểm tra đích truyền là hai bước riêng. Dữ liệu nhập chưa được hỗ trợ vẫn có thể lưu để đối chiếu. Không gửi tới vùng nhớ không xác định.

MC 3E giữ chế độ đọc word cũ cho B/L/F/V. Mỗi word lấy 16 bit kể từ địa chỉ khai báo. Gộp tối đa 256 word liên tiếp theo bước 16 bit. Đọc riêng các vùng chồng lấn như B10 và B11. Dùng Bool để ghi một bit. Giao diện xác nhận một giá trị. API adapter cũ cho phép ghi theo lô trong một yêu cầu. Giới hạn S7 là PDU đã thương lượng trừ 28 byte, MC 3E theo lệnh 1401 trong bảng binary E71 mục 8.2 là 960 word hoặc 7.168 bit. Module thực tế có thể hỗ trợ ít hơn. Không tự chia lệnh ghi thành nhiều gói.

Với DVP không xác định model cụ thể, chỉ dùng các đoạn cơ sở liên tục M0–M1535 và D0–D4095. Ánh xạ tuyến tính của thư viện tại M1536 cho cùng offset 0x0E00 với CS0. Chặn toàn bộ phần mở rộng, gồm cả thao tác nhiều thanh ghi đi qua ranh giới. Không dịch âm thầm sang vùng khác. Chưa kiểm tra PLC vật lý. Dùng địa chỉ được xác nhận cho đúng CPU.

Kiểm tra trên loopback cho thấy lời gọi cấp cao Sharp7 1.1.84 và McpX 0.6.0 có thể chấp nhận phản hồi không khớp. Do đó adapter dùng mã kiểu của hai thư viện và đọc nguyên frame trong `PlcTcpSession` với hạn 5 giây cho mỗi lần trao đổi. S7 kiểm TSAP, PDU reference, hàm, kích thước và mã kết quả. [MC Protocol Reference Manual](https://dl.mitsubishielectric.com/dl/fa/document/manual/plc/sh080008/sh080008ab.pdf) mục 5.3 và 8.1–8.2 mô tả route, độ rộng và bảng mã cho 3E. Không có số thứ tự riêng trên 3E. Chỉ gửi một yêu cầu mỗi lúc, kiểm route và số byte đúng thao tác. Phản hồi lỗi thiết bị khác với sai cấu trúc. Mất đồng bộ sẽ đóng TCP. Giao diện từ chối số Float khác không mà mất độ lớn thành 0 và hiển thị giá trị Float thực sẽ truyền.

Đường Modbus và Delta giữ bộ đóng gói DBI.Drivers.Modbus, dùng chung bộ đọc TCP theo chiều dài MBAP. Đối chiếu transaction, protocol, unit, function, số byte và địa chỉ hoặc dữ liệu ACK trước khi nhận kết quả. Mỗi yêu cầu dùng giới hạn 2 giây của [thư viện TCP cũ](https://github.com/buiminhduc23011/DBI.Drivers/blob/2e4d91b525f522f282ab5dd721d5c439ef30a982/DBI.Drivers.Modbus/Comm/ModbusEthernetAdapter.cs), áp dụng cho cả gói, kể cả khi bị chia nhỏ. Khi mất kết nối, ACK không xác định hoặc phản hồi sai đích, phiên về Offline. Cần kiểm tra trạng thái và chủ động Start lại. Không tự gửi lại.
