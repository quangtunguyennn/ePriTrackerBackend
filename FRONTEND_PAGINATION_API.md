# Hợp đồng API phân trang cho frontend

## Trạng thái tương thích

Các API phân trang dưới đây là endpoint mới. Không đổi response của endpoint cũ:

- `GET /api/product/all` tiếp tục trả mảng `TrackedProductDTO` và yêu cầu role `User`.
- `GET /api/Event/getPublishedEvents` tiếp tục trả mảng sự kiện.
- `GET /api/Event/getLiveEventProducts/{eventId}` tiếp tục trả mảng sản phẩm hoặc lỗi hiện có.

Frontend có thể chuyển từng màn hình sang endpoint mới mà không làm hỏng client đang dùng response mảng. Các endpoint sự kiện mới chỉ trả dữ liệu công khai; endpoint chi tiết trả `404` nếu sự kiện không tồn tại, đã ẩn hoặc hết hạn.

## Cấu trúc phân trang

Các endpoint thành công trả:

```json
{
  "items": [],
  "page": 1,
  "pageSize": 20,
  "total": 0
}
```

`total` được tính sau tìm kiếm/lọc nhưng trước phân trang. `page` bắt đầu từ 1; mặc định `page=1`, `pageSize=20`, tối đa 100. Trang vượt quá cuối vẫn là `200 OK`, với `items: []` và tổng thực tế. Tham số phân trang sai trả `400`:

```json
{ "message": "pageSize must be an integer between 1 and 100." }
```

Thứ tự có ID làm khóa phụ để ổn định giữa các trang. Đây là phân trang offset; dữ liệu thay đổi giữa các request vẫn có thể làm mục bị dịch chuyển.

## Danh sách sản phẩm đang theo dõi

```http
GET /api/product/all/paged?page=1&pageSize=20&search=dien%20thoai&store=all&priceStatus=all&availability=all&sort=default
Authorization: Bearer <JWT có role User>
```

Tham số tùy chọn:

| Tham số | Mặc định | Giá trị |
|---|---|---|
| `search` | rỗng | Tìm chuỗi con trong tên sản phẩm; không phân biệt hoa/thường, dấu tiếng Việt hoặc `đ`/`d`; bỏ khoảng trắng đầu/cuối. |
| `store` | `all` | `all`, `Tiki`, `CellphoneS`, `HACOM`, `GearVN`. Đối chiếu theo scraper nhận diện hostname URL, không tìm chuỗi tùy ý trong URL. |
| `priceStatus` | `all` | `all`, `target-reached`, `below-initial`, `above-initial`, `target-set`, `target-unset`. |
| `availability` | `all` | `all`, `in-stock`, `out-of-stock`, `delisted`. |
| `sort` | `default` | `default`, `price-asc`, `price-desc`, `updated`, `biggest-drop`. |
| `page` | `1` | Số nguyên từ 1 trở lên. |
| `pageSize` | `20` | Số nguyên từ 1 đến 100. |

`priceStatus` sử dụng giá hợp lệ lớn hơn 0:

- `target-reached`: giá gần nhất và giá mục tiêu hợp lệ, giá gần nhất không lớn hơn mục tiêu.
- `below-initial` / `above-initial`: giá gần nhất và giá ban đầu hợp lệ, so sánh nghiêm ngặt.
- `target-set` / `target-unset`: dựa trên việc giá mục tiêu có hợp lệ hay không.

`delisted` ưu tiên hơn trạng thái kho. `in-stock` và `out-of-stock` chỉ xét sản phẩm chưa bị gỡ. DTO hiện tại dùng `IsInStock` kiểu boolean, không có giá trị kho không xác định riêng.

Sắp xếp giá dùng `latestPrice`; `updated` dùng `lastUpdatedAt` giảm dần. `biggest-drop` dùng `initialPrice - latestPrice` giảm dần và chỉ xếp sản phẩm có giá hợp lệ, thực sự giảm ở đầu danh sách; phần còn lại ở cuối. `default` giữ thứ tự sản phẩm mới tạo trước (`AddedAt` giảm dần), không phải ngày người dùng bắt đầu theo dõi. Mọi tiêu chí đồng hạng dùng `productId`.

Response chứa các trường của `TrackedProductDTO` trong `items`, cùng:

```json
{
  "items": [],
  "page": 1,
  "pageSize": 20,
  "total": 0,
  "hasTrackedProducts": true
}
```

