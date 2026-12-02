# Tích hợp đăng nhập Google và xác thực email

## Chuẩn bị

- Frontend local: `http://localhost:5173`.
- Backend local khi chạy profile `http`: `http://localhost:5130`. Cổng thực tế phụ thuộc profile backend; đặt `VITE_API_BASE_URL` bằng địa chỉ backend, không phải frontend.
- Backend phải được cập nhật migration và cấu hình Google Client ID, SMTP trước khi thử. Xem [SECRETS.md](./SECRETS.md).
- Trong Google Cloud, thêm origin frontend, ví dụ `http://localhost:5173`, vào **Authorized JavaScript origins**. Nếu OAuth consent screen ở chế độ Testing, thêm tài khoản Google vào test users.
- Đăng nhập Google dùng **Google Identity Services**, không dùng callback `/signin-google`. Frontend chỉ cần Client ID công khai; không đưa client secret hoặc mật khẩu SMTP vào frontend.
- Khi triển khai thực tế, dùng HTTPS cho cả frontend và backend.

Các request bên dưới dùng `Content-Type: application/json`. Có thể gửi `Accept-Language: vi` để nhận thông báo tiếng Việt nếu backend có bản dịch; không dựa vào nội dung `message` để quyết định luồng.

## 1. Đăng ký bằng email và mật khẩu

### Đăng ký

`POST /api/auth/register`

```json
{
  "firstName": "An",
  "lastName": "Nguyen",
  "email": "an@example.com",
  "password": "ExamplePassword123"
}
```

- `firstName`, `lastName`: bắt buộc, tối đa 50 ký tự.
- `email`: bắt buộc, đúng định dạng email, tối đa 255 ký tự.
- `password`: bắt buộc, từ 8 đến 256 ký tự.

Phản hồi:

| HTTP | Ý nghĩa | Hành động frontend |
|---|---|---|
| `200` | Tài khoản được tạo, backend đã gửi OTP. Body: `{ "message": "Check your email for the verification code." }` | Chuyển sang màn hình nhập mã, giữ email đã nhập. Chưa đăng nhập tự động. |
| `400` | Email đã được dùng, hoặc dữ liệu không hợp lệ. | Hiển thị lỗi; cho phép người dùng mở màn hình xác thực nếu tài khoản đang chờ xác thực. |
| `409` | Request đăng ký xung đột với thay đổi tài khoản đồng thời. | Báo người dùng thử lại. |
| `503` | Không gửi được email xác thực. Tài khoản **có thể đã được tạo**. | Cho người dùng sang màn hình xác thực để gửi lại mã sau khi SMTP hoạt động; không đăng ký lại ngay. |
| `503` với `code: "default_role_unavailable"` | Backend thiếu role `User`; tài khoản chưa được tạo. | Báo chức năng tạm thời không khả dụng và liên hệ hỗ trợ. |

Email đã thuộc tài khoản Google cũng được coi là đã sử dụng: không tạo tài khoản thứ hai. Có thể hướng dẫn người dùng thử đăng nhập Google mà không suy ra email đó dùng phương thức nào.

Tài khoản đăng ký mới không đăng nhập được bằng mật khẩu trước khi xác thực. Các tài khoản cũ vẫn đăng nhập như trước.

Tài khoản có `IsActive` khác `true` không thể đăng nhập bằng mật khẩu hoặc Google.
JWT đã cấp cũng bị từ chối ở request được bảo vệ tiếp theo sau khi tài khoản bị
vô hiệu hóa; frontend xử lý `401` bằng cách xóa phiên và yêu cầu đăng nhập lại.
Admin có thể tra cứu và vô hiệu hóa tài khoản thường qua các API trong
[`admin-users.http`](./ePriTrackerBackend/admin-users.http); không thể vô hiệu
hóa tài khoản Admin qua API này. Kết nối SignalR đang mở được ngắt trên instance
thực hiện thao tác; triển khai nhiều instance cần cơ chế ngắt kết nối liên instance.

### Xác thực OTP

`POST /api/auth/verify-email`

```json
{
  "email": "an@example.com",
  "code": "012345"
}
```

`code` là **chuỗi** gồm đúng 6 chữ số; giữ số `0` ở đầu. Mã có hiệu lực 10 phút, chỉ dùng một lần và bị khóa sau 5 lần nhập sai.

