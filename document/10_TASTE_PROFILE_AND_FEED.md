# 10 — TasteProfile và feed theo K2

C30: [giao thức đánh giá offline K3](evaluation/README.md) tái dùng scorer, quota MMR,
onboarding và EMA thật. `MmrReranker.Rank` có `maxPages` tùy chọn (mặc định `int.MaxValue`)
để simulator dừng sau trang đầu, giữ nguyên mọi caller và kết quả production.

## Phạm vi C11–C12 và ranh giới module

C11 triển khai aggregate, repository, EF mapping và migration. C12 triển khai
grid, submit và status onboarding qua MediatR, adapter ContentDiscovery tại host,
DI trong AddContentDiscoveryModule. C15 triển khai API sửa gu; consumer Like thuộc C13.
ContentDiscovery sở hữu TasteProfile, taste_profiles và taste_clusters. Domain
không phụ thuộc EF/HTTP hoặc module khác. Host adapter dùng AppDbContext duy nhất,
đăng ký ITasteProfileRepository trong AddContentDiscoveryModule.

Embedding cố định: CLIP ViT-B/32 frozen 512 chiều, không fine-tune; Vector-index-api
và Qdrant collection posts_demo, cosine. Category C03 chỉ phục vụ đánh giá,
không là feature của ranker. Không thay model, key hoặc cấu hình dịch vụ trong C11.

## Aggregate và invariant

TasteProfile: ProfileId UUID của user, Clusters chỉ đọc, Version integer bắt đầu 1.
TasteCluster: Id UUID, Centroid float[512] chuẩn hóa L2, Weight double trong [0,1],
Locked bool, Label string tối đa 40 ký tự .NET, Source một trong
onboarding|like|image|keyword, UpdatedAt UTC. Centroid trả bản sao để caller không
thay đổi nội bộ; cluster không có setter public. Reject vector sai chiều, zero,
NaN/Infinity, source sai, label null/quá dài và ProfileId rỗng.

- Mỗi profile có 1–5 cụm, tổng weight = 1 (sai số floating point cho phép 1e-10
  trong test). Remove cụm cuối bị từ chối. Chưa onboarding thì chưa có hàng DB.
- CreateFromOnboarding nhận 6–10 embedding đã được application xác nhận thuộc
  các postId riêng biệt của grid và 8 global centroid được cache. Domain chuẩn
  hóa vector, gán về centroid cosine gần nhất; hòa chọn centroid xuất hiện trước.
  Mỗi nhóm có centroid là trung bình vector chọn, weight tỷ lệ số ảnh. Nếu có
  hơn 5 nhóm, gộp cặp gần nhất đến khi còn 5, giữ tổng weight các nhóm gộp.
  Trung bình zero không có hướng hợp lệ nên bị từ chối.
- ApplyLike(embedding, alpha=0.2, tau=0.55): chuẩn hóa embedding, tìm cụm gần
  nhất theo cosine. alpha phải finite trong (0,1], tau finite trong [-1,1]. Nếu
  cosine >= tau và cụm không khóa, cập nhật normalize((1-alpha)c + alpha*e),
  cộng 0.05 vào weight thô rồi chuẩn hóa phần không khóa. Nếu cụm gần nhất khóa
  và cosine >= tau, toàn bộ thao tác là no-op, kể cả Version/UpdatedAt.
- Khi cosine < tau, tạo cụm source=like, label tự động (tag phổ biến nhất của bài gần centroid, xem mục Đặt tên cụm tự động), weight thô 0.05. Nếu đầy,
  gộp hai cụm không khóa có cosine cao nhất trước. Nếu không đủ hai cụm không
  khóa khi đầy, hoặc tất cả cụm khóa, bỏ qua Like; tuyệt đối không mở khóa/gộp
  cụm khóa để lấy chỗ. Weight/centroid/metadata/UpdatedAt của cụm khóa giữ nguyên
  trong mọi ApplyLike. Phần weight còn lại phân bổ cho các cụm không khóa.
- Gộp giữ Id/label/source của cụm xuất hiện trước, centroid là trung bình có
  trọng số rồi chuẩn hóa, weight là tổng hai cụm, xóa cụm còn lại. Nếu hai hướng
  đối nhau triệt tiêu chính xác, giữ hướng cụm sống sót. Hòa cosine chọn cặp
  xuất hiện trước; thứ tự cụm không phải hợp đồng API. Hai weight bằng zero do
  underflow dùng trung bình đều; khi tổng weight cần chuẩn hóa bằng zero, phân
  bổ đều phần weight khả dụng. Phần khả dụng clamp [0,1] để tránh âm do làm tròn.
- AddCluster(source,centroid,label) là thao tác chủ động của user: thêm weight
  thô 1/(n+1), với n là số cụm trước khi thêm/gộp, rồi chuẩn hóa phần không khóa. Khi đầy, chỉ gộp cặp không khóa; không
  có cặp thì ném InvalidOperationException và giữ nguyên aggregate.
- Remove, Rename, SetLocked là thao tác user, được áp dụng cả cho cụm khóa.
  Remove chuẩn hóa phần không khóa, giữ weight cụm khóa; nếu mọi cụm còn lại đều khóa thì chuẩn hóa tất cả. Rename/SetLocked cùng giá trị là no-op.
  Caller phải xác thực user sở hữu profile; domain không nhận JWT hoặc messageId.
- Mỗi thao tác thay đổi thành công tăng Version đúng một lần, onboarding bắt
  đầu 1. No-op hoặc validation lỗi không thay aggregate. UpdatedAt chỉ thay ở
  cụm thực sự thay đổi; tự động không đổi nhãn/source.

K-means và grid thuộc application/vector adapter C12; aggregate không thực hiện
training hay network call. Chi tiết thuật toán và cache ở mục C12 bên dưới.

## Persistence, CQRS và concurrency

