# Hướng dẫn deploy ePriTracker

Tài liệu cho người deploy (chưa cần có server sẵn – đọc trước để chọn server phù hợp). Hệ thống gồm 3 phần:

| Phần | Công nghệ | Chạy ở đâu |
|---|---|---|
| Backend (repo này) | ASP.NET Core 8 + Hangfire + Playwright (Chromium) | Server, sau reverse proxy HTTPS |
| Frontend (repo `ePriTracker`) | React + Vite – build ra file tĩnh | Cùng server (Nginx/IIS) hoặc dịch vụ static hosting |
| Cơ sở dữ liệu | SQL Server (Express là đủ) | Cùng server hoặc dịch vụ SQL riêng |

Ví dụ trong tài liệu dùng `api.your-domain.com` cho backend và `your-domain.com` cho frontend – thay bằng tên miền thật.

---

## 0. Chọn server

- **Tối thiểu:** 2 vCPU, 4 GB RAM, 30 GB ổ đĩa (Chromium của Playwright và SQL Server cần RAM). Load test trên laptop: một instance chịu ổn định ~600 request/giây với các API đọc.
- **Hệ điều hành – chọn một:**
  - **Windows Server** + IIS + SQL Server Express: gần với máy dev nhất, dễ cho nhóm.
  - **Ubuntu 22.04/24.04** + Nginx + SQL Server for Linux (cần ≥ 2 GB RAM riêng cho SQL Server) hoặc SQL Server ở dịch vụ khác.
- Cần: .NET 8 **ASP.NET Core Runtime** (hoặc Hosting Bundle trên Windows/IIS), PowerShell (để cài Chromium), Node.js 20+ (chỉ để build frontend, có thể build trên máy dev rồi copy `dist/`).
- **Lưu ý về IP:** HACOM, GearVN (Cloudflare) và Tiki có thể chặn IP của datacenter. Sau khi deploy phải thử cào từng sàn (bước 7). Không được lách chặn (đổi IP, giả trình duyệt) – sàn nào chặn thì coi như không hỗ trợ trên server đó; hệ thống tự tạm dừng sàn bị chặn và giữ nguyên giá cũ.

---

## 1. Chuẩn bị bí mật (trước khi deploy)

Các khoá cũ từng nằm trong lịch sử git của repo công khai → **phải tạo mới, không dùng lại**:

| Bí mật | Lấy ở đâu |
|---|---|
| Mật khẩu ứng dụng Gmail (SMTP) | Google Account → Security → App passwords: **thu hồi cái cũ**, tạo cái mới |
| YouTube Data API key | Google Cloud Console → Credentials: **xoá key cũ**, tạo key mới (nên giới hạn theo IP server) |
| Khoá JWT | Tự sinh, ≥ 32 byte: `openssl rand -base64 64` (Linux) hoặc PowerShell 7: `[Convert]::ToBase64String([Security.Cryptography.RandomNumberGenerator]::GetBytes(64))` |
| Google OAuth Client ID | Google Cloud Console → OAuth client (Web): thêm `https://your-domain.com` vào **Authorized JavaScript origins** |

Bí mật chỉ đặt bằng **biến môi trường trên server**, không bao giờ ghi vào `appsettings*.json` (có test chặn việc này).

---

## 2. Tạo cơ sở dữ liệu

Lịch sử migration không dựng được database trống, nên dùng script có sẵn (schema theo model hiện tại + đánh dấu mọi migration đã chạy + 2 role `Admin`, `User`):

```powershell
sqlcmd -S <server> -E -Q "CREATE DATABASE [ePriTracker]"
sqlcmd -S <server> -E -I -d ePriTracker -i deploy/create-database.sql
```

(`-E` = đăng nhập Windows; dùng `-U <user> -P <password>` nếu SQL Server dùng tài khoản SQL. `-I` là bắt buộc.)

- Các bảng của Hangfire được backend **tự tạo** ở lần chạy đầu – tài khoản SQL của backend cần quyền tạo bảng trên database này.
- Sau này có migration mới: `dotnet ef database update --project ePriTrackerBackend --connection "<chuỗi kết nối server>"` chạy bình thường.
- Đổi model / thêm migration → chạy lại `deploy/generate-create-database.ps1` để cập nhật `create-database.sql`.

