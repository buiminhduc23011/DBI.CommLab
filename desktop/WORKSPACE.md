# Không gian làm việc

Mở ứng dụng ở trạng thái **Offline**. Chọn **New PLC** nếu chưa có cấu hình. Nếu chuyển từ 1.x, dùng **File → Import CommTest…** trước khi tạo và lưu workspace mới. Xem [cách chuyển và khôi phục dữ liệu](MIGRATION.md).

## Bảng và tab

- Explorer liệt kê profile và các bảng. Chọn tên bảng để mở. Tên có thể trùng nhau, mỗi bảng có ID riêng. **New table** tạo bảng thuộc profile đang hoạt động.
- Chọn **Split right** để đặt tab hiện tại bên phải, **Split below** để đặt bên dưới. Mở ít nhất hai tài liệu để chia vùng. Kéo đường phân cách để thay đổi kích thước. Dùng menu **Window** hoặc chuột phải trên tab để đổi thứ tự, chuyển nhóm hoặc gộp.
- Nút **×** hoặc **Ctrl+W** đóng view. Mở lại từ Explorer để xem cùng dữ liệu. Chỉ **Delete table…** mới xóa bảng, sau khi xác nhận. Có thể đổi tên khi đang chia vùng.
- Chọn **Activate** trên một profile để đổi PLC hoạt động. Khi còn thay đổi chưa lưu, **Save** lưu trước khi đổi, **Discard** bỏ thay đổi, **Cancel** giữ nguyên. Ứng dụng ngắt phiên cũ trước khi kích hoạt profile khác và chờ bạn chủ động kết nối.
- **Ctrl+S** lưu dữ liệu. **Ctrl+Tab** và **Ctrl+Shift+Tab** chuyển tab. **F6** chuyển focus giữa Explorer, tài liệu và Output. Hoàn tất hoặc hủy sửa ô bằng **Enter** hoặc **Esc** trước khi rời bảng.
- **View** cho phép ẩn hoặc hiện Explorer, Output, đổi theme và **Reset layout**. Chọn **Output**, **Traffic** hoặc **Errors** để lọc nhật ký phiên. Dùng bộ lọc chữ và **Copy** để sao chép các dòng đang hiện.

## Lưu và khôi phục

Dữ liệu nằm trong `current/workspace.json`. Mỗi lần lưu thay đổi, bản trước được kiểm tra và sao lưu ở `current/workspace.previous.json`. Nếu có một tiến trình khác đã lưu trước, ứng dụng báo xung đột. Giữ cửa sổ đang sửa, ghi lại thay đổi và so sánh với bản mới trước khi quyết định bỏ.

`layout.json` nằm riêng trong thư mục dữ liệu. Ứng dụng lưu thứ tự tab, kích thước và hướng chia, panel, theme, ID profile và view đang chọn. Kéo vạch chia hoặc chọn bằng bàn phím rồi dùng phím mũi tên để chỉnh kích thước. Khi tạo hoặc xóa bảng, bố cục tab mới chỉ được ghi sau khi lưu dữ liệu. **Discard** giữ cách chia tab trước lần sửa cấu trúc đầu tiên. Thay đổi theme và kích thước panel vẫn được giữ.

Ứng dụng không lưu phiên kết nối, mật khẩu, lịch sử thông điệp hay quality Good. Khi mở, tham chiếu đúng định dạng đến bảng không còn tồn tại được bỏ qua kèm cảnh báo. Nếu tệp hỏng, ứng dụng giữ nguyên tệp và dùng bố cục mặc định trong bộ nhớ. **Reset layout** sao lưu tệp hỏng trước khi ghi bố cục mới. Lệnh này không xóa profile hay đóng phiên. Nếu lưu bố cục thất bại vì tệp đang bị khóa, giải phóng khóa rồi thử **Save**. Khi đóng, ứng dụng thử lại và yêu cầu xác nhận nếu lỗi vẫn còn.

Nếu ngay lúc khởi động không thể đọc bố cục do thiếu quyền hoặc tệp bị khóa, ứng dụng tạm khóa thao tác lưu và reset bố cục. Khôi phục quyền đọc rồi mở lại. Khi nhập dữ liệu, các thay đổi bố cục đang chờ phải được lưu thành công trước khi thay workspace.
