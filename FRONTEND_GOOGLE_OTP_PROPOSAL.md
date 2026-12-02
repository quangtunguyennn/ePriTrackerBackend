# Contract backend: đăng nhập Google và OTP

Contract này mô tả phiên bản backend có migration `AddGoogleOtpChallenges`. **Mã đã được cập nhật, nhưng không đồng nghĩa đã triển khai lên server.** Phối hợp phát hành frontend và backend: client cũ giả định mọi response `200` của Google đều có JWT và không tương thích với `otp_required`.

## Luồng

1. Gọi `GET /api/auth/google-config`, dùng `clientId` với Google Identity Services để lấy ID token `credential`.
2. Gửi `credential` tới `POST /api/auth/google`.
3. Nếu response có `token` và `userRoles`, đăng nhập bằng JWT ứng dụng.
4. Nếu response có `status: "otp_required"`, hiển thị `maskedEmail`, giữ `challengeId` trong bộ nhớ và cho người dùng nhập OTP. Chưa đăng nhập.
5. Gọi `POST /api/auth/google/verify`. Chỉ đăng nhập khi nhận JWT ứng dụng.
6. Gọi `POST /api/auth/google/resend` nếu cần mã mới. Nếu challenge hết hạn hoặc bị mất, bắt đầu lại bằng Google.

Không yêu cầu nhập email hoặc chọn user trong màn hình OTP. Không dùng Google ID token hoặc challenge để gọi API yêu cầu đăng nhập. Trạng thái liên kết được lưu ở backend, không dựa vào localStorage.

## API

Các request dùng `Content-Type: application/json`.

### `POST /api/auth/google`

```json
{ "credential": "<Google ID token>" }
```

`200` — đã liên kết và được phép đăng nhập:

```json
{ "token": "<application JWT>", "userRoles": ["User"] }
```

`200` — cần OTP; không có JWT:

```json
{
  "status": "otp_required",
  "challengeId": "<opaque challenge>",
  "maskedEmail": "u***@example.com"
}
```

Frontend kiểm tra hình dạng response: chỉ đăng nhập nếu có `token` và `userRoles`; nếu `status` là `otp_required` thì hiển thị OTP. Với response không nhận diện được, báo lỗi thay vì giả định thành công.

### `POST /api/auth/google/verify`

```json
{ "challengeId": "<opaque challenge>", "code": "012345" }
```

`code` là chuỗi gồm đúng 6 chữ số; giữ số `0` đầu. `200` thành công:

```json
{ "token": "<application JWT>", "userRoles": ["User"] }
```

Challenge và OTP chỉ dùng một lần. Nếu request bị timeout, không suy ra liên kết thành công; thử đăng nhập Google lại.

### `POST /api/auth/google/resend`

```json
{ "challengeId": "<opaque challenge>" }
```

`200`:

```json
{ "status": "otp_sent" }
```

Chỉ báo đã gửi khi nhận `200`. Mã mới thay thế mã cũ. Nếu `503`, mã mới không được kích hoạt; có thể nhập mã cũ còn hiệu lực hoặc thử gửi lại. Với timeout/lỗi mạng, không thể biết email đã được gửi hay chưa; thử gửi lại khi đủ cooldown hoặc bắt đầu lại qua Google.

## Lỗi

Lỗi nghiệp vụ có dạng `{ "code": "...", "message": "..." }`. Dùng `code`, không dựa vào nội dung `message`. Lỗi kiểm tra dữ liệu tự động có thể trả validation problem với `errors` thay vì `code`; lỗi mạng và `429` từ bộ giới hạn IP có thể không có JSON.

