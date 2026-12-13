# C30 — Đánh giá K3

## Hiệu năng feed (C31)

Chạy tại gốc repository bằng Windows PowerShell 5.1:
`powershell -NoProfile -File evaluation/k6/run.ps1`;
PowerShell 7 dùng `pwsh -File evaluation/k6/run.ps1`. Không cần k6 trên host.

Container `grafana/k6:1.6.1` gọi `http://host.docker.internal:5000`,
GET `/api/posts/feed?page=1&pageSize=20`: 10 VU, warm-up 10 giây,
nghỉ chuyển pha 5 giây, đo 60 giây; ba lượt bật rồi ba lượt tắt TasteFeed.
Năm user seed login tuần tự một lần trong setup; 10 VU dùng chung token,
nghỉ 2 giây sau mỗi request (tối đa 5 req/s, dưới 600 req/phút/IP).
Setup đọc profile; nếu chưa có cụm, lấy grid và gửi sáu ảnh đầu qua onboarding
với Idempotency-Key. Benchmark đo user **đã onboarding**; không ghi đè gu có sẵn.

`evaluation/results/k6_feed.csv`: 6 dòng, p50/p95/p99 ms, err_rate, req/s.
`scoring_ms.csv`: 3 dòng, count/p50/p95/max ms, lấy log hai API từ lúc bắt đầu
mỗi lượt bật, gồm warm-up. Scoring chỉ đo score + MMR, không gồm lấy ứng viên
hoặc hydration. Sáu summary JSON giữ kết quả k6, loại setup_data chứa token.
Latency/error/rps chỉ tính pha đo; runner yêu cầu lỗi dưới 1% và có mẫu scoring.