| Bảng/cột | Kiểu PostgreSQL | Ràng buộc |
|---|---|---|
| taste_profiles.profile_id | uuid | PK, FK Profiles.Id, cascade delete |
| taste_profiles.version | integer | NOT NULL, >=1, EF concurrency token |
| taste_clusters.id | uuid | PK, domain cấp UUID |
| taste_clusters.profile_id | uuid | NOT NULL, FK taste_profiles, index, cascade delete |
| taste_clusters.centroid | real[] | NOT NULL, một chiều, 512 phần tử |
| taste_clusters.weight | double precision | NOT NULL, [0,1] |
| taste_clusters.locked | boolean | NOT NULL |
| taste_clusters.label | varchar(40) | NOT NULL |
| taste_clusters.source | varchar(10) | NOT NULL, check enum string |
| taste_clusters.updated_at | timestamp with time zone | NOT NULL, UTC |

Giới hạn số cụm, tổng weight, finite/L2 và bảo vệ cụm khóa là invariant domain,
không phải trigger DB. Không ghi SQL trực tiếp vào state aggregate. Mapping dùng
backing field _clusters/_centroid; EF snapshot phát hiện thay centroid và orphan
removal xóa cụm đã Remove/gộp.

ITasteProfileRepository.ReadAsync dùng AsNoTracking + Include, trả null nếu chưa
onboarding. FindForUpdateAsync dùng tracking + Include toàn bộ cụm; Add đăng ký
aggregate mới, SaveChangesAsync commit qua AppDbContext. Không có truy vấn dữ
liệu module khác trong repository. FK tới Profiles được cấu hình ở host.

EF UPDATE profile có điều kiện version gốc, giúp hai replica không ghi đè gu.
Mọi thay đổi cụm phải đi qua aggregate để tăng Version. SaveChanges mặc định
atomic; command task sau dùng TransactionBehavior và map
DbUpdateConcurrencyException hoặc concurrent insert PK sang 409, reload trước khi
retry. Không tiếp tục dùng graph tracking sau Save lỗi. Không bắt/nuốt concurrency
trong adapter, không retry mù thay đổi của user.

Migration 20261212163104_AddTasteProfile chỉ thêm hai bảng và index/check/FK,
không rewrite dữ liệu cũ. Startup hai replica dùng advisory lock hiện có rồi
Migrate. Rebuild/up -d riêng favi-api-1 và favi-api-2, giữ volumes và stack chạy.
Rollback code qua git revert commit C11; hai bảng additive có thể giữ lại. Down
migration xóa dữ liệu gu, chỉ chạy khi đã sao lưu và có yêu cầu riêng.

## Hợp đồng HTTP (onboarding C12, API sửa gu C15)

Tất cả route yêu cầu JWT; ProfileId lấy từ user đăng nhập, không nhận từ body.
Các request thay đổi yêu cầu Idempotency-Key và đi qua IdempotencyMiddleware
hiện có, không thêm bypass. Key không dùng chung giữa các thao tác. UUID ở JSON
là string, UpdatedAt ISO-8601 UTC, camelCase.

DTO:

```typescript
type TasteSource = 'onboarding' | 'like' | 'image' | 'keyword';
type TasteClusterDto = {
  id: string; weight: number; locked: boolean;
  label: string; source: TasteSource; updatedAt: string;
  images?: {postId: string; mediaUrl: string}[]; // GET profile bổ sung tối đa 3 ảnh
}; // centroid 512 chiều chỉ giữ nội bộ, không bao giờ trả qua API (C17)
type TasteProfileDto = {
  profileId: string; clusters: TasteClusterDto[]; version: number;
};
type OnboardingGridDto = {
  postId: string; mediaUrl: string; groupIndex: number;
}[]; // 24 bài riêng biệt, 3 bài/groupIndex từ 0 đến 7
type OnboardingRequest = { postIds: string[] }; // 6–10 UUID riêng biệt từ grid
type PatchClusterRequest = { label?: string; locked?: boolean }; // ít nhất một field
type ImagesClusterRequest = { postIds: string[] }; // 1–10 UUID riêng biệt
type KeywordClusterRequest = { text: string }; // không rỗng sau trim
```

| Method/route | Body | Thành công dự kiến |
|---|---|---|
| GET /api/taste/profile | Không | 200 TasteProfileDto; chưa onboarding: clusters=[], version=0 |
| GET /api/taste/onboarding-grid | Không | 200 OnboardingGridDto, grid 24 ảnh cache |
| POST /api/taste/onboarding | OnboardingRequest | 200 TasteProfileDto; thay hồ sơ cũ khi gửi lại |
| GET /api/taste/onboarding-status | Không | 200 {completed: boolean} |
| DELETE /api/taste/clusters/{id} | Không | 200 TasteProfileDto sau xóa; cụm cuối: 409 |
| PATCH /api/taste/clusters/{id} | PatchClusterRequest | 200 TasteProfileDto |
| POST /api/taste/clusters/from-images | ImagesClusterRequest | 200 TasteProfileDto, source=image |
| POST /api/taste/clusters/{id}/images | ImagesClusterRequest | 200 TasteProfileDto, giữ số cụm và metadata |
| POST /api/taste/clusters/match | ImagesClusterRequest | 200 {clusterId, label, similarity, threshold} |
| POST /api/taste/clusters/from-keyword | KeywordClusterRequest | 200 TasteProfileDto, source=keyword |

Tạo cụm từ ảnh lấy embedding batch, centroid trung bình chuẩn hóa; keyword dùng
CLIP text embedding. Giữ URL seed tương đối /seed-assets/ do gateway phục vụ.
ProfileDto luôn phản ánh aggregate đã lưu. Submit onboarding là yêu cầu chủ động
của user, thay toàn bộ cụm cũ (kể cả cụm khóa), không phải cập nhật tự động.
Sai input: 400; thiếu JWT: 401; cluster không
thuộc profile hiện tại: 404; version conflict/hết chỗ không gộp được: 409.
Lỗi idempotency theo document/03. C15 cho phép khởi tạo profile bằng ảnh/keyword;
text không trắng, tối đa 4096 ký tự trước trim, theo giới hạn vector service C10.

