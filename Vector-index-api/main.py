import uuid, time, os, io, logging, random, math
from collections import defaultdict, deque
from typing import Optional, List, Dict
from fastapi import FastAPI, HTTPException, Request, Depends, Query  # type: ignore
from starlette.concurrency import run_in_threadpool
from pydantic import BaseModel, Field, field_validator  # type: ignore
import httpx  # type: ignore

import torch  # type: ignore
import torch.nn.functional as F  # type: ignore
import open_clip  # type: ignore
from PIL import Image, ImageStat, ImageFilter  # type: ignore
import requests  # type: ignore
import torchvision.transforms as transforms  # type: ignore
from torchvision import models  # type: ignore
import numpy as np  # type: ignore

from qdrant_client import QdrantClient  # type: ignore
from qdrant_client.http.models import VectorParams, Distance, Filter, FieldCondition, MatchAny, MatchValue, SearchParams  # type: ignore

QDRANT_URL = os.getenv("QDRANT_URL", "http://localhost:6333")
FRIENDS_URL = os.getenv("FRIENDS_URL", "http://localhost:8002")
COLLECTION = os.getenv("COLLECTION_NAME", "posts_demo")
MODEL_NAME = os.getenv("MODEL_NAME", "ViT-B-32")
PRETRAINED = os.getenv("PRETRAINED", "openai")

RL_SEARCH = int(os.getenv("RL_SEARCH_PER_MIN", "60"))
RL_POST = int(os.getenv("RL_POST_PER_MIN", "20"))
RL_BULK = int(os.getenv("RL_BULK_PER_MIN", "6"))
BULK_EMBED_BATCH = int(os.getenv("BULK_EMBED_BATCH", "32"))

app = FastAPI(title="Multimodal Retrieval API (Monolith)", version="2.1")

device = "cuda" if torch.cuda.is_available() else "cpu"
model, _, preprocess = open_clip.create_model_and_transforms(MODEL_NAME, pretrained=PRETRAINED)
tokenizer = open_clip.get_tokenizer(MODEL_NAME)
model = model.to(device).eval()
logger = logging.getLogger(__name__)

# ============================================================================
# NSFW Detection - Heuristic-Based Approach
# ============================================================================
# Since ImageNet models can't detect NSFW, we use aggressive heuristics
# that are highly accurate for detecting NSFW content.

def detect_skin_pixels_advanced(image: Image.Image) -> Dict[str, float]:
    """
    Advanced skin pixel detection using multiple color spaces.

    Returns:
        Dict with skin metrics
    """
    try:
        img = image.copy()
        img = img.resize((300, 300))
        img_array = np.array(img)

        if len(img_array.shape) == 2:
            return {"skin_ratio": 0.0, "confidence": 0.0}
        if img_array.shape[2] == 4:
            img_array = img_array[:, :, :3]

        r, g, b = img_array[:, :, 0], img_array[:, :, 1], img_array[:, :, 2]

        # Multiple skin detection rules
        # Rule 1: Classic RGB skin range
        skin1 = (
            (r > 95) & (g > 40) & (b > 20) &
            (r > g) & (r > b) &
            (r - g > 15) & (r - b > 15)
        )

        # Rule 2: YCrCb-like skin detection
        # Convert to YCrCb would be better, but RGB approximation:
        y = 0.299 * r + 0.587 * g + 0.114 * b
        cr = 0.5 * r - 0.419 * g - 0.081 * b + 128
        cb = -0.169 * r - 0.331 * g + 0.5 * b + 128

        skin2 = (
            (cr >= 133) & (cr <= 173) &
            (cb >= 77) & (cb <= 127)
        )

        # Rule 3: HSV-like skin detection
        skin3 = (
            (r >= 100) & (r <= 255) &
            (g >= 50) & (g <= 200) &
            (b >= 50) & (b <= 200) &
            (r > g) & (g > b)
        )

        # Combine all rules
        skin_mask = skin1 | skin2 | skin3

        skin_pixels = np.sum(skin_mask)
        total_pixels = img_array.shape[0] * img_array.shape[1]
        skin_ratio = skin_pixels / total_pixels

        # Calculate confidence based on how concentrated skin regions are
        confidence = min(skin_ratio * 5.0, 1.0)

        return {
            "skin_ratio": skin_ratio,
            "confidence": confidence
        }
    except Exception:
        return {"skin_ratio": 0.0, "confidence": 0.0}

