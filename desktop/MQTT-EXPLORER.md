# MQTT Explorer trong DBI.CommLab

## Bắt đầu trên môi trường lab

1. Mở **File → New broker** hoặc chọn dấu cộng trong **MQTT brokers**. Điền tên, host, cổng, client ID riêng, phiên bản giao thức và TLS. Cấu hình mới mặc định tắt tự kết nối lại. Client ID giữ nguyên cả dấu nối ký tự Unicode. Kiểm tra dạng escape trong hộp xác nhận khi tên hoặc client ID có ký tự dễ nhầm.
2. Chọn **Connect** tại tab broker, kiểm tra đích, nhập thông tin đăng nhập nếu cần rồi xác nhận. Với TCP thường, ứng dụng yêu cầu xác nhận riêng khi có thông tin đăng nhập. Dùng TLS và kiểm tra chứng chỉ máy chủ. Password chỉ dùng cho phiên này.
3. Nhập `lab/+/speed`, chọn QoS và nhấn **Subscribe**. Kiểm tra SUBACK. Broker có thể cấp QoS thấp hơn. Mở danh sách filter, chọn filter đang hoạt động và bấm **Unsubscribe** để hủy. Biểu tượng ngôi sao ghi nhớ hoặc bỏ gợi ý filter và QoS, kể cả khi offline. Chọn **Save** để lưu. Kết nối mới do người dùng mở không tự đăng ký.
4. Cho một publisher trong lab gửi `1450` đến `lab/motor/speed`. Mở nhánh **lab → motor → speed**. Cây chỉ gồm những topic đã nhận được và còn trong bộ nhớ. Topic cha cũng có thể mang dữ liệu. Dấu / liên tiếp tạo cấp rỗng. Dùng **Search topics** để lọc theo đường dẫn mà vẫn giữ topic đang xem.
5. Mở Watch Table và chọn **Window → Split right** để theo dõi cạnh PLC. Từng broker giữ phiên, cây và bộ đếm riêng. Đóng tab ẩn giao diện, phiên vẫn chạy. Mở lại từ Explorer và chọn **Disconnect** để dừng cả kết nối lại. Chọn **Save** để lưu cấu hình, không lưu payload hay password. Lần khởi động sau luôn offline.

## Xem bản tin

- **Latest** cập nhật theo topic đã chọn. Chọn một dòng **History** để ghim bản tin theo số thứ tự. Chọn Latest để tiếp tục theo dõi. Khi mất kết nối, xem thời điểm UTC, mã thế hệ và trạng thái trước khi dùng giá trị cũ.
- **Text** giải mã UTF-8 nghiêm ngặt. **JSON** kiểm tra cú pháp và cho xem tài liệu. Lỗi hiển thị rõ. **HEX** giữ thứ tự byte. Không có trình duyệt hay thực thi mã trong payload. Nội dung lớn có thông báo giới hạn xem trước. Payload quá giới hạn lưu chỉ còn metadata, không thể dùng lại như bản tin đủ.
- Cờ **Retain** trên bản tin nhận phụ thuộc cách broker chuyển tiếp. Bản retained có thể đến ngay sau khi đăng ký. Một bản live vẫn có thể là kết quả của lệnh publish có retain.
- **Pause** chỉ dừng hiển thị. **Resume** đọc tiếp từng batch. Các số đếm phân biệt backlog, gap của reader, lần đổi kết nối, lịch sử bị loại và payload quá lớn. **Clear history** bỏ dữ liệu đang xem và nhảy đến cuối hàng đợi cục bộ. Không thay subscription hoặc bản retained trên broker. Xem [ngưỡng và kết quả đo](MQTT.md).
- Tốc độ RX đo số bản tin mỗi giây theo khoảng thời gian thực hiển thị. TX đếm lệnh gửi thành công theo mức ACK của giao thức, không chứng minh thiết bị đã xử lý.

