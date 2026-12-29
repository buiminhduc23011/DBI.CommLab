<p align="center">
  <img src="docs/images/hero.svg" alt="DBI.CommTest" width="100%">
</p>

<p align="center"><img alt="WPF · .NET 10" src="https://img.shields.io/badge/WPF%20·%20.NET%2010-512BD4?style=for-the-badge&logo=dotnet&logoColor=white"> <img alt="Windows x64" src="https://img.shields.io/badge/Windows%20x64-0078D4?style=for-the-badge&logo=windows&logoColor=white"> <img alt="PLC Watch Table" src="https://img.shields.io/badge/PLC%20Watch%20Table-0F766E?style=for-the-badge"> <img alt="MQTT Explorer" src="https://img.shields.io/badge/MQTT%20Explorer-F59E0B?style=for-the-badge"></p>

---

# DBI.CommLab

**Watch Table PLC và MQTT Explorer trong cùng một cửa sổ — ứng dụng desktop Windows chạy hoàn toàn offline cho kỹ sư tự động hóa.**

DBI.CommLab 2.0 là ứng dụng WPF/.NET 10 gộp driver PLC, bảng giám sát thanh ghi và công cụ soi MQTT vào một chương trình native. Không cần trình duyệt, web server, Node.js hay backend chạy nền: dữ liệu workspace nằm cục bộ, mở ứng dụng là làm việc ngay cả khi chưa kết nối thiết bị.

## Giao diện

<p align="center"><img src="docs/images/comlab-watch.png" alt="DBI.CommLab — Watch Table PLC" width="100%"></p>

<p align="center"><em>DBI.CommLab — Watch Table PLC</em></p>

<p align="center"><img src="docs/images/comlab-mqtt.png" alt="DBI.CommLab — MQTT Explorer" width="100%"></p>

<p align="center"><em>DBI.CommLab — MQTT Explorer</em></p>

<p align="center"><img src="docs/images/comlab-split.png" alt="DBI.CommLab — chia cửa sổ cạnh nhau" width="100%"></p>

<p align="center"><em>DBI.CommLab — chia cửa sổ cạnh nhau</em></p>

## Tính năng nổi bật

### Watch Table PLC đa giao thức

- Kết nối **Modbus TCP**, **Siemens S7-1200/1500** (Sharp7), **Mitsubishi FX3U/FX5U** (McpX, MC 3E binary) và **Delta AS/DVP** (DBI.Drivers.Delta.PLC).
- Nhiều profile PLC và nhiều bảng độc lập; chia tab ngang/dọc, kéo thả đổi kích thước, chuyển nhóm, gộp tab, lưu workspace offline.
- Thêm tag đơn hoặc thêm nhanh hàng loạt địa chỉ liên tiếp; hỗ trợ Bool, Int16, UInt16, Int32, UInt32, Float và các kiểu tương đương Word/DWord/Real.
- Đọc/ghi có kiểm soát: hộp xác nhận ghi hiển thị profile, đích, địa chỉ, kiểu và giá trị; không tự gửi lại lệnh khi mất xác nhận.
- Trạng thái chất lượng **Good / Bad / N/A**, thời điểm cập nhật, giá trị cuối khi timeout, bộ đếm **Last cycle**, **Skipped**, **Errors**, **Requests**.
- Output chẩn đoán theo phiên: lọc **Output**, **Traffic**, **Errors**, sao chép dòng đang hiển thị.

### MQTT Explorer

- Quản lý nhiều broker: host, port, client ID riêng (giữ nguyên ký tự Unicode), phiên bản giao thức, TLS và kiểm tra chứng chỉ, đăng nhập.
- Subscribe/unsubscribe theo topic filter với QoS; lưu bộ lọc yêu thích kể cả khi offline; nhận SUBACK và hiển thị QoS thực tế.
- Cây topic trực quan, tìm kiếm topic, xem bản tin **Latest** và **History** có ghim thời điểm, xem payload dạng cây/JSON, publish bản tin có chủ đích.
- Mỗi broker có phiên, cây topic và bộ đếm riêng; đóng tab không làm mất phiên. Cấu hình được lưu, không lưu mật khẩu hay payload.

### Làm việc offline và chuyển đổi dữ liệu

- Mở ứng dụng ở trạng thái **Offline**; mọi thao tác cấu hình, sắp xếp bảng và soạn tag đều thực hiện được trước khi kết nối.
- Workspace lưu cục bộ bằng SQLite (`%LOCALAPPDATA%\DBI.CommLab\2.0`); hỗ trợ khôi phục bản lưu trước và backup khi import.
- **File → Import CommTest** nhập profile, bảng, register và thiết lập từ gói xuất của CommTest 1.x; **Export rollback copy** tạo bản quay lui khi cần. Xem [hướng dẫn chuyển dữ liệu](desktop/MIGRATION.md).
- Giao diện sáng/tối đồng nhất, font Segoe UI cho nhãn và Consolas cho dữ liệu, menu Window đầy đủ, phím tắt `Ctrl+S`, `Ctrl+W`, `Ctrl+Tab`, `F6`, `F2`.

## Bắt đầu nhanh

Yêu cầu Windows x64 và .NET SDK 10.0.401 (xem `global.json`). Chạy từ gốc repository:

```powershell
dotnet build desktop/DBI.CommLab/DBI.CommLab.csproj
dotnet test tests/CommLab.Tests/CommLab.Tests.csproj -c Release
dotnet run --project tests/CommLab.DesktopSmoke/CommLab.DesktopSmoke.csproj -c Release -- --case all
```

Smoke test mở cửa sổ WPF thật, dùng thư mục dữ liệu tạm riêng và kiểm tra trạng thái Offline qua Windows UI Automation. Có thể tăng thời gian chờ trên VM chậm bằng `COMMLAB_SMOKE_START_SECONDS` và `COMMLAB_SMOKE_CLOSE_SECONDS`.

## Tài liệu

- [Watch Table, driver và thao tác ghi](desktop/PLC.md)
- [Vòng đời kết nối và runtime](desktop/RUNTIME.md)
- [Không gian làm việc, chia tab và phím tắt](desktop/WORKSPACE.md)
- [MQTT Explorer](desktop/MQTT-EXPLORER.md) · [Giao thức MQTT và giới hạn](desktop/MQTT.md)
- [Chuyển dữ liệu từ CommTest 1.x](desktop/MIGRATION.md)
- [Đóng gói nội bộ Windows x64](desktop/PACKAGING.md)

---

<p align="center"><img src="docs/images/dbi-logo.png" alt="DBI" height="36"> <strong>DBI</strong> · <a href="https://dbivn.com">dbivn.com</a></p>
