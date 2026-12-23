# DBI.CommLab 2.0 cho Windows x64

Bản nội bộ dùng WPF, .NET 10 tự chứa và driver trong cùng process. Không kèm trình duyệt, máy chủ web, Node hay runtime 1.x. Biểu tượng DBI có các cỡ 16 đến 256 px. Cửa sổ và bộ cài dùng cùng [tệp ICO](DBI.CommLab/Assets/DBI.ico). Giữ nguyên tên repo GitHub DBI.CommLab và đường dẫn checkout hiện có.

## Tạo và kiểm tra gói cục bộ

Đầu ra tự chứa dùng [runtime 10.0.16](https://github.com/dotnet/core/blob/main/release-notes/10.0/10.0.16/10.0.16.md) cho .NET và Windows Desktop. SDK 10.0.401 mặc định tạo gói 10.0.12. Khi cập nhật bản vá, đối chiếu cả hai framework trong `DBI.CommLab.runtimeconfig.json` và chạy lại smoke. Phiên bản SDK không xác định phiên bản runtime đang chạy.

Từ gốc checkout sạch dùng Windows x64, Windows PowerShell, SDK trong `global.json`, Python cho fixture TLS, Git và phiên desktop tương tác. Đóng các ứng dụng thử nghiệm của chính lượt trước. Dùng [NSIS 3.13 portable](https://github.com/tauri-apps/binary-releases/releases/tag/nsis-3.13) giải nén ở thư mục riêng. ZIP có SHA-256 `BA63DFFC4410EE89193E1CB5A41989991BD77C61068DA17E3156D136B7B0B3D8`. Không cần cài NSIS. Có thể thay tham số bằng đường dẫn tuyệt đối đến `Bin\makensis.exe` trong thư mục đã giải nén.

```powershell
dotnet restore desktop/DBI.CommLab/DBI.CommLab.csproj
dotnet build desktop/DBI.CommLab/DBI.CommLab.csproj -c Release --no-restore
dotnet test tests/CommLab.Tests/CommLab.Tests.csproj -c Release
dotnet run --project tests/CommLab.DesktopSmoke/CommLab.DesktopSmoke.csproj -c Release -- --case all
dotnet publish desktop/DBI.CommLab/DBI.CommLab.csproj -c Release -r win-x64 --self-contained true -o artifacts/publish
git diff --check
git status --short
powershell.exe -NoProfile -File tooling/New-CommLabPackage.ps1 -MakeNsis C:\Tools\nsis-3.13\Bin\makensis.exe -SevenZip C:\Tools\7z2606\7z.exe
dotnet run --project tests/CommLab.DesktopSmoke/CommLab.DesktopSmoke.csproj -c Release -- --case verify-package --exe artifacts/publish/DBI.CommLab.exe
dotnet run --project tests/CommLab.DesktopSmoke/CommLab.DesktopSmoke.csproj -c Release -- --case packaged-plc-mqtt --exe artifacts/publish/DBI.CommLab.exe
```

`dotnet publish` ở đây [tạo thư mục trên máy](https://learn.microsoft.com/dotnet/core/deploying/deploy-with-cli). Lệnh đóng gói chạy lại publish vào thư mục mới và đối chiếu với đầu ra của gate, kiểm tên phiên bản, kiến trúc và mã nguồn. Dùng `-Pilot` khi kiểm trước commit. Manifest đánh dấu đây là lượt thử, không dùng để nghiệm thu HEAD sạch. Script tạo ZIP, bộ cài NSIS và `artifacts/manifest.json`. Hai gói chưa ký số. Giữ manifest ở nơi tin cậy. SHA-256 chỉ giúp phát hiện khác biệt so với manifest. Không gắn tag hoặc chạy luồng phát hành Electron.

Khi thử gói, harness so sánh SHA-256 từng tệp, đối chiếu ZIP, bộ cài, phiên bản, commit và runtime. Trước khi chạy lại, giữ bản sao các artifact và log cần đối chiếu. Ca `packaged-plc-mqtt` dùng đúng EXE đã chỉ định với thư mục dữ liệu tạm. Khi cửa sổ mở, kiểm tra đường dẫn module runtime từ thư mục publish. Bài thử đọc 40001, quan sát hai broker, dùng subscriber riêng để kiểm tra publish, ngắt từng kết nối và mở lại offline. Chỉ in PASS khi process đã thoát sạch. Thử trên máy có SDK không xác minh được cài mới trên VM sạch.

Kiểm tra tĩnh NSIS dùng [7-Zip x64](https://github.com/ip7z/7zip/releases/tag/26.06). Script chỉ giải nén phần chứa chương trình trong thư mục thử mới. Sau khi xác minh, bản cũ do script sinh ra được giữ ở thư mục riêng trong `artifacts`. Lượt thử trước commit có lệnh riêng `--case package-pilot --exe artifacts/publish/DBI.CommLab.exe`. Không dùng gói pilot cho máy triển khai.

## Tương thích với CommTest 1.0.10

Dùng NSIS Unicode theo người dùng, không tự khởi động. [CommTest 1.0.10](https://github.com/buiminhduc23011/DBI.CommLab/releases/tag/v1.0.10) có `appId` là `com.dbivn.commtest`. Tag dùng electron-builder với chế độ cho phép chọn thư mục. Từ namespace UUID v5 của electron-builder và appId này, khóa của phiên bản cũ dự kiến là `1535fb21-7399-59cf-bd9d-c271d8a03581`. Đối chiếu [quy tắc NSIS của electron-builder](https://www.electron.build/docs/nsis/) và registry thực trên VM. Hash SHA-256 của DBI.CommTest-Setup-1.0.10.exe từ GitHub là `5E63A63E89E7877FC86065464906C09582D06A53688C7F1FDBC673060CD7FDE0`.

Bộ cài mới nhận diện khóa cũ ở HKCU hoặc HKLM, giữ nguyên đăng ký và thư mục cũ, kể cả SQLite bên trong backend. Dùng thư mục mã riêng trong `%LOCALAPPDATA%\Programs\DBI.CommLab` và khóa uninstall riêng theo người dùng. Đây là quy trình chuyển sang bản mới có thể quay lui bằng bản sao. Khả năng nâng cấp tại chỗ chưa được xác minh. Không dùng uninstaller CommTest để dọn backend. Không khởi động ứng dụng sau cài đặt. Thư mục làm việc của CommLab ở `%LOCALAPPDATA%\DBI.CommLab\2.0`. Chỉ nhập khi người dùng chọn tệp xuất đã xác minh. Xem [hướng dẫn chuyển dữ liệu và các khác biệt 1.x](MIGRATION.md).

## Ranh giới thử nghiệm

Chỉ thử cài đặt, nâng cấp, gỡ và rollback trên Windows VM được provision riêng, mạng cô lập, dùng dữ liệu giả. Giữ snapshot sạch trước từng ca. Trước nâng cấp, giữ cả bản sao Chromium đã đóng, SQLite và WAL, bộ cài, manifest và snapshot. Đối chiếu ID, thứ tự, số 0 đầu, Unicode, giá trị, chế độ R/W và cài đặt PLC. Không xem kết quả từ source tag hoặc tệp đã giải nén là kết quả của bộ cài. Không dùng PLC thật hay broker bên ngoài để thử.

Theo yêu cầu ưu tiên kiểm tra tính năng, không chạy so sánh RAM giữa 1.x và 2.0. Độ trễ phản hồi cửa sổ và nhận dữ liệu khi có tải xem [kiểm thử MQTT](MQTT-EXPLORER.md). Ca cross-protocol còn đo thời gian từ đổi giá trị trên simulator đến khi đọc được ô mới qua UI Automation. Số đo gồm thời gian chờ chu kỳ poll và truy vấn giao diện.

Bài kiểm tra dùng [Windows Job Object](https://learn.microsoft.com/windows/win32/api/winnt/ns-winnt-jobobject_basic_process_id_list) riêng cho cây tiến trình. Chỉ báo thành công khi chương trình đã đóng và không còn tiến trình con. Trong trường hợp lỗi chỉ thu hồi tiến trình thuộc lần thử.
