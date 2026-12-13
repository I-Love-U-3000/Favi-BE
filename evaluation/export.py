"""Read-only Qdrant export joined to one PostgreSQL statement and cached grid."""
import hashlib
import json
import math
from datetime import datetime, timezone
from pathlib import Path
import requests
from relabel_posts_catalog import classify

root = Path(__file__).resolve().parent
def load(name):
    return json.loads((root / name).read_text(encoding="utf-8-sig"))

posts, catalog, grid = load("posts.json"), load("catalog.json"), load("grid.json")
assert grid and len(grid["Images"]) == 24 and len(grid["Centroids"]) == 8, "Cached onboarding grid required"
labels = {p["local_path"]: p for p in catalog}
eligible = [p for p in catalog if p.get("eval_eligible")]
match = sum(classify(p)[0] == p["category"] != "other" for p in eligible) / len(eligible)
assert match >= .7, "Keyword consistency below 70%"
vectors = {}
offset = None
while True:
    body = dict(limit=256, with_vector=True, with_payload=True)
    if offset is not None:
        body["offset"] = offset
    response = requests.post("http://qdrant:6333/collections/posts_demo/points/scroll", json=body, timeout=30)
    response.raise_for_status()
    page = response.json()["result"]
    for point in page["points"]:
        key = point["payload"]["post_id"]
        assert key not in vectors, "Duplicate vector post ID"
        vector = point["vector"]
        assert len(vector) == 512 and all(math.isfinite(x) for x in vector) and sum(x*x for x in vector) > 0
        vectors[key] = vector
    offset = page.get("next_page_offset")
    if offset is None:
        break
def date(value):
    return datetime.fromisoformat(value.replace("Z", "+00:00"))
now = max(date(p["createdAt"]) for p in posts)
rows = []
excluded = dict(unlabelled=0, missing_vector=0, invisible=0)
assert len({p["id"] for p in posts}) == len(posts)
for p in posts:
    matches = [labels[url] for url in p["images"] if url in labels and labels[url].get("eval_eligible")]
    if not matches:
        excluded["unlabelled"] += 1
        continue
    assert len({m["category"] for m in matches}) == 1, "Ambiguous multi-image category"
    if p["id"] not in vectors:
        excluded["missing_vector"] += 1
        continue
    if p["privacy"] != 0 or p["archived"] or p["nsfw"] or p["deletedAt"]:
        excluded["invisible"] += 1
        continue
    rows.append(dict(**p, category=matches[0]["category"], vector=vectors[p["id"]]))
while True:
    now = max(date(p["createdAt"]) for p in rows)
    visible = [p for p in rows if not p["banned"] or (p["bannedUntil"] and date(p["bannedUntil"]) <= now)]
    if len(visible) == len(rows):
        break
    excluded["invisible"] += len(rows) - len(visible)
    rows = visible
ids = {p["id"]: p for p in rows}
for image in grid["Images"]:
    assert image["PostId"] in ids, "Grid post missing from validated catalog"
    assert image["MediaUrl"] in ids[image["PostId"]]["images"], "Grid image mapping mismatch"
    assert len(image["Vector"]) == 512 and all(math.isfinite(x) for x in image["Vector"])
snapshot = dict(now=now.isoformat(), posts=rows, grid=grid)
raw = json.dumps(snapshot, ensure_ascii=False, separators=(",", ":")).encode()
(root / "snapshot.json").write_bytes(raw)
manifest = dict(exported_at=datetime.now(timezone.utc).isoformat(), clock=now.isoformat(), sha256=hashlib.sha256(raw).hexdigest(),
    catalog_sha256=hashlib.sha256((root / "catalog.json").read_bytes()).hexdigest(), keyword_match_rate=match,
    total_posts=len(posts), snapshot_posts=len(rows), excluded=excluded, grid_images=24,
    snapshot_atomic=False, social_candidates=0, initial_impressions=0)
grid_urls = {url for image in grid["Images"] for url in ids[image["PostId"]]["images"]}
manifest["evaluation_posts"] = sum(not any(url in grid_urls for url in p["images"]) for p in rows)
manifest["protocol"] = dict(seeds=[30, 31, 32], users=200, sessions=5, page_size=20,
    taste_candidates=200, social_candidates=100, exploration_candidates=50,
    alpha=.2, tau=.55, mmr_lambda=.7, exploration_slots=2, min_slots_per_cluster=1,
    like_relevant=.6, like_other=.05, onboarding_epsilon=.02)
(root / "manifest.json").write_text(json.dumps(manifest, indent=2)+"\n", encoding="utf-8")
print(f"Validated {len(rows)} posts; keyword consistency {match:.2%}")
