using Favi_BE.API.Models.Entities;
using Favi_BE.Interfaces;
using Favi_BE.Interfaces.Services;
using Favi_BE.Models.Dtos;
using Favi_BE.Models.Entities;
using Favi_BE.Models.Entities.JoinTables;
using Favi_BE.Models.Enums;
using Favi_BE.Modules.ContentDiscovery.Application.Contracts;
using Favi_BE.Modules.ContentDiscovery.Application.Contracts.ReadModels;
using LegacyPrivacy = Favi_BE.Models.Enums.PrivacyLevel;

namespace Favi_BE.API.Application.ContentDiscovery;

internal sealed class ContentDiscoveryQueryReaderAdapter : IContentDiscoveryQueryReader
{
    private readonly IUnitOfWork _uow;
    private readonly IPrivacyGuard _privacy;
    private readonly IColdStartQueryReader _coldStart;
    private readonly TasteFeedPipeline _tasteFeed;

    public ContentDiscoveryQueryReaderAdapter(IUnitOfWork uow, IPrivacyGuard privacy, IColdStartQueryReader coldStart, TasteFeedPipeline tasteFeed)
    {
        _uow = uow;
        _privacy = privacy;
        _coldStart = coldStart;
        _tasteFeed = tasteFeed;
    }

    // ── Post ─────────────────────────────────────────────────────────────

    public async Task<PostReadModel?> GetPostByIdAsync(Guid postId, Guid? viewerId, CancellationToken ct = default)
    {
        var post = await _uow.Posts.GetPostWithAllAsync(postId);
        if (post is null || post.DeletedDayExpiredAt is not null) return null;
        if (!await _privacy.CanViewPostAsync(post, viewerId)) return null;
        var commentsCount = await _uow.Comments.CountAsync(c => c.PostId == postId);
        var repostsCount = await _uow.Reposts.GetRepostCountAsync(postId);
        return MapPostWithCount(post, commentsCount, repostsCount);
    }

    public async Task<IReadOnlyList<PostReadModel>> GetPostsByIdsAsync(
        IEnumerable<Guid> postIds, Guid? viewerId, CancellationToken ct = default)
    {
        var idList = postIds.Distinct().ToList();
        if (idList.Count == 0) return [];

        var posts = await _uow.Posts.GetPostsByIdsAsync(idList, ct);
        var visible = new List<Post>();
        foreach (var p in posts)
        {
            if (p.DeletedDayExpiredAt is not null) continue;
            if (await _privacy.CanViewPostAsync(p, viewerId))
            {
                visible.Add(p);
            }
        }
        return await MapPostsWithRepostCountsAsync(visible, ct);
    }

    public async Task<bool> ProfileExistsAsync(Guid profileId, CancellationToken ct = default)
        => await _uow.Profiles.GetByIdAsync(profileId) is not null;

    public async Task<(IReadOnlyList<PostReadModel> Items, int TotalCount)> GetProfilePostsAsync(
        Guid profileId, Guid? viewerId, int page, int pageSize, CancellationToken ct = default)
    {
        if (!await ProfileExistsAsync(profileId, ct))
            throw new KeyNotFoundException($"Profile '{profileId}' not found.");

        var profile = await _uow.Profiles.GetByIdAsync(profileId);
        if (!await _privacy.CanViewProfileAsync(profile!, viewerId))
            return ([], 0);

        var skip = (page - 1) * pageSize;
        var (posts, total) = await _uow.Posts.GetProfilePostsPagedAsync(profileId, skip, pageSize, viewerId);

        var visible = new List<Post>();
        foreach (var p in posts)
        {
            if (await _privacy.CanViewPostAsync(p, viewerId))
                visible.Add(p);
        }

        return (await MapPostsWithRepostCountsAsync(visible, ct), total);
    }