| HTTP | `code` | Hành động frontend |
|---|---|---|
| `400` | `invalid_otp` | Mã không đúng hoặc hết hạn; nhập lại hoặc gửi lại nếu được phép. |
| `400` | `challenge_expired` | Challenge không hợp lệ, hết hạn hoặc đã dùng; bắt đầu lại bằng Google. |
| `400` | `attempts_exceeded` | Hết lượt nhập; chờ challenge hết hạn rồi bắt đầu lại bằng Google. |
| `401` | `invalid_google_credential` | Thử đăng nhập Google lại. |
| `403` | `account_unavailable` | Tài khoản không hoạt động; liên hệ hỗ trợ. |
| `403` | `link_not_allowed` | Tài khoản Admin không được liên kết Google mới bằng OTP; liên hệ hỗ trợ. |
| `409` | `google_link_conflict` | Liên kết xung đột hoặc request đồng thời; thử đăng nhập Google lại, liên hệ hỗ trợ nếu vẫn lỗi. |
| `429` | `rate_limited` | Chờ cooldown hoặc hết thời gian challenge rồi thử lại. |
| `503` | `email_unavailable` | Gửi email thất bại. Nếu gọi `/google`, bắt đầu lại bằng Google; nếu gọi `/resend`, thử lại hoặc dùng mã cũ còn hạn. |
| `503` | `google_not_configured` | Google đăng nhập chưa khả dụng. |
| `503` | `default_role_unavailable` | Backend thiếu role `User`; chưa tạo tài khoản. Liên hệ hỗ trợ, sau đó thử lại OTP nếu challenge còn hiệu lực hoặc bắt đầu lại bằng Google. |

| Giới hạn | Giá trị |
|---|---|
| OTP | 6 chữ số; hiệu lực 10 phút, một lần sử dụng |
| Challenge | 20 phút tính từ lần bắt đầu challenge |
| Nhập sai OTP | Tối đa 5 lần cho mỗi challenge; gửi lại hoặc bắt đầu lại trong cùng thời gian không xóa số lần sai |
| Gửi OTP | Tối thiểu 60 giây giữa các lần gửi; tối đa 5 lần trong thời gian challenge |
| Giới hạn IP | Các endpoint auth dùng chung 20 request/phút/IP trên mỗi instance |

Khi bắt đầu Google lại trong lúc challenge vẫn còn hạn, backend có thể trả `429` do cooldown/giới hạn gửi hoặc `attempts_exceeded`; không tạo lượt thử mới để vượt giới hạn.

## Chính sách tài khoản

- Google đã liên kết từ trước được coi là đã hoàn tất OTP; vẫn đăng nhập trực tiếp sau khi xác thực Google credential.
- Email đã có tài khoản mật khẩu được liên kết vào chính user cũ sau OTP; không đổi user ID, dữ liệu, mật khẩu hoặc roles.
- Không liên kết Google mới vào tài khoản Admin; liên kết Admin đã có từ trước vẫn được giữ.
- Email đã liên kết với Google `sub` khác bị từ chối, không tự gộp hay ghi đè.
- Tài khoản `IsActive` khác `true` không nhận token hoặc liên kết mới. Đăng nhập mật khẩu cũng từ chối tài khoản này.

## Bảo mật và triển khai

- Không đưa challenge, OTP, Google credential hoặc JWT vào URL, log hay analytics.
- Challenge chỉ dùng cho Google OTP; nếu mất do đóng/tải lại trang, bắt đầu lại bằng Google.
- Có thể lưu JWT theo cơ chế xác thực hiện có sau khi đăng nhập. Không lưu cờ “đã xác thực Google” để quyết định bỏ qua OTP.
- OTP Google và OTP đăng ký mật khẩu là hai luồng độc lập.
- Backend phải áp dụng migration trước khi chạy mã mới. Migration dừng nếu email bị trùng sau chuẩn hóa; cần xử lý thủ công, không tự gộp tài khoản. Không áp dụng migration khi chưa kiểm tra/backup dữ liệu.
- Migration `EnsureDefaultUserRole` tạo role `User` nếu thiếu; không tự gán role cho các tài khoản đã tồn tại.
- Lỗi SMTP khi bắt đầu không tạo challenge có thể sử dụng. Việc xoay JWT signing key cũng làm các challenge đang chờ không còn sử dụng được; bắt đầu lại bằng Google.
- Đăng ký và xác thực email bằng mật khẩu vẫn theo [tài liệu tích hợp](./FRONTEND_AUTH_INTEGRATION.md).