## API sửa gu C15

### Bổ sung ảnh và tìm cụm gần nhất C19

Hai endpoint mới dùng cùng validation/quyền xem và một batch embedding như from-images:
1–10 postIds khác Guid.Empty, không trùng; ảnh không khả dụng/thiếu embedding hoặc
trung bình bằng zero trả 400 INVALID_TASTE_INPUT. Không trả centroid.

`POST clusters/{id}/images` gửi EditTasteCommand(AddImages), tracking và transaction
hiện có; cụm không thuộc user trả 404 TASTE_CLUSTER_NOT_FOUND, cụm khóa trả 409
TASTE_CLUSTER_LOCKED trước khi gọi vector. Aggregate `BlendCluster` bảo vệ khóa,
giữ label/source/weight/locked và số cụm, tăng Version một lần, cập nhật UpdatedAt.
Với e_i = normalize(v_i), m = mean(e_i), công thức là
`c' = normalize((1−α)c + αm)`; không chuẩn hóa m trước khi blend.
α lấy từ cùng IOptions<TasteLikeOptions> (TasteFeed:Alpha) mà consumer Like sử dụng.
Trường hợp hai hướng triệt tiêu chính xác giữ centroid c theo invariant Blend hiện có.

`POST clusters/match` gửi TasteMatchQuery, dùng repository ReadAsync AsNoTracking,
không backfill label hoặc ghi profile. Chọn cosine lớn nhất giữa normalize(m) và
centroid của các cụm không khóa; hòa giữ thứ tự profile. Trả clusterId/label/similarity
của cụm thắng kể cả khi similarity dưới threshold; FE quyết định gợi ý theo threshold.
Chưa có profile hoặc mọi cụm khóa: cả ba trường null. threshold luôn lấy từ
TasteFeed:Tau qua cùng TasteLikeOptions của consumer Like.

Cả hai route POST giữ chính sách Idempotency-Key hiện có của middleware, kể cả
match chỉ đọc; client dùng key mới cho mỗi lần match để tránh replay kết quả cũ.
Không thêm bypass, không thay consumer, ranking/retrieval, schema hoặc migration.
TasteEditorTests kiểm lỗi input/quyền, 404, locked 409, match rỗng/toàn khóa/bỏ qua
cụm khóa/gần nhất, blend nhiều ảnh đúng trung bình và α cấu hình, L2 và metadata.

Kiểm chứng C19 ngày 13/12/2026:
- `dotnet test Favi-BE/Favi-BE.sln --no-restore --verbosity quiet`: 75 unit + 67
  architecture pass, không fail/skip, giữ toàn bộ test cũ.
- Đặt DOCKER_CONFIG=.docker-local, dùng binary docker-compose.exe của Rancher Desktop
  với `-f docker-compose.yml -f .docker-local/flag-compose.yml up -d --build favi-api-1 favi-api-2`:
  build/up thành công, cả hai replica healthy; `docker exec favi-api-1 printenv TasteFeed__Enabled`
  và replica 2 đều trả true.
- `powershell -NoProfile -File Favi-BE/Favi-BE.UnitTests/SmokeTasteAddImages.ps1`:
  đăng ký user local, onboarding thật sáu ảnh, POST match qua localhost:5000 trả 200
  có clusterId và threshold=0.55; thêm ảnh trả 200, số cụm 3→3; khóa rồi thêm trả
  409 TASTE_CLUSTER_LOCKED. Script không in JWT/password và giữ stack chạy.

`TasteProfileController` chỉ gửi `TasteProfileQuery` / `EditTasteCommand` qua MediatR.
`ITasteEditor` là port trong ContentDiscovery; `TasteEditor` là adapter host dùng
AppDbContext duy nhất, đăng ký typed HttpClient trong ContentDiscoveryModuleExtensions.
Không thay schema, không thêm migration, không thay key/model/category hay feed C14.

- GET profile: repository AsNoTracking; chưa có profile trả profileId của JWT,
  version=0, clusters=[]. Mỗi cluster bổ sung `images: {postId,mediaUrl}[]`.
  Từng centroid tìm cosine k-NN bằng `/search/multi`, batch 1000, sắp score giảm
  và postId tăng. Lọc quyền xem trước khi chọn ba bài gần nhất; không loại bài
  đã like hay bài chính user vì đây là ảnh đại diện, không phải feed retrieval.
  Batch tiếp theo loại các ID đã xét để bài ẩn không chiếm chỗ. Nếu toàn bộ
  collection có ít hơn ba ảnh khả dụng thì trả số ảnh thực có. Giới hạn exclusion
  của C10 là 10000: vượt giới hạn khi chưa đủ ba ảnh trả 503, không trả ảnh giả.
  Không cache profile/representatives nên xóa cụm được phản ánh ngay lần GET sau.
- Quyền ảnh cho GET/from-images: ảnh jpg/jpeg/png/webp/gif/avif; không NSFW;
  tác giả/viewer không bị ban còn hiệu lực. Chủ bài có thể xem bài riêng (kể cả
  archived/soft-deleted); user khác xét theo quyền post (`Post.Privacy` là Public,
  hoặc Followers khi đang follow, khớp `PrivacyGuard.CanViewPostAsync`, không đòi
  `Profile.PrivacyLevel`). Giữ URL `/seed-assets/` tương đối, không ghép host.
- DELETE: chỉ tìm cụm trong profile của JWT, kể cả cụm khóa; cụm cuối trả 409
  TASTE_LAST_CLUSTER. Chuẩn hóa weight phần còn lại, EF xóa orphan trong transaction.
  Chỉ chấp nhận JSON hoặc request không Content-Type; form Content-Type bị từ chối
  415 trước mutation để không lọt qua bypass form của middleware chung.
