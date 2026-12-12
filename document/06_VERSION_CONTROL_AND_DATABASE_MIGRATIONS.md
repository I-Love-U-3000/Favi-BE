# 06 — Version Control (Git), Database Migrations & Seed Pipeline (Favi-BE)

## 1. Version Control & Git Strategy

The Favi-BE codebase adheres to standardized version control protocols ensuring stability and complete traceability:

### 1.1 Conventional Commits Specification
Every commit message must clearly state the change type and affected scope:
- `feat(auth): add auth session aggregate and query reader`
- `fix(engagement): prevent race condition on comment reaction toggle`
- `refactor(socialgraph): extract follow relations into dedicated module`
- `test(e2e): add k6 scenario for feed scrolling pagination`
- `docs(arch): update bounded contexts dependency matrix`

### 1.2 Binary Rollback Contract
- When migrating business slices via the Strangler Fig pattern, **each complete slice must reside in exactly one Git Commit**.
- **Rollback Rule**: In the event post-deployment monitoring detects a regression, rollback is executed via a single command:
  ```bash
  git revert <slice-commit-hash>
  ```
  This immediately re-enables legacy DI registrations and routing cleanly without rushed, error-prone production patching.

---

## 2. Database Schema Evolution (EF Core Migrations)

### 2.1 Zero-Downtime Schema Evolution Rules
When evolving production database schemas:
1. **Additive Only Changes**:
   - Add new nullable columns (`NULL`) or columns with safe defaults (`DEFAULT`).
   - Create new tables.
   - Immediate renaming or dropping of columns is prohibited while legacy application versions are running.
2. **Three-Phase Pattern for Renaming / Dropping Columns**:
   - *Phase 1 (Expand)*: Create new column; deploy code that dual-writes to both old and new columns.
   - *Phase 2 (Migrate)*: Run backfill scripts to synchronize historic records from old to new column; shift all read operations to the new column.
   - *Phase 3 (Contract)*: After stability signoff, deploy a migration that drops the deprecated old column.

### 2.2 Common EF Core CLI Commands
Run within `Favi-BE/Favi-BE`:
```bash
# Add new migration for DbContext
dotnet ef migrations add <MigrationName> --project Favi-BE.API --startup-project Favi-BE.API

# Update database directly (development/staging)
dotnet ef database update --project Favi-BE.API --startup-project Favi-BE.API

# Generate idempotent SQL script for DBA review prior to production deployment
dotnet ef migrations script --idempotent --output migration.sql --project Favi-BE.API
```

### 2.3 Multi-Replica Startup Advisory Lock (Cluster Startup Coordination)

