"""Deterministic content labels; no generated captions or labels as evidence."""
import argparse
from collections import Counter
import json
import re
from pathlib import Path

ROOT = Path(__file__).resolve().parents[2]
CATALOG = ROOT / "Favi-BE/Favi-BE.API/seed/catalogs/real-posts-catalog.json"
RULES = json.loads(Path(__file__).with_name("category_keywords.json").read_text(encoding="utf-8"))
TOPICS = {
    "water_sea": ["nature", "travel"], "sky_night": ["nature"],
    "plants_flowers": ["nature"], "landscape": ["nature", "travel"],
    "people_portrait": ["lifestyle"],
    "travel_nature": ["travel", "nature"], "food_cafe": ["food", "coffee"],
    "city_urban": ["city"], "tech_workspace": ["technology"],
    "technology": ["technology"], "pets_animals": ["animals"],
    "sports_fitness": ["sports", "fitness"], "art_lifestyle": ["art", "lifestyle"],
    "other": []}


def normalize(value):
    return " ".join(word for word in re.findall(r"\w+", value.lower(), flags=re.UNICODE)
                    if word not in {"instagram", "www", "https", "com", "i", "my", "you"})


def evidence(item):
    caption = item.get("caption_en") or ""
    if caption.startswith("A stunning ") and caption.endswith(" photograph"):
        caption = ""
    # Preserve original source tags on repeated runs. Never inspect derived tags.
    tags = item.get("source_tags", item.get("tags", []))
    tags = [tag for tag in tags if tag.lower() not in {"favi", "lifestyle"}]
    return normalize(" ".join([caption, *tags]))


def classify(item):
    text = " " + evidence(item) + " "
    matches = {category: [word for word in words if " " + normalize(word) + " " in text]
               for category, words in RULES.items()}
    # Nature ties follow the approved table order; higher tiers take priority.
    tiers = [["people_portrait", "pets_animals"],
             ["food_cafe", "technology", "sports_fitness"], ["city_urban"],
             ["water_sea", "sky_night", "plants_flowers", "landscape"],
             ["art_lifestyle"]]
    category = "other"
    for tier in tiers:
        best = max(tier, key=lambda name: len(matches[name]))
        if matches[best]:
            category = best
            break
    return category, matches


def relabel(items):
    normal, moderation = [], []
    for original in items:
        item = dict(original)
        if item.get("is_nsfw") or item["category"] in {"nsfw_trigger", "violent_trigger"}:
            item["eval_eligible"] = False
            moderation.append(item)
            continue
        item.setdefault("source_tags", item.get("tags", []))
        category, matches = classify(item)
        item.update(category=category, caption=item.get("caption_en") or "",
                    eval_eligible=category != "other", label_evidence=matches,
                    tags=TOPICS[category], filename=f"posts/{item['id']}.jpg",
                    local_path=f"/seed-assets/posts/{item['id']}.jpg")
        normal.append(item)
    counts = Counter(item["category"] for item in normal)
    for item in normal:
        item["eval_eligible"] = item["category"] != "other" and counts[item["category"]] >= 100
    return normal, moderation


def write_json(path, value):
    path.parent.mkdir(parents=True, exist_ok=True)
    path.write_text(json.dumps(value, ensure_ascii=False, indent=2) + "\n", encoding="utf-8")


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--catalog", type=Path, default=CATALOG)
    args = parser.parse_args()
    normal, moderation = relabel(json.loads(args.catalog.read_text(encoding="utf-8")))
    write_json(args.catalog, normal)
    if moderation:
        write_json(args.catalog.with_name("moderation-posts-catalog.json"), moderation)
    print(f"Normal: {len(normal)}; separated moderation fixtures: {len(moderation)}")
