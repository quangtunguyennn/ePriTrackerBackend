# Hướng dẫn frontend: lọc sản phẩm đang theo dõi

## Phạm vi và trạng thái

- Backend hỗ trợ tìm kiếm tên bằng tham số `search` trên API danh sách hiện có. Các bộ lọc khác và sắp xếp được thực hiện **ở frontend** trên kết quả trả về; tài liệu này là hướng dẫn triển khai, chưa nối chức năng vào giao diện.
- Không có endpoint mới hay thay đổi database/migration. Không gửi request khi chỉ đổi cửa hàng, giá, tình trạng hoặc sắp xếp.
- Chỉ áp dụng cho danh sách của user đang đăng nhập, không phải toàn bộ sản phẩm hệ thống.
- Không hiển thị “Đang khuyến mãi” từ việc giá giảm so với giá ban đầu: hệ thống không xác nhận đó là giá khuyến mãi.

## Dữ liệu hiện có

`getTrackedProducts()` trong `src/api/productApi.js` hiện gọi `GET /api/product/all`, dùng client xác thực hiện có. Endpoint yêu cầu JWT có role `User`, trả trực tiếp **mảng** sản phẩm, không có phân trang. Ví dụ một phần tử (các giá trị chỉ để minh họa):

```json
{
  "productId": "b19a6c59-71b7-44b9-84df-22ca171e29cb",
  "productName": "Sản phẩm ví dụ",
  "productLink": "https://tiki.vn/product-p123.html",
  "imageURL": "",
  "description": "",
  "latestPrice": 900000,
  "initialPrice": 1000000,
  "targetPrice": 950000,
  "addedAt": "2026-11-01T10:00:00",
  "lastUpdatedAt": "2026-11-20T10:00:00+07:00",
  "isInStock": true,
  "outOfStockSince": null,
  "isDelisted": false,
  "delistedAt": null,
  "platformProductId": null
}
```

| Trường                       | Ý nghĩa cần dùng                                                                                                                                                           |
| ---------------------------- | -------------------------------------------------------------------------------------------------------------------------------------------------------------------------- |
| `productName`, `productLink` | Tên và link sản phẩm. Nhận diện sàn bằng helper frontend `getPlatformFromUrl` trong `src/utils/platform.js`.                                                               |
| `latestPrice`                | Giá gần nhất hệ thống ghi nhận; có thể `null` hoặc `0` khi chưa có giá. Hết hàng/đã gỡ vẫn có thể giữ giá cũ, không nhất thiết mua được ở giá đó.                          |
| `initialPrice`               | Giá riêng của user khi bắt đầu theo dõi; nếu lúc đó chưa có giá, ban đầu là `null` và có thể được điền bằng giá thực đầu tiên sau đó. Không phải giá niêm yết/gốc của sàn. |
| `targetPrice`                | Giá mục tiêu riêng của user, có thể `null`. Giao diện hiện coi giá mục tiêu `> 0` là đã đặt.                                                                               |
| `isInStock`, `isDelisted`    | Trạng thái lần gần nhất hệ thống xác định; ưu tiên `isDelisted` khi cả hai cùng đúng.                                                                                      |
| `lastUpdatedAt`              | Thời điểm khởi tạo sản phẩm, ghi nhận thay đổi giá hoặc sản phẩm có hàng trở lại; không phải thời điểm kiểm tra gần nhất. Có thể `null`.                                   |
| `addedAt`                    | Thời điểm sản phẩm được tạo trong hệ thống, **không phải** thời điểm user thêm theo dõi. Danh sách mặc định hiện được backend sắp theo trường này giảm dần.                |

Không có `trackedAt` trong `Item` hoặc DTO hiện tại; không thể suy ra ngày user thêm theo dõi từ `addedAt`. Không hiển thị tùy chọn sắp xếp “Ngày theo dõi” dựa trên `addedAt`. Muốn hỗ trợ chính xác cần lưu thời điểm theo dõi và đưa vào API trong một thay đổi riêng; không nằm trong phạm vi không đổi DB này.

## API tìm kiếm tên

```http
GET /api/product/all?search=dien%20thoai
Authorization: Bearer <application JWT>
```

- `search` là chuỗi tùy chọn; không gửi, gửi rỗng hoặc chỉ gồm khoảng trắng đều trả toàn bộ danh sách theo dõi như trước. Không tìm thấy trả `200` và `[]`.
- Backend bỏ khoảng trắng ở hai đầu, tìm chuỗi con liên tiếp trong `productName`, không phân biệt hoa/thường, dấu tiếng Việt và `đ`/`d`; ví dụ `dien thoai` khớp `Điện thoại`. Không tách từ hoặc tìm theo link. Một từ khóa chỉ gồm dấu sau chuẩn hóa không khớp sản phẩm nào.
- API chỉ trả sản phẩm của user trong JWT, giữ DTO và thứ tự mặc định như request không tìm kiếm. Không có JWT hợp lệ trả `401`; role không được phép trả `403`.
- Backend hiện tải toàn bộ danh sách theo dõi của user rồi lọc trong bộ nhớ trên server; đây **không** phải tìm kiếm tại database, không có phân trang và không giải quyết chi phí tải danh sách lớn từ DB. Không thay schema/index.