| HTTP | Ý nghĩa |
|---|---|
| `200` | Email đã xác thực. Hiển thị thành công và đưa người dùng đến đăng nhập. |
| `400` | Mã không hợp lệ, hết hạn, đã dùng hoặc hết lượt thử; hoặc dữ liệu đầu vào không hợp lệ. Cho phép gửi lại mã. |

### Gửi lại OTP

`POST /api/auth/resend-verification`

```json
{ "email": "an@example.com" }
```

`200` trả thông báo chung: nếu tài khoản đang chờ xác thực và đủ điều kiện, mã sẽ được gửi. **Không suy ra email đã tồn tại hoặc email đã được gửi** từ phản hồi này. Mỗi tài khoản phải chờ ít nhất một phút giữa các lần gửi. Mã mới thay thế mã cũ.

`503` nghĩa là không gửi được email; thông báo cho người dùng thử lại sau. Màn hình xác thực nên cho phép nhập lại email để phục hồi nếu người dùng đóng hoặc tải lại trang.

### Đăng nhập sau xác thực

`POST /api/auth/login`

```json
{ "email": "an@example.com", "password": "ExamplePassword123" }
```

Thành công `200`:

```json
{ "token": "<JWT của ứng dụng>", "userRoles": ["User"] }
```

`401` trả thông báo chung `Invalid email or password.`; trường hợp chưa xác thực email cũng trả `401`, không có mã lỗi riêng. Cho người dùng đường dẫn đến màn hình xác thực/gửi lại OTP.

## 2. Đăng nhập Google

Sau khi backend được cập nhật và migration được áp dụng, làm theo [contract Google OTP](./FRONTEND_GOOGLE_OTP_PROPOSAL.md). `POST /api/auth/google` có thể trả JWT hoặc `status: "otp_required"` cùng challenge; frontend không được coi mọi response `200` là đăng nhập thành công.

Backend đang chạy phiên bản cũ vẫn cấp JWT ngay cho Google mới và trả `409` khi email đã tồn tại. Phối hợp nâng cấp backend và frontend để tránh nhầm contract giữa hai phiên bản.

## 3. Thêm mật khẩu cho tài khoản Google

Xem [contract thêm mật khẩu qua OTP](./FRONTEND_PASSWORD_SETUP.md) để tích hợp `hasPassword`, gửi mã, xác thực và xử lý lỗi.

## 4. Dùng JWT và xử lý lỗi chung

- Gửi `Authorization: Bearer <JWT của ứng dụng>` với các API yêu cầu đăng nhập. `userRoles` dùng để điều hướng/hiển thị; backend vẫn kiểm tra quyền.
- `GET /api/auth/me` yêu cầu JWT; response có `userName`, `userEmail`, `roles`, `hasPassword`.
- Các endpoint POST đăng ký, đăng nhập, Google và OTP dùng chung giới hạn **20 request/phút/IP** trên mỗi instance. Khi nhận `429`, báo người dùng chờ rồi thử lại; không giả định luôn có JSON body.
- Lỗi nghiệp vụ thường có dạng `{ "message": "..." }`. Lỗi kiểm tra dữ liệu tự động của ASP.NET có thể có dạng validation problem với trường `errors` thay vì `message`; lỗi mạng cũng có thể không có response.
- Không ghi mật khẩu, OTP, Google ID token hoặc JWT vào log, URL hay thông báo lỗi. Không chia sẻ client secret.

## Kiểm tra tích hợp

1. Đăng ký mới → nhận OTP → đăng nhập trước xác thực bị từ chối → nhập OTP đúng → đăng nhập thành công.
2. Thử OTP sai, hết hạn, đã dùng; thử gửi lại và chờ tối thiểu một phút.
3. Với backend mới: thử Google với email tài khoản mật khẩu; OTP đúng liên kết vào user cũ, giữ mật khẩu và roles. Tài khoản Admin không được liên kết Google mới.
4. Với backend mới: Google chưa tồn tại nhận challenge, OTP đúng tạo tài khoản; lần sau đăng nhập ngay. Thử lại challenge đã dùng và các request đồng thời.
5. Kiểm tra khi SMTP/Google chưa cấu hình, khi bị `429` và khi backend không kết nối được.
6. Tài khoản Google chưa có mật khẩu → setup OTP → thêm mật khẩu → đăng nhập bằng cả Google và email/mật khẩu vào cùng tài khoản; thử OTP sai, gửi lại, timeout và request lặp lại.