- PATCH: ít nhất một trường khác null; label tối đa 40 ký tự .NET, cho phép rỗng;
  locked là bool. Validate toàn bộ trước mutation. `PatchCluster` đổi cả hai trường
  và chỉ tăng Version một lần; gửi lại cùng giá trị là no-op.
  TasteInput action filter chạy trước auto-validation của ApiController để JSON,
  UUID hoặc kiểu dữ liệu sai cũng trả envelope 400 INVALID_TASTE_INPUT.
- From-images: 1–10 UUID không rỗng, không trùng; kiểm quyền theo batch DB rồi
  gọi một `/embed/posts`, yêu cầu đủ vector. Trung bình các embedding L2 rồi
  chuẩn hóa centroid; mean zero trả 400. Source=image, label tự động (xem mục Đặt tên cụm tự động).
- From-keyword: trim text rồi gọi `/embed/text`, kiểm finite/nonzero/512 chiều,
  chuẩn hóa L2. Source=keyword, label = chính từ khoá (trim, tối đa 40 ký tự, thêm số 2, 3 nếu trùng). Không lưu text gốc vào label hoặc log.
- Hai route tạo: profile chưa có dùng `CreateWithCluster`, Version=1, weight=1.
  Profile có rồi dùng AddCluster và chuẩn hóa weight (weight thô mới 1/(n+1), giữ weight cụm khóa).
  Adapter kiểm tra đủ 5 cụm **trước** gọi vector/mutation, trả 409 TASTE_PROFILE_FULL;
  không gọi nhánh merge của AddCluster. Quy tắc merge tự động Like giữ theo K2.
- Mutation đi qua IdempotencyMiddleware và TransactionBehavior hiện có. Save và
  commit concurrency lỗi trả 409 CONCURRENCY_CONFLICT (kể cả insert PK đua nhau),
  không retry mù hoặc dùng lại graph đã lỗi. Feed C14 đọc profile mỗi request nên
  không cần invalidation cache khi user xóa/đổi tên cụm.

Lỗi C15 tuân envelope document/08: `{statusCode,code,message}`. Input sai hoặc ảnh
không khả dụng/thiếu embedding: 400 INVALID_TASTE_INPUT; cụm không thuộc user hoặc
không có: 404 TASTE_CLUSTER_NOT_FOUND; cụm cuối: 409 TASTE_LAST_CLUSTER; đầy profile:
409 TASTE_PROFILE_FULL; ghi đồng thời: 409 CONCURRENCY_CONFLICT; vector HTTP lỗi hoặc
timeout: 503 TASTE_UNAVAILABLE. JWT và Idempotency-Key theo middleware chung.

Kiểm tra C15: `TasteEditorTests` chạy controller qua MediatR, repository EF InMemory,
vector HTTP giả lập, representative có bài ẩn đứng đầu, centroid mean/L2, khởi tạo,
CRUD/ownership, combined PATCH, locked Like no-op, full profile không merge, orphan
delete và validation. `SmokeTasteEditor.ps1` gọi gateway :5000 với tài khoản test
mới; kiểm năm endpoint, lỗi chính, replay, 3 ảnh đại diện, khóa rồi Like và xóa cụm
đang có reason taste trước khi gọi lại feed C14 để kiểm không có reason của cụm đã xóa.
Script chờ inbox/outbox xác nhận consumer
Like đã Processed (tối đa 45 giây, SQL timeout 10 giây/process 20 giây), sau đó mới
so centroid/Version. Kiểm thêm form DELETE bị từ chối trước mutation.
Script không in password/JWT. Để stack chạy sau kiểm tra.
Nếu tái dùng build stage đã có bin/obj rồi COPY source cập nhật, timestamp source
có thể cũ hơn DLL khiến publish incremental giữ binary cũ. Khi kiểm C15 trên stage
này, force build API bằng `dotnet build --no-incremental` trước publish `--no-build`;
so checksum DLL chạy trong container để xác nhận binary mới. Context tạm tại
`.docker-local` chỉ chứa source/catalog, loại bin/obj và media đã bind-mount;
không commit context, override Compose hoặc Dockerfile kiểm thử.
Rollback C15: revert riêng commit C15; không có schema hoặc migration cần rollback.

Kiểm chứng C15 ngày 13/12/2026: 34 test Taste (gồm 3 TasteEditorTests) và 67
architecture tests pass. Smoke qua gateway :5000 pass đủ năm endpoint, các lỗi
chính, missing key ở cả bốn mutation, replay, ba ảnh đại diện, form DELETE 415,
combined PATCH tăng Version một lần, Like có inbox Processed và centroid/Version
cụm khóa không đổi, xóa cụm đang có taste reason rồi feed không còn reason đó.
Hai replica healthy, dùng image cùng source C15 + commit C13 đã chốt. Khi chạy
smoke phải bật TasteFeed__Enabled=true trên cả hai replica qua override local;
Compose gốc có thể khôi phục cấu hình feed tắt khi recreate mà không kèm override.
Kết thúc giữ stack và cờ taste feed chạy; không kiểm tải lớn hoặc dọn dữ liệu smoke.

## Onboarding C12: thuật toán, cache và luồng dữ liệu

1. Adapter gọi GET /vectors/sample?limit=3000 của C10, một request cho toàn bộ
   sample. Sắp xếp theo postId, loại ID trùng, chuẩn hóa L2 các vector 512 chiều;
   từ chối vector zero/NaN/Infinity/sai chiều. Không sử dụng category làm feature.
2. Spherical k-means K=8: k-means++ với Random(12), xác suất chọn center kế tiếp
   tỷ lệ khoảng cách Euclidean bình phương tới center gần nhất. Trên vector L2,
   khoảng cách này tương đương 2*(1-cosine). Tối đa 30 vòng assign/mean/normalize,
   dừng sớm khi assignment không đổi; hòa lấy groupIndex nhỏ nhất. Nhóm rỗng hoặc
   mean zero giữ center cũ; sample thiếu 8 hướng khác nhau bị từ chối.