`hasTrackedProducts` cho biết tài khoản có sản phẩm theo dõi trước khi áp dụng tìm kiếm/lọc. Endpoint yêu cầu đăng nhập và chỉ truy vấn sản phẩm gắn với tài khoản trong JWT; không dùng `total=0` để kết luận người dùng chưa theo dõi sản phẩm.

Frontend nên gửi toàn bộ điều kiện đang chọn trong mỗi request, debounce `search`, bỏ phản hồi cũ nếu request mới hơn đã hoàn tất, và đặt `page=1` khi tìm kiếm/lọc/sắp xếp thay đổi. Bỏ lọc/sắp xếp trên client vì chỉ được áp dụng server-side trên toàn bộ danh sách.

Sau khi thêm hoặc xóa, tải lại trang hiện tại. Nếu xóa làm trang đó vượt quá trang cuối, tính `lastPage = max(1, ceil(total / pageSize))` từ response rồi tải trang đó.

## Sự kiện đã xuất bản

```http
GET /api/Event/getPublishedEvents/paged?page=1&pageSize=20&search=dai%20tiec%20dien%20may
```

`search` không bắt buộc, tìm chuỗi con trong `title`, không phân biệt hoa/thường và dấu tiếng Việt, gồm `đ`/`d`; chuẩn hóa Unicode tổ hợp, bỏ khoảng trắng đầu/cuối. Tìm kiếm diễn ra trên tất cả sự kiện đang công khai trước khi tính `total` và phân trang. Không có từ khóa hoặc chỉ có khoảng trắng sẽ trả tất cả sự kiện công khai.

`items` giữ các trường sự kiện cần cho giao diện: `eventId`, `title`, `platform`, `imageUrl`, `eventLink`, `previewImageUrls`, `endsAt`, `endsAtIsExact`.

## Chi tiết một sự kiện

```http
GET /api/Event/{eventId}
```

Endpoint công khai trả một sự kiện đang xuất bản/chưa hết hạn, với cùng trường trong `items` của danh sách. Dùng endpoint này để tải tiêu đề, sàn, ảnh và thời gian kết thúc cho trang chi tiết; không tải toàn bộ danh sách để tìm một `eventId`. ID không tồn tại hoặc sự kiện không công khai trả `404` cùng `{ "message": "Event not found." }`.

## Sản phẩm trong sự kiện

```http
GET /api/Event/getLiveEventProducts/{eventId}/paged?page=1&pageSize=20&search=dien%20thoai
```

`search` không bắt buộc; tìm chuỗi con trong `productName`, không phân biệt hoa/thường và dấu tiếng Việt (`đ`/`d` được chuẩn hóa). Tìm kiếm áp dụng lên toàn bộ danh sách sản phẩm đã sẵn sàng trước khi phân trang.

`items` giữ `productId`, `productName`, `imageURL`, `productLink`, `initialPrice`, `latestPrice`, `desc` (có thể gồm `lastUpdatedAt` từ DTO hiện tại). Nếu sự kiện không công khai/không còn tồn tại, trả `404`.

- Sản phẩm đã sẵn sàng nhưng danh sách thực sự rỗng: `200`, `items: []`, `total: 0`.
- Sản phẩm đang tải từ sàn: `503 Service Unavailable` với `{ "message": "..." }`. Frontend tiếp tục cơ chế thử lại hiện có; không chuyển lỗi này thành danh sách rỗng.
- Lỗi tham số phân trang: `400` với `{ "message": "..." }`.

Frontend nên đặt lại trang khi từ khóa đổi và bỏ tìm kiếm client-side trên từng trang. Trong lúc nhận `503`, giữ trạng thái loading/thử lại thay vì hiển thị trạng thái sự kiện không có sản phẩm.

## Gợi ý tích hợp

1. Chuyển `GET /api/product/all` sang `/api/product/all/paged`; gửi tìm kiếm, lọc và sắp xếp hiện hành trên server.
2. Thêm điều khiển trang và state `page`, `pageSize`, `total`; khi điều kiện truy vấn đổi, đặt trang về 1.
3. Chuyển danh sách sự kiện sang `/api/Event/getPublishedEvents/paged`; chuyển trang chi tiết sang `GET /api/Event/{eventId}`.
4. Chuyển danh sách sản phẩm sự kiện sang route `/paged`; xử lý riêng `503` để giữ hành vi thử lại.
5. Giữ các endpoint mảng cũ cho đến khi mọi client đã chuyển xong.