    public async Task<(IReadOnlyList<PostReadModel> Items, int TotalCount)> GetNewsFeedAsync(
        Guid userId, int page, int pageSize, CancellationToken ct = default)
    {
        var taste = await _tasteFeed.GetAsync(userId, page, pageSize,
            () => GetLegacyNewsFeedAsync(userId, page, pageSize, ct),
            ids => GetPostsByIdsAsync(ids, userId, ct), ct);
        return taste ?? await GetLegacyNewsFeedAsync(userId, page, pageSize, ct);
    }

    private async Task<(IReadOnlyList<PostReadModel> Items, int TotalCount)> GetLegacyNewsFeedAsync(
        Guid userId, int page, int pageSize, CancellationToken ct = default)
    {
        var cold = await GetColdStartFeedAsync(userId, page, pageSize, ct);
        if (cold.HasValue) return cold.Value;
        var now = DateTime.UtcNow;

        // Stage 1: Gather lightweight candidate DTOs (70% network, 30% discovery)
        var networkCandidates = await _uow.Posts.GetFeedCandidatesAsync(userId, 200, ct);
        var discoveryCandidates = await _uow.Posts.GetDiscoveryCandidatesAsync(userId, 100, ct);

        // Deduplicate candidates
        var allCandidatesDict = new Dictionary<Guid, FeedCandidateDto>();
        foreach (var p in networkCandidates) allCandidatesDict[p.Id] = p;
        foreach (var p in discoveryCandidates) allCandidatesDict.TryAdd(p.Id, p);
        var candidates = allCandidatesDict.Values.ToList();

        if (candidates.Count == 0)
        {
            return ([], 0);
        }

        // Viewer social signals & single viewer check
        var viewer = await _uow.Profiles.GetByIdAsync(userId);
        if (viewer == null || (viewer.IsBanned && (!viewer.BannedUntil.HasValue || viewer.BannedUntil > now)))
        {
            return ([], 0);
        }
        var viewerIsAdmin = viewer.Role == UserRole.Admin;

        var followedIds = (await _uow.Follows.GetFolloweeIdsAsync(userId, ct)).ToHashSet();
        var followerIds = (await _uow.Follows.GetFollowerIdsAsync(userId, ct)).ToHashSet();

        var recentReactions = await _uow.Reactions.GetRecentReactionsByProfileIdAsync(userId, now.AddDays(-30), ct);
        var authorInteractionCounts = recentReactions
            .Where(r => r.Post != null)
            .GroupBy(r => r.Post!.ProfileId)
            .ToDictionary(g => g.Key, g => g.Count());

        // Score candidate posts in-memory (zero DB queries in loop)
        var scoredPosts = new List<(FeedCandidateDto Post, double Score)>();

        foreach (var post in candidates)
        {
            if (!viewerIsAdmin && post.IsAuthorBanned && (!post.AuthorBannedUntil.HasValue || post.AuthorBannedUntil > now))
                continue;

            var authorId = post.ProfileId;
            var isSelf = authorId == userId;
            var isFollowed = followedIds.Contains(authorId);
            var isMutual = followerIds.Contains(authorId);

            if (!isSelf && !viewerIsAdmin)
            {
                if (post.Privacy == PrivacyLevel.Private) continue;
                if (post.Privacy == PrivacyLevel.Followers && !isFollowed) continue;
            }

            // A. Social Affinity Score A(u, a) in [1.0, 5.0]
            double affinity = 1.0;
            if (isSelf)
            {
                affinity += 1.0;
            }
            else if (isFollowed)
            {
                affinity += 1.5;
                if (isMutual) affinity += 0.5;
            }

            if (authorInteractionCounts.TryGetValue(authorId, out var count))
            {
                affinity += Math.Min(2.0, count * 0.4);
            }

            // B. Quality & Engagement Score Q(p)
            var quality = Math.Log10(1.0 + (1.1 * post.ReactionsCount) + (2.0 * post.CommentsCount));

            // C. Topic / Tag Overlap T(u, p)
            double topicScore = Math.Min(1.5, post.TagCount * 0.3);

            // D. Time Decay (Half-life ~ 14 hours => lambda = 0.05)
            var ageHours = Math.Max(0, (now - post.CreatedAt).TotalHours);
            var decay = Math.Exp(-0.05 * ageHours);

            var baseScore = ((2.5 * affinity) + (1.5 * quality) + (1.0 * topicScore)) * decay;
            scoredPosts.Add((post, baseScore));
        }

        // Sort and apply Diversity & Anti-Fatigue Damping
        var authorPostCount = new Dictionary<Guid, int>();
        var finalRanked = scoredPosts
            .OrderByDescending(x => x.Score)
            .Select(x =>
            {
                var authorId = x.Post.ProfileId;
                authorPostCount.TryGetValue(authorId, out var seenCount);
                authorPostCount[authorId] = seenCount + 1;

                var multiplier = seenCount switch
                {
                    0 => 1.0,
                    1 => 0.65,
                    _ => 0.40
                };

                return (x.Post, AdjustedScore: x.Score * multiplier);
            })
            .OrderByDescending(x => x.AdjustedScore)
            .Select(x => x.Post)
            .ToList();

        var total = finalRanked.Count;
        var skip = (page - 1) * pageSize;
        var pageCandidateIds = finalRanked.Skip(skip).Take(pageSize).Select(c => c.Id).ToList();

        // Stage 2: Batch hydrate only the selected page posts
        var hydratedPosts = await _uow.Posts.GetPostsByIdsAsync(pageCandidateIds, ct);
        var postMap = hydratedPosts.ToDictionary(p => p.Id);
        var orderedPosts = pageCandidateIds
            .Where(id => postMap.ContainsKey(id))
            .Select(id => postMap[id])
            .ToList();
        var pagePosts = await MapPostsWithRepostCountsAsync(orderedPosts, ct);

        return (pagePosts, total);
    }