3. Lọc bài trong sample qua AppDbContext AsNoTracking: Public, tác giả Public
   và không bị ban đang hiệu lực; bài không NSFW, archive hay soft-delete; ảnh
   có local_path trong real-posts-catalog.json với eval_eligible=true và
   is_nsfw=false. Không suy diễn eligibility từ category. Mỗi center chọn 3 bài
   gần nhất còn khả dụng, hòa theo postId; loại trùng toàn grid theo groupIndex.
   Thiếu 24 bài hợp lệ trả lỗi, không trả grid thiếu hoặc dùng ảnh giả.
4. Redis key taste:onboarding:centroids lưu JSON {Centroids, Images}; Images
   chứa postId, mediaUrl, groupIndex và vector tương ứng. TTL tuyệt đối 24 giờ,
   đọc không gia hạn. Lưu grid cùng center và embedding bảo đảm submit dùng đúng
   snapshot. Key :lock dùng SET NX, token UUID và lease 120 giây; replica khác
   đọc lại cache mỗi 250 ms tối đa 50 giây, sau đó trả 503. Lua compare/delete
   chỉ giải phóng lock của chính request. Vector HTTP timeout 90 giây.
5. GET grid kiểm tra lại eligibility hiện tại; bài bị ẩn sau khi cache không
   được trả ra. Grid có bài không còn hợp lệ trả 503 và Lua compare/delete hủy
   đúng snapshot cũ; request kế tiếp tạo cache mới, không chờ hết TTL 24 giờ.
   URL /seed-assets/ giữ tương đối và được phục vụ qua gateway :5000.
6. POST yêu cầu JWT và Idempotency-Key qua middleware hiện có. Body phải có
   6–10 UUID riêng biệt, không rỗng, thuộc grid hiện tại và còn eligible. Dùng
   embedding đã cache, không gọi vector service N lần. Domain gán tới center
   cosine gần nhất, tính mean/weight và gộp xuống tối đa 5 cụm như C11.
7. Chưa có hồ sơ: Add với Version=1. Đã có: ReplaceFromOnboarding kiểm tra đầy
   đủ trước khi thay cụm, tăng Version một lần, EF xóa orphan và thêm cụm mới
   trong cùng transaction. User chủ động reset được xóa cụm locked. Replay cùng
   idempotency key giữ response/Version; key mới tạo thao tác thay thế mới.
   Concurrent update/insert trả 409, không retry mù. Status completed=true khi
   repository ReadAsync trả hồ sơ, false nếu chưa có.

AppDbContext.ApplyAuditAndVersion bỏ qua tăng Version tự động với TasteProfile,
giống aggregate ProfileInterests, vì domain đã sở hữu việc tăng Version. Nếu
không bỏ qua, một lần submit lại sẽ tăng từ 1 lên 3 thay vì 2. Test persistence
C12 xác nhận Version=2 và orphan cũ đã xóa, kể cả lần SaveChanges của pipeline.

Kiểm tra C12:

- `dotnet test Favi-BE/Favi-BE.UnitTests --filter FullyQualifiedName~TasteOnboardingTests`:
  k-means dữ liệu tổng hợp, deterministic/L2/validation, reset cụm locked chủ động,
  controller qua MediatR, persistence Version và orphan removal.
- `dotnet test Favi-BE/Favi-BE.ArchitectureTests`: kiểm ranh giới module.
- `powershell -File Favi-BE/Favi-BE.UnitTests/SmokeTasteOnboarding.ps1`: tài khoản
  test tự tạo, JWT, grid 24 bài eligible/8 nhóm, GET 24 ảnh qua gateway trả 200,
  submit 6 ảnh, kiểm 1–5 cụm/L2/weight, missing key, duplicate/off-grid/input ngắn,
  replay giữ Version/Id, submit key mới thay cụm và Version=2, status false→true.
  Script không in password/token; giữ tài khoản test để truy vết kết quả.

GET/POST dependency chưa sẵn sàng trả 503 ONBOARDING_UNAVAILABLE; selection sai
trả 400 INVALID_ONBOARDING_SELECTION. Thiếu catalog deployment là lỗi cấu hình,
không fallback sang bài không được xác minh. Không thêm schema/migration C12.

## Hợp đồng feed K2 (C14)

TasteFeed:Enabled=false trả feed cũ y nguyên. Khi true:

1. Retrieval taste Qdrant k-NN từng centroid, quota tỷ lệ weight, tổng khoảng
   200; social bài mới người follow khoảng 100; exploration bài <48h hoặc <50
   impressions khoảng 50.
2. Filter bài chính user, đã like, ẩn/kiểm duyệt và trùng.
3. Score = w_t*taste + w_r*recency + w_s*social + c*sqrt(ln(N)/(n_i+1)).
   Gán cụm theo cosine thô lớn nhất; taste=clamp(cos/maxCosCùngCụm,0,1), bằng 0 khi maxCos<=0. Redis lưu n_i (impressions
   bài) và N (tổng impressions). TasteFeed:* mặc định w_t=0.6, w_r=0.2,
   w_s=0.2, c=0.1. FeedScorer dùng max(1,N) trước ln để xử lý N=0.
4. Re-rank MMR lambda=0.7 trên embedding; trang 20 bài có 2 slot exploration.
5. Mỗi FeedItem có reason theo DTO dưới. Không dùng category làm feature.

```typescript
type FeedReasonDto = {
  code: 'taste' | 'social' | 'explore' | 'new';
  clusterId?: string; clusterLabel?: string; text: string;
};
type TasteFeedItemDto = {
  kind: 'Post' | 'Repost'; post: PostDto | null; repost: RepostDto | null;
  createdAt: string; reason: FeedReasonDto;
}; // PostDto/RepostDto giữ payload feed hiện có; chỉ bổ sung reason khi bật taste feed
type TasteFeedPageDto = {
  data: TasteFeedItemDto[]; page: number; size: number; totalCount: number;
};
```