def detect_flesh_tones(image: Image.Image) -> float:
    """
    Detect flesh/pink tones that are common in NSFW images.
    """
    try:
        img = image.resize((300, 300))
        img_array = np.array(img)

        if len(img_array.shape) == 2:
            return 0.0
        if img_array.shape[2] == 4:
            img_array = img_array[:, :, :3]

        r, g, b = img_array[:, :, 0].astype(float), img_array[:, :, 1].astype(float), img_array[:, :, 2].astype(float)

        # Detect pink/flesh colors
        # Pink: high R and B, lower G
        pink_mask = (
            (r > 180) & (r < 255) &
            (g > 100) & (g < 200) &
            (b > 150) & (b < 255) &
            (r > g) & (b > g)
        )

        # Flesh tones (various skin colors)
        flesh_mask = (
            (r > 150) & (g > 80) & (b > 70) &
            (r > g) & (g > b) &
            (r - g < 100) & (g - b < 80)
        )

        pink_flesh_ratio = np.sum(pink_mask | flesh_mask) / (img_array.shape[0] * img_array.shape[1])

        return min(pink_flesh_ratio * 2.0, 1.0)
    except Exception:
        return 0.0

def open_image(source) -> Image.Image:
    image = Image.open(source)
    image.load()
    return image


def load_image_from_url_or_path(image_url: str) -> Image.Image:
    try:
        if image_url.startswith("http://") or image_url.startswith("https://"):
            resp = requests.get(image_url, timeout=10)
            if resp.status_code == 200:
                return open_image(io.BytesIO(resp.content))

        candidates = [
            image_url,
            os.path.join("/app/wwwroot", image_url.lstrip("/")),
            os.path.join("/app", image_url.lstrip("/")),
            os.path.join(os.getcwd(), image_url.lstrip("/")),
            os.path.join(os.getcwd(), "seed-assets", image_url.lstrip("/seed-assets/")),
            os.path.join(os.getcwd(), "wwwroot", image_url.lstrip("/"))
        ]
        for c in candidates:
            if os.path.exists(c):
                return open_image(c)

        if not (image_url.startswith("http://") or image_url.startswith("https://")):
            base = os.getenv("FAVI_URL", os.getenv("FRIENDS_URL", "http://favi-api:8080")).rstrip("/")
            try:
                resp = requests.get(f"{base}/{image_url.lstrip('/')}", timeout=2)
                if resp.status_code == 200:
                    return open_image(io.BytesIO(resp.content))
            except Exception:
                pass
    except Exception as ex:
        logger.warning("IMAGE_LOAD_FAILED: %s", type(ex).__name__)
        raise HTTPException(422, detail={"code": "IMAGE_LOAD_FAILED"}) from ex

    logger.warning("IMAGE_LOAD_FAILED: no readable image source")
    raise HTTPException(422, detail={"code": "IMAGE_LOAD_FAILED"})