    public async Task<(IReadOnlyList<PostReadModel> Items, int TotalCount)> GetGuestFeedAsync(
        int page, int pageSize, CancellationToken ct = default)
    {
        var now = DateTime.UtcNow;

        var candidates = await _uow.Posts.GetGuestFeedCandidatesAsync(200, ct);

        var scored = new List<(FeedCandidateDto Post, double Score)>();
        foreach (var post in candidates)
        {
            if (post.Privacy != PrivacyLevel.Public)
                continue;

            if (post.IsAuthorBanned && (!post.AuthorBannedUntil.HasValue || post.AuthorBannedUntil > now))
                continue;

            // Velocity in last 2 hours
            var velocity = post.RecentReactionsCount / 2.0;

            var ageHours = Math.Max(0, (now - post.CreatedAt).TotalHours);
            var decay = Math.Exp(-0.08 * ageHours);

            var score = (1.0 + (1.0 * post.ReactionsCount) + (2.5 * post.CommentsCount))
                        * decay
                        * (1.0 + (0.5 * velocity));

            scored.Add((post, score));
        }

        // Apply author damping for guest feed
        var authorPostCount = new Dictionary<Guid, int>();
        var finalRanked = scored
            .OrderByDescending(x => x.Score)
            .Select(x =>
            {
                var authorId = x.Post.ProfileId;
                authorPostCount.TryGetValue(authorId, out var seenCount);
                authorPostCount[authorId] = seenCount + 1;

                var multiplier = seenCount switch
                {
                    0 => 1.0,
                    1 => 0.65,
                    _ => 0.40
                };

                return (x.Post, AdjustedScore: x.Score * multiplier);
            })
            .OrderByDescending(x => x.AdjustedScore)
            .Select(x => x.Post)
            .ToList();

        var total = finalRanked.Count;
        var skip = (page - 1) * pageSize;
        var pageCandidateIds = finalRanked.Skip(skip).Take(pageSize).Select(c => c.Id).ToList();

        // Stage 2: Batch hydrate only the selected page posts
        var hydratedPosts = await _uow.Posts.GetPostsByIdsAsync(pageCandidateIds, ct);
        var postMap = hydratedPosts.ToDictionary(p => p.Id);
        var orderedPosts = pageCandidateIds
            .Where(id => postMap.ContainsKey(id))
            .Select(id => postMap[id])
            .ToList();
        var pagePosts = await MapPostsWithRepostCountsAsync(orderedPosts, ct);

        return (pagePosts, total);
    }