Cây hiển thị tối đa 8 cấp. Với topic sâu hơn, nhãn cuối gộp các cấp còn lại, giữ nguyên cả dấu phân cách. Dùng ô tìm kiếm để xem đường dẫn đầy đủ. Lịch sử hiển thị số thứ tự và thời gian UTC. Bản tin đã ghim bị loại sẽ có cảnh báo cho đến khi chọn bản khác hoặc **Latest**. Khi phiên đổi và bản tin đang xem thuộc phiên trước, nhãn **Previous session** xuất hiện. Bấm nhãn để trở lại theo dõi bản tin mới nhất. Mã G ở chân tab là phiên hiện tại. Rê chuột lên các bộ đếm để xem dung lượng theo byte.

## Gửi có chủ đích

Chọn nút chỉ dùng để nhóm sẽ bỏ chọn bản tin cũ. Khi không có bản tin trong lịch sử hoặc topic chứa ký tự điều khiển, hộp gửi để trống đích. Di chuột trên tên topic để kiểm tra đường dẫn chính xác. Ô **Exact topic** trong hộp gửi và xác nhận xóa hiển thị khoảng trắng cùng mọi ký tự ngoài ASCII in được theo mã UTF-16. Ví dụ, ký tự vô hình U+200B hiện thành `\u200B`, còn chuỗi sáu ký tự có dấu gạch ngược thật hiện thành `\\u200B`. Chỉnh tên gốc trong ô **Topic**. Ứng dụng không diễn giải chuỗi escape do bạn gõ, không đổi chuẩn Unicode và gửi đúng byte UTF-8 của tên gốc.

Mở **Publish…** trong tab đích. Kiểm tra broker, host, cổng, phiên bản, TLS, client ID và topic. Dùng topic cụ thể như `lab/test/echo`. Text và JSON mã hóa UTF-8, giữ nguyên chuỗi, khoảng trắng và thứ tự trường. HEX chấp nhận cặp chữ số hex liền nhau hoặc các byte cách nhau bởi khoảng trắng. Chọn QoS 0, 1 hoặc 2. **Retain** mặc định tắt. Chỉ chọn **Publish** sau khi kiểm tra lại.

Gửi bản tin rỗng có Retain sẽ **xóa bản retained trên broker**. Ứng dụng yêu cầu xác nhận riêng. **Cancel**, đóng hộp thoại, sai định dạng hoặc thay phiên trong lúc xác nhận đều không gửi. Nếu kết quả chưa rõ, kiểm tra bằng subscriber độc lập. Ứng dụng không tự gửi lại.

JSON được kiểm tra tuần tự trên toàn payload. Khi tài liệu lồng sâu hoặc việc thụt dòng làm vượt độ dài trang, trình xem giữ văn bản gốc. Các trang Text/JSON luôn chứa trọn ký tự UTF-8. HEX chia theo byte. Bộ đếm **Resets** đếm mỗi lần chuyển sang kết nối MQTT đã nhận CONNACK thành công, kể cả khi tab ẩn hoặc Pause. Lần kết nối đầu tiên và lần thử thất bại không được tính. Clear history đặt lại mốc đếm.

## Đo cửa sổ đang nhận dữ liệu

Mỗi lần làm mới chỉ vẽ một lần. Nếu còn backlog, ứng dụng lấy tiếp đến mốc đã quan sát đầu lượt, tối đa 4 batch theo dung lượng vòng đệm 2.048 bản tin. Giới hạn mỗi batch là 512 bản tin hoặc 4 MiB. Thử nghiệm ban đầu 08:54 UTC ngày 21/12/2026 chỉ đọc một batch mỗi lần làm mới, bỏ lỡ 4.295 và 4.288 bản tin khi đồng thời đổi theme liên tục với hai luồng 16.384 bản tin. Bộ đếm gap hiển thị cả khi đã xử lý hết backlog.

Chạy `dotnet run --project tests/CommLab.DesktopSmoke -c Release -- --case mqtt-burst-pilot` trước `--case mqtt-burst`. Hai broker loopback cùng gửi bản tin 1 KiB, mỗi bên lặp qua các topic riêng. Kịch bản mở hai tab cạnh nhau, gõ tìm kiếm, đổi theme khi đang nhận, đo qua UI Automation, rồi kiểm tra backlog, số topic giữ được và bản tin cuối. Log JSON ở `artifacts/measurements` ghi thời gian thao tác gồm cả chi phí UI Automation, số bản tin, kích thước và working set của cửa sổ. Không cộng bộ nhớ của fixture vào bộ nhớ ứng dụng.