Runner dùng Compose binary Rancher Desktop và DOCKER_CONFIG local bị ignore,
base + flag override khi bật, base khi tắt, không build hoặc stop/down.
Finally luôn bật lại và kiểm E21 trên cả hai replica; stack được giữ chạy.
Các process có timeout, container tải dư được dọn. NGINX reload sau khi recreate
API để cập nhật địa chỉ upstream. Không đổi gateway hoặc key.
Feed đọc có cập nhật impressions nên các lượt không dùng snapshot giống hệt nhau;
kết quả local chỉ dùng so sánh trên cùng máy/dataset, không suy ra tải production.
Xem [quy trình benchmark](../07_TESTING_AND_BENCHMARKING.md#c31-tastefeed-flag-comparison-in-container-k6).

Kết quả local ngày 2026-12-13 (trung bình percentile của ba lượt, không phải
percentile gộp; đơn vị ms):

| TasteFeed | Mean p95 | Mean p99 | Tỉ lệ lỗi cả ba lượt |
|---|---:|---:|---:|
| Bật | 1017.58 | 2178.60 | 0% |
| Tắt | 407.70 | 630.35 | 0% |

| Lượt bật | Mẫu scoring | p50 scoring | p95 scoring | Max scoring |
|---|---:|---:|---:|---:|
| 1 | 282 | 55.26 | 92.52 | 245.09 |
| 2 | 285 | 55.10 | 85.12 | 197.46 |
| 3 | 278 | 57.19 | 94.68 | 170.50 |

Đạt gate C31 về lỗi dưới 1%; chưa đạt SLO feed p95 250 ms của tài liệu 07.
Log scoring chỉ lọc replica/mốc thời gian, có thể lẫn request ngoài benchmark
nếu người khác cùng gọi feed. Không kết luận nút thắt từ timer scoring riêng.

Đây là **kiểm nghiệm cơ chế bằng người dùng mô phỏng**, không phải người dùng thật.
Không suy diễn kết quả thành hiệu quả sản phẩm hay bằng chứng nhân quả ở người dùng thật.

## Chạy lại

Tại thư mục gốc repository, với stack local đang chạy và .NET 10 SDK:

```powershell
powershell -NoProfile -File evaluation/run.ps1
# Chỉ khi cần snapshot mới:
powershell -NoProfile -File evaluation/run.ps1 -RefreshSnapshot
```

Nếu container chưa có matplotlib, cài một lần (không sửa Dockerfile):

```powershell
$env:DOCKER_CONFIG = "$PWD\.docker-local"
docker exec favi-vector-api python -m pip install --timeout 30 matplotlib==3.10.8
```

Runner đặt timeout từng process (export 180s, simulator tối đa 7200s), không bật server,
không ghi DB, không gọi API feed và không stop/down stack. Dùng snapshot có sẵn mặc định.
Không cần Compose; nếu vận hành stack riêng, dùng binary Compose theo AGENTS/brief.
Snapshot vector lớn được ignore, giữ local `evaluation/data/snapshot.json`; manifest
được lưu Git chứa checksum SHA-256, thời điểm xuất, đồng hồ, số bản ghi bị loại và
độ nhất quán keyword. Cần giữ snapshot để tái lập chính xác khi DB đã thay đổi.

## Dữ liệu và validation gate

Một SELECT PostgreSQL lấy bài, author, URLs, tags, created_at, số Like, tổng reaction,
comment và trạng thái visibility. Qdrant scroll batch 256 lấy vector thật `posts_demo`.
Grid và centroid lấy nguyên cache onboarding hiện có, không làm mới cache/ghi Redis.
Gate kiểm ID duy nhất, vector 512 chiều hữu hạn khác zero, mapping URL/grid, category,
visibility và keyword consistency >=70% trước khi nhận snapshot. Simulator kiểm checksum
trước khi chạy. Export không atomic giữa PostgreSQL, Qdrant, Redis.

Category tái kiểm bằng `scripts/seed_images/relabel_posts_catalog.py`: keyword nguồn
Unsplash + `caption_en`, loại caption sinh từ category; tuyệt đối không suy nhãn từ CLIP.
Chỉ dùng catalog `eval_eligible` (category có ít nhất 100 ảnh); không khớp keyword bị loại.
`keyword_match_rate` trong manifest là độ nhất quán quy tắc, không phải độ chính xác
thị giác độc lập. `logs/C03.final.md` không có tại checkout khi triển khai C30.
Loại toàn bộ 24 post grid và mọi bài dùng chung bất kỳ URL ảnh với bài grid khỏi tập đánh giá.
Chỉ bài public, không NSFW/archived/deleted, tác giả không bị ban tại đồng hồ snapshot.
Cold-start thêm điều kiện author public đúng reader. Không đưa category vào scoring/retrieval, ngoại trừ cold_start_oracle được ghi rõ là cận trên.

## Giao thức cố định

- Seed 30, 31, 32; mỗi seed 200 người mới, không follow ai (social source rỗng), 5 phiên,
  mỗi phiên một trang đầu 20 bài. Người dùng xử lý theo thứ tự cố định.
- 1–3 category thật, lấy category không hoàn lại theo Zipf mũ 1 trên tên category sắp tăng;
  weight sở thích theo thứ tự chọn là 1/rank rồi chuẩn hóa.
- Chọn 6 ảnh grid không hoàn lại với xác suất tỷ lệ weight category thật, epsilon=0.02
  cho category khác. Thiếu 6 ảnh đúng gu vẫn lấy đủ theo epsilon; số user thiếu ghi CSV.
  Submit theo thứ tự grid như code thật. Dùng `CreateFromOnboarding` với centroid cache thật.
  `OnboardingKMeans.Fit` thật cũng được chạy kiểm trên tối đa 3000 vector snapshot cố định;
  không thay centroid cache bằng kết quả fit lại vì sẽ làm grid khác hệ đang chạy.
- Like xác suất 0.6 nếu thuộc category thật, 0.05 nếu khác. Biến ngẫu nhiên ghép cặp
  SHA-256(seed,user,session,postId), độc lập thứ tự RNG tiêu thụ từng phương pháp.
  Mọi phương pháp có state likes/impressions riêng. Impressions global trên 200 user trong
  từng method/config/seed, bắt đầu 0; tăng sau mỗi trang. Bài đã Like bị filter ở feed thích nghi.
- Đồng hồ = max(created_at) snapshot. Retrieval exploration vẫn dùng tuổi <48h HOẶC impressions <50; hai metric báo cáo được đo riêng.
- k-NN cosine chính xác trên catalog snapshot đánh giá; chia TasteCandidates=200 theo weight
  và largest remainder đúng `TasteCandidateSource`. Retrieval trước filter liked. Exploration=50
  bài đủ điều kiện mới/ít impression theo created_at giảm rồi ID tăng. SocialCandidates=100
  được giữ trong cấu hình nhưng trả rỗng vì user mới.
- Gọi trực tiếp `FeedScorer`, `MmrReranker`, `ReasonBuilder`, `TasteProfile.ApplyLike` thật;
  alpha=0.2, tau=0.55, lambda=0.7, exploration slots=2, MinSlotsPerCluster=1 mặc định C18.
  `MmrReranker.maxPages` là tham số dừng sớm tùy chọn, default không đổi; simulator dùng 1.
  Trang đầu giống hoàn toàn rank toàn pool, được unit test; không đổi công thức/quota.

## Baseline, ablation và quét

Random lấy thứ tự ngẫu nhiên ghép cặp; popularity xếp reaction+2×comment rồi recency/ID.
cold_start lấy tags của đúng sáu ảnh đã chọn dùng cho full, đếm số ảnh chứa mỗi tag, xếp tần suất giảm rồi tag ordinal tăng khi hòa, lấy tối đa ba tag. cold_start_oracle giữ tags mapping category thật như C30: **cận trên: người dùng khai báo đúng chủ đề**. Cả hai dùng pool 20/topic và fallback 60,
gọi `ColdStartRanker` thật. Không có graph provider; giữ nguyên baseline topic không thích nghi
qua 5 phiên, kể cả pool/Like (chủ ý khác reader thật thoát cold-start sau Like).
Các baseline không học gu; dùng hồ sơ onboarding ban đầu để đo cluster coverage.

Ablation một centroid = trung bình 6 ảnh, xuyên suốt chỉ một cụm; gọi EMA thật với tau=-1
để không tạo thêm cụm (alpha giữ nguyên). Không MMR: lambda=1, vẫn giữ quota C18.
Không chỗ khám phá: slots=0, vẫn giữ nguồn exploration và UCB. Không thực hiện ablation
“không chia chỗ theo cụm”: API C18 không có cờ tắt quota, MinSlotsPerCluster=0 vẫn chia quota;
theo quyết định Opus không sửa cơ chế chỉ để thêm ablation này.

Quét alpha={0.1,0.2,0.3} × tau={0.45,0.55,0.65}, lambda=0.7; quét lambda={0.5,0.7,0.9}
tại alpha=0.2,tau=0.55. Chạy cùng scenario/like variates cho mọi cấu hình, không chọn seed đẹp.

## Metric và đầu ra

P@20 = số bài relevant /20, kể cả trang thiếu. nDCG nhị phân với discount 1/log2(rank+1),
IDCG dựa trên số bài relevant còn eligible, tối đa 20; IDCG=0 trả 0. Category coverage =
số category trên trang / số category trong catalog đánh giá. Cluster coverage = số cụm
có bài trên trang / số cụm hồ sơ, gán theo cosine lớn nhất (kể cả bài baseline/explore).
fresh48h = số bài có created_at > clock−48h trên trang /20 (biên đúng 48h bị loại). low_exposure = số bài có impressions tích lũy trước hiển thị <50 /20; tích lũy qua tất cả user và phiên, riêng từng method/config/seed, tăng sau trang. fresh_pool_share = số bài <48h / toàn bộ catalog đánh giá sau loại grid, cùng mốc clock; đây là mốc so sánh cố định, không phải metric xếp hạng. Trung bình 1000 user-session trong từng seed, sau đó
mean ± sample std (ddof=1) của ba seed, cộng theo thứ tự seed tăng để tái lập số thực. CSV giữ đầy đủ precision; bảng/PNG làm tròn.

Xoá: hồ sơ ban đầu có >1 cụm, chọn cụm đầu theo thứ tự onboarding; cố định membership bài
theo centroid trước xóa. So trang trước/sau trên pool/counts không đổi, không Like xen giữa.
Reduction=100×(before−after)/before, before=0 hoặc chỉ 1 cụm ghi N/A qua số user loại.
Báo mean reduction user hợp lệ từng seed và mục tiêu >=80%, không ép kết quả đạt.
Khoá cụm đầu, chạy 5 phiên Like; drift centroid = 1−cos và drift weight phải bằng 0.
Vector bằng từng phần tử được ghi drift 0 chính xác để tránh sai số cosine.
Locked share trước/sau là tỷ lệ membership cố định của cụm khóa trong top-20,
đo lại trên cùng pool không lọc Like và impressions=0 để cô lập thay đổi hồ sơ.

`evaluation/results/`: main_results.csv, ablation.csv, sweep_alpha_tau.csv, sweep_lambda.csv,
edit_compliance.csv, seed_results.csv; baseline.png, alpha_tau.png, lambda.png.
Hình: [baseline/full](../../evaluation/results/baseline.png),
[alpha × tau](../../evaluation/results/alpha_tau.png), [MMR lambda](../../evaluation/results/lambda.png).
Không báo latency vì chạy offline song song không đại diện latency HTTP/production.
`plot.py` kiểm 60 hàng seed, đủ ba seed, metric hữu hạn [0,1] và sinh bảng trực tiếp từ CSV.

<!-- RESULTS START -->

Snapshot: 3145 bài hợp lệ, 3121 bài sau loại grid; keyword consistency=100.00%; clock=2026-12-12T14:27:05.103148+00:00.

| Method | P@20 | nDCG@20 | Category coverage | Cluster coverage | Fresh48h | Low exposure | Fresh pool share |
|---|---:|---:|---:|---:|---:|---:|---:|
| cold_start | 0.2735 ± 0.0134 | 0.2722 ± 0.0141 | 0.4955 ± 0.0022 | 0.7985 ± 0.0153 | 0.0532 ± 0.0015 | 0.0875 ± 0.0000 | 0.0618 ± 0.0000 |
| cold_start_oracle | 0.8241 ± 0.0169 | 0.8106 ± 0.0168 | 0.3360 ± 0.0029 | 0.7266 ± 0.0140 | 0.0410 ± 0.0035 | 0.1933 ± 0.0064 | 0.0618 ± 0.0000 |
| full | 0.4577 ± 0.0196 | 0.4443 ± 0.0199 | 0.6957 ± 0.0104 | 1.0000 ± 0.0000 | 0.3622 ± 0.0056 | 0.7984 ± 0.0043 | 0.0618 ± 0.0000 |
| popularity | 0.1138 ± 0.0103 | 0.1069 ± 0.0106 | 0.8821 ± 0.0035 | 0.6780 ± 0.0098 | 0.0399 ± 0.0002 | 0.0982 ± 0.0036 | 0.0618 ± 0.0000 |
| random | 0.2522 ± 0.0110 | 0.2515 ± 0.0115 | 0.9294 ± 0.0018 | 0.8896 ± 0.0038 | 0.0619 ± 0.0022 | 1.0000 ± 0.0000 | 0.0618 ± 0.0000 |

cold_start_oracle: **cận trên: người dùng khai báo đúng chủ đề**.

Ablation:

| Method | P@20 | nDCG@20 | Category coverage | Cluster coverage | Fresh48h | Low exposure | Fresh pool share |
|---|---:|---:|---:|---:|---:|---:|---:|
| no_exploration_slots | 0.4694 ± 0.0211 | 0.4660 ± 0.0211 | 0.6635 ± 0.0080 | 1.0000 ± 0.0000 | 0.2784 ± 0.0070 | 0.7945 ± 0.0054 | 0.0618 ± 0.0000 |
| no_mmr | 0.4666 ± 0.0164 | 0.4619 ± 0.0136 | 0.6465 ± 0.0076 | 1.0000 ± 0.0000 | 0.3658 ± 0.0068 | 0.7738 ± 0.0068 | 0.0618 ± 0.0000 |
| one_centroid | 0.5247 ± 0.0173 | 0.5175 ± 0.0169 | 0.6663 ± 0.0099 | 1.0000 ± 0.0000 | 0.3495 ± 0.0027 | 0.8525 ± 0.0033 | 0.0618 ± 0.0000 |

Edit compliance (per seed):

| Seed | Valid deletion users | N/A | Reduction % | >=80% | Centroid drift | Weight drift | Locked share before | After |
|---|---:|---:|---:|---|---:|---:|---:|---:|
| 30 | 200 | 0 | 96.688095238095229 | True | 0 | 0 | 0.22149999999999967 | 0.2197499999999997 |
| 31 | 200 | 0 | 94.588095238095249 | True | 0 | 0 | 0.2247499999999997 | 0.22524999999999962 |
| 32 | 200 | 0 | 94.527976190476195 | True | 0 | 0 | 0.24449999999999983 | 0.24424999999999975 |

Edit mean ± sample std across three seeds:

- delete_reduction_percent: 95.2681 ± 1.2302
- locked_centroid_drift: 0.0000 ± 0.0000
- locked_weight_drift: 0.0000 ± 0.0000
- locked_share_before: 0.2302 ± 0.0124
- locked_share_after: 0.2297 ± 0.0129

Onboarding shortage users (mean ± sample std): cold_start=128.67 ± 8.74, cold_start_oracle=128.67 ± 8.74, full=128.67 ± 8.74, popularity=128.67 ± 8.74, random=128.67 ± 8.74.

Diễn giải từ CSV: full P@20=0.4577; random=0.2522; popularity=0.1138; cold_start=0.2735; cold_start_oracle=0.8241; one_centroid=0.5247. Các giá trị này không chứng minh full tối ưu precision. Category coverage full / bỏ MMR / bỏ chỗ khám phá: 0.6957 / 0.6465 / 0.6635.

Quét alpha × tau: P@20 mean từ 0.4545 đến 0.4584; không coi khác biệt nhỏ này là có ý nghĩa thống kê. Quét lambda 0.5 → 0.9: P@20 0.4485 → 0.4643, category coverage 0.7191 → 0.6650.

<!-- RESULTS END -->

## Mối đe doạ tính hợp lệ

Cluster coverage=1 của một centroid là trường hợp mẫu số bằng 1, không chứng minh
đa sở thích tốt. cold_start_oracle biết topic thật từ cùng tags dùng suy relevance nên là oracle, chỉ là cận trên khi người dùng khai báo đúng chủ đề. Cả hai cold-start lặp lại baseline tĩnh qua 5 phiên
theo giao thức; lợi thế đo được không đồng nghĩa vượt trội trên người dùng thật.

Đọc baseline/full và ablation cùng độ lệch giữa seed, không coi chênh lệch nhỏ là có ý nghĩa
thống kê. Coverage cao có thể đi cùng precision thấp. Xóa centroid không cấm category;
việc bài còn gần các cụm khác hoặc thuộc exploration có thể làm giảm tuân thủ dưới 80%.
Khóa giữ centroid/weight, không đảm bảo tỷ lệ bài của cụm khóa trong feed bất biến.

Nhãn keyword có nhiễu; caption cũng tham gia embedding tạo tương quan với relevance.
Onboarding grid 24 ảnh thiếu đủ sáu ảnh đúng gu cho khoảng 128/200 user (mean 128.67, std 8.74); fallback epsilon có thể làm lệch cả full và cold_start thực tế.
Mô hình Like đơn giản, không dislike/skip/dwell time, user mới không follow, không phản ánh
user cũ. Impressions ban đầu 0 có thể khiến low_exposure gần 1 (đặc biệt random), không chứng minh
phân phối nội dung mới theo thời gian tốt. Exact k-NN khác Qdrant ANN; dùng catalog đã lọc
đánh giá thay vì toàn bộ kho và snapshot đa dịch vụ không atomic. Centroid/UUID/timestamps
domain mới có thể khác giữa lần chạy nhưng không dùng để seed/tie-break kết quả.

## Kiểm tra và rollback

```powershell
dotnet test Favi-BE/Favi-BE.UnitTests --filter FullyQualifiedName~EvaluationMetrics
dotnet test Favi-BE/Favi-BE.sln
```

Metric tests dùng ví dụ tay, trang thiếu, IDCG=0, biên 48 giờ/50 impressions và top ba tag theo số ảnh với tie-break ordinal; giữ test dừng MMR không đổi trang đầu.
Kiểm chứng C32 ngày 13/12/2026: 5 test EvaluationMetrics pass; toàn solution
74 unit tests + 67 architecture tests pass, không fail/skip. Cảnh báo SignalR
NU1903 và xung đột phiên bản EF hiện có được ghi nhận, không đổi dependency ngoài scope.
Hai lần chạy đầy đủ liên tiếp trên code C32 cuối và cùng snapshot cho SHA-256 trùng khớp ở cả 6 CSV;
ba PNG đã được sinh lại và kiểm trực quan. CSV/PNG của C31 không bị thay đổi. Snapshot 21.48 MB được giữ local và ignore khỏi Git.
Rollback bằng revert commit C32, không migration, không thay dữ liệu hay key.