    public async Task<(IReadOnlyList<PostReadModel> Items, int TotalCount)> GetExploreFeedAsync(
        Guid userId, int page, int pageSize, CancellationToken ct = default)
    {
        var skip = (page - 1) * pageSize;
        var (posts, total) = await _uow.Posts.GetExploreFeedPagedAsync(userId, skip, pageSize);
        var visible = new List<Post>();
        foreach (var p in posts)
        {
            if (await _privacy.CanViewPostAsync(p, userId))
                visible.Add(p);
        }
        return (await MapPostsWithRepostCountsAsync(visible, ct), total);
    }

    public async Task<(IReadOnlyList<PostReadModel> Items, int TotalCount)> GetLatestFeedAsync(
        int page, int pageSize, CancellationToken ct = default)
    {
        var skip = (page - 1) * pageSize;
        var (posts, total) = await _uow.Posts.GetLatestPostsPagedAsync(skip, pageSize);
        var visible = new List<Post>();
        foreach (var p in posts)
        {
            if (await _privacy.CanViewPostAsync(p, null))
                visible.Add(p);
        }
        return (await MapPostsWithRepostCountsAsync(visible, ct), total);
    }

    public async Task<(IReadOnlyList<PostReadModel> Items, int TotalCount)> GetArchivedPostsAsync(
        Guid userId, int page, int pageSize, CancellationToken ct = default)
    {
        var skip = (page - 1) * pageSize;
        var (posts, total) = await _uow.Posts.GetArchivedByProfilePagedAsync(userId, skip, pageSize);
        return (await MapPostsWithRepostCountsAsync(posts.ToList(), ct), total);
    }

    public async Task<(IReadOnlyList<PostReadModel> Items, int TotalCount)> GetRecycleBinAsync(
        Guid userId, int page, int pageSize, CancellationToken ct = default)
    {
        var skip = (page - 1) * pageSize;
        var (posts, total) = await _uow.Posts.GetRecycleBinByProfilePagedAsync(userId, skip, pageSize);
        return (await MapPostsWithRepostCountsAsync(posts.ToList(), ct), total);
    }

    public async Task<(IReadOnlyList<PostReadModel> Items, int TotalCount)> SearchPostsAsync(
        string query, Guid? userId, int page, int pageSize, CancellationToken ct = default)
    {
        var skip = (page - 1) * pageSize;
        var posts = await _uow.Posts.SearchPostsByCaptionAsync(query, skip, pageSize);
        var visible = new List<Post>();
        foreach (var p in posts)
        {
            if (await _privacy.CanViewPostAsync(p, userId))
                visible.Add(p);
        }
        var result = await MapPostsWithRepostCountsAsync(visible, ct);
        return (result, result.Count);
    }

    // ── Repost ───────────────────────────────────────────────────────────

    public async Task<RepostReadModel?> GetRepostByIdAsync(Guid repostId, Guid? viewerId, CancellationToken ct = default)
    {
        var repost = await _uow.Reposts.GetRepostByIdAsync(repostId);
        if (repost is null) return null;

        if (repost.OriginalPost == null || repost.OriginalPost.DeletedDayExpiredAt != null || repost.OriginalPost.IsArchived)
            return null;

        if (!await _privacy.CanViewPostAsync(repost.OriginalPost, viewerId))
            return null;

        var repostCount = await _uow.Reposts.GetRepostCountAsync(repost.OriginalPostId);
        var hasReposted = viewerId.HasValue && await _uow.Reposts.HasRepostedAsync(viewerId.Value, repost.OriginalPostId);

        return MapRepost(repost, repostCount, hasReposted);
    }

