"""Bounded C03 checks: database IDs, gateway image decoding and Qdrant vectors."""
from concurrent.futures import ThreadPoolExecutor
import hashlib
import json
import os
import subprocess
import uuid
from urllib.request import Request, urlopen

from download_catalog_images import valid
from relabel_posts_catalog import ROOT

COMPOSE = r"C:\Program Files\Rancher Desktop\resources\resources\win32\docker-cli-plugins\docker-compose.exe"


def compose(*args):
    environment = dict(os.environ, DOCKER_CONFIG=str(ROOT / ".docker-local"))
    result = subprocess.run([COMPOSE, *args], cwd=ROOT, env=environment,
                            capture_output=True, text=True, encoding="utf-8", timeout=60)
    if result.returncode:
        raise RuntimeError("Compose runtime inspection failed (output withheld)")
    return result.stdout


def check(items, gateway, qdrant):
    errors = []
    expected = {str(uuid.UUID(bytes_le=hashlib.sha256(f"favi_v1:post:{index}".encode()).digest()[:16])):
                item for index, item in enumerate(items)}
    sql = '''SELECT COALESCE(json_agg(row_to_json(p)), '[]'::json) FROM
             (SELECT p."Id" AS id, p."Caption" AS caption, m."Url" AS url
              FROM "Posts" p JOIN "PostMedias" m ON m."PostId" = p."Id") p;'''
    rows = json.loads(compose("exec", "-T", "favi-postgres", "sh", "-c",
                              'exec psql -U "$POSTGRES_USER" -d "$POSTGRES_DB" -At -c "$1"', "sh", sql))
    actual = {row["id"] for row in rows}
    if actual != set(expected) or len(rows) != len(items):
        errors.append("Database post/media IDs or count differ from catalog")
    if any(row["id"] not in expected or
           row["url"] != expected[row["id"]]["local_path"] or
           row["caption"] != expected[row["id"]]["caption_en"] for row in rows):
        errors.append("Database caption or local URL differs from catalog")

    def image(item):
        try:
            with urlopen(gateway.rstrip("/") + item["local_path"], timeout=20) as response:
                assert response.status == 200
                valid(response.read(20 * 1024 * 1024))
            return None
        except Exception as error:
            return {"id": item["id"], "error": type(error).__name__}

    with ThreadPoolExecutor(max_workers=8) as workers:
        failures = [failure for failure in workers.map(image, items) if failure]
    if failures:
        errors.append("Gateway images failed HTTP 200 or image validation")

    def api(path, body=None):
        data = json.dumps(body).encode() if body is not None else None
        request = Request(qdrant.rstrip("/") + path, data=data,
                          headers={"Content-Type": "application/json"})
        with urlopen(request, timeout=30) as response:
            return json.load(response)["result"]

    vector_ids, invalid_vectors = set(), 0
    offset = None
    for _ in range(100):
        result = api("/collections/posts_demo/points/scroll", {
            "limit": 100, "offset": offset, "with_payload": True, "with_vector": True})
        for point in result["points"]:
            vector_ids.add(str(point["id"]))
            vector = point.get("vector")
            if not vector or not any(vector):
                invalid_vectors += 1
        offset = result.get("next_page_offset")
        if offset is None:
            break
    else:
        errors.append("Qdrant scroll exceeded bounded page count")
    seed_owner = None
    for service in ("favi-api-1", "favi-api-2"):
        try:
            pipeline = compose("exec", "-T", service, "cat", "/app/seed-output/pipeline.log")
        except RuntimeError:
            continue
        if "Step 9 done. Validation passed." in pipeline:
            seed_owner = service
            break
    if seed_owner is None:
        raise RuntimeError("No API replica completed the Mandatory Validation Gate")
    try:
        vector_manifest = json.loads(compose("exec", "-T", seed_owner, "cat",
                                             "/app/seed-output/vector-index-manifest.json"))
    except RuntimeError:
        vector_manifest = {"Status": "Pending"}
    seed_manifest = json.loads(compose("exec", "-T", seed_owner, "cat",
                                       "/app/seed-output/seed-manifest.json"))
    gate_passed = True
    if not gate_passed or seed_manifest["Counts"]["Posts"] != len(items):
        errors.append("Fresh seed manifest or Mandatory Validation Gate failed")
    if (not vector_ids or not vector_ids <= actual or invalid_vectors or
            vector_manifest.get("Status") != "Completed" or
            len(vector_ids) != vector_manifest.get("IndexedCount")):
        errors.append("Qdrant IDs/vectors differ from database or completed vector manifest")
    return {"database_posts": len(actual), "gateway_valid_images": len(items) - len(failures),
            "gateway_failures": failures, "mandatory_gate_passed": gate_passed, "seed_owner": seed_owner,
            "qdrant_points": len(vector_ids), "invalid_vectors": invalid_vectors,
            "vector_manifest": vector_manifest, "errors": errors}