Frontend cập nhật `getTrackedProducts(search)` để truyền `{ params: { search } }` cho Axios (không tự nối query string), và dùng kết quả làm đầu vào cho các bộ lọc còn lại. Ví dụ: `api.get("/api/product/all", { params: { search } }).then((res) => res.data)`. Giữ `getTrackedProducts()` không tham số hoạt động như cũ.

Debounce nhập liệu; khi có request chồng nhau, hủy request cũ hoặc bỏ qua phản hồi lỗi thời để kết quả khớp từ khóa mới nhất. Khi xóa tìm kiếm hoặc xóa toàn bộ bộ lọc, gọi lại không có `search`; sau thêm hoặc xóa, cập nhật/tải lại đúng kết quả ứng với từ khóa hiện hành. Xử lý loading và lỗi thật, không thay lỗi bằng danh sách rỗng thành công. Nếu cần phân biệt “chưa theo dõi sản phẩm nào” với “không có kết quả”, lưu riêng trạng thái tổng danh sách từ lần tải không tìm kiếm; không suy ra tổng bằng mảng kết quả tìm kiếm.

## Hành vi cần triển khai tại `src/pages/Product.jsx`

Giữ `products` là kết quả API cho từ khóa hiện hành. Tạo state cho từng bộ lọc và lựa chọn sắp xếp; tính danh sách hiển thị từ `products` (có thể dùng `useMemo`). Các bộ lọc khác nhóm kết hợp **AND**; mặc định tất cả đều không lọc. Sắp xếp trên bản sao, không mutate `products`. Giữ nguyên thêm/xóa, hiệu ứng thẻ, loading, thông báo lỗi và các props của `ProductItem`.

### Tìm kiếm và bộ lọc

1. **Tên**: gửi `search` lên API theo quy tắc ở trên. Bỏ bộ lọc tên cũ ở client để không loại nhầm kết quả khớp không dấu do backend trả về.
2. **Cửa hàng**: tất cả, Tiki, CellphoneS, HACOM, GearVN. So sánh kết quả của `getPlatformFromUrl(productLink)` với đúng tên trên. Link không nhận diện được chỉ xuất hiện ở “Tất cả”; không tự gán sàn theo chuỗi xuất hiện trong đường dẫn/query.
3. **Tình trạng giá**: chọn một trong các mục dưới đây; chúng có thể chồng lấn về mặt dữ liệu nhưng mỗi lần chỉ chọn một mục:
   - Tất cả.
   - Đã chạm giá mục tiêu: `targetPrice > 0`, `latestPrice > 0`, và `latestPrice <= targetPrice`.
   - Thấp hơn giá ban đầu: cả `initialPrice` và `latestPrice` hợp lệ, `latestPrice < initialPrice`.
   - Cao hơn giá ban đầu: cả hai hợp lệ, `latestPrice > initialPrice`.
   - Đã đặt mục tiêu: `targetPrice > 0`; chưa đặt: `targetPrice` không phải giá hợp lệ.
   - Giá hợp lệ là số hữu hạn lớn hơn 0. Giá bằng nhau không thuộc nhóm thấp hơn hay cao hơn. Dữ liệu thiếu/0 không được tính là giá bằng 0 hoặc là đã chạm mục tiêu.
4. **Tình trạng sản phẩm**: tất cả; đã gỡ (`isDelisted === true`); hết hàng (`isDelisted !== true && isInStock === false`); còn hàng (`isDelisted !== true && isInStock === true`). Các nhóm này không trùng nhau. Nếu thiếu trạng thái, không tự xếp vào nhóm còn/hết hàng; vẫn hiển thị ở “Tất cả”.
5. **Khoảng giá nâng cao**: hai ô tối thiểu/tối đa tùy chọn, tính theo VND trên `latestPrice` hợp lệ; bao gồm cả hai đầu mút. Cho phép một đầu để trống; ô trống không có giới hạn. Giá nhập phải là số hữu hạn không âm; nếu min > max hoặc nhập sai, hiển thị lỗi, không âm thầm coi như đã áp dụng. Sản phẩm chưa có giá hợp lệ không khớp khi có ít nhất một giới hạn hợp lệ.