    public async Task<(IReadOnlyList<RepostReadModel> Items, int TotalCount)> GetRepostsByProfileAsync(
        Guid profileId, Guid? viewerId, int page, int pageSize, CancellationToken ct = default)
    {
        var skip = (page - 1) * pageSize;
        var (reposts, total) = await _uow.Reposts.GetRepostsByProfilePagedAsync(profileId, skip, pageSize);

        var result = new List<RepostReadModel>();
        foreach (var r in reposts)
        {
            if (r.OriginalPost == null || r.OriginalPost.DeletedDayExpiredAt != null || r.OriginalPost.IsArchived)
                continue;

            if (!await _privacy.CanViewPostAsync(r.OriginalPost, viewerId))
                continue;

            var repostCount = await _uow.Reposts.GetRepostCountAsync(r.OriginalPostId);
            var hasReposted = viewerId.HasValue && await _uow.Reposts.HasRepostedAsync(viewerId.Value, r.OriginalPostId);
            result.Add(MapRepost(r, repostCount, hasReposted));
        }

        return (result, total);
    }

    // ── Feed with reposts ────────────────────────────────────────────────

    public async Task<(IReadOnlyList<FeedItemReadModel> Items, int TotalCount)> GetFeedWithRepostsAsync(
        Guid userId, int page, int pageSize, CancellationToken ct = default)
    {
        var taste = await _tasteFeed.GetAsync(userId, page, pageSize,
            () => GetLegacyNewsFeedAsync(userId, page, pageSize, ct),
            ids => GetPostsByIdsAsync(ids, userId, ct), ct);
        if (taste.HasValue)
            return (taste.Value.Items.Select(p => new FeedItemReadModel(FeedItemKind.Post, p, null, p.CreatedAt)).ToList(),
                taste.Value.TotalCount);
        return await GetLegacyFeedWithRepostsAsync(userId, page, pageSize, ct);
    }

    private async Task<(IReadOnlyList<FeedItemReadModel> Items, int TotalCount)> GetLegacyFeedWithRepostsAsync(
        Guid userId, int page, int pageSize, CancellationToken ct = default)
    {
        var cold = await GetColdStartFeedAsync(userId, page, pageSize, ct);
        if (cold.HasValue)
            return (cold.Value.Items.Select(p => new FeedItemReadModel(
                FeedItemKind.Post, p, null, p.CreatedAt)).ToList(), cold.Value.TotalCount);
        var (posts, _) = await _uow.Posts.GetFeedPagedAsync(userId, 0, 200);
        var reposts = await _uow.Reposts.GetFeedRepostsAsync(userId, 0, 200);

        var feedItems = new List<FeedItemReadModel>();

        var visiblePosts = new List<Post>();
        foreach (var p in posts)
        {
            if (await _privacy.CanViewPostAsync(p, userId))
                visiblePosts.Add(p);
        }
        foreach (var pm in await MapPostsWithRepostCountsAsync(visiblePosts, ct))
        {
            feedItems.Add(new FeedItemReadModel(FeedItemKind.Post, pm, null, pm.CreatedAt));
        }

        foreach (var r in reposts)
        {
            if (r.OriginalPost == null || r.OriginalPost.DeletedDayExpiredAt != null || r.OriginalPost.IsArchived)
                continue;

            if (!await _privacy.CanViewPostAsync(r.OriginalPost, userId))
                continue;

            var repostCount = await _uow.Reposts.GetRepostCountAsync(r.OriginalPostId);
            var hasReposted = await _uow.Reposts.HasRepostedAsync(userId, r.OriginalPostId);
            feedItems.Add(new FeedItemReadModel(FeedItemKind.Repost, null, MapRepost(r, repostCount, hasReposted), r.CreatedAt));
        }

        var sorted = feedItems
            .OrderByDescending(f => f.CreatedAt)
            .ToList();

        var total = sorted.Count;
        var paged = sorted
            .Skip((page - 1) * pageSize)
            .Take(pageSize)
            .ToList();

        return (paged, total);
    }

