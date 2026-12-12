"""Download regular post assets with bounded concurrency, retries and image checks."""
from concurrent.futures import ThreadPoolExecutor
from io import BytesIO
import json
from pathlib import Path
from urllib.parse import parse_qsl, urlencode, urlsplit, urlunsplit
from urllib.request import Request, urlopen

from PIL import Image
from relabel_posts_catalog import CATALOG, ROOT, write_json

ASSETS = ROOT / "Favi-BE/Favi-BE.API/wwwroot/seed-assets"


def valid(data):
    with Image.open(BytesIO(data)) as image:
        image.verify()


def download(item):
    destination = ASSETS / item["filename"]
    try:
        if destination.exists():
            valid(destination.read_bytes())
            return None
    except Exception:
        pass
    source = urlsplit(item["url"])
    if source.hostname != "images.unsplash.com" or item.get("is_nsfw"):
        return {"id": item["id"], "error": "Not a regular Unsplash image"}
    query = dict(parse_qsl(source.query))
    query.update(w="1080", q="80", fm="jpg")
    url = urlunsplit(source._replace(query=urlencode(query)))
    destination.parent.mkdir(parents=True, exist_ok=True)
    for attempt in range(3):
        try:
            with urlopen(Request(url, headers={"User-Agent": "FaviSeed/1.0"}), timeout=25) as response:
                data = response.read(20 * 1024 * 1024)
            valid(data)
            temporary = destination.with_suffix(".tmp")
            temporary.write_bytes(data)
            temporary.replace(destination)
            return None
        except Exception as error:
            failure = {"id": item["id"], "error": type(error).__name__,
                       "http_status": getattr(error, "code", None)}
    return failure


if __name__ == "__main__":
    items = json.loads(CATALOG.read_text(encoding="utf-8"))
    failures = []
    with ThreadPoolExecutor(max_workers=8) as workers:
        for count, failure in enumerate(workers.map(download, items), 1):
            if failure:
                failures.append(failure)
            if count % 100 == 0:
                print(f"Checked {count}/{len(items)}; failures {len(failures)}", flush=True)
    write_json(Path(__file__).with_name("reports") / "c03-download.json",
               {"total": len(items), "successful": len(items) - len(failures), "failures": failures})
    raise SystemExit(bool(failures))