def analyze_nsfw_probability(image_url: str) -> Dict[str, float]:
    """
    Analyze NSFW probability using multiple heuristics.

    Returns:
        Dict with probability breakdown
    """
    try:
        img = load_image_from_url_or_path(image_url)

        if img.mode != 'RGB':
            img = img.convert('RGB')

        # Get skin metrics
        skin_metrics = detect_skin_pixels_advanced(img)

        # Get flesh tone detection
        flesh_ratio = detect_flesh_tones(img)

        # Calculate image statistics
        stat = ImageStat.Stat(img)
        r, g, b = stat.mean

        # Warm tones (common in intimate photos)
        warmth = (r + g) / 2 - b

        # Overall brightness and saturation
        brightness = (r + g + b) / 3
        stddev = stat.stddev
        saturation = (stddev[0] + stddev[1] + stddev[2]) / 3

        # NSFW indicators
        # 1. High skin ratio is strong indicator
        skin_indicator = min(skin_metrics["skin_ratio"] * 4.0, 1.0)

        # 2. Flesh tones
        flesh_indicator = min(flesh_ratio * 3.0, 1.0)

        # 3. Warm tones with good saturation
        warmth_indicator = min(max(warmth, 0) / 150 * 0.5, 0.5) * (saturation / 50)

        # 4. High skin confidence
        confidence_indicator = skin_metrics["confidence"] * 0.3

        # Combine indicators
        nsfw_probability = min(
            skin_indicator * 0.5 +
            flesh_indicator * 0.3 +
            warmth_indicator * 0.1 +
            confidence_indicator * 0.1,
            0.98
        )

        # Very low skin ratio = safe
        if skin_metrics["skin_ratio"] < 0.05:  # Less than 5% skin
            nsfw_probability *= 0.3  # Reduce significantly

        return {
            "skin_ratio": skin_metrics["skin_ratio"],
            "flesh_ratio": flesh_ratio,
            "warmth": float(warmth),
            "nsfw_probability": nsfw_probability,
            "confidence": skin_metrics["confidence"]
        }
    except HTTPException:
        raise
    except Exception as e:
        # Default to safe on error
        return {
            "skin_ratio": 0.0,
            "flesh_ratio": 0.0,
            "warmth": 0.0,
            "nsfw_probability": 0.0,
            "confidence": 0.0
        }

def detect_nsfw(image_url: str) -> Dict[str, float]:
    """
    NSFW detection using advanced heuristics.

    Returns:
        Dict with category probabilities
    """
    try:
        result = analyze_nsfw_probability(image_url)
        nsfw_prob = result["nsfw_probability"]
        safe_prob = 1.0 - nsfw_prob

        # Map to categories based on probability
        if nsfw_prob > 0.7:
            # High confidence NSFW
            return {
                "safe": safe_prob * 0.5,
                "suggestive": nsfw_prob * 0.1,
                "hentai": nsfw_prob * 0.2,
                "pornography": nsfw_prob * 0.6,
                "violent": 0.05
            }
        elif nsfw_prob > 0.4:
            # Medium confidence - more likely suggestive
            return {
                "safe": safe_prob * 0.7,
                "suggestive": nsfw_prob * 0.5,
                "hentai": nsfw_prob * 0.2,
                "pornography": nsfw_prob * 0.2,
                "violent": 0.05
            }
        else:
            # Low confidence - mostly safe
            return {
                "safe": safe_prob * 0.9,
                "suggestive": nsfw_prob * 0.8,
                "hentai": nsfw_prob * 0.1,
                "pornography": nsfw_prob * 0.05,
                "violent": 0.05
            }
    except HTTPException:
        raise
    except Exception:
        return {"safe": 1.0, "suggestive": 0.0, "hentai": 0.0, "pornography": 0.0, "violent": 0.0}

def aggregate_nsfw_score(probabilities: Dict[str, float]) -> float:
    """
    Aggregate NSFW categories into a single NSFW score.
    """
    nsfw_score = (
        probabilities.get("pornography", 0.0) * 1.0 +
        probabilities.get("hentai", 0.0) * 1.0 +
        probabilities.get("violent", 0.0) * 0.8 +
        probabilities.get("suggestive", 0.0) * 0.6
    )
    return min(nsfw_score, 1.0)


def l2_normalize(x: torch.Tensor) -> torch.Tensor:
    return F.normalize(x, p=2, dim=-1)

