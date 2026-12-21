# Theo dõi PLC trong DBI.CommLab

Giao diện dùng chữ đứng Segoe UI cho nhãn và Consolas cho địa chỉ, số liệu, dấu thời gian và nhật ký. Tiêu đề dùng nét đậm vừa. Hai giao diện sáng và tối dùng cùng kiểu chữ và kích thước.

Mở ứng dụng offline, chọn **New PLC** hoặc **PLC settings**. Kiểm tra đúng giao thức, địa chỉ IPv4, cổng và các tham số theo hãng. Một PLC có thể hoạt động tại một thời điểm. Explorer cho phép đọc các bảng khác khi chưa kích hoạt profile đó. Chọn tên profile để kích hoạt. Việc đổi tab và đổi theme không tự kết nối.

1. Mở bảng từ Explorer hoặc chọn **New table**. Chọn **Add tag** ngay dưới dữ liệu để thêm một hoặc nhiều dòng liên tiếp từ một địa chỉ. Số dòng mỗi lần từ 1 đến 100 như bản 1.x. Địa chỉ Modbus giữ cả số 0 ở đầu. Quyền R là mặc định. Nhấn **Ctrl+S** để lưu.
2. Dùng **F2** hoặc nhấp đôi tên hay địa chỉ để sửa. **Enter** chốt nội dung, **Esc** hủy. Dùng menu chuột phải để sửa toàn bộ thông số hoặc xóa tag có xác nhận. Ô Value chỉ hiển thị kết quả đọc. Tại bảng hẹp, ẩn cột phụ tự động hoặc đổi cột từ menu của bảng.
3. Chọn **Start** để kết nối và đọc tất cả bảng của profile đang hoạt động, kể cả bảng đã đóng tab. Giá trị mới đi kèm Good và giờ cập nhật. Timeout hoặc Bad giữ số cũ. **Stop** ngắt kết nối và chuyển quality về N/A. Khi mở lại, giá trị lưu lần trước vẫn có nhãn N/A đến khi đọc thành công.
4. Chọn dòng W rồi chọn **Write…**. Nhập giá trị, đối chiếu profile, đích, địa chỉ, kiểu và giá trị ở bước xác nhận cuối. Cancel, Esc, đóng hộp thoại, mất kết nối hoặc thay đổi đích đều không gửi lệnh. Nếu đã gửi nhưng không nhận được xác nhận, kết quả chưa xác định. Kiểm tra giá trị bằng lần đọc tiếp theo trước khi quyết định thao tác khác. Ứng dụng không tự gửi lại. Chỉ báo đã đọc lại khi có kết quả đọc thực sự.

**Last cycle** đo thời gian xử lý một lần lấy mẫu từ lúc bắt đầu yêu cầu đến khi cập nhật giá trị. Đây là thời gian của cả chu kỳ. **Skipped** đếm nhịp bị bỏ qua do lần đọc trước chưa xong. **Errors** đếm chu kỳ lỗi. **Requests** đếm yêu cầu theo báo cáo driver, không suy ra số frame vật lý. Output cho phép lọc và sao chép nhật ký chẩn đoán.

Xem [vòng đời và driver](RUNTIME.md) và [phím tắt workspace](WORKSPACE.md). Bằng chứng chỉ từ loopback và cấu hình thử. Chưa thử phần cứng.

## Kiểm tra trên Windows

Từ thư mục gốc, dùng `dotnet test tests/CommLab.Tests/CommLab.Tests.csproj --filter FullyQualifiedName~Plc` và `dotnet run --project tests/CommLab.DesktopSmoke/CommLab.DesktopSmoke.csproj -- --case plc`. Harness chỉ chụp cửa sổ do nó mở. Ca kích thước đi qua hai màn hình nếu có, đo hàng theo DIP, cuộn tới dòng 500 và thử thêm bằng Insert. Ca đọc ghi dùng PLC loopback, xác minh bằng yêu cầu thực tại simulator. Có thể chạy riêng `plc-density`, `plc-long` hoặc `plc-io`.

Để tạo ảnh đối chiếu, thêm `-CaptureDensity` vào lệnh chạy `tooling/Test-LegacyExport.ps1` trong [hướng dẫn chuyển dữ liệu](MIGRATION.md). Dữ liệu gốc là hai dòng mẫu của renderer v1.0.10 đã dựng từ tag cũ trong thư mục tạm. Kích thước cũ đo trong vùng nội dung trình duyệt, kích thước WPF tính cả khung cửa sổ. Ảnh và JSON nằm tại `artifacts/screenshots`.

| Bảng hai hàng | Hàng | Khoảng trống tới Add | Cuộn dọc |
| --- | --- | --- | --- |
| 1.0.10 · 1024×640 và 1280×800 | 32,67 CSS px | 374,67 và 534,67 CSS px | Luôn bật |
| WPF · 1024×640 và 1280×800 | 28 DIP | 2–4 DIP | Chỉ khi tràn |

Các tên ảnh có dạng `legacy-light-1024.png`, `plc-light-1024-96.png`, `plc-dark-1280-144.png`. Dùng `plc-editing.png`, `plc-online.png`, `plc-scroll-bottom.png` để xem khi sửa trong lúc đọc, sau khi ghi và khi cuộn.

Biểu tượng cửa sổ và executable dùng cùng hình DBI. Đã đối chiếu bản PNG 500×500 của `DBI/web/public/icon.png` với `app-shell/assets/icon.png` theo SHA-256. Nếu cần dựng lại ICO từ bản trong repo, chạy `python tooling/build-brand-icon.py` với Pillow. Script chỉ bỏ viền trong suốt và tạo 10 kích cỡ từ 16 tới 256 px.
