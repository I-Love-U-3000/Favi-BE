"""Remove only exhausted HTTP 404/410 records after a completed download run."""
import json
import re

from download_catalog_images import ASSETS, valid
from relabel_posts_catalog import CATALOG, ROOT, relabel, write_json
from validate_posts_catalog import validate


def prune():
    reports = ROOT / "scripts/seed_images/reports"
    download = json.loads((reports / "c03-download.json").read_text(encoding="utf-8"))
    items = json.loads(CATALOG.read_text(encoding="utf-8"))
    assert download["total"] == len(items), "Download report does not match catalog size"
    missing = [failure for failure in download["failures"] if failure.get("http_status") in (404, 410)]
    assert len(missing) == len(download["failures"]), "Other download errors remain; do not reseed"
    excluded = {failure["id"] for failure in missing}
    assert excluded <= {item["id"] for item in items}, "Unknown failed ID"
    retained, _ = relabel([item for item in items if item["id"] not in excluded])
    report = validate(retained)
    errors = [error for error in report["errors"] if error != "Catalog count differs from SeedConfig.Posts"]
    assert not errors, errors
    for item in retained:
        valid((ASSETS / item["filename"]).read_bytes())
    audit_path = reports / "c03-missing-images.json"
    previous = json.loads(audit_path.read_text(encoding="utf-8"))["removed"] if audit_path.exists() else []
    history = {failure["id"]: failure for failure in [*previous, *missing]}
    config = ROOT / "Favi-BE/Favi-BE.API/seed/config.cs"
    text = config.read_text(encoding="utf-8")
    text, replacements = re.subn(r"Posts = new\(\d+, \d+\)",
                                f"Posts = new({len(retained)}, {len(retained)})", text, count=1)
    assert replacements == 1
    write_json(CATALOG, retained)
    config.write_text(text, encoding="utf-8")
    write_json(audit_path, {
        "reason": "Unsplash HTTP 404/410 after initial request and two retries",
        "removed": list(history.values()),
    })
    print(f"Removed {len(missing)}; retained {len(retained)}; coverage {report['coverage']:.4%}")


if __name__ == "__main__":
    prune()
