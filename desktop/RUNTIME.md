# DBI.CommLab 2.0 • Runtime Windows x64

Ứng dụng WPF dùng .NET 10. Mã adapter, parser, bộ gộp yêu cầu và bộ giải mã trong `backend/src/Drivers` được biên dịch cho .NET 10. Chỉ dùng driver trong tiến trình. Không cần chạy backend 1.x hoặc mở REST. Cấu hình đã lưu và cột `connections.status` của SQLite không tạo phiên.

Mỗi lần Start cấp một thế hệ kết nối. Trong lúc mở, Start cùng đích dùng chung kết quả. Đổi đích cần Stop. Một phiên tuần tự hóa thao tác trên driver, hủy hàng chờ trước khi ngắt và đợi lời gọi đồng bộ đang chạy kết thúc. Kết quả đến trễ bị loại. Khi đóng cửa sổ, ứng dụng đợi thu hồi phiên. Nếu xác nhận ghi bị mất, kiểm tra lại giá trị bằng lần đọc chủ động trước khi quyết định ghi tiếp.

| Giao thức | Thư viện | Kiểm tra |
| --- | --- | --- |
| Modbus TCP | DBI.Drivers.Modbus 1.1.1 | TCP loopback, kiểm riêng địa chỉ, unit, số lệnh |
| Siemens S7-1200, S7-1500 | Sharp7 1.1.84 | Kiểm parser, chưa thử thiết bị |
| Mitsubishi FX3U, FX5U | McpX 0.6.0 | Kiểm parser, chưa thử thiết bị |
| Delta AS, DVP | DBI.Drivers.Delta.PLC 1.1.2 | Kiểm parser, chưa thử thiết bị |

Chẩn đoán bằng `dotnet test tests/CommLab.Tests/CommLab.Tests.csproj --filter FullyQualifiedName~RuntimeLifecycle` và `dotnet run --project tests/CommLab.DesktopSmoke/CommLab.DesktopSmoke.csproj -- --case startup`. Smoke dùng DB tạm có dòng connected trỏ về listener loopback thuộc harness và kiểm tra cả IPv4 lẫn IPv6 nếu hệ thống hỗ trợ. Không kết nối thiết bị khi mở profile.

Thông tin phiên và lỗi chỉ có hiệu lực trong lúc chạy. Đo chu kỳ gồm thời gian xử lý, không dùng chỉ số này làm độ trễ mạng.