Ví dụ reason: {code:"taste", clusterId:"UUID", clusterLabel:"Biển xanh",
text:"Giống gu 'Biển xanh' của bạn"}; social: "Từ người bạn theo dõi";
explore: "Bài mới đang tìm khán giả"; new: "Bài mới dành cho bạn".

Like consumer task sau phải TryStartProcessingAsync(messageId, consumerName)
qua IInbox, lấy embedding rồi gọi ApplyLike, lưu state và inbox trong transaction
phù hợp; duplicate message không được ApplyLike lần hai. Domain C11 không tự
dedup event và không gọi vector service trong transaction DB.

## Kiểm chứng

TasteProfileTests kiểm count/weight/L2, EMA, locked no-op và bảo toàn state khi
gộp, gộp cặp gần nhất, all-locked/full profile, CRUD user, defensive copy và
validation. TasteProfilePersistenceTests kiểm mapping/repository qua DI,
round-trip, AsNoTracking, orphan delete và stale Version. Mặc định dùng InMemory;
đặt C11_TEST_CONNECTION để chạy round-trip trên PostgreSQL đã migrate trong
transaction rollback, timeout 30 giây; không in connection string. Toàn bộ
ArchitectureTests/NetArchTest hiện có phải pass.

## Phễu cá nhân hóa C14

Hai route GET `/api/posts/feed` và `/api/posts/feed-with-reposts` sử dụng
TasteFeedPipeline sau cờ `TasteFeed:Enabled`. Mặc định bật ở Development, tắt ở
môi trường khác; cấu hình/env ghi đè (`TasteFeed__Enabled`). Khi tắt, gọi đúng
reader cũ và bỏ trường reason khỏi JSON. OptionsMonitor hỗ trợ reload cấu hình;
biến môi trường cần tạo lại replica. Không thêm endpoint mutation hoặc migration.

Luồng khi bật:

1. ITasteProfileRepository đọc hồ sơ AsNoTracking. Chưa có cụm: dùng luồng feed
   hiện có (cold-start trước, fallback feed cũ cho user đã tương tác), bổ sung
   reason explore và ghi impressions. Không tạo/sửa hồ sơ trong request feed.
2. TasteCandidateSource gọi một `/search/multi`, chia quota 200 theo weight bằng
   phần nguyên và phần dư lớn nhất. SocialCandidateSource lấy 100 bài mới của
   người đang follow. ExplorationCandidateSource lấy 50 bài có tuổi <48 giờ
   hoặc impressions <50, đọc Redis theo batch 256, quét tiếp nếu batch chưa đủ.
   Các source đọc DB tuần tự vì dùng chung scoped AppDbContext.
3. CandidateFilter loại trùng ID, bài chính user, Like/Love của user, NSFW,
   archived, soft-delete, tác giả/viewer bị ban còn hiệu lực; bài Followers chỉ
   được đọc khi viewer follow tác giả, Private bị loại. Adapter host truy vấn
   AppDbContext duy nhất, module không tham chiếu DbContext/module khác.
4. Batch `/embed/posts` lấy embedding; thiếu vector có taste/similarity bằng 0,
   vẫn giữ tín hiệu social/recency/UCB. FeedScorer dùng công thức K2;
   recency=exp(-max(0,ageHours)/RecentHours), social=1 khi thuộc social source.
   UCB dùng ln(max(1,N))/(max(0,n_i)+1), nên N=0 hoặc n_i=0 luôn hữu hạn.
   Gán cụm bằng cosine thô lớn nhất (hòa giữ thứ tự cụm); chuẩn hóa taste theo max cosine trong pool cùng cụm. Không dùng category.
5. MmrReranker chọn greedy lambda*score-(1-lambda)*max cosine với bài đã chọn.
   Cache max similarity giúp chi phí O(C²*d), với C số ứng viên và d=512.
   Mỗi trang dành 2 slot exploration khi đủ ứng viên; nếu thiếu, trả số có sẵn.
   Lambda=1 giữ thứ tự score khi không áp quota. Sắp toàn pool rồi mới phân trang;
   impressions thay đổi có thể đổi thứ tự giữa các request, không có cursor snapshot.
6. Hydrate batch trang đã chọn, kiểm lại quyền qua reader hiện có. ReasonBuilder
   ưu tiên explore, social, taste (kèm clusterId/clusterLabel), rồi new. Route feed
   trả reason trên PostResponse; feed-with-reposts trả thêm reason trên FeedItemDto.
   Khi bật và có gu, phễu trả các bài Post; nhánh tắt giữ cả repost của feed cũ.
7. FeedImpressions dùng Lua Redis tăng hash `feed:impr` theo UUID string và key
   `feed:impr:total` cùng một thao tác nguyên tử cho các bài thực sự trả trong trang.
   GET lặp lại được tính là lượt hiển thị mới; không đếm candidate hoặc trang rỗng.
   Stopwatch chỉ đo score+MMR, log cấu trúc `taste_feed_scoring_ms {ElapsedMs}`.

Cấu hình `TasteFeed:*` trong appsettings: TasteCandidates=200, SocialCandidates=100,
ExplorationCandidates=50, TasteWeight=0.6, RecencyWeight=0.2, SocialWeight=0.2,
UcbCoefficient=0.1, Lambda=0.7, ExplorationSlots=2, MinSlotsPerCluster=1, RecentHours=48,
LowImpressions=50. Request size mặc định hiện tại là 10; dùng `size=20` để lấy
trang 20 bài. Trang cuối hoặc pool nhỏ có thể ít hơn size. Redis/vector lỗi được
trả qua error pipeline hiện có; không giả lập vector hoặc trả feed taste sai.

TasteFeedTests kiểm UCB N=0/n_i=0, trọng số, Lambda=1, diversity khi lambda nhỏ,
quota 2 slot trên nhiều trang, thiếu exploration và không trùng ID.
Rollback: revert commit C14 hoặc tắt TasteFeed:Enabled; không có schema cần revert.