---

## 3. Build và cài backend

Trên máy dev (thư mục chứa `.sln`):

```powershell
dotnet publish ePriTrackerBackend -c Release -o publish
```

Copy thư mục `publish/` lên server, rồi **cài Chromium cho Playwright** ngay trong thư mục đó (bắt buộc – thiếu thì cào Tiki, sự kiện CellphoneS, tìm kiếm HACOM sẽ lỗi):

```bash
# Linux (cài luôn thư viện hệ thống Chromium cần)
pwsh ./playwright.ps1 install --with-deps chromium
# Windows
powershell -ExecutionPolicy Bypass -File .\playwright.ps1 install chromium
```

### Biến môi trường của backend

| Biến | Giá trị | Bắt buộc |
|---|---|---|
| `ASPNETCORE_ENVIRONMENT` | `Production` | Có (mặc định nếu không đặt) |
| `ConnectionStrings__DBConnection` | `Server=...;Database=ePriTracker;User Id=...;Password=...;TrustServerCertificate=True;` | Có |
| `JwtSettings__SecretKey` | khoá JWT mới (bước 1) | Có – thiếu thì backend không khởi động |
| `Cors__AllowedOrigins__0` | `https://your-domain.com` (thêm `__1`, `__2`… nếu có nhiều tên miền, ví dụ `https://www.your-domain.com`) | Có – thiếu thì backend không khởi động |
| `SmtpSettings__Password` | app password Gmail mới | Có (đăng ký cần OTP qua email) |
| `Authentication__Google__ClientId` | Client ID Google | Nếu dùng đăng nhập Google |
| `YouTubeApiKey` | key mới | Không (thiếu thì không có video review) |
| `ASPNETCORE_FORWARDEDHEADERS_ENABLED` | `true` | Có khi chạy sau **Nginx** (để biết IP thật của người dùng cho giới hạn đăng nhập). IIS tự xử lý, không cần |
| `ASPNETCORE_URLS` | `http://127.0.0.1:5000` | Khi chạy sau Nginx (Kestrel chỉ nghe nội bộ) |

Khác so với máy dev (đã cấu hình sẵn trong code):
- Swagger và dashboard Hangfire **tắt** ở Production; trạng thái job xem ở trang Admin.
- HTTPS + HSTS bật; JWT dùng Issuer/Audience `ePriTracker` (`appsettings.Production.json`) – mọi người đăng nhập lại sau khi deploy.
- CORS chỉ cho các tên miền trong `Cors__AllowedOrigins__*`.

### Chạy như dịch vụ

**Linux (systemd)** – `/etc/systemd/system/epritracker.service`:

```ini
[Unit]
Description=ePriTracker backend
After=network.target

[Service]
WorkingDirectory=/opt/epritracker/publish
ExecStart=/usr/bin/dotnet /opt/epritracker/publish/ePriTrackerBackend.dll
Restart=always
RestartSec=10
User=epritracker
Environment=ASPNETCORE_ENVIRONMENT=Production
Environment=ASPNETCORE_URLS=http://127.0.0.1:5000
Environment=ASPNETCORE_FORWARDEDHEADERS_ENABLED=true
EnvironmentFile=/etc/epritracker/secrets.env

[Install]
WantedBy=multi-user.target
```

`/etc/epritracker/secrets.env` (quyền `chmod 600`, chủ sở hữu root) chứa các dòng `ConnectionStrings__DBConnection=...`, `JwtSettings__SecretKey=...`, `Cors__AllowedOrigins__0=...`, `SmtpSettings__Password=...`… Sau đó: `sudo systemctl enable --now epritracker`, xem log: `journalctl -u epritracker -f`.

**Windows (IIS)** – cài .NET 8 Hosting Bundle, tạo site trỏ vào thư mục `publish`, Application Pool đặt **No Managed Code** và **Start Mode = AlwaysRunning** (Hangfire chạy job nền, không được để IIS tắt app khi rảnh – bật thêm *Preload Enabled* cho site). Biến môi trường đặt trong `web.config` (phần `<environmentVariables>` của `aspNetCore`) hoặc biến môi trường hệ thống; không commit file chứa bí mật.

### Reverse proxy + HTTPS (Nginx)