Các phép so sánh giá, bao gồm “đã chạm mục tiêu”, sử dụng **giá ghi nhận gần nhất**, kể cả sản phẩm hết hàng/đã gỡ, giống cách trang hiện tính `targetReached`. Khi hiển thị, nêu rõ đây là giá ghi nhận gần nhất, không khẳng định còn mua được hoặc vừa chạm mục tiêu. User có thể kết hợp lọc “Còn hàng” nếu muốn loại sản phẩm không còn bán.

### Sắp xếp

- **Mặc định**: giữ thứ tự từ API (hiện là `addedAt` của sản phẩm giảm dần), không gọi là ngày theo dõi.
- **Giá gần nhất thấp → cao / cao → thấp**: theo `latestPrice` hợp lệ.
- **Cập nhật gần đây**: theo `lastUpdatedAt` mới nhất trước; ngày thiếu hoặc không parse được đặt cuối.
- **Giảm nhiều nhất kể từ khi theo dõi**: theo chênh lệch tuyệt đối `initialPrice - latestPrice` giảm dần, chỉ tính khi cả hai giá hợp lệ và `latestPrice < initialPrice`; sản phẩm không giảm hoặc thiếu giá đặt sau nhóm đã giảm.

Giá thiếu/không hợp lệ luôn xếp cuối trong cả hai chiều. Với các giá/ngày/mức giảm bằng nhau hoặc cùng không có dữ liệu, giữ nguyên thứ tự tương đối từ API. Không dùng chuỗi giá đã định dạng để tính toán. Giá cũ của sản phẩm hết hàng/đã gỡ vẫn được dùng theo quy tắc giá ghi nhận ở trên.

## Nối giao diện

- Thay các nút `Date Added`, `Price`, select `Price Status` và nút `Advanced Filters` chưa nối bằng các điều khiển có state và nhãn rõ ràng. Có thể dùng `Advanced Filters` để mở/đóng phần khoảng giá.
- Thêm lựa chọn “Tất cả” và nút xóa bộ lọc, đưa tìm kiếm, cửa hàng, giá, tình trạng, khoảng giá và sắp xếp về mặc định. Giữ các lựa chọn đang áp dụng khi tải lại danh sách sau thêm hoặc xóa; danh sách hiển thị phải tính lại từ dữ liệu mới.
- Phân biệt danh sách thực sự trống với không có kết quả do bộ lọc; cho phép xóa bộ lọc khi không có kết quả. Đảm bảo dùng được bằng bàn phím, có label cho từng input, responsive và dịch qua `t(...)` theo cách dự án đang dùng.
- Cập nhật `src/api/productApi.js` để truyền `search`. Không đổi API thêm theo dõi, giá mục tiêu hoặc xóa.

## Kiểm thử nghiệm thu frontend

1. Tìm `dien thoai` thấy `Điện thoại`; thử chữ hoa, `đ`/`d`, không tìm thấy, xóa từ khóa và các request trả về không theo thứ tự. Kết hợp cửa hàng + tình trạng + khoảng giá; xóa bộ lọc khôi phục danh sách và thứ tự mặc định. Link sai hoặc không nhận diện không bị gán nhầm sàn.
2. Với `initialPrice = 100`, `latestPrice = 80`, `targetPrice = 80`: khớp “thấp hơn”, “đã đặt”, “đã chạm”; với giá bằng 100 không khớp thấp/cao; giá 120 chỉ khớp cao. Thiếu giá hoặc giá `0` không được tính vào so sánh hoặc chạm mục tiêu.
3. Với `isDelisted = true` và `isInStock = false`, chỉ khớp “đã gỡ”; `false/false` là hết hàng, `false/true` là còn hàng. Xác nhận giá cuối cùng vẫn được dùng khi lọc giá và UI không gọi đó là giá đang bán.
4. Khoảng `80–100` nhận đúng cả 80 và 100; thử một đầu trống, giá thiếu, min > max và dữ liệu không hợp lệ. Không coi giá thiếu là 0.
5. Kiểm tra cả hai chiều giá, ngày cập nhật thiếu/sai, mức giảm âm/bằng 0/thiếu; giá thiếu ở cuối, các giá trị bằng nhau giữ thứ tự cũ. Không sửa mảng gốc.
6. Thêm và xóa khi đang lọc, bao gồm thêm sản phẩm không khớp bộ lọc; kiểm tra loading, lỗi tải, trạng thái rỗng, điều khiển bàn phím và bản dịch.

Frontend hiện không khai báo test runner trong `package.json`; dùng bộ kiểm thử sẵn có nếu được bổ sung sau, hoặc kiểm thử thủ công các trường hợp trên và chạy `npm run lint`, `npm run build` tại dự án frontend.