Kiểm chứng C14 ngày 13/12/2026: 42 unit tests và 67 architecture tests pass.
Smoke qua gateway :5000 dùng tài khoản local và TasteProfile fixture tạo qua
aggregate (độc lập grid C12): cold-start 20 reason explore; có gu 20 reason,
đúng 2 exploration và không trùng; cả hai route tăng tổng impressions đúng 20.
TasteFeed__Enabled=false trên hai replica trả payload cũ không có reason và
không ghi taste impressions; phục hồi true và giữ hai replica healthy.
Log taste_feed_scoring_ms được kiểm sau request. Không kiểm tải lớn; quét catalog
exploration có chi phí tuyến tính khi phải tìm bài cũ ít lượt hiển thị.

## Consumer Like C13

Engagement truyền ReactionType từ TogglePostReactionCommand qua
PostReactionAddedDomainEvent sang PostReactionToggledIntegrationEvent. Field mới
là string nullable trong integration event; thiếu field không được suy diễn là
Like. Consumer notification hiện có giữ nguyên hành vi. Không đổi model CLIP,
key, schema hoặc migration. DI consumer và options ở AddContentDiscoveryModule.

PostLikeTasteConsumer là adapter host trong Application/ContentDiscovery, dùng
AppDbContext duy nhất và ITasteProfileRepository; không thêm tham chiếu giữa các
module. Chỉ ReactionType="Like" cập nhật gu của ActorId. Reaction khác và payload
cũ thiếu ReactionType được acknowledge nhưng không gọi vector service/đổi gu.
Unlike không phát event thêm reaction, vì vậy không hoàn tác hoặc cập nhật gu.
Giữ nguyên phạm vi event hiện có: self-reaction bị mapper chặn; đổi loại reaction
đã tồn tại không phát PostReactionAddedDomainEvent. C13 không thay các quy tắc đó.

Luồng xử lý:

1. Tạo scope DB riêng để rollback không để aggregate dirty trong scope batch
   outbox/consumer khác. Đọc inbox AsNoTracking để bỏ qua replay đã hoàn tất.
2. Like gọi một batch POST /embed/posts {postIds:[postId]} qua TasteCandidateSource
   (timeout 15 giây). Network hoàn tất trước transaction DB. Thiếu/sai vector
   hoặc HTTP lỗi phải throw, không acknowledge để outbox retry; không tạo vector giả.
3. Mở transaction, gọi IInbox.TryStartProcessingAsync(messageId,
   nameof(PostLikeTasteConsumer), type, payload). Khóa dedupe là messageId outbox,
   không phải EventId trong payload; mỗi consumer có tên riêng.
4. Load tracking qua FindForUpdateAsync. Chưa có profile: CreateFromLike tạo đúng
   một cụm source=like, label rỗng, unlocked, centroid L2 512-d, weight=1,
   Version=1. Đã có: ApplyLike dùng TasteFeed:Alpha=0.2 và TasteFeed:Tau=0.55.
   Options validate finite, Alpha trong (0,1], Tau trong [-1,1] khi khởi động.
   Cờ TasteFeed:Enabled chỉ điều khiển feed; không chặn học từ Like.
5. Transaction chạy trong Npgsql execution strategy; mỗi transient retry tạo scope
   DB mới và kiểm lại inbox, không gọi lại vector service. Lưu aggregate,
   MarkProcessedAsync rồi commit cùng transaction. Exception
   rollback cả state và inbox; dispose scope loại bỏ tracked state, outbox retry.
   Không MarkFailed sau rollback vì có thể ghi đè inbox đã được replica khác
   hoàn tất. Unique index (messageId,consumer) và token Version hiện có ngăn
   duplicate đồng thời/ghi đè gu; xung đột insert/update rollback và retry qua outbox.
6. Locked cluster giữ nguyên centroid, weight, label, timestamp; Like gần cụm
   khóa là no-op cả Version. Cụm mới/EMA/merge tuân đúng invariant aggregate C11.

OutboxProcessor fan-out tuần tự tới mọi IInboxConsumer có MessageType trùng.
Một consumer lỗi vẫn thử các consumer còn lại; chỉ đánh dấu outbox Processed khi
mọi consumer thành công. Retry gọi lại fan-out, từng consumer tự dedupe qua IInbox.
Giữ chính sách hiện có: 5 lần thất bại chuyển Poisoned, cần vận hành xử lý/replay;
không thêm cơ chế retry hoặc sửa InboxProcessor trong C13.

Kiểm chứng C13:

- PostLikeTasteConsumerTests: first Like, replay cùng messageId, EMA với Alpha/Tau
  cấu hình, cụm mới, locked no-op, bỏ qua Love/Unlike/payload cũ, thiếu embedding
  không acknowledge và retry được.
- OutboxFanOutTests: hai consumer cùng type; consumer đầu lỗi vẫn chạy consumer
  sau; retry không lặp side effect đã hoàn tất.
- SmokeTasteLike.ps1: tài khoản local riêng, bốn vector có cosine cặp <0.55;
  Like đầu tạo profile rồi ba Like khác gu tăng cụm; đọc taste_clusters bằng psql,
  replay riêng outbox của user test và kiểm fingerprint/Version không đổi;
  Unlike không đổi gu. HTTP timeout 30s, psql 20s, chờ consumer tối đa 45s.
  Không phụ thuộc GET /api/taste/profile (thuộc C15), không in password/JWT.
  Script giữ user test để truy vết và không stop/down stack.

Rollback C13: revert commit C13; không có migration cần rollback. Profile đã học
được giữ lại. Không tự xóa dữ liệu gu hoặc sửa inbox đã xử lý khi rollback.

