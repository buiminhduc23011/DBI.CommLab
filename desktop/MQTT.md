# Phiên MQTT trong DBI.CommLab

Mỗi broker dùng một phiên riêng. Khi mở workspace, mọi phiên ở Disconnected. Người vận hành chọn broker, kiểm tra địa chỉ, cổng, phiên bản 3.1.1 hoặc 5.0, TLS, client ID và chọn Connect. Ứng dụng không tự đăng ký #. Dùng bộ lọc hẹp trước, ví dụ `lab/+/speed`. Hãy đặt client ID riêng. Hai phiên không dùng chung client ID trong ứng dụng vì broker có thể ngắt phiên trước khi thấy ID trùng.

Chỉ nhập username và password lúc kết nối. Với MQTT 3.1.1 phải có username nếu gửi password. MQTT 5.0 cho phép chỉ có password. Bỏ trống trường tùy chọn trên form để không gửi trường đó. Runtime phân biệt vắng mặt và trường rỗng, hỗ trợ mật khẩu nhị phân đến 65.535 byte. Chọn TLS để Windows xác minh chuỗi chứng chỉ và tên máy. Lỗi xác thực hoặc chứng chỉ dừng kết nối. Không có tự hạ cấp. TCP thường truyền thông tin xác thực ở dạng có thể đọc được trên đường truyền và cần xác nhận riêng. Credential không thuộc cấu hình lưu, event, kết quả lệnh hay nhật ký. Disconnect giải phóng dữ liệu đăng nhập của phiên. Không ghi payload vào Output.

## Trạng thái và lệnh

- Connecting chỉ bắt đầu từ Connect. Connected yêu cầu CONNACK thành công. Nếu đã bật reconnect, mất đường truyền tạm thời chuyển phiên sang Reconnecting. Phiên sạch mới đăng ký lại những filter đã nhận SUBACK thành công. Mỗi lần đăng ký lại vẫn kiểm tra ACK. Từ chối xác thực, chứng chỉ lỗi và lỗi vĩnh viễn chuyển sang Faulted. Disconnect hủy chờ và đưa về Disconnected.
- Subscribe và Unsubscribe chờ SUBACK hoặc UNSUBACK. QoS yêu cầu và được cấp có thể khác nhau. Bộ lọc giữ nguyên chữ hoa thường, Unicode và cấp rỗng. Dấu + chiếm đúng một cấp, # đứng riêng ở cấp cuối, bao gồm cả topic cha. Wildcard ở đầu không nhận topic bắt đầu bằng $. Muốn theo dõi `$SYS` dùng `$SYS/#`.
- Publish dùng đích cụ thể, không có wildcard. QoS 0 chỉ xác nhận đã gửi từ client. QoS 1 chờ PUBACK. QoS 2 chờ PUBREC và PUBCOMP. ACK của broker không chứng minh thiết bị đích đã xử lý. Khi kết quả chưa rõ, kiểm tra phía nhận trước khi chủ động gửi tiếp. Ứng dụng không xếp lệnh gửi lại sau reconnect.
- Mỗi sự kiện nhận có mã phiên, thế hệ kết nối, số thứ tự, thời điểm UTC, topic, độ dài payload, bytes nếu còn đủ, QoS, retain và dup. Cursor chỉ đọc trong cùng thế hệ. Báo gap nếu cursor đã cũ hoặc dữ liệu bị loại. Giữ lịch sử trong RAM. Thao tác xem không phát lệnh điều khiển.

Ví dụ sự kiện do fixture tạo ra, đã lược bỏ nội dung.

```json
{"generation":2,"sequence":17,"receivedAtUtc":"2026-12-21T00:00:00Z","topic":"lab/motor/speed","payloadLength":4,"qos":1,"retain":false,"dup":false}
```

