"""Prepare five fixed catalog-order samples per category for independent visual review."""
from collections import defaultdict
import json
from PIL import Image, ImageDraw, ImageOps
from download_catalog_images import ASSETS
from relabel_posts_catalog import CATALOG, write_json


if __name__ == "__main__":
    groups = defaultdict(list)
    for item in json.loads(CATALOG.read_text(encoding="utf-8")):
        if item["category"] != "other" and len(groups[item["category"]]) < 5:
            groups[item["category"]].append(item)
    output = ASSETS / "review"
    output.mkdir(exist_ok=True)
    samples = []
    for category, items in sorted(groups.items()):
        sheet = Image.new("RGB", (1250, 280), "white")
        draw = ImageDraw.Draw(sheet)
        for column, item in enumerate(items):
            path = ASSETS / item["filename"]
            if not path.exists():
                raise SystemExit(f"Sample not downloaded yet: {item['id']}")
            with Image.open(path) as picture:
                picture = ImageOps.contain(picture.convert("RGB"), (245, 230))
                sheet.paste(picture, (column * 250, 25))
            draw.text((column * 250, 3), item["id"], fill="black")
            samples.append({"id": item["id"], "category": category,
                            "caption_en": item["caption_en"], "correct": None})
        path = output / f"{category}.jpg"
        sheet.save(path)
        print(path)
    write_json(output / "samples.json", {"selection": "first five records per category; other excluded",
                                        "samples": samples})