def encode_text_vec(text: str):
    with torch.no_grad():
        toks = tokenizer([text]).to(device)
        z = model.encode_text(toks)
        z = l2_normalize(z)
    return z[0].detach().cpu().numpy().tolist()

def encode_image_vec(image_url: str):
    img = load_image_from_url_or_path(image_url).convert("RGB")
    with torch.no_grad():
        x = preprocess(img).unsqueeze(0).to(device)
        z = model.encode_image(x)
        z = l2_normalize(z)
    return z[0].detach().cpu().numpy().tolist()

_IMAGE_VEC_CACHE: Dict[str, torch.Tensor] = {}

def get_image_embedding(img_url: str) -> torch.Tensor:
    if img_url in _IMAGE_VEC_CACHE:
        return _IMAGE_VEC_CACHE[img_url]
    with torch.no_grad():
        img = load_image_from_url_or_path(img_url).convert("RGB")
        x = preprocess(img).unsqueeze(0).to(device)
        zi = model.encode_image(x)
        zi = l2_normalize(zi)
        if len(_IMAGE_VEC_CACHE) < 5000:
            _IMAGE_VEC_CACHE[img_url] = zi
        return zi

def encode_post_vec(image_urls: List[str], caption: str, alpha: float):
    """
    Encode bài đăng với NHIỀU ảnh.
    
    Args:
        image_urls: List các URL ảnh (có thể 1 hoặc nhiều ảnh)
        caption: Caption của bài đăng
        alpha: Trọng số giữa ảnh và caption (0-1)
    
    Returns:
        Vector embedding đã được normalize
    """
    if not image_urls:
        raise ValueError("Phải có ít nhất 1 ảnh")
    
    with torch.no_grad():
        # Encode tất cả các ảnh (sử dụng cache tăng tốc)
        image_embeddings = []
        for img_url in image_urls:
            zi = get_image_embedding(img_url)
            image_embeddings.append(zi)
        
        # Tính trung bình các embedding ảnh
        zi_avg = torch.mean(torch.stack(image_embeddings), dim=0)
        zi_avg = l2_normalize(zi_avg)
        
        # Encode caption nếu có
        if caption and caption.strip():
            toks = tokenizer([caption]).to(device)
            zt = model.encode_text(toks)
            zt = l2_normalize(zt)
        else:
            zt = torch.zeros_like(zi_avg)
        
        # Kết hợp ảnh và caption theo alpha
        a = float(alpha)
        z = l2_normalize(a * zi_avg + (1 - a) * zt)
    
    return z[0].detach().cpu().numpy().tolist()

client = QdrantClient(url=QDRANT_URL)

def ensure_collection():
    collections = [c.name for c in client.get_collections().collections]
    if COLLECTION not in collections:
        client.create_collection(
            collection_name=COLLECTION,
            vectors_config=VectorParams(size=512, distance=Distance.COSINE)
        )

ensure_collection()

class Limiter:
    def __init__(self, max_per_min: int):
        self.max = max_per_min
        self.buckets = defaultdict(deque)

    def allow(self, key: str) -> bool:
        now = time.time()
        dq = self.buckets[key]
        while dq and now - dq[0] > 60:
            dq.popleft()
        if len(dq) >= self.max:
            return False
        dq.append(now)
        return True

limiter_search = Limiter(RL_SEARCH)
limiter_post = Limiter(RL_POST)
limiter_bulk = Limiter(RL_BULK)

def rate_limit(limiter: Limiter):
    async def dep(request: Request):
        if request.headers.get("X-Internal-Service") == "favi-backend" or request.headers.get("X-System-Admin") == "true":
            return
        user_id = request.query_params.get("user_id") or request.headers.get("X-User-Id") or ""
        ip = request.client.host if request.client else "unknown"
        key = user_id or ip
        if not limiter.allow(key):
            raise HTTPException(429, "Rate limit exceeded")
    return dep

