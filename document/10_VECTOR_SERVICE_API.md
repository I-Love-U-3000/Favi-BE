# Vector service API (C10)

## Model and ownership

The internal FastAPI service uses the existing frozen OpenCLIP ViT-B/32 OpenAI
weights, L2-normalized 512-dimensional embeddings and Qdrant `posts_demo`
(cosine). No training, category feature, .NET DI, DbContext or migration changes.
Existing post indexing retains its image/caption blend; text uses the same
model's text encoder. These new POST routes are read/computation operations,
not persistence mutations, and do not require an idempotency key.

## Contracts

- `POST /embed/text {text}` returns `{vector: float[512]}`. Text must be nonblank,
  at most 4096 characters; the existing CLIP tokenizer applies its context limit.
- `POST /embed/posts {postIds: string[]}` returns
  `{items: [{postId, vector}]}`. One Qdrant retrieve, 1–1000 input IDs;
  duplicate IDs collapse, missing IDs are omitted, result order is unspecified.
  Uses the existing UUID/UUIDv5 point ID mapping; vectors are read without re-encoding.
- `POST /search/multi {vectors: [{vector, limit}], excludeIds: string[]}` returns
  `{items: [{postId, score}]}`. Accepts 1–5 finite nonzero 512-d vectors;
  each limit is 1–1000 (default 40), at most 10000 exclusions.
  Runs k-NN per vector, filters exclusions in Qdrant, merges by post ID keeping
  maximum cosine score, sorts descending score then ascending ID.
  This internal candidate API does not enforce viewer privacy or moderation;
  the feed's application filter must enforce visibility before returning posts.
- `GET /vectors/sample?limit=N` returns `{items: [{postId, vector}]}`;
  N is 1–10000 (default 1000). Uniform reservoir sampling scans all points in
  pages of 256, uses O(N) retained memory and O(collection size) time, returns
  fewer items if collection is smaller. Suitable for the one-time cached
  onboarding k-means sample, not a per-feed request. Concurrent writes mean
  this is not a transactional snapshot.

Invalid request bodies/query limits return HTTP 422. Qdrant failures propagate
as service errors, never fabricated vectors or empty success responses.

## Image failures and health

Image download, file lookup and decoding failures return HTTP 422 with
`detail.code = IMAGE_LOAD_FAILED`; no hash-based color image/tensor fallback.
NSFW routes propagate this failure instead of treating an unavailable image as
safe. Logs record the error code and exception type without URLs, credentials
or remote response bodies. Bulk indexing can have committed earlier chunks
before a later image fails; retries upsert the same deterministic point IDs.

Blocking CLIP/Qdrant routes execute in FastAPI's thread pool. The async search
route offloads its blocking calls; `/healthz` stays on the event loop and does
not wait for indexing, locks or dependency probes. `/depsz` probes Qdrant in a
worker thread and remains the existing container readiness check. Thread pool
saturation can delay data/readiness routes but does not block `/healthz`.

## Verification

Run `python -m pytest tests -q` from `Vector-index-api` with runtime requirements
and pytest installed. Tests mock model initialization and Qdrant, cover four
contracts, validation, exclusion/deduplication, paged reservoir replacement,
image failure propagation and health during a blocked bulk index request.
Real smoke checks use localhost:18080 and stored seed IDs/vectors; they do not
write Qdrant points. Leave the Compose stack running after verification.
