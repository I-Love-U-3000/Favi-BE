# Kịch bản Demo 6 phút — Taste Funnel (Favi)

Tài liệu hướng dẫn trình diễn trực tiếp luồng **Taste Profile & Personalized Feed** trong tối đa **360 giây (6 phút)**.

## 1. Checklist trước giờ bảo vệ

- [ ] **Stack Docker**: Các container `favi-api-1`, `favi-api-2`, `gateway`, `postgres`, `qdrant`, `vector-api` đều ở trạng thái `healthy`.
- [ ] **Frontend dev server**: `http://localhost:3000` đang chạy và truy cập bình thường.
- [ ] **Chạy `demo-reset.ps1`**: `pwsh -NoProfile -File scripts/demo/demo-reset.ps1` trả về `PASS` toàn bộ (< 120 giây); đọc `.docker-local/demo-account.txt` và `.docker-local/demo-plan.txt` (không để lộ mật khẩu lên màn chiếu).
- [ ] **Tắt badge Next.js dev**: Ẩn hoặc thu gọn badge góc màn hình trên `localhost:3000` để giao diện sạch.
- [ ] **Ngôn ngữ**: Đặt giao diện ở tiếng Việt (`/vi/...`) trước khi bắt đầu.
- [ ] **Video dự phòng**: Chuẩn bị sẵn bản quay màn hình full luồng 6 bước để phát ngay nếu mạng/container gặp sự cố.

## 2. Kịch bản chi tiết (tổng <= 360 giây)

| Bước | Thao tác chính xác (URL, nút bấm) | Điều phải thấy | Thời lượng (giây) | Phương án dự phòng |
|---|---|---|---|---|
| 1 | Mở `http://localhost:3000/vi/login` → đăng nhập bằng tài khoản mới trong `.docker-local/demo-account.txt`. Tự động chuyển sang màn hình onboarding → chọn **6 ảnh** theo chỉ số ô trong `.docker-local/demo-plan.txt` (2 nhóm chủ đề có `cos < 0.55` so với ảnh núi, ví dụ **Biển/Sứa** + **Chó**, không chọn rừng) → bấm **Hoàn tất**. Sau đó vào **"Gu của tôi"** (`http://localhost:3000/vi/taste`) đổi tên 2 cụm vừa tạo (ví dụ `"Biển"` và `"Chó"`) để tránh nhãn tự sinh trùng (`"Du lịch & thiên nhiên"`, `"… 2"`). | Chuyển về bảng tin (`http://localhost:3000/vi`), các bài viết gợi ý hiển thị chip lý do **"Giống gu '…'"** với tên cụm đã đổi. | 65 | Nếu onboarding không tự chuyển, vào trực tiếp `http://localhost:3000/vi/onboarding`; nếu chip chưa hiện, bấm F5. |
| 2 | Mở URL ảnh `<chủ đề>` trong `.docker-local/demo-plan.txt` (`step2_like_url`, dạng `http://localhost:3000/vi/posts/<id>`) → bấm nút **Thích (Like)** → vào mục **"Gu của tôi"** (`http://localhost:3000/vi/taste`). | Cụm gu mới (chủ đề của ảnh vừa like) xuất hiện sau vài giây (consumer xử lý bất đồng bộ; bấm **Tải lại** nếu chưa thấy ngay). | 50 | Đợi thêm 3–5 giây rồi bấm **Tải lại** trên trang Gu của tôi; nếu vẫn chậm, chuyển sang bước 3 rồi quay lại kiểm tra. |
| 3 | Tại **"Gu của tôi"**, chọn nút **Xoá** ở cụm đã đổi tên (ví dụ **"Chó"**). | Hộp thoại xác nhận hiển thị **3 ảnh đại diện** của cụm → bấm **Xác nhận** → hiện thông báo **"Đã cập nhật gu · Xem bảng tin"** → bấm **Xem bảng tin**, không còn chip của cụm vừa xoá. | 45 | Nếu toast biến mất nhanh, bấm trực tiếp logo về bảng tin `http://localhost:3000/vi` để kiểm chứng chip đã biến mất. |
| 4 | Trên thanh tìm kiếm, gõ `neon city night` → bấm **Tìm ảnh** → chọn **3–6 ảnh** phố đêm (bỏ qua ảnh lệch chủ đề) → bấm **"Tạo gu mới"** → bấm **Xác nhận**. *(Hoặc mở một bài viết bất kỳ → bấm **"Thêm vào gu"** → cụm gần nhất được chọn sẵn).* | Bảng tin cập nhật, xuất hiện bài viết gắn chip **"Giống gu 'neon city night'"**. | 70 | Dùng phương án phụ: mở bài viết có sẵn → **"Thêm vào gu"** để chứng minh luồng cập nhật cụm tức thời. |
| 5 | Mở terminal chạy `pwsh scripts/demo/demo-flag.ps1 -State off` → tải lại `http://localhost:3000/vi` → chạy lại `pwsh scripts/demo/demo-flag.ps1 -State on`. | Khi `off`: bảng tin quay về luồng cũ, **không còn chip lý do**. Khi `on`: chip lý do hoạt động trở lại. *(Thời gian chờ thực tế của script: ~16.2s khi tắt, ~21.9s khi bật lại).* | 80 | Nếu script tắt/bật mất thời gian lâu hơn dự kiến, giải thích cơ chế feature flag qua Docker Compose override trong lúc chờ container healthy. |
| 6 | Chuyển sang slide tổng kết số liệu đánh giá (K3 offline evaluation & latency). | Trình bày bảng số liệu chất lượng gợi ý và thời gian phản hồi. | 50 | Mở sẵn tab slide ở cửa sổ riêng để chuyển bằng `Alt+Tab` tức thì. |

## 3. Bảng tổng thời gian

| Hạng mục | Thời lượng (giây) |
|---|---|
| Bước 1: Đăng nhập & Onboarding 6 ảnh | 65 |
| Bước 2: Like ảnh theo demo-plan & cập nhật cụm bất đồng bộ | 50 |
| Bước 3: Xoá cụm đã đổi tên & kiểm chứng bảng tin | 45 |
| Bước 4: Tìm kiếm ngữ nghĩa `neon city night` & tạo gu mới | 70 |
| Bước 5: Demo bật/tắt Feature Flag (`demo-flag.ps1`) | 80 |
| Bước 6: Chiếu slide số liệu | 50 |
| **Tổng cộng** | **360 giây (6 phút 00 giây)** |