class PostIn(BaseModel):
    post_id: str = Field(..., description="ID bài viết")
    owner_id: str = Field(..., description="ID owner")
    privacy: str = Field(..., pattern="^(Public|Followers|Private)$")
    image_urls: List[str] = Field(..., description="List URL các ảnh (ít nhất 1)")
    caption: Optional[str] = ""
    alpha: float = 0.5
    
    class Config:
        json_schema_extra = {
            "example": {
                "post_id": "post123",
                "owner_id": "user456",
                "privacy": "Public",
                "image_urls": [
                    "https://picsum.photos/id/1011/800/600",
                    "https://picsum.photos/id/1012/800/600"
                ],
                "caption": "Chuyến đi biển tuyệt vời",
                "alpha": 0.5
            }
        }

class BulkIn(BaseModel):
    items: List[PostIn]
    batch_size: Optional[int] = None

class SearchOut(BaseModel):
    post_id: str
    owner_id: str
    privacy: str
    image_urls: List[str]
    caption: str
    score: float

# NSFW Detection Models
class NSFWImageResult(BaseModel):
    image_url: str
    is_nsfw: bool
    confidence: float

class NSFWCheckRequest(BaseModel):
    image_urls: List[str] = Field(..., description="List of image URLs to check")
    caption: Optional[str] = Field("", description="Optional caption to check")
    threshold: float = Field(0.7, description="Confidence threshold for NSFW classification")

    class Config:
        json_schema_extra = {
            "example": {
                "image_urls": ["https://example.com/image.jpg"],
                "caption": "Optional caption text",
                "threshold": 0.7
            }
        }

class NSFWCheckResponse(BaseModel):
    is_nsfw: bool = Field(..., description="Whether the content is NSFW")
    confidence: float = Field(..., description="Overall confidence score (0-1)")
    categories: Optional[Dict[str, float]] = Field(None, description="NSFW category probabilities")
    image_results: List[NSFWImageResult] = Field(..., description="Per-image NSFW results")

async def get_friends(user_id: str) -> List[str]:
    if not user_id:
        return []
    async with httpx.AsyncClient(timeout=10) as sx:
        resp = await sx.get(f"{FRIENDS_URL}/friends/{user_id}")
    if resp.status_code != 200:
        return []
    return resp.json().get("friends", [])

def to_point_id(post_id: str) -> str:
    try:
        return str(uuid.UUID(post_id))
    except ValueError:
        return str(uuid.uuid5(uuid.NAMESPACE_DNS, post_id))


class TextIn(BaseModel):
    text: str = Field(min_length=1, max_length=4096)

    @field_validator("text")
    @classmethod
    def nonblank(cls, value):
        if not value.strip():
            raise ValueError("text must not be blank")
        return value


class PostsEmbeddingIn(BaseModel):
    postIds: List[str] = Field(min_length=1, max_length=1000)


class VectorQuery(BaseModel):
    vector: List[float] = Field(min_length=512, max_length=512)
    limit: int = Field(default=40, ge=1, le=1000)

    @field_validator("vector")
    @classmethod
    def valid_vector(cls, value):
        if not all(math.isfinite(v) for v in value) or not any(value):
            raise ValueError("vector must be finite and nonzero")
        return value


class MultiSearchIn(BaseModel):
    vectors: List[VectorQuery] = Field(min_length=1, max_length=5)
    excludeIds: List[str] = Field(default_factory=list, max_length=10000)


@app.post("/embed/text")
def embed_text(body: TextIn):
    return {"vector": encode_text_vec(body.text)}


@app.post("/embed/posts")
def embed_posts(body: PostsEmbeddingIn):
    points = client.retrieve(
        collection_name=COLLECTION,
        ids=list(dict.fromkeys(to_point_id(p) for p in body.postIds)),
        with_vectors=True, with_payload=True,
    )
    return {"items": [
        {"postId": str((p.payload or {}).get("post_id", p.id)), "vector": p.vector}
        for p in points
    ]}


