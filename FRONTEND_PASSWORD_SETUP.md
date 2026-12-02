# Contract frontend: thêm mật khẩu cho tài khoản Google

## Trạng thái triển khai

- Backend đã có mã cho các API dưới đây. Migration `AddPasswordSetupChallenge` đã được áp dụng vào database local `ePriTracker2`.
- Chưa xác nhận backend đang chạy đã được cập nhật hoặc khởi động lại; migration ở local không có nghĩa các môi trường khác đã được triển khai.
- Cần triển khai backend mới, áp dụng migration tương ứng và cấu hình SMTP ở môi trường cần tích hợp.
- Contract đăng nhập Google/OTP hiện tại: [FRONTEND_GOOGLE_OTP_PROPOSAL.md](./FRONTEND_GOOGLE_OTP_PROPOSAL.md).

## Luồng giao diện

1. Người dùng đăng nhập bằng JWT ứng dụng, mở phần cài đặt tài khoản.
2. Gọi `GET /api/auth/me`. Nếu `hasPassword` là `false`, có thể hiển thị chức năng **Thêm mật khẩu**. Backend vẫn kiểm tra điều kiện khi thực hiện.
3. Gọi `POST /api/auth/password/setup`. Khi nhận `status: "otp_required"`, hiển thị `maskedEmail`, giữ `challengeId` trong bộ nhớ và mở màn hình nhập OTP cùng mật khẩu mới.
4. Nếu cần mã mới, gọi `POST /api/auth/password/setup/resend`; chỉ báo đã gửi khi nhận `status: "otp_sent"`.
5. Gọi `POST /api/auth/password/setup/verify`. Chỉ báo thành công khi nhận `status: "password_added"`, sau đó gọi lại `/api/auth/me` để cập nhật giao diện.

Không yêu cầu người dùng nhập email để nhận OTP: backend xác định user từ JWT và gửi tới email đã xác thực của tài khoản đó. Challenge không phải JWT và chỉ dùng cho luồng thêm mật khẩu; không dùng OTP đăng ký hoặc OTP liên kết Google.

## Điều kiện

- Tài khoản đang hoạt động, có Google đã liên kết, email đã xác thực và chưa có mật khẩu.
- **Tài khoản Admin không được dùng luồng này.**
- `hasPassword` chỉ phục vụ hiển thị, không chứng minh tài khoản đủ điều kiện. Backend kiểm tra lại các điều kiện khi gửi lại và hoàn tất.
- Không thể ghi đè mật khẩu đã có; đổi hoặc đặt lại mật khẩu là luồng khác.
- Sau khi thêm mật khẩu, user ID, dữ liệu, roles và liên kết Google không thay đổi. Người dùng có thể đăng nhập bằng Google hoặc email/mật khẩu vào cùng tài khoản.
- Nếu email đã thuộc tài khoản Google, đăng ký bằng email không tạo tài khoản thứ hai. Có thể hướng dẫn người dùng thử đăng nhập Google, nhưng không suy ra phương thức đăng nhập của email tùy ý.

## API

Tất cả endpoint bên dưới yêu cầu header:

```http
Authorization: Bearer <application JWT>
```

Với request có JSON body, gửi thêm `Content-Type: application/json`. Địa chỉ backend phụ thuộc môi trường.

### 1. Lấy trạng thái tài khoản

`GET /api/auth/me`

`200`:

```json
{
  "userName": "An Nguyen",
  "userEmail": "an@example.com",
  "roles": ["User"],
  "hasPassword": false
}
```

Các trường cũ được giữ nguyên; `hasPassword` là trường mới. `true` nghĩa là tài khoản đã có mật khẩu; API không trả mật khẩu hoặc hash.

### 2. Bắt đầu và gửi OTP

`POST /api/auth/password/setup`

Không cần request body. `200` khi backend đã gửi email và lưu challenge:

```json
{
  "status": "otp_required",
  "challengeId": "<opaque challenge>",
  "maskedEmail": "a***@example.com"
}
```

Lưu `challengeId` trong bộ nhớ frontend để gửi ở các bước tiếp theo. Bắt đầu lại thành công trong khi challenge cũ còn hạn sẽ thay thế challenge cũ, nhưng không reset giới hạn gửi hoặc số lần nhập sai.

### 3. Gửi lại OTP

`POST /api/auth/password/setup/resend`

```json
{ "challengeId": "<opaque challenge>" }
```

`200`:

```json
{ "status": "otp_sent" }
```

Sau khi gửi và lưu thành công, mã mới thay thế mã cũ; thời hạn challenge không được gia hạn.

### 4. Xác thực OTP và lưu mật khẩu

`POST /api/auth/password/setup/verify`

```json
{
  "challengeId": "<opaque challenge>",
  "code": "012345",
  "password": "ExamplePassword123"
}
```

- `code`: chuỗi gồm đúng 6 chữ số; giữ số `0` đầu.
- `password`: dài 8–256 ký tự, không rỗng hoặc chỉ gồm khoảng trắng.

`200`:

```json
{ "status": "password_added" }
```

