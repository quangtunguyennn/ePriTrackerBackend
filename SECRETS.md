# Cấu hình bí mật (secrets)

`appsettings.json` nằm trên GitHub nên **không chứa bí mật**. Ba giá trị sau được đặt ngoài repo:

| Khoá | Dùng cho | Thiếu thì sao |
|---|---|---|
| `JwtSettings:SecretKey` | Ký token đăng nhập (≥ 32 byte) | Máy dev: **tự sinh** lần chạy đầu. Server: **không khởi động**, báo lỗi kèm hướng dẫn |
| `YouTubeApiKey` | Video review ở trang chi tiết | Không có video review, phần còn lại vẫn chạy |
| `SmtpSettings:Password` | Gửi email thông báo và OTP đăng ký (Gmail app password) | Không gửi email thông báo; đăng ký mới không nhận được OTP và phải gửi lại khi SMTP hoạt động |

Test `CommittedAppSettings_ContainNoSecrets` sẽ báo đỏ nếu ai đó dán lại bí mật vào `appsettings.json`.

## Máy dev (User Secrets)

**Không cần làm gì để chạy được.** Lần chạy đầu ở môi trường Development (mọi profile trong `launchSettings.json`, cả IIS Express), backend thấy chưa có khoá JWT sẽ tự sinh 64 byte ngẫu nhiên và lưu vào User Secrets – các lần sau dùng lại khoá đó.

YouTube và email thông báo là tuỳ chọn; SMTP là bắt buộc để xác thực đăng ký mới. Để cấu hình, chạy script ở thư mục gốc repo (ô nhập bị ẩn, Enter để bỏ qua):

```powershell
powershell -ExecutionPolicy Bypass -File .\setup-secrets.ps1
```

### Đăng nhập Google và xác thực đăng ký

- Tạo OAuth client loại **Web application** trong Google Cloud. Thêm `http://localhost:5173` vào **Authorized JavaScript origins** (thay bằng origin frontend thật khi deploy). Nếu ứng dụng ở chế độ Testing, thêm tài khoản vào danh sách test users.
- Đặt client ID (không phải client secret) trong cấu hình backend, ví dụ chạy tại thư mục chứa solution:

  ```powershell
  dotnet user-secrets set "Authentication:Google:ClientId" "<Google client ID>" --project .\ePriTrackerBackend
  ```

  Trên server dùng biến môi trường `Authentication__Google__ClientId`. Tính năng dùng Google Identity Services để gửi ID token tới API và kiểm tra chữ ký, issuer, audience và thời hạn; **không sử dụng client secret hoặc redirect URI `/signin-google`**. Không đưa client secret vào frontend hay source.
- Cấu hình SMTP và `SmtpSettings:Password` qua User Secrets hoặc biến môi trường để gửi OTP; SMTP thiếu hoặc lỗi sẽ trả lỗi, không báo gửi thành công. Nếu gửi thất bại sau khi tạo tài khoản, mở trang xác thực và dùng nút gửi lại sau một phút.
- Trước khi chạy phiên bản mới, sao lưu database và áp dụng migration từ thư mục chứa solution:

  ```powershell
  dotnet ef database update --project .\ePriTrackerBackend
  ```

  Tài khoản cũ vẫn đăng nhập như trước. Tài khoản đăng ký mới phải nhập OTP 6 chữ số trong 10 phút; tối đa 5 lần nhập sai cho mỗi mã, gửi lại tối thiểu cách nhau một phút. Nếu email Google trùng tài khoản có sẵn, hệ thống từ chối đăng nhập Google thay vì tự liên kết.
- Khởi động lại backend sau khi đổi cấu hình. Khi triển khai thực tế, dùng HTTPS cho cả frontend và backend để bảo vệ OTP và token. Giới hạn request hiện lưu trong bộ nhớ của từng backend instance; triển khai nhiều instance cần thêm giới hạn tập trung ở gateway.
- Client ID là thông tin công khai, nhưng client secret hoặc mật khẩu SMTP phải giữ bí mật; nếu từng bị lộ, thu hồi và tạo mới.

Đổi khoá JWT (mọi người dùng phải đăng nhập lại): xoá khoá rồi chạy lại backend để nó tự sinh khoá mới:

```powershell
dotnet user-secrets remove "JwtSettings:SecretKey" --project ePriTrackerBackend
```

Giá trị lưu tại `%APPDATA%\Microsoft\UserSecrets\928ce124-4681-44de-914f-6070de5dc811\secrets.json` – ngoài repo. Mỗi máy có JWT key riêng là bình thường: token tạo trên máy này không dùng được ở máy khác.

> Chạy lệnh/script trong terminal của chính bạn (Windows Terminal, Developer PowerShell). Công cụ chạy dạng ứng dụng đóng gói (MSIX, vd ứng dụng Claude desktop) bị Windows chuyển `%APPDATA%` sang thư mục ảo riêng → Visual Studio không thấy file.

### Database riêng của từng máy

`appsettings.json` dùng chung cho cả nhóm nên luôn trỏ tới LocalDB `(localdb)\MSSQLLocalDB`, database `ePriTracker2`. **Không sửa chuỗi kết nối trong file này** (commit lên sẽ làm hỏng máy người khác). Máy dùng SQL Server khác (vd SQL Express) hoặc database tên khác thì ghi đè bằng User Secrets, chạy tại thư mục chứa solution:

```powershell
dotnet user-secrets set "ConnectionStrings:DBConnection" "Server=localhost\SQLEXPRESS01;Database=ePriTracker2;Trusted_Connection=True;TrustServerCertificate=True;" --project .\ePriTrackerBackend
```

Bỏ ghi đè để quay về LocalDB: `dotnet user-secrets remove "ConnectionStrings:DBConnection" --project .\ePriTrackerBackend`.

## Server / máy demo (biến môi trường)

Dấu `:` đổi thành `__`:

```
JwtSettings__SecretKey=...
YouTubeApiKey=...
SmtpSettings__Password=...
```

## Thời hạn đăng nhập

`JwtSettings:DurationInMinutes` trong `appsettings.json` (mặc định 60, giới hạn 5 – 1440 phút).

## Thu hồi các key cũ đã lộ trên GitHub

Các giá trị cũ vẫn còn trong lịch sử Git, nên **phải thu hồi và tạo mới** (chủ tài khoản thực hiện):

1. **Gmail app password**: https://myaccount.google.com/apppasswords → xoá mật khẩu ứng dụng cũ → tạo mới → nhập bằng `setup-secrets.ps1`.
2. **YouTube API key**: Google Cloud Console → APIs & Services → Credentials → xoá hoặc "Regenerate key"; nên giới hạn key chỉ cho YouTube Data API v3 → nhập bằng `setup-secrets.ps1`.
3. **JWT key**: mỗi máy tự sinh (xem trên). Mọi token cũ tự hết hiệu lực.

Không cần viết lại lịch sử Git: key cũ đã thu hồi thì không còn dùng được.

### CORS khi chạy frontend ở cổng khác

Backend chỉ nhận request từ trình duyệt của các địa chỉ trong `Cors:AllowedOrigins` (máy dev: `http://localhost:5173` trong `appsettings.Development.json`). Nếu Vite chạy ở cổng khác (vd 5174 vì 5173 đang bận), thêm địa chỉ đó cho máy mình mà không sửa file chung:

```powershell
dotnet user-secrets set "Cors:AllowedOrigins:2" "http://localhost:5174" --project .\ePriTrackerBackend
```

Trên server dùng biến môi trường `Cors__AllowedOrigins__0=https://your-domain.com` – xem `DEPLOY.md`.
