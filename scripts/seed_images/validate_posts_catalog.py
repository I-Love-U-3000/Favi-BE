"""Report keyword consistency separately from independent visual correctness."""
import argparse
from collections import Counter
import json
import re
from pathlib import Path
from relabel_posts_catalog import CATALOG, ROOT, RULES, classify, relabel, write_json


def self_test():
    def label(caption):
        return classify({"caption_en": caption, "tags": ["favi", "lifestyle"]})[0]
    assert label("A laptop on an office desk") == "technology"
    assert label("A cat beside a beach") == "pets_animals"
    assert label("water sky") == "water_sea"
    assert label("sky clouds water") == "sky_night"
    assert label("woman beside a laptop") == "people_portrait"
    assert label("educational catalog") == "other"  # no substring cat/dog
    assert label("A stunning food cafe photograph") == "other"
    assert label("A DOG!") == "pets_animals"
    normal, moderation = relabel([
        {"id": "test", "category": "food_cafe", "caption_en": "a dog", "tags": ["favi"]},
        {"id": "fixture", "category": "violent_trigger"}])
    assert len(normal) == len(moderation) == 1
    assert relabel(normal)[0] == normal
    assert normal[0]["caption"] == "a dog"
    assert normal[0]["tags"] == ["animals"]
    assert normal[0]["eval_eligible"] is False
    for category, words in RULES.items():
        assert len(words) == len(set(words)), category
    current = json.loads(CATALOG.read_text(encoding="utf-8"))
    assert not validate(current)["errors"]
    ineligible = [dict(item, eval_eligible=False) for item in current]
    assert "Eligible coverage is below 60%" in validate(ineligible)["errors"]
    assert "Fewer than 4000 regular posts remain" in validate(current[:3999])["errors"]
    print("Self-test passed")


def validate(items):
    eligible = [item for item in items if item.get("eval_eligible") is True]
    distribution = Counter(item["category"] for item in items)
    eligible_distribution = Counter(item["category"] for item in eligible)
    matching = sum(classify(item)[0] == item["category"] != "other" for item in eligible)
    coverage = len(eligible) / len(items) if items else 0
    rate = matching / len(eligible) if eligible else 0
    errors = []
    config = (ROOT / "Favi-BE/Favi-BE.API/seed/config.cs").read_text(encoding="utf-8")
    expected = re.search(r"Posts = new\((\d+), (\d+)\)", config)
    if not expected or int(expected[1]) != len(items) or int(expected[2]) != len(items):
        errors.append("Catalog count differs from SeedConfig.Posts")
    if len(items) < 4000:
        errors.append("Fewer than 4000 regular posts remain")
    if len({item["id"] for item in items}) != len(items):
        errors.append("Duplicate catalog IDs")
    if any(item.get("is_nsfw") or item["category"] not in {*RULES, "other"} for item in items):
        errors.append("Moderation fixture or unknown category in normal catalog")
    if coverage < 0.60:
        errors.append("Eligible coverage is below 60%")
    if sum(count >= 100 for count in eligible_distribution.values()) < 6:
        errors.append("Fewer than 6 categories have at least 100 eligible posts each")
    if rate < 0.70:
        errors.append("Keyword consistency is below 70%")
    if any(item.get("eval_eligible") != (item["category"] != "other" and
           distribution[item["category"]] >= 100) for item in items):
        errors.append("Eligibility does not follow category size")
    if any(item.get("caption") != item.get("caption_en") for item in items):
        errors.append("Display caption differs from source caption")
    if any(item.get("local_path") != f"/seed-assets/posts/{item['id']}.jpg" for item in items):
        errors.append("Unexpected local image path")
    return dict(total=len(items), eligible=len(eligible), coverage=coverage,
                keyword_match_rate=rate, category_distribution=dict(sorted(distribution.items())),
                eligible_distribution=dict(sorted(eligible_distribution.items())),
                other=distribution["other"], errors=errors,
                metric_limit="Rule consistency, not independent semantic or visual accuracy.",
                visual_review={"status": "not performed", "correctness_rate": None},
                runtime={"download": "not run", "reseed": "not run", "gateway": "not checked", "qdrant": "not checked"})


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--self-test", action="store_true")
    parser.add_argument("--require-local-assets", action="store_true")
    parser.add_argument("--runtime", action="store_true")
    parser.add_argument("--gateway", default="http://localhost:5000")
    parser.add_argument("--qdrant", default="http://localhost:6333")
    parser.add_argument("--report", type=Path, default=ROOT / "scripts/seed_images/reports/c03-catalog-quality.json")
    args = parser.parse_args()
    if args.self_test:
        self_test()
    report = validate(json.loads(CATALOG.read_text(encoding="utf-8")))
    visual_report = ROOT / "scripts/seed_images/reports/c03-visual-review.json"
    if visual_report.exists():
        report["visual_review"] = json.loads(visual_report.read_text(encoding="utf-8"))
    if args.require_local_assets:
        from download_catalog_images import ASSETS, valid
        missing = []
        for item in json.loads(CATALOG.read_text(encoding="utf-8")):
            try:
                valid((ASSETS / item["filename"]).read_bytes())
            except Exception:
                missing.append(item["id"])
        report["local_assets"] = {"invalid_or_missing": missing, "valid": report["total"] - len(missing)}
        if missing:
            report["errors"].append("Local images are missing or invalid; reseed is blocked")
    if args.runtime:
        from validate_seed_runtime import check
        try:
            report["runtime"] = check(json.loads(CATALOG.read_text(encoding="utf-8")),
                                      args.gateway, args.qdrant)
            report["errors"].extend(report["runtime"]["errors"])
        except Exception as error:
            report["runtime"] = {"status": "failed", "error_type": type(error).__name__}
            report["errors"].append("Runtime check failed: " + type(error).__name__)
    write_json(args.report, report)
    print(json.dumps(report, indent=2))
    raise SystemExit(bool(report["errors"]))