Đối chiếu [OASIS 3.1.1](https://docs.oasis-open.org/mqtt/mqtt/v3.1.1/os/mqtt-v3.1.1-os.html) và [OASIS 5.0](https://docs.oasis-open.org/mqtt/mqtt/v5.0/os/mqtt-v5.0-os.html), mục 1.5, 3, 4.3 và 4.7. [MQTTnet 5.1.0.1559](https://github.com/dotnet/MQTTnet/tree/8321806acf1dbd075fcdf8e34218ba7bc25844c8/Source/MQTTnet) chạy ngay trong tiến trình WPF. MQTTnet.Server chỉ dành cho fixture loopback.

Với 5.0, `$share/<group>/<filter>` có nghĩa đăng ký theo nhóm khi broker hỗ trợ. Với 3.1.1, đầu `$share/` là phần bình thường của filter. Khi broker giảm giới hạn gói, filter không còn vừa sẽ bị bỏ khỏi phiên đang chạy với thông báo. Những filter còn phù hợp vẫn được khôi phục. QoS 2 chỉ đưa một bản vào history cho mỗi packet ID đang chờ PUBREL. Sau PUBREL, ID đó dùng lại được kể cả với cùng payload. Nếu broker đã chấp nhận ở PUBREC nhưng mất ID ở PUBCOMP, kết quả gửi chưa rõ và kết nối lỗi dừng lại.

Ứng dụng chỉ dùng phương thức đăng nhập thông thường. Nếu broker trả về AUTH, thuộc tính xác thực nâng cao hoặc Response Information chưa yêu cầu, ứng dụng đóng phiên và báo lỗi giao thức. Kết quả đăng ký lại được giữ riêng theo từng filter trong thế hệ mới nhất, kể cả trường hợp nhiều filter thất bại. Chỉ chốt việc bỏ filter lỗi cùng lúc công bố kết quả khi khôi phục xong. Nếu kết nối rớt giữa lượt khôi phục, lần thử tiếp theo dùng đủ danh sách đã xác nhận trước đó.

## Hiệu chuẩn và đo lại

Dùng `dotnet run --project tests/CommLab.MqttBench -c Release -- --calibrate` để đo client, hai broker loopback, bộ nhận chậm, kích thước payload tăng dần và số lượng topic. Tiếp theo chạy `--pilot` rồi `--full` trên luồng phiên thật. Kết quả JSON trong `artifacts/measurements` bao gồm cả điều kiện chạy. Đo bộ nhớ của tiến trình benchmark gồm broker và client. Phép đo ứng dụng desktop riêng nằm trong kiểm chứng gói cài.

Lượt hiệu chuẩn 21/12/2026 lúc 06:40 UTC chạy Windows 10.0.26300, .NET 10.0.16, Intel model 186, 16 luồng. Mỗi broker nhận 128 × 32 B, 512 × 512 B, 2048 × 1 KiB, 256 × 32 KiB, rồi 24 × 512 KiB qua hai client khác nhau, QoS 0. Bộ đo giữ bản sao đến cuối lượt để mô phỏng người đọc dừng. Đỉnh working set cả quá trình là 144.293.888 B. Trong 50 ms, mỗi broker nhận tới 335 gói 1 KiB hoặc 7 gói 512 KiB. Lượt 1 KiB có 1.024 topic, độ trễ p95 khoảng 60–133 ms. Lượt 32 KiB có p95 tối đa 191,11 ms. Số liệu này dùng chọn điểm bắt đầu và có thể thay đổi theo máy.

| Phạm vi | Mặc định | Cơ sở và cách xử lý |
| --- | --- | --- |
| Bộ đệm phiên | 2.048 sự kiện hoặc 8 MiB | Một lượt 1 KiB theo số lượng, một lượt 32 KiB theo byte. Loại cũ nhất và cộng số bản tin cùng số byte bị mất. |
| Nhận vào trước callback và batch hiển thị | 512 gói hoặc 4 MiB, làm mới 50 ms | Lớn hơn đỉnh 335 gói và 7 × 512 KiB. Khi đầy chờ giải phóng ở đường đọc TCP. Mỗi lần lấy dữ liệu có giới hạn riêng để không chặn UI. |
| Payload và gói đường truyền | 512 KiB và 2 MiB | Lưu nguyên mẫu lớn nhất đã đo. Vượt 512 KiB chỉ giữ metadata, không gửi dữ liệu cắt. Giới hạn gói gồm header bằng nửa ngân sách đầu vào. Vượt giới hạn gói thì dừng kết nối trước khi cấp bộ nhớ nội dung, báo lý do và gap. |
| Topic và lịch sử | 1.024 topic, tối đa 128 bản tin mỗi topic, tổng 2.048 bản tin hoặc 8 MiB | Bao phủ 1.024 topic thử và cả lượt 128 gói cho một topic. Giữ bản mới, đếm phần bị loại. |
| Nhật ký dùng chung | 2.048 dòng hoặc 1 MiB, 4 KiB mỗi dòng | Bằng số sự kiện một lượt, dùng 512 B/dòng như mẫu nhỏ, cho phép dòng dài gấp 8 lần và đánh dấu khi cắt. |
| Hạn lệnh và chờ kết nối lại | 5 giây, chờ 0,5 → 1 → 2 → 4 → 8 giây | Chờ đầu lớn hơn hai lần p95 cao nhất. Hạn lệnh cho cả kết nối và ACK có dư địa cho TLS. Giới hạn 16 lần thời gian chờ đầu, dừng ngay khi Disconnect. |

Các ngưỡng dữ liệu tính theo từng phiên. Chi phí sự kiện tính số byte payload giữ lại, chuỗi topic UTF-16 và phần dự phòng 128 B cho bản ghi. Đây là ngân sách dữ liệu, không phải giới hạn working set của CLR. Chỉnh tại `MqttLimits`, chạy lại kiểm tra biên và hai lượt đo trước khi thay đổi cấu hình triển khai.

Trong JSON, `displayMs = -1` giữ cursor đến cuối lượt. Các giá trị dương là chu kỳ đọc thử. `missing` là phần reader bỏ lỡ. `stats.Evicted` còn gồm dữ liệu đã được đọc trước khi loại. `maxDrainMs` đo thời gian lấy một batch và cập nhật history trong tiến trình đo. `p95Ms` tính từ lúc bắt đầu gửi đến khi reader lấy bản tin còn giữ được, có cả thời gian chờ. Tốc độ gửi thật có thể chậm hơn chu kỳ yêu cầu vì bộ định thời của hệ điều hành. Giao diện WPF được đo riêng.

Lượt đầy đủ 07:51 UTC ngày 21/12/2026, hai broker chạy đồng thời và mỗi bên có cùng tải. 2.048 gói 1 KiB trên 1.024 topic với reader 50 ms có 0 gap, p95 262,18–264,16 ms. Khi dừng reader, 16.384 gói 1 KiB trên 4.096 topic làm mất đúng 14.336 gói và 14.680.064 byte payload ở mỗi bên. 128 gói 512 KiB mất 113, giữ đủ 15 gói trong ngân sách kể cả metadata. Cả 80 gói 512 KiB + 1 B chỉ giữ metadata. Thời gian xử lý batch lớn nhất 3,73 ms. Peak working set của cả fixture là 289.685.504 byte. Đây là số đo pipeline không có WPF.

Mốc 07:51 ghi lại kết quả lần đo đầu. Mỗi lần chạy tạo lại JSON với thời điểm UTC và số đo mới trên máy chạy. Đối chiếu trường `time` khi đọc p95 và working set. Các chỉ số thời gian và bộ nhớ có thể khác giữa các lần chạy.

Khi SUBACK hoặc UNSUBACK đến sát hạn, ứng dụng chỉ đổi danh sách nếu vẫn có thể xác nhận kết quả trong phiên đó. Nếu hết hạn hoặc hủy đúng lúc chờ cập nhật, ứng dụng đóng kết nối để chúng không lệch nhau. Chế độ kết nối lại chỉ khôi phục danh sách đã xác nhận trước lệnh chưa rõ kết quả. Nếu SUBACK đã cấp QoS cao hơn yêu cầu, ứng dụng dừng với lỗi giao thức ngay cả khi người dùng vừa hủy lệnh.

## Kiểm thử độc lập

Test TLS cần Python 3.10+ với ssl. `tests/Fixtures/mqtt-tls.py` nhận đúng một kết nối TLS trên 127.0.0.1 và chuyển tiếp tới MQTTnet.Server cùng máy. Khóa máy chủ tạm được xóa sau khi OpenSSL đọc. CA chỉ đặt trong bộ kiểm tra nội bộ. Không cài khóa hoặc thêm CA vào Windows. Ứng dụng phân phối dùng hệ thống tin cậy Windows cùng kiểm tra thu hồi online. Test không dùng hạ tầng kiểm tra thu hồi bên ngoài.

Khi đổi MQTTnet, chạy cả ba nhóm MqttProtocol, MqttLifecycle và MqttCapacity. Adapter giới hạn gói dựa vào thứ tự đọc header và body ở [MqttChannelAdapter](https://github.com/dotnet/MQTTnet/blob/8321806acf1dbd075fcdf8e34218ba7bc25844c8/Source/MQTTnet/Adapter/MqttChannelAdapter.cs). SDK lưu Maximum Packet Size vắng mặt thành 0. Khi broker công bố giới hạn khác 0, ứng dụng kiểm toàn bộ gói đã mã hóa trước khi gửi. Với PUBREC từ chối, giữ mã lỗi và chặn PUBREL của phiên bản SDK này. Fixture TCP riêng kiểm các byte này, bộ lọc có cấp rỗng và UNSUBACK. Bộ so khớp của phiên bản MQTTnet.Server thử bỏ qua `lab//speed` với `lab/+/speed`, nên fixture TCP kiểm cả filter trên dây và bản tin có cấp rỗng.