```nginx
server {
    server_name api.your-domain.com;
    location / {
        proxy_pass         http://127.0.0.1:5000;
        proxy_http_version 1.1;
        proxy_set_header   Upgrade $http_upgrade;
        proxy_set_header   Connection "upgrade";
        proxy_set_header   Host $host;
        proxy_set_header   X-Forwarded-For $proxy_add_x_forwarded_for;
        proxy_set_header   X-Forwarded-Proto $scheme;
        proxy_read_timeout 120s;   # thêm sản phẩm / gợi ý có thể chờ sàn lâu
    }
}
```

Backend đã tự nén JSON (Brotli/Gzip, trừ `/api/auth` và `/hubs`), nên ở khối `api.your-domain.com` **không cần** bật `gzip` của Nginx – Nginx không nén lại response đã nén. Nén file tĩnh của frontend thì bật ở khối frontend (bước 4).

Chứng chỉ HTTPS miễn phí: `sudo certbot --nginx -d api.your-domain.com -d your-domain.com`.

---

## 4. Build và cài frontend

Trong repo `ePriTracker`, xem thêm `DEPLOY.md` của repo đó:

```powershell
copy .env.production.example .env.production   # sửa VITE_API_BASE_URL=https://api.your-domain.com
npm ci
npm run build                                   # kết quả trong dist/
```

Copy `dist/` lên server. Đây là ứng dụng một trang (SPA) – mọi đường dẫn không phải file phải trả về `index.html`:

```nginx
server {
    server_name your-domain.com;
    root /var/www/epritracker;
    index index.html;
    gzip on;                                   # nén JS/CSS/HTML của frontend
    gzip_types text/css application/javascript image/svg+xml application/json;
    location / { try_files $uri /index.html; }
    location /assets/ { expires 1y; add_header Cache-Control "public, immutable"; }
}
```

---

## 5. Tạo tài khoản Admin

1. Đăng ký tài khoản trên website và xác thực email.
2. Sửa email trong `deploy/promote-admin.sql`, rồi chạy: `sqlcmd -S <server> -E -I -d ePriTracker -i deploy/promote-admin.sql`
3. Đăng xuất, đăng nhập lại để nhận quyền Admin.

---

## 6. Kiểm tra sau khi deploy

- [ ] Mở `https://your-domain.com`, đăng ký → nhận email OTP → đăng nhập.
- [ ] Đăng nhập Google (nếu bật).
- [ ] Thêm thử **một sản phẩm của từng sàn** (Tiki, CellphoneS, HACOM, GearVN).
- [ ] Trang Admin → Scraper Monitoring: không có sàn nào báo bị chặn (403/429); Background jobs chạy (job giá mỗi phút, sự kiện 15/30 phút).
- [ ] Trang Events có sự kiện CellphoneS/HACOM/GearVN (đồng bộ ngay khi backend khởi động).
- [ ] Chuông thông báo cập nhật (SignalR qua Long Polling, đi qua proxy bình thường).
- [ ] Gõ sai mật khẩu 5 lần → lần sau bị chặn 15 phút (thông báo "Too many…").

---

## 7. Vận hành

- **Sao lưu database hằng ngày** (SQL Server Agent / cron + `sqlcmd BACKUP DATABASE`), giữ ít nhất 7 bản, thỉnh thoảng thử khôi phục.
- **Cập nhật phiên bản:** sao lưu DB → chạy migration mới (nếu có) → dừng dịch vụ → thay thư mục `publish` → chạy lại. Frontend: build lại và thay `dist/`.
- **Giới hạn:**
  - Giới hạn đăng nhập, cache và khoá chống cào trùng nằm trong bộ nhớ của một instance – chạy nhiều instance thì cần Redis và giới hạn ở gateway.
  - Gmail giới hạn ~500 email/ngày; nhiều người dùng thì chuyển sang dịch vụ email (SendGrid, Mailgun…) – chỉ cần đổi `SmtpSettings__*`.
  - Tốc độ gọi mỗi sàn được giới hạn trong `appsettings.json` (`Scraping:Platforms:*:MinIntervalMs`) – không giảm các giá trị này.
- **Đổi khoá JWT** (mọi người phải đăng nhập lại): thay `JwtSettings__SecretKey` rồi khởi động lại.
