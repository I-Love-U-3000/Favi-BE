import importlib
import sys
import threading
import time
from types import SimpleNamespace
from unittest.mock import MagicMock, patch

import pytest
from fastapi.testclient import TestClient


@pytest.fixture
def api(monkeypatch):
    # Avoid downloading CLIP or connecting Qdrant during unit tests.
    clip = MagicMock()
    clip.create_model_and_transforms.return_value = (MagicMock(), None, MagicMock())
    monkeypatch.setitem(sys.modules, "open_clip", clip)
    with patch("qdrant_client.QdrantClient") as factory:
        sys.modules.pop("main", None)
        module = importlib.import_module("main")
    module.client = factory.return_value
    module.client.reset_mock()
    return module, TestClient(module.app)


def point(id, score=0.5):
    return SimpleNamespace(id=id, payload={"post_id": id}, vector=[1.0] + [0.0]*511, score=score)


def test_text(api, monkeypatch):
    module, client = api
    encoder = MagicMock(return_value=point("p").vector)
    monkeypatch.setattr(module, "encode_text_vec", encoder)
    response = client.post("/embed/text", json={"text": "blue sea"})
    assert response.status_code == 200
    assert len(response.json()["vector"]) == 512
    encoder.assert_called_once_with("blue sea")
    assert client.post("/embed/text", json={"text": "  "}).status_code == 422


def test_posts_batch(api):
    module, client = api
    module.client.retrieve.return_value = [point("p")]
    response = client.post("/embed/posts", json={"postIds": ["p", "missing", "p"]})
    assert response.status_code == 200
    assert response.json()["items"] == [{"postId": "p", "vector": point("p").vector}]
    assert module.client.retrieve.call_count == 1
    assert module.client.retrieve.call_args.kwargs["ids"] == [module.to_point_id("p"), module.to_point_id("missing")]


def test_multi(api):
    module, client = api
    module.client.search.side_effect = [[point("p", .4), point("excluded", .99)], [point("p", .8), point("q", .6)]]
    query = {"vector": point("p").vector, "limit": 2}
    response = client.post("/search/multi", json={"vectors": [query, query], "excludeIds": ["excluded"]})
    assert response.status_code == 200
    assert response.json()["items"] == [{"postId": "p", "score": .8}, {"postId": "q", "score": .6}]
    assert module.client.search.call_args.kwargs["query_filter"].must_not
    assert client.post("/search/multi", json={"vectors": [{"vector": [0]*512}]}).status_code == 422
    assert client.post("/search/multi", json={"vectors": [{"vector": [1]}]}).status_code == 422


def test_sample(api, monkeypatch):
    module, client = api
    module.client.scroll.side_effect = [([point("a"), point("b")], "next"), ([point("c")], None)]
    monkeypatch.setattr(module.random, "randrange", lambda _: 0)
    response = client.get("/vectors/sample?limit=2")
    assert response.status_code == 200
    assert [p["postId"] for p in response.json()["items"]] == ["c", "b"]
    assert module.client.scroll.call_args.kwargs["offset"] == "next"
    assert client.get("/vectors/sample?limit=0").status_code == 422


def test_image_failure_is_422(api, monkeypatch):
    module, client = api
    monkeypatch.setattr(module.requests, "get", MagicMock(side_effect=OSError("unavailable")))
    body = {"post_id": "p", "owner_id": "u", "privacy": "Public", "image_urls": ["https://invalid/image"]}
    response = client.post("/posts", json=body)
    assert response.status_code == 422
    assert response.json()["detail"]["code"] == "IMAGE_LOAD_FAILED"
    module.client.upsert.assert_not_called()
    assert client.post("/nsfw/check", json={"image_urls": body["image_urls"]}).status_code == 422


def test_health_during_indexing(api, monkeypatch):
    module, client = api
    started, release = threading.Event(), threading.Event()
    def encode(*args):
        started.set()
        assert release.wait(5)
        return point("p").vector
    monkeypatch.setattr(module, "encode_post_vec", encode)
    body = {"items": [{"post_id": "p", "owner_id": "u", "privacy": "Public", "image_urls": ["image"]}]}
    with TestClient(module.app) as shared:
        thread = threading.Thread(target=lambda: shared.post("/bulk_posts", json=body))
        thread.start()
        try:
            assert started.wait(3)
            start = time.monotonic()
            assert shared.get("/healthz").status_code == 200
            assert time.monotonic() - start < 1
        finally:
            release.set()
            thread.join(timeout=5)
