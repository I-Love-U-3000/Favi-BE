# 10 — TasteProfile và feed theo K2

## Phạm vi C11 và ranh giới module

C11 triển khai aggregate, repository, EF mapping và migration; các route/DTO bên
dưới là hợp đồng cho task sau, chưa có controller/handler, consumer Like, grid
cache hoặc ranker mới. Feed cũ và DTO runtime hiện tại giữ nguyên.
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
- Khi cosine < tau, tạo cụm source=like, label rỗng, weight thô 0.05. Nếu đầy,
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
  thô 0.05 rồi chuẩn hóa tất cả weight. Khi đầy, chỉ gộp cặp không khóa; không
  có cặp thì ném InvalidOperationException và giữ nguyên aggregate.
- Remove, Rename, SetLocked là thao tác user, được áp dụng cả cho cụm khóa.
  Remove chuẩn hóa lại tất cả weight; Rename/SetLocked cùng giá trị là no-op.
  Caller phải xác thực user sở hữu profile; domain không nhận JWT hoặc messageId.
- Mỗi thao tác thay đổi thành công tăng Version đúng một lần, onboarding bắt
  đầu 1. No-op hoặc validation lỗi không thay aggregate. UpdatedAt chỉ thay ở
  cụm thực sự thay đổi; tự động không đổi nhãn/source.

K-means toàn cục K=8 chạy một lần trên embedding seed rồi cache. Grid 24 ảnh lấy
3 ảnh gần mỗi centroid. Đây là trách nhiệm application/vector adapter task sau;
không thực hiện training hay network call trong aggregate.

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

## Hợp đồng HTTP dự kiến (chưa expose trong C11)

Tất cả route yêu cầu JWT; ProfileId lấy từ user đăng nhập, không nhận từ body.
Các request thay đổi yêu cầu Idempotency-Key và đi qua IdempotencyMiddleware
hiện có, không thêm bypass. Key không dùng chung giữa các thao tác. UUID ở JSON
là string, UpdatedAt ISO-8601 UTC, camelCase.

DTO:

```typescript
type TasteSource = 'onboarding' | 'like' | 'image' | 'keyword';
type TasteClusterDto = {
  id: string; centroid: number[]; weight: number; locked: boolean;
  label: string; source: TasteSource; updatedAt: string;
}; // centroid có đúng 512 phần tử finite, L2=1
type TasteProfileDto = {
  profileId: string; clusters: TasteClusterDto[]; version: number;
};
type OnboardingGridDto = {
  groups: { centroidId: number; posts: { postId: string; imageUrl: string }[] }[];
}; // 8 groups, 3 posts/group; centroidId từ 0 đến 7
type OnboardingRequest = { postIds: string[] }; // 6–10 UUID riêng biệt từ grid
type PatchClusterRequest = { label?: string; locked?: boolean }; // ít nhất một field
type ImagesClusterRequest = { postIds: string[] }; // không rỗng, UUID riêng biệt
type KeywordClusterRequest = { text: string }; // không rỗng sau trim
```

| Method/route | Body | Thành công dự kiến |
|---|---|---|
| GET /api/taste/profile | Không | 200 TasteProfileDto; chưa onboarding: clusters=[], version=0 |
| GET /api/taste/onboarding-grid | Không | 200 OnboardingGridDto, grid 24 ảnh cache |
| POST /api/taste/onboarding | OnboardingRequest | 201 TasteProfileDto; đã có profile: 409 |
| DELETE /api/taste/clusters/{id} | Không | 200 TasteProfileDto sau xóa; cụm cuối: 409 |
| PATCH /api/taste/clusters/{id} | PatchClusterRequest | 200 TasteProfileDto |
| POST /api/taste/clusters/from-images | ImagesClusterRequest | 200 TasteProfileDto, source=image |
| POST /api/taste/clusters/from-keyword | KeywordClusterRequest | 200 TasteProfileDto, source=keyword |

Tạo cụm từ ảnh lấy embedding batch, centroid trung bình chuẩn hóa; keyword dùng
CLIP text embedding. Giữ URL seed tương đối /seed-assets/ do gateway phục vụ.
ProfileDto luôn phản ánh aggregate đã lưu. Chưa thiết kế reset onboarding thay
thế cụm cũ, tránh tự xóa cụm khóa. Sai input: 400; thiếu JWT: 401; cluster không
thuộc profile hiện tại: 404; version conflict/hết chỗ không gộp được: 409.
Lỗi idempotency theo document/03. Giới hạn request từ ảnh/độ dài text và khả năng
khởi tạo profile bằng API từ ảnh/keyword cần chốt ở task triển khai endpoint.

## Hợp đồng feed K2 (task sau)

TasteFeed:Enabled=false trả feed cũ y nguyên. Khi true:

1. Retrieval taste Qdrant k-NN từng centroid, quota tỷ lệ weight, tổng khoảng
   200; social bài mới người follow khoảng 100; exploration bài <48h hoặc <50
   impressions khoảng 50.
2. Filter bài chính user, đã like, ẩn/kiểm duyệt và trùng.
3. Score = w_t*taste + w_r*recency + w_s*social + c*sqrt(ln(N)/(n_i+1)).
   taste=max_i(cosine(embedding,centroid_i)*weight_i). Redis lưu n_i (impressions
   bài) và N (tổng impressions). TasteFeed:* mặc định w_t=0.6, w_r=0.2,
   w_s=0.2, c=0.1. Task ranker phải xử lý N=0 trước log.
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