Kết quả C13 ngày 13/12/2026: 20 unit tests liên quan và 67 architecture tests pass.
Smoke API/psql pass: Like đầu + ba bài khác gu tăng Version/cụm 1→4; replay
giữ nguyên fingerprint/Version, Unlike không đổi gu. Stack giữ chạy. Npgsql
retry yêu cầu bọc transaction trong CreateExecutionStrategy; scope mới mỗi lần
thử tránh tái sử dụng aggregate sau rollback. Bản kiểm local dùng dotnet publish
rồi compose cp assembly/restart hai API; không tạo Docker build context.

## Đặt tên cụm tự động và DTO gọn (C17)

- Cụm tạo từ onboarding, like (cụm mới), from-images không còn label rỗng. Label =
  tag phổ biến nhất trong 10 bài k-NN gần centroid (`/search/multi`, bỏ bài NSFW,
  archived, đã xoá); bảng map tag→nhãn VI nằm trong `TasteClusterLabels` (ví dụ
  travel/nature/landscape → "Du lịch & thiên nhiên"), tag lạ viết hoa chữ đầu, không
  có tag thì "Khám phá". From-keyword: label = chính từ khoá.
- `TasteProfile.UniqueLabel` bảo đảm không trùng tên trong cùng hồ sơ (thêm " 2", " 3",
  tối đa 40 ký tự). Like consumer nuốt lỗi HTTP khi đặt tên (dùng "Khám phá") để không
  chặn cập nhật gu.
- Backfill: GET /api/taste/profile gặp cụm label rỗng thì đặt tên và lưu lại một lần
  (Version tăng 1).
- ReasonBuilder: label rỗng → "Giống gu của bạn" (không in dấu nháy rỗng).
- `TasteClusterView` và response của onboarding submit/edit không còn centroid
  (`TasteProfileView.From` cho response ghi, ảnh đại diện chỉ có ở GET).
- `TasteOnboarding` HttpClient nay có BaseAddress VectorIndex:BaseUrl để gọi k-NN.

## Chia chỗ đa sở thích C18

FeedScorer gán mỗi ứng viên về centroid có cosine thô cao nhất, không nhân weight.
Điểm taste là cosine chia max cosine của các ứng viên gán cùng cụm trong lượt retrieval,
clamp [0,1]; nếu max không dương thì taste=0. Thiếu vector có cosine=0.
Score recency/social/UCB giữ nguyên. ReasonBuilder dùng chính cụm đã gán này.

Mỗi trang chạy MMR tự nhiên với quota exploration trước để xác định các bài social
được chọn. Các bài vừa social vừa exploration tính exploration, theo thứ tự reason.
Ngân sách taste = số chỗ trang - exploration có sẵn - social tự nhiên. Chia theo
weight bằng largest remainder: bảo đảm MinSlotsPerCluster (mặc định 1), rồi cấp
chỗ theo phần thiếu so với quota lý tưởng lớn nhất; hòa giữ thứ tự cụm theo weight.
Cụm không có ứng viên taste không nhận quota; cụm hết ứng viên nhường phần dư cho
các cụm còn ứng viên theo weight. Khi số chỗ không đủ minimum, ưu tiên weight cao.
Trang cuối dùng số ứng viên còn lại làm ngân sách. Weight đều bằng 0 thì chia đều.

MMR cuối giữ công thức lambda*score-(1-lambda)*maxCosine, chỉ cho bài taste thuộc
cụm còn quota tham gia. Social đã được chọn tự nhiên và exploration không tiêu quota
cụm. Giữ chỗ cho hai nhóm này để đủ số đã phân bổ; nếu thiếu pool thì lấp chỗ bằng
ứng viên còn lại. Redundancy được giữ qua các trang; lượt MMR tự nhiên dùng bản sao
cache để không ảnh hưởng lượt cuối. Hai lượt vẫn có chi phí O(C²*d).

AddCluster chủ động dùng weight thô 1/(n+1) trước NormalizeWeights(true), vì vậy
với n=2 không khóa, weight sau chuẩn hóa của cụm mới là 1/4. Đây không phải weight
cuối 1/(n+1). Add/Remove giữ weight cụm khóa; Remove chỉ còn cụm khóa dùng fallback
NormalizeWeights(false) để tổng bằng 1. Không đổi ApplyLike, API hay schema.

Test C18 bao phủ quota 8/5/5 trên 18 chỗ taste, cụm trống/cạn, cụm text cosine thấp,
reason theo cosine thô, social không chiếm quota, hai exploration và bảo toàn weight khóa.

Kiểm chứng C18 ngày 13/12/2026:
- `dotnet test Favi-BE/Favi-BE.sln --no-restore --verbosity quiet`: 69 unit + 67
  architecture = 136 pass, không skip/fail; không thay assertion của test cũ.
- Rebuild đúng hai bước compose: up -d --build hai API, rồi up -d với
  `.docker-local/flag-compose.yml`; cả hai replica có TasteFeed__Enabled=true.
- `powershell -NoProfile -File Favi-BE/Favi-BE.UnitTests/SmokeTasteMultiInterest.ps1`:
  user mới chọn 3 động vật, 2 hoa, 2 landscape qua onboarding thật; weight 3/7,2/7,2/7.
  GET `/api/posts/feed?page=1&pageSize=20`: Động vật=8, Du lịch & thiên nhiên=5,
  Du lịch & thiên nhiên 2=5, explore=2. Sau POST từ khóa neon city night:
  Động vật=7, Du lịch & thiên nhiên=5, Du lịch & thiên nhiên 2=5,
  neon city night=1, explore=2. Stack giữ chạy.
- Giới hạn theo quyết định gán cosine thô: minimum chỉ áp dụng cụm có ứng viên
  đã được gán. Smoke bổ sung biển/hoa/bầu trời cho thấy có thể không có reason
  text sau thêm neon city night; quota không thể tạo ứng viên cho cụm không thắng
  cosine thô. Không đổi quy tắc gán cụm để né giới hạn này. Chưa kiểm tải lớn.