    private async Task<(IReadOnlyList<PostReadModel> Items, int TotalCount)?> GetColdStartFeedAsync(
        Guid userId, int page, int pageSize, CancellationToken ct)
    {
        if (page < 1 || pageSize < 1 || pageSize > 100)
            throw new ArgumentOutOfRangeException(nameof(page), "Page >= 1 and pageSize in [1,100] required.");
        var ids = await _coldStart.GetRankedPostIdsAsync(userId, ct);
        if (ids is null) return null;
        var posts = await _coldStart.LoadVisiblePostsAsync(userId, ids, ct);
        var map = posts.ToDictionary(p => p.Id);
        var visible = ids.Where(map.ContainsKey).Select(id => map[id]).ToList();
        // Filter before paging; do not sort by CreatedAt after recommendation ranking.
        var skip = ((long)page - 1) * pageSize;
        return (skip >= visible.Count ? [] : visible.Skip((int)skip).Take(pageSize).ToList(), visible.Count);
    }

    // ── Collection ───────────────────────────────────────────────────────

    public async Task<CollectionReadModel?> GetCollectionByIdAsync(
        Guid collectionId, Guid? viewerId, CancellationToken ct = default)
    {
        var collection = await _uow.Collections.GetByIdAsync(collectionId);
        if (collection is null) return null;
        if (!await _privacy.CanViewCollectionAsync(collection, viewerId)) return null;

        var withPosts = await _uow.Collections.GetCollectionWithPostsAsync(collectionId);
        return MapCollection(withPosts);
    }

    public async Task<(IReadOnlyList<CollectionReadModel> Items, int TotalCount)> GetCollectionsByOwnerAsync(
        Guid ownerId, Guid? viewerId, int page, int pageSize, CancellationToken ct = default)
    {
        var skip = (page - 1) * pageSize;
        var (collections, total) = await _uow.Collections.GetAllByOwnerPagedAsync(ownerId, skip, pageSize);

        var result = new List<CollectionReadModel>();
        foreach (var c in collections)
        {
            if (await _privacy.CanViewCollectionAsync(c, viewerId))
                result.Add(MapCollection(c));
        }

        return (result, total);
    }

    public async Task<(IReadOnlyList<PostReadModel> Items, int TotalCount)> GetCollectionPostsAsync(
        Guid collectionId, Guid? viewerId, int page, int pageSize, CancellationToken ct = default)
    {
        var collection = await _uow.Collections.GetByIdAsync(collectionId);
        if (collection is null || !await _privacy.CanViewCollectionAsync(collection, viewerId))
            return ([], 0);

        var skip = (page - 1) * pageSize;
        var (posts, total) = await _uow.Posts.GetPostsByCollectionPagedAsync(collectionId, skip, pageSize);
        var visible = new List<Post>();
        foreach (var p in posts)
        {
            if (await _privacy.CanViewPostAsync(p, viewerId))
                visible.Add(p);
        }
        return (await MapPostsWithRepostCountsAsync(visible, ct), total);
    }

    public async Task<(IReadOnlyList<CollectionReadModel> Items, int TotalCount)> GetTrendingCollectionsAsync(
        Guid? viewerId, int page, int pageSize, CancellationToken ct = default)
    {
        var now = DateTime.UtcNow;
        var recentWindow = now.AddHours(-48);

        // 1. Fetch trending candidates (up to 100)
        var candidates = await _uow.Collections.GetTrendingCandidatesAsync(100, ct);

        // 2. Score candidates
        var scored = new List<(Collection Collection, double Score)>();
        foreach (var c in candidates)
        {
            if (!await _privacy.CanViewCollectionAsync(c, viewerId))
                continue;

            var postCount = c.PostCollections?.Count ?? 0;
            if (postCount == 0) continue;

            var totalReactions = c.Reactions?.Count ?? 0;
            var recentReactions = c.Reactions?.Count(r => r.CreatedAt >= recentWindow) ?? 0;

            // Effective last active time (creation or last update)
            var lastActive = c.UpdatedAt > c.CreatedAt ? c.UpdatedAt : c.CreatedAt;
            var ageHours = Math.Max(0, (now - lastActive).TotalHours);

            // Universal Gravity Formula:
            // Score = log2(1 + N_posts) * (1.0 + R_all + 3.0 * R_recent_48h) / ((ageHours / 24.0) + 2.0)^1.2
            var gravityDivider = Math.Pow((ageHours / 24.0) + 2.0, 1.2);
            var score = (Math.Log2(1.0 + postCount)
                        * (1.0 + totalReactions + (3.0 * recentReactions)))
                        / gravityDivider;

            scored.Add((c, score));
        }

        // 3. Sort by score descending and paginate
        var ordered = scored.OrderByDescending(x => x.Score).Select(x => x.Collection).ToList();
        var total = ordered.Count;
        var skip = (page - 1) * pageSize;
        var paged = ordered.Skip(skip).Take(pageSize).Select(MapCollection).ToList();

        return (paged, total);
    }