Chỉ nhận `200` sau khi mật khẩu đã được lưu dạng hash và challenge được tiêu thụ. Gửi lại verify sau khi thành công thường nhận `409 password_exists`; không ghi đè mật khẩu.

## Giới hạn

| Giới hạn | Giá trị |
|---|---|
| OTP | 6 chữ số; hiệu lực 10 phút từ lúc gửi, chỉ dùng một lần |
| Challenge | 20 phút từ lúc bắt đầu; gửi lại không gia hạn |
| Nhập sai OTP | Tối đa 5 lần; lần sai thứ 5 trả `attempts_exceeded` |
| Gửi OTP | Tối thiểu 60 giây giữa các lần gửi; tối đa 5 lần, bao gồm lần đầu |
| Giới hạn IP | Các endpoint auth dùng chung 20 request/phút/IP trên mỗi instance |

Gửi lại hoặc bắt đầu lại khi challenge còn hạn không reset số lần thử/gửi. Khi hết lượt thử hoặc gửi, chờ challenge hết hạn rồi bắt đầu lại. Nếu OTP hết hạn trước challenge, có thể gửi lại nếu còn lượt. Backend không trả thời điểm hết hạn hoặc số lượt còn lại; đồng hồ giao diện chỉ mang tính tham khảo.

## Lỗi và xử lý

Lỗi nghiệp vụ có dạng `{ "code": "...", "message": "..." }`. Dựa vào `code`, không dựa vào nội dung `message`. Ví dụ:

```json
{ "code": "invalid_otp", "message": "Invalid or expired verification code." }
```

| HTTP | `code` / dạng trả về | Hành động frontend |
|---|---|---|
| `400` | `invalid_otp` | Mã sai hoặc hết hạn; nhập lại hoặc gửi lại nếu còn lượt. |
| `400` | `challenge_expired` | Challenge sai, hết hạn, đã dùng hoặc không thuộc user; bắt đầu lại. |
| `400` | `attempts_exceeded` | Chờ challenge hết hạn rồi bắt đầu lại. |
| `400` | `invalid_password` | Yêu cầu nhập mật khẩu hợp lệ. |
| `400` | Validation problem có `errors` | Dữ liệu thiếu hoặc sai định dạng, ví dụ OTP không đủ 6 chữ số. |
| `401` | `invalid_session` hoặc response không có body | Đăng nhập lại. |
| `403` | `not_eligible` | Tài khoản không đủ điều kiện, bao gồm Admin. |
| `403` | `account_unavailable` | Tài khoản không tồn tại hoặc không hoạt động. |
| `404` | Từ `/api/auth/me` | User không tồn tại; xử lý phiên hiện tại. |
| `409` | `password_exists` | Đã có mật khẩu; không tiếp tục setup, cập nhật lại trạng thái. |
| `409` | `concurrent_request` | Request xung đột; kiểm tra `hasPassword` trước khi thử lại. |
| `429` | `rate_limited` hoặc không có body | Chờ cooldown, hoặc challenge hết hạn nếu đã hết lượt gửi. |
| `503` | `email_unavailable` | Gửi email thất bại; thử lại sau. |

Không giả định mọi lỗi đều có JSON: lỗi mạng, xác thực và `429` từ bộ giới hạn IP có thể không có body.

## SMTP, timeout và challenge bị mất

- Khi nhận `503 email_unavailable`, không báo gửi thành công. Nếu gửi lại thất bại, mã cũ vẫn dùng được nếu chưa hết hạn; email có thể đến muộn, nên chỉ dùng mã được xác nhận gửi thành công gần nhất.
- Nếu **verify timeout hoặc mất mạng**, không suy ra thành công hay thất bại. Gọi `/api/auth/me`: nếu `hasPassword: true` thì mật khẩu đã tồn tại; nếu `false`, có thể thử lại khi challenge còn hợp lệ.
- Nếu **resend timeout hoặc mất mạng**, không biết mã mới đã được lưu hay chưa. Chờ cooldown rồi thử gửi lại nếu còn lượt; không giả định mã nào còn hiệu lực.
- Nếu **bắt đầu timeout hoặc mất challenge** do tải lại/đóng trang, chờ cooldown và gọi bắt đầu lại. Giới hạn của challenge còn hạn vẫn áp dụng.
- Không đưa JWT, challenge, OTP hoặc mật khẩu vào URL, log hoặc analytics.

## Kiểm thử tích hợp

1. Google mới → hoàn tất OTP Google → `/me` trả `hasPassword: false` → setup OTP → thêm mật khẩu → `/me` trả `true`; đăng nhập lại bằng cả hai cách vào cùng user.
2. Tài khoản email/mật khẩu đã liên kết Google vẫn giữ mật khẩu; setup bị từ chối, không ghi đè.
3. Thử OTP sai, hết hạn, đã dùng, sai challenge; gửi lại trước cooldown, hết lượt gửi/nhập.
4. Thử lỗi SMTP, timeout verify/resend, request lặp lại và mất challenge.
5. Thử tài khoản Admin, không hoạt động hoặc JWT hết hạn; không cho thêm mật khẩu.
