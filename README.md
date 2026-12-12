# Favi-BE

## Chạy local

Chạy PowerShell tại gốc repository. Cần Rancher Desktop với Docker engine Linux
đang chạy, kết nối mạng để tải image/package/model và các cổng bên dưới còn trống.
Không dùng overlay `docker-compose.resource-allocation.yml` cho local thông thường.

Chuẩn bị một lần (thư mục cấu hình Docker chỉ lưu local):

```powershell
$env:DOCKER_CONFIG = Join-Path $PWD '.docker-local'
New-Item -ItemType Directory -Force $env:DOCKER_CONFIG | Out-Null
$exclude = git rev-parse --git-path info/exclude
if (-not (Select-String -LiteralPath $exclude -SimpleMatch '.docker-local/' -Quiet)) {
    Add-Content -LiteralPath $exclude -Value '.docker-local/'
}
$compose = 'C:\Program Files\Rancher Desktop\resources\resources\win32\docker-cli-plugins\docker-compose.exe'
```

Mỗi cửa sổ PowerShell mới cần đặt lại `$env:DOCKER_CONFIG` và `$compose` như trên.
Validate rồi dựng toàn bộ 10 dịch vụ bằng một lệnh:

```powershell
& $compose -f docker-compose.yml config --quiet
& $compose -f docker-compose.yml up -d --build
```

Lần build đầu tải PyTorch CPU và model OpenCLIP; cần chờ tải/warmup hoàn tất.
API tự migrate và seed trước khi nhận request. Một replica giữ PostgreSQL advisory
lock, replica còn lại chờ vô hạn (`CommandTimeout = 0` riêng cho lệnh lấy lock)
rồi bỏ qua seed nếu dữ liệu đã tồn tại. Nếu replica giữ lock ngừng tiến triển,
replica chờ vẫn chưa ready; kiểm tra log seed trước khi can thiệp. Bộ seed gồm
5.000 user, 5.000 post và nhiều quan hệ/reaction; không tắt seed để vượt healthcheck.
Healthcheck API có `start_period: 30m` để dành thời gian cho cold start; đây không
phải thời gian chờ bắt buộc nếu API sẵn sàng sớm. Vector indexing chạy nền.
Gateway chỉ khởi động sau khi cả hai API và Vector API healthy.

Trong lúc bulk indexing, Vector API có thể chậm trả probe và tạm unhealthy.
Kiểm tra log và tiến độ collection; khi Vector healthy trở lại, chạy lại lệnh
`up -d --build` nếu Compose đã dừng vì dependency chưa healthy. Không reset volume
hoặc tắt seed để vượt kiểm tra.

| Dịch vụ | URL / cổng trên máy local |
|---|---|
| NGINX gateway / API | http://localhost:5000 |
| Health / readiness qua gateway | http://localhost:5000/health và http://localhost:5000/health/ready |
| Feed khách | http://localhost:5000/api/posts/guest-feed?page=1&size=5 |
| Vector API | http://localhost:18080/docs, `/healthz`, `/depsz` |
| Qdrant | http://localhost:6333/collections |
| PostgreSQL | localhost:5432 |
| Redis | localhost:6379 |
| Prometheus | http://localhost:9090 |
| Grafana | http://localhost:3050 |
| Hai API replica / nginx-exporter | Chỉ truy cập trong mạng Compose |

Kiểm tra trạng thái và endpoint:

```powershell
& $compose -f docker-compose.yml ps -a
curl.exe --fail-with-body http://localhost:5000/health
curl.exe --fail-with-body http://localhost:5000/health/ready
curl.exe --fail-with-body 'http://localhost:5000/api/posts/guest-feed?page=1&size=5'
curl.exe --fail-with-body http://localhost:18080/healthz
curl.exe --fail-with-body http://localhost:18080/depsz
curl.exe --fail-with-body http://localhost:6333/collections
& $compose -f docker-compose.yml exec -T gateway nginx -t
& $compose -f docker-compose.yml exec -T vector-index-api pip check
```

Đạt khi đủ 10 dịch vụ running, các dịch vụ có healthcheck healthy, các HTTP probe
trả 200, feed có dữ liệu và Qdrant có collection `posts_demo`. Theo dõi log seed
để xác nhận validation gate hoàn tất và indexing nền có tiến triển:

```powershell
& $compose -f docker-compose.yml logs -f --tail 100 favi-api-1 favi-api-2 vector-index-api
& $compose -f docker-compose.yml logs -f --tail 100 gateway
```

Dừng nhưng giữ container và dữ liệu, hoặc gỡ container nhưng giữ volume:

```powershell
& $compose -f docker-compose.yml stop
& $compose -f docker-compose.yml down
```

Reset sạch **xóa toàn bộ dữ liệu local của project hiện tại**, gồm PostgreSQL,
Qdrant, Redis và Grafana. Chỉ chạy tại đúng repository/project cần reset:

```powershell
& $compose -f docker-compose.yml down -v
& $compose -f docker-compose.yml up -d --build
```