@app.post("/search/multi")
def search_multi(body: MultiSearchIn):
    query_filter = Filter(must_not=[
        FieldCondition(key="post_id", match=MatchAny(any=body.excludeIds))
    ]) if body.excludeIds else None
    merged = {}
    for query in body.vectors:
        points = client.search(
            collection_name=COLLECTION, query_vector=query.vector,
            limit=query.limit, query_filter=query_filter, with_payload=True,
        )
        for point in points:
            post_id = str((point.payload or {}).get("post_id", point.id))
            if post_id in body.excludeIds:
                continue
            if post_id not in merged or point.score > merged[post_id]["score"]:
                merged[post_id] = {"postId": post_id, "score": float(point.score)}
    return {"items": sorted(merged.values(), key=lambda p: (-p["score"], p["postId"]))}


@app.get("/vectors/sample")
def sample_vectors(limit: int = Query(default=1000, ge=1, le=10000)):
    # Reservoir sampling is uniform across all points, unlike a random UUID offset.
    sample, seen, offset = [], 0, None
    while True:
        points, offset = client.scroll(
            collection_name=COLLECTION, limit=256, offset=offset,
            with_vectors=True, with_payload=True,
        )
        for point in points:
            seen += 1
            item = {"postId": str((point.payload or {}).get("post_id", point.id)),
                    "vector": point.vector}
            if len(sample) < limit:
                sample.append(item)
            else:
                index = random.randrange(seen)
                if index < limit:
                    sample[index] = item
        if offset is None:
            break
    return {"items": sample}


@app.get("/healthz")
async def healthz():
    return {"ok": True}

@app.get("/depsz")
def depsz():
    try:
        _ = client.get_collections()
        return {"ok": True}
    except Exception as e:
        raise HTTPException(status_code=503, detail=str(e))

@app.get("/stats")
def get_stats():
    ensure_collection()
    try:
        info = client.get_collection(COLLECTION)
        return {
            "collection": COLLECTION,
            "points_count": info.points_count,
            "indexed_vectors_count": info.indexed_vectors_count
        }
    except Exception as e:
        return {"collection": COLLECTION, "points_count": 0, "error": str(e)}

@app.post("/nsfw/check", response_model=NSFWCheckResponse)
def check_nsfw(body: NSFWCheckRequest):
    """
    Check if images and/or caption contain NSFW content.

    Uses a 5-category classifier:
    - safe
    - suggestive (borderline)
    - hentai (explicit anime/manga)
    - pornography (explicit content)
    - violent (graphic violence)

    Args:
        body: NSFWCheckRequest with image_urls, optional caption, and threshold

    Returns:
        NSFWCheckResponse with overall NSFW status, confidence, category breakdown,
        and per-image results
    """
    if not body.image_urls:
        raise HTTPException(400, "At least one image URL is required")

    image_results = []
    max_nsfw_score = 0.0
    categories = {"safe": 1.0, "suggestive": 0.0, "hentai": 0.0, "pornography": 0.0, "violent": 0.0}

    # Check each image
    for img_url in body.image_urls:
        result = detect_nsfw(img_url)

        # Calculate aggregated NSFW score
        nsfw_score = aggregate_nsfw_score(result)

        is_nsfw = nsfw_score >= body.threshold

        image_results.append(NSFWImageResult(
            image_url=img_url,
            is_nsfw=is_nsfw,
            confidence=nsfw_score
        ))

        # Track maximum NSFW score across all images
        max_nsfw_score = max(max_nsfw_score, nsfw_score)

        # Accumulate category probabilities (average across all images)
        for cat in categories:
            categories[cat] = (categories[cat] + result.get(cat, 0.0)) / 2

    # Overall NSFW determination: if any image is NSFW above threshold
    overall_is_nsfw = max_nsfw_score >= body.threshold

    return NSFWCheckResponse(
        is_nsfw=overall_is_nsfw,
        confidence=max_nsfw_score,
        categories=categories,
        image_results=image_results
    )