The local Compose API readiness probe has a 30-minute start period because
migration and the main seed pipeline run before the HTTP listener starts.
Successful probes can mark the API healthy earlier; the start period only defers
counting failed probes. Gateway startup waits for both replicas to become healthy.
The advisory-lock command sets `CommandTimeout = 0` (unlimited wait), so the
waiting replica does not fail after the default 30 seconds while another replica
seeds. This applies only to lock acquisition; other database command timeouts and
seed validation remain unchanged. The session lock is released in `finally` or
when the database session ends. A stalled lock holder can therefore keep the
waiting replica unready indefinitely; inspect seed progress before intervening.
Vector indexing continues in the background after the main seed completes.
See [local startup/reset commands](../README.md#chạy-local); `down -v` removes
the current Compose project's database, vector, Redis and Grafana volumes.
In Docker Compose environments comprising multiple API replicas (`favi-api-1`, `favi-api-2`), cold-starts or fresh deployments (`docker-compose down -v && docker-compose up -d`) trigger simultaneous invocations of `ApplyDatabaseMigrationsAndSeedAsync()`.

To prevent race conditions, duplicate seed records, and foreign key deadlocks:
- The system employs a **PostgreSQL Session-Level Advisory Lock** (`SELECT pg_advisory_lock(742189);`) implemented in [`StartupTasksExtensions.cs`](file:///c:/Users/MINH%20QUANG/Favi/Favi-BE/Favi-BE/Favi-BE.API/DependencyInjection/StartupTasksExtensions.cs).
- The first container to acquire the lock executes the migration pipeline (including [`20260423000000_AddUpdatedAtAndVersionToProfile`](file:///c:/Users/MINH%20QUANG/Favi/Favi-BE/Favi-BE/Favi-BE.API/Migrations/20260423000000_AddUpdatedAtAndVersionToProfile.cs) adding `UpdatedAt` and `Version` to `Profiles`) and completes the Seed Pipeline.
- The secondary container is held at the lock boundary; once released (`SELECT pg_advisory_unlock(742189);`), it checks that migrations are current and seed data is present (`hasExistingProfiles == true`), automatically bypasses seed generation, and begins accepting live traffic.

---

## 3. Optimistic Concurrency Control & Record Versioning

To prevent data corruption caused by concurrent overwrites (**Lost Update Problem**) when multiple clients or processes concurrently modify the same entity (e.g., editing user profiles, updating post captions, modifying collection metadata):

### 3.1 Database Column Conventions
Entity tables subject to concurrent modifications (`Profiles`, `Posts`, `Collections`, `Comments`, `Stories`, `Messages`, `Conversations`, `Reposts`) standardize on two technical columns:
- **`Version` (`integer NOT NULL DEFAULT 1`)**: Stores the current monotonically increasing revision number.
- **`UpdatedAt` (`timestamp with time zone NOT NULL DEFAULT NOW()`)**: Tracks the exact timestamp of the latest mutation.

### 3.2 Application-Level Concurrency Verification Workflow
Within the CQRS command pipeline, version verification operates as follows:

```
[ Client ]                           [ Command Handler ]                   [ Database ]
    │                                         │                                  │
    │── 1. Query Data (includes Version = N) ─▶│                                 │
    │◀─ Returns Dto (Version = N) ────────────│                                  │
    │                                         │                                  │
    │── 2. Send UpdateCommand(Version = N) ──▶│                                  │
    │                                         │── 3. FindByIdAsync() ───────────▶│
    │                                         │◀─ Entity(Version = M) ───────────│
    │                                         │                                  │
    │                                         ├── M != N? ──▶ Return 409 Conflict│
    │                                         │               (CONCURRENCY_      │
    │                                         │                CONFLICT)         │
    │                                         │                                  │
    │                                         └── M == N? ──▶ Incr Version = N+1 │
    │                                                         UpdatedAt = Now()  │
    │                                                         Save to DB ───────▶│
    │◀─ 4. Success Response (200 OK) ─────────┴──────────────────────────────────┘
```

1. **Query**: Client queries the resource and receives a DTO containing the current `Version` (e.g., `Version = 1`).
2. **Dispatch Mutation**: When sending an update command (e.g., [`UpdateProfileCommand`](file:///c:/Users/MINH%20QUANG/Favi/Favi-BE/Favi-BE/Favi-BE.Modules.Auth/Application/Commands/UpdateProfile/UpdateProfileCommandHandler.cs), `UpdatePostCommand`, `UpdateCollectionCommand`), the client transmits its known `Version`.
3. **Version Check**:
   ```csharp
   if (request.Version.HasValue && request.Version.Value != entity.Version)
   {
       return CommandResult.Fail("CONCURRENCY_CONFLICT", 
           "The record was modified in another session. Please refresh and try again.");
   }
   ```
4. **Increment & Commit**: If versions match, the handler applies updates, increments `Version = Version + 1`, and sets `UpdatedAt = DateTime.UtcNow`.
5. **Client Response**: If conflict is detected, controllers map `CONCURRENCY_CONFLICT` to HTTP **`409 Conflict`**, prompting the client application to refresh its view before re-submitting changes.

### 3.3 Database-Level Concurrency Tokens (EF Core Roadmap)
Complementing application handler checks, entities configured with EF Core Concurrency Tokens enforce database-level validation:
```csharp
builder.Entity<Profile>()
    .Property(p => p.Version)
    .IsConcurrencyToken();
```
EF Core generates SQL statements formatted as `WHERE "Id" = @id AND "Version" = @oldVersion`. If the row was modified concurrently, zero rows are affected and EF Core throws `DbUpdateConcurrencyException`, protecting database integrity even against external raw SQL updates.

---

## 4. Deterministic Seed Pipeline & Test Data Architecture

To support high-concurrency stress testing, realistic UI testing, and benchmarks, the system includes a **Deterministic Seed Pipeline**:

```
[ Step 0: Constants & Context ] ──▶ Read configurations, initialize deterministic PRNG
              │
              ▼
[ Step 1: Users & Profiles ]    ──▶ Generate test profiles with realistic avatar distributions
              │
              ▼
[ Step 2: Social Graph ]        ──▶ Establish Follow relationships using Power-Law (Zipf)
              │
              ▼
[ Step 3: Posts & Media ]       ──▶ Insert posts linked to static assets in /seed-assets/
              │
              ▼
[ Step 4: Engagement ]          ──▶ Generate hierarchical comment trees and reaction distributions
              │
              ▼
[ Step 5: Tags & Collections ]  ──▶ Associate hashtags and curated collections
              │
              ▼
[ Step 6: Notifications ]       ──▶ Seed notification inboxes across accounts
              │
              ▼
[ Step 7: Stories ]             ──▶ Create active (< 24h) and expired stories
              │
              ▼
[ Mandatory Validation Gate ]   ──▶ Validate referential integrity, counts & FK consistency
```

### 4.1 Realistic Data Distribution Models (90-9-1 Rule & Zipfian Power-Law)
Rather than naive uniform distributions, seed data simulates actual social dynamics:
- 1% of accounts (Influencers/Creators) hold 90% of followers and engagement.
- 9% of accounts are regular active participants.
- 90% of accounts are passive consumers (lurkers).
This exposes the database to realistic "Hot User / Hot Post" row-locking contention and hotspot indexing scenarios during benchmark runs.

### 4.2 Mandatory Validation Gate
Prior to completing the seed routine, an automated integrity suite validates:
- Zero orphan records with invalid foreign keys.
- Every post links to at least one valid media attachment.
- Follower/following counter denormalizations on `profiles` match table counts in `follows` with 100% precision.

### 4.3 C03 source-based regular post catalog

The regular catalog starts with 4,900 Unsplash posts. After a completed download
run, records returning HTTP 404/410 after the initial request and two retries
are removed by `prune_missing_images.py`; IDs and reasons are recorded in
`scripts/seed_images/reports/c03-missing-images.json`. Other download failures
block pruning and reseeding. The retained catalog must contain at least 4,000
posts; SeedConfig.Posts is updated to its exact count. The 100 original
NSFW/violent fixtures are preserved separately in
`seed/catalogs/moderation-posts-catalog.json` and are not consumed by regular
post seeding or downloaded to public assets. Display captions equal `caption_en`;
original URLs and source tags remain available for auditing.

`category_keywords.json` specifies whole-word/phrase rules. Normalization ignores
instagram, www, https, com, i, my and you. Default favi/lifestyle source tags and
generated fallback captions are excluded as evidence. Priority tiers are:
people_portrait/pets_animals; food_cafe/technology/sports_fitness; city_urban;
water_sea/sky_night/plants_flowers/landscape; art_lifestyle. Within each tier,
most matching keywords wins; ties follow the listed order. No evidence means
other. Categories below 100 records and other have eval_eligible=false.
Derived topic tags never become classifier evidence on subsequent runs.

The acceptance gate requires unique regular records matching SeedConfig.Posts,
at least 4,000 records, keyword match >=70%,
eligible coverage >=60%, and at least six categories >=100 eligible records each.
After removing post_00087 (HTTP 404), 4,899 regular posts remain, including
3,209 eligible (65.5032%), seven eligible
categories and 100% rule consistency. There are 1,563 other records. Rule
consistency is not independent visual correctness; see the quality report for
visual review and runtime status.

Independent visual review inspected five fixed catalog-order images per
non-other category: 43/55 compatible labels (78.18%); eligible categories alone
30/35 (85.71%). The criterion requires a substantial visible subject rather than
incidental subjects or device names only mentioned in captions. This small,
nonrandom sample is not a population accuracy estimate. Full per-image
decisions are in scripts/seed_images/reports/c03-visual-review.json. Technology
and sports include caption-driven false positives, but remain ineligible due
to their category sizes; the approved rules and thresholds are unchanged.

SeedConfig and privacy validators expect the retained catalog count: 100
follower-only and the remaining posts public. Catalog order maps to
StableSeed.DeterministicGuid(seedKey, "post", zeroBasedCatalogPosition); retain
catalog IDs and order when comparing evaluations to seeded posts. SeedPosts
requires the complete catalog and local files, uses source captions without
artificial benchmark hashtags, and never repeats records by modulo. SeedTags
uses each mapped catalog record's topic tags without random additions. Other
posts may have no topic tags. The old artificial two-tags/1,000-post benchmark
quota is removed from seed validation; benchmark changes remain outside C03.

Download to `Favi-BE/Favi-BE.API/wwwroot/seed-assets/posts/{catalog-id}.jpg` using
8 workers, w=1080, JPEG, 20-second request timeout and three attempts. Verify
image content with Pillow by fully decoding pixels (not just checking headers);
write a temporary file then rename atomically.
Existing valid images are reused. Failures log IDs/error types, without secrets,
and do not stop remaining downloads. After approved 404/410 pruning, any
missing/invalid retained image blocks reseeding. Eligibility is recalculated
after pruning without reducing the coverage/category gates.
Images, Python caches and .docker-local are excluded in Git's worktree-aware
info/exclude. The existing read-only Compose mount and NGINX alias serve
/seed-assets/ directly; no gateway or Compose change is needed.

Local preparation (use an installed Python or uv run --with pillow --no-project):

```powershell
python scripts/seed_images/relabel_posts_catalog.py
python scripts/seed_images/validate_posts_catalog.py --self-test
uv run --with pillow --no-project python scripts/seed_images/download_catalog_images.py
uv run --with pillow --no-project python scripts/seed_images/prune_missing_images.py
uv run --with pillow --no-project python scripts/seed_images/validate_posts_catalog.py --require-local-assets
```

Only after all local images pass and
`C:\Users\tpq\Favi-BE\handover\logs\C02.final.md` exists may the shared stack be
reset. Check that marker every 60 seconds for no more than 90 minutes; on timeout,
stop without resetting. Do not start FE. Reset destroys the local stack volumes:

```powershell
$env:DOCKER_CONFIG = "$PWD\.docker-local"
$compose = "C:\Program Files\Rancher Desktop\resources\resources\win32\docker-cli-plugins\docker-compose.exe"
& $compose config --quiet
& $compose down -v --timeout 30
& $compose up -d --build --wait --wait-timeout 2400
& $compose exec -T gateway nginx -t
```

Use bounded process timeouts for Compose invocations. Verify the Mandatory
Validation Gate, database counts, every regular image via gateway HTTP 200 plus
image decoding, and Qdrant posts_demo points against the new seed manifest.
Qdrant presence alone does not prove genuine-image embeddings; the Vector API
color fallback is explicitly outside this task (C10). Do not claim runtime
success until these checks finish.

Run `validate_posts_catalog.py --require-local-assets --runtime` with Pillow.
Runtime inspection uses bounded Compose subprocesses and HTTP requests. It
compares deterministic post IDs, exact source captions and local media paths
against PostgreSQL; decodes every regular image through the gateway; scrolls
Qdrant posts_demo with vectors and checks post ID membership, nonempty vectors,
and completed manifest IndexedCount. EligibleCount is retained in the report
so partial indexing remains visible; point presence is not a claim of complete
catalog vector coverage. The seed-owner replica is detected from its successful
validation marker rather than assuming replica 1 owns the seed lock.
It also requires the pipeline validation success
marker and a seed manifest with the current post count. Runtime failures are
reported without emitting captured database/container output or credentials.

C03 resumed execution (2026-12-12): completed all remaining downloads with
8 workers, 20-second timeout and two retries. Only post_00087 remained HTTP 404
and was removed under the approved policy. All 4,899 retained assets decode
successfully. Catalog gates pass with 3,209 eligible, 65.5032% coverage, seven
eligible categories and 100% keyword consistency; 1,563 records remain other.
Independent visual review is recorded separately. C02.final.md was confirmed
before the successful down -v. Clean build completed; the first up encountered
a transient Docker Hyper-V socket timeout. Both APIs were subsequently healthy,
and one up --no-build retry completed successfully. NGINX configuration passed.
The final self-test/local/runtime validator exited 0: PostgreSQL has 4,899 posts
with matching deterministic IDs, captions and local URLs; all 4,899 images
return gateway HTTP 200 and fully decode; the Mandatory Validation Gate passed
on seed-owner replica 2. Qdrant posts_demo contains 4,899 nonempty vectors,
matching the completed manifest IndexedCount and EligibleCount (TargetCount
4,925 is capped by the available 4,899 posts). All point IDs belong to this seed.
The color fallback remains outside C03, so image provenance of embeddings is
not claimed. Verification services are stopped after checks; volumes remain
available. See c03-catalog-quality.json for the machine-readable results.