    // ── Mappers ──────────────────────────────────────────────────────────

    private async Task<IReadOnlyList<PostReadModel>> MapPostsWithRepostCountsAsync(
        IReadOnlyList<Post> posts, CancellationToken ct)
    {
        if (posts.Count == 0) return [];
        var repostCounts = await _uow.Reposts.GetRepostCountsAsync(posts.Select(p => p.Id), ct);
        return posts
            .Select(p => MapPostWithCount(p, p.Comments?.Count ?? 0, repostCounts.GetValueOrDefault(p.Id)))
            .ToList();
    }

    private static PostReadModel MapPostWithCount(Post post, int commentsCount, int repostsCount = 0) => new(
        post.Id,
        post.ProfileId,
        post.Caption,
        post.CreatedAt,
        post.UpdatedAt,
        (int)post.Privacy,
        post.PostMedias
            .OrderBy(m => m.Position)
            .Select(m => new PostMediaReadModel(
                m.Id, m.PostId ?? Guid.Empty, m.Url, m.PublicId,
                m.Width, m.Height, m.Format, m.Position, m.ThumbnailUrl))
            .ToList(),
        post.PostTags
            .Where(pt => pt.Tag is not null)
            .Select(pt => new TagReadModel(pt.Tag.Id, pt.Tag.Name))
            .ToList(),
        post.LocationName is not null
            ? new PostLocationReadModel(
                post.LocationName, post.LocationFullAddress,
                post.LocationLatitude, post.LocationLongitude)
            : null,
        post.IsNSFW,
        commentsCount,
        post.Version,
        post.Profile?.Username,
        post.Profile?.DisplayName,
        post.Profile?.AvatarUrl,
        repostsCount);

    private static RepostReadModel MapRepost(Repost repost, int repostCount, bool isRepostedByCurrentUser) => new(
        repost.Id,
        repost.ProfileId,
        repost.Profile.Username,
        repost.Profile.DisplayName,
        repost.Profile.AvatarUrl,
        repost.OriginalPostId,
        repost.OriginalPost.Caption,
        repost.OriginalPost.ProfileId,
        repost.OriginalPost.Profile.Username,
        repost.OriginalPost.Profile.DisplayName,
        repost.OriginalPost.Profile.AvatarUrl,
        repost.OriginalPost.PostMedias
            .OrderBy(m => m.Position)
            .Select(m => new PostMediaReadModel(
                m.Id, m.PostId ?? Guid.Empty, m.Url, m.PublicId,
                m.Width, m.Height, m.Format, m.Position, m.ThumbnailUrl))
            .ToList(),
        repost.Caption,
        repost.CreatedAt,
        repost.UpdatedAt,
        repost.Comments.Count,
        repostCount,
        isRepostedByCurrentUser);

    private static CollectionReadModel MapCollection(Collection c) => new(
        c.Id,
        c.ProfileId,
        c.Title,
        c.Description,
        c.CoverImageUrl,
        (int)c.PrivacyLevel,
        c.CreatedAt,
        c.UpdatedAt,
        c.PostCollections.Select(pc => pc.PostId).ToList(),
        c.PostCollections.Count,
        c.Version);
}