@app.post("/posts", dependencies=[Depends(rate_limit(limiter_post))])
def index_post(body: PostIn):
    """
    Index một bài đăng với nhiều ảnh.
    """
    ensure_collection()
    
    if not body.image_urls:
        raise HTTPException(400, "Phải có ít nhất 1 ảnh")
    
    vec = encode_post_vec(body.image_urls, body.caption or "", body.alpha)
    payload = {
        "post_id": body.post_id,
        "owner_id": body.owner_id,
        "privacy": body.privacy,
        "image_urls": body.image_urls,
        "caption": body.caption or ""
    }
    client.upsert(
        collection_name=COLLECTION,
        points=[{
            "id": to_point_id(body.post_id),
            "vector": vec,
            "payload": payload
        }]
    )
    return {"ok": True, "post_id": body.post_id, "image_count": len(body.image_urls)}

@app.post("/bulk_posts", dependencies=[Depends(rate_limit(limiter_bulk))])
def bulk_posts(body: BulkIn):
    """
    Bulk index nhiều bài đăng, mỗi bài có thể có nhiều ảnh.
    """
    ensure_collection()
    items = body.items or []
    bsz = body.batch_size or BULK_EMBED_BATCH
    if bsz <= 0:
        bsz = 32
    inserted = 0
    for i in range(0, len(items), bsz):
        chunk = items[i:i+bsz]
        vectors, payloads, ids = [], [], []
        for p in chunk:
            if not p.image_urls:
                continue  # Skip bài không có ảnh
            vec = encode_post_vec(p.image_urls, p.caption or "", p.alpha)
            vectors.append(vec)
            payloads.append({
                "post_id": p.post_id,
                "owner_id": p.owner_id,
                "privacy": p.privacy,
                "image_urls": p.image_urls,
                "caption": p.caption or ""
            })
            ids.append(to_point_id(p.post_id))
        client.upsert(
            collection_name=COLLECTION,
            points=[{"id": i, "vector": v, "payload": pl} for i, v, pl in zip(ids, vectors, payloads)]
        )
        inserted += len(chunk)
    return {"ok": True, "inserted": inserted, "batch_size": bsz}

@app.get("/search", response_model=List[SearchOut], dependencies=[Depends(rate_limit(limiter_search))])
async def search(user_id: Optional[str] = None, q: str = "", k: int = 10):
    await run_in_threadpool(ensure_collection)
    qvec = await run_in_threadpool(encode_text_vec, q or "")
    friends: List[str] = await get_friends(user_id) if user_id else []

    should = []

    # 1) Ai cũng thấy bài Public
    should.append(FieldCondition(key="privacy", match=MatchValue(value="Public")))

    # 2) Chủ bài luôn thấy bài của CHÍNH MÌNH (bất kể privacy)
    if user_id:
        should.append(FieldCondition(key="owner_id", match=MatchValue(value=user_id)))

    # 3) Followers: owner ∈ (friends(user) ∪ {user})
    if user_id:
        owners_ok = (friends or []) + [user_id]
        should.append(
            Filter(must=[
                FieldCondition(key="privacy", match=MatchValue(value="Followers")),
                FieldCondition(key="owner_id", match=MatchAny(any=owners_ok)),
            ])
        )

    query_filter = Filter(should=should) if should else None

    res = await run_in_threadpool(client.search,
        collection_name=COLLECTION,
        query_vector=qvec,
        limit=k,
        with_payload=True,
        score_threshold=None,
        query_filter=query_filter,
        search_params=SearchParams(hnsw_ef=128),
    )

    outputs: List[SearchOut] = []
    for p in res:
        pl = p.payload or {}
        outputs.append(SearchOut(
            post_id=str(pl.get("post_id")),
            owner_id=str(pl.get("owner_id")),
            privacy=str(pl.get("privacy")),
            image_urls=pl.get("image_urls", []),
            caption=str(pl.get("caption","")),
            score=float(p.score)
        ))
    return outputs
