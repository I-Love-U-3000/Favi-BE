using Favi_BE.Common;
using Favi_BE.Interfaces.Services;
using Favi_BE.Models.Dtos;
using Favi_BE.Models.Enums;
using Favi_BE.Modules.ContentDiscovery.Application.Contracts.ReadModels;
using Favi_BE.Modules.ContentDiscovery.Application.Queries.GetArchivedPosts;
using Favi_BE.Modules.ContentDiscovery.Application.Queries.GetExploreFeed;
using Favi_BE.Modules.ContentDiscovery.Application.Queries.GetFeedWithReposts;
using Favi_BE.Modules.ContentDiscovery.Application.Queries.GetGuestFeed;
using Favi_BE.Modules.ContentDiscovery.Application.Queries.GetLatestFeed;
using Favi_BE.Modules.ContentDiscovery.Application.Queries.GetNewsFeed;
using Favi_BE.Modules.ContentDiscovery.Application.Queries.GetPostById;
using Favi_BE.Modules.ContentDiscovery.Application.Queries.GetPostsBatch;
using Favi_BE.Modules.ContentDiscovery.Application.Queries.GetProfilePosts;
using Favi_BE.Modules.ContentDiscovery.Application.Queries.GetRecycleBin;
using Favi_BE.Modules.ContentDiscovery.Application.Queries.GetRepostById;
using Favi_BE.Modules.ContentDiscovery.Application.Queries.GetRepostsByProfile;
using Favi_BE.Modules.ContentPublishing.Application.Commands.AddPostMedia;
using Favi_BE.Modules.ContentPublishing.Application.Commands.ArchivePost;
using Favi_BE.Modules.ContentPublishing.Application.Commands.CreatePost;
using Favi_BE.Modules.ContentPublishing.Application.Commands.DeletePost;
using Favi_BE.Modules.ContentPublishing.Application.Commands.PermanentDeletePost;
using Favi_BE.Modules.ContentPublishing.Application.Commands.RestorePost;
using Favi_BE.Modules.ContentPublishing.Application.Commands.SharePost;
using Favi_BE.Modules.ContentPublishing.Application.Commands.UnsharePost;
using Favi_BE.Modules.ContentPublishing.Application.Commands.UpdatePost;
using Favi_BE.Modules.ContentPublishing.Application.Contracts.WriteModels;
using Favi_BE.Modules.ContentPublishing.Domain;
using Favi_BE.Modules.Engagement.Application.Commands.TogglePostReaction;
using Favi_BE.Modules.Engagement.Application.Queries.GetBatchPostReactions;
using Favi_BE.Modules.Engagement.Application.Queries.GetPostReactions;
using Favi_BE.Modules.Engagement.Application.Queries.GetPostReactors;
using MediatR;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using EngagementReactionType = Favi_BE.Modules.Engagement.Domain.ReactionType;

namespace Favi_BE.Controllers
{
    [ApiController]
    [Route("api/[controller]")]
    public class PostsController : ControllerBase
    {
        private readonly ITagService _tags;
        private readonly ISearchService _search;
        private readonly ICloudinaryService _cloudinary;
        private readonly IMediator _mediator;

        public PostsController(
            ITagService tags,
            ISearchService search,
            ICloudinaryService cloudinary,
            IMediator mediator)
        {
            _tags = tags;
            _search = search;
            _cloudinary = cloudinary;
            _mediator = mediator;
        }

        private Guid? TryGetUserId()
        {
            if (User?.Identity?.IsAuthenticated != true) return null;
            try { return User.GetUserId(); }
            catch { return null; }
        }

        // ======================
        // GET: Chi tiết post
        // ======================
        [HttpGet("{id:guid}")]
        public async Task<ActionResult<PostResponse>> GetById(Guid id)
        {
            var viewerId = TryGetUserId();
            var post = await _mediator.Send(new GetPostByIdQuery(id, viewerId));
            if (post is null)
                return NotFound(new { code = "POST_NOT_FOUND", message = "Bài viết không tồn tại hoặc đã bị xoá." });

            var reactions = await _mediator.Send(new GetPostReactionsQuery(id, viewerId));
            return Ok(MapToPostResponse(post, reactions));
        }

        // ======================
        // POST: Batch lấy danh sách posts theo IDs
        // ======================
        [HttpPost("batch")]
        public async Task<ActionResult<List<PostResponse>>> GetBatch([FromBody] BatchPostsRequest request)
        {
            if (request?.Ids == null || request.Ids.Count == 0)
                return Ok(new List<PostResponse>());

            if (request.Ids.Count > 100)
                return BadRequest(new { code = "BATCH_LIMIT_EXCEEDED", message = "Tối đa 100 bài viết mỗi lượt yêu cầu." });

            var viewerId = TryGetUserId();
            var posts = await _mediator.Send(new GetPostsBatchQuery(request.Ids, viewerId));
            var postMap = posts.ToDictionary(p => p.Id);

            var validIds = request.Ids.Where(id => postMap.ContainsKey(id)).Distinct().ToList();
            var reactionsMap = await _mediator.Send(new GetBatchPostReactionsQuery(validIds, viewerId));

            var responses = request.Ids
                .Where(id => postMap.ContainsKey(id))
                .Select(id => MapToPostResponse(postMap[id], reactionsMap.GetValueOrDefault(id, EmptyReactions)))
                .ToList();

            return Ok(responses);
        }

        // ======================
        // GET: Bài viết theo Profile
        // ======================
        [HttpGet("profile/{profileId:guid}")]
        public async Task<ActionResult<PaginationResult<PostResponse>>> GetByProfile(
            Guid profileId, [FromQuery] int page = 1, [FromQuery] int size = 10, [FromQuery] int? pageSize = null)
        {
            var actualSize = pageSize.HasValue && pageSize.Value > 0 ? pageSize.Value : (size > 0 ? size : 10);
            var viewerId = TryGetUserId();
            try
            {
                var (items, total) = await _mediator.Send(new GetProfilePostsQuery(profileId, viewerId, page, actualSize));
                var responses = new List<PostResponse>();
                foreach (var p in items)
                {
                    var reactions = await _mediator.Send(new GetPostReactionsQuery(p.Id, viewerId));
                    responses.Add(MapToPostResponse(p, reactions));
                }
                return Ok(PaginationResult<PostResponse>.Create(responses, page, actualSize, total));
            }
            catch (KeyNotFoundException)
            {
                return NotFound(new { code = "PROFILE_NOT_FOUND", message = "Hồ sơ không tồn tại." });
            }
        }

        // ======================
        // GET: Feed cá nhân
        // ======================
        [Authorize]
        [HttpGet("feed")]
        public async Task<ActionResult<PaginationResult<PostResponse>>> GetPersonalFeed(
            [FromQuery, System.ComponentModel.DataAnnotations.Range(1, int.MaxValue)] int page = 1,
            [FromQuery, System.ComponentModel.DataAnnotations.Range(1, 100)] int size = 10,
            [FromQuery, System.ComponentModel.DataAnnotations.Range(1, 100)] int? pageSize = null,
            CancellationToken cancellationToken = default)
        {
            var actualSize = pageSize.HasValue && pageSize.Value > 0 ? pageSize.Value : (size > 0 ? size : 10);
            var userId = User.GetUserId();
            var (items, total) = await _mediator.Send(new GetNewsFeedQuery(userId, page, actualSize), cancellationToken);
            var postIds = items.Select(p => p.Id).ToList();
            var reactionsMap = await _mediator.Send(new GetBatchPostReactionsQuery(postIds, userId));
            var responses = items.Select(p => MapToPostResponse(p, reactionsMap.GetValueOrDefault(p.Id, EmptyReactions))).ToList();
            return Ok(PaginationResult<PostResponse>.Create(responses, page, actualSize, total));
        }

        // ======================
        // GET: Feed với Reposts
        // ======================
        [Authorize]
        [HttpGet("feed-with-reposts")]
        public async Task<ActionResult<PaginationResult<FeedItemDto>>> GetFeedWithReposts(
            [FromQuery, System.ComponentModel.DataAnnotations.Range(1, int.MaxValue)] int page = 1,
            [FromQuery, System.ComponentModel.DataAnnotations.Range(1, 100)] int size = 10,
            [FromQuery, System.ComponentModel.DataAnnotations.Range(1, 100)] int? pageSize = null,
            CancellationToken cancellationToken = default)
        {
            var actualSize = pageSize.HasValue && pageSize.Value > 0 ? pageSize.Value : (size > 0 ? size : 10);
            var userId = User.GetUserId();
            var (items, total) = await _mediator.Send(new GetFeedWithRepostsQuery(userId, page, actualSize), cancellationToken);

            var postIds = items
                .Select(i => i.Kind == FeedItemKind.Post ? i.Post?.Id : i.Repost?.OriginalPostId)
                .Where(id => id.HasValue)
                .Select(id => id!.Value)
                .Distinct()
                .ToList();
            var reactionsMap = await _mediator.Send(new GetBatchPostReactionsQuery(postIds, userId));

            var dtos = new List<FeedItemDto>();
            foreach (var item in items)
            {
                if (item.Kind == FeedItemKind.Post && item.Post is not null)
                {
                    var reactions = reactionsMap.GetValueOrDefault(item.Post.Id, EmptyReactions);
                    dtos.Add(new FeedItemDto(FeedItemType.Post, MapToPostResponse(item.Post, reactions), null, item.CreatedAt, item.Post.Reason));
                }
                else if (item.Kind == FeedItemKind.Repost && item.Repost is not null)
                {
                    var repostReactions = reactionsMap.GetValueOrDefault(item.Repost.OriginalPostId, EmptyReactions);
                    dtos.Add(new FeedItemDto(FeedItemType.Repost, null, MapToRepostResponse(item.Repost, repostReactions), item.CreatedAt));
                }
            }

            return Ok(PaginationResult<FeedItemDto>.Create(dtos, page, actualSize, total));
        }

        // ======================
        // GET: Feed cho Guest
        // ======================
        [HttpGet("guest-feed")]
        [AllowAnonymous]
        public async Task<ActionResult<PaginationResult<PostResponse>>> GetGuestFeed(
            [FromQuery] int page = 1, [FromQuery] int size = 10, [FromQuery] int? pageSize = null)
        {
            var actualSize = pageSize.HasValue && pageSize.Value > 0 ? pageSize.Value : (size > 0 ? size : 10);
            var (items, total) = await _mediator.Send(new GetGuestFeedQuery(page, actualSize));
            var postIds = items.Select(p => p.Id).ToList();
            var reactionsMap = await _mediator.Send(new GetBatchPostReactionsQuery(postIds, null));
            var responses = items.Select(p => MapToPostResponse(p, reactionsMap.GetValueOrDefault(p.Id, EmptyReactions))).ToList();
            return Ok(PaginationResult<PostResponse>.Create(responses, page, actualSize, total));
        }

        // ======================
        // GET: Explore
        // ======================
        [Authorize]
        [HttpGet("explore")]
        public async Task<ActionResult<PaginationResult<PostResponse>>> GetExplore(
            [FromQuery] int page = 1, [FromQuery] int size = 10, [FromQuery] int? pageSize = null)
        {
            var actualSize = pageSize.HasValue && pageSize.Value > 0 ? pageSize.Value : (size > 0 ? size : 10);
            var userId = User.GetUserId();
            var (items, total) = await _mediator.Send(new GetExploreFeedQuery(userId, page, actualSize));
            var responses = new List<PostResponse>();
            foreach (var p in items)
            {
                var reactions = await _mediator.Send(new GetPostReactionsQuery(p.Id, userId));
                responses.Add(MapToPostResponse(p, reactions));
            }
            return Ok(PaginationResult<PostResponse>.Create(responses, page, actualSize, total));
        }

        // ======================
        // GET: Latest
        // ======================
        [HttpGet("latest")]
        public async Task<ActionResult<PaginationResult<PostResponse>>> GetLatest(
            [FromQuery] int page = 1, [FromQuery] int size = 10, [FromQuery] int? pageSize = null)
        {
            var actualSize = pageSize.HasValue && pageSize.Value > 0 ? pageSize.Value : (size > 0 ? size : 10);
            var viewerId = TryGetUserId();
            var (items, total) = await _mediator.Send(new GetLatestFeedQuery(page, actualSize));
            var responses = new List<PostResponse>();
            foreach (var p in items)
            {
                var reactions = await _mediator.Send(new GetPostReactionsQuery(p.Id, viewerId));
                responses.Add(MapToPostResponse(p, reactions));
            }
            return Ok(PaginationResult<PostResponse>.Create(responses, page, actualSize, total));
        }

        // ======================
        // GET: Post theo Tag
        // ======================
        [HttpGet("tag/{tagId:guid}")]
        public async Task<ActionResult<PaginationResult<PostResponse>>> GetByTag(
            Guid tagId, [FromQuery] int page = 1, [FromQuery] int size = 10, [FromQuery] int? pageSize = null)
        {
            var actualSize = pageSize.HasValue && pageSize.Value > 0 ? pageSize.Value : (size > 0 ? size : 10);
            var viewerId = TryGetUserId();
            var result = await _tags.GetPostsByTagAsync(tagId, viewerId, page, actualSize);
            return Ok(PaginationResult<PostResponse>.Create(result.Items.ToList(), page, actualSize, result.TotalCount));
        }

        // ======================
        // GET: Related posts
        // ======================
        [HttpGet("{id:guid}/related")]
        public async Task<ActionResult<PaginationResult<PostResponse>>> GetRelated(
            Guid id, [FromQuery] int page = 1, [FromQuery] int size = 10, [FromQuery] int? pageSize = null)
        {
            var actualSize = pageSize.HasValue && pageSize.Value > 0 ? pageSize.Value : (size > 0 ? size : 10);
            var userId = TryGetUserId();
            var post = await _mediator.Send(new GetPostByIdQuery(id, userId));
            if (post is null)
                return NotFound(new { code = "POST_NOT_FOUND", message = "Bài viết không tồn tại hoặc đã bị xoá." });

            var candidateMap = new Dictionary<Guid, (PostResponse Post, double Score)>();
            var sourceTagIds = post.Tags.Select(t => t.Id).ToHashSet();

            // Strategy 1: Candidate posts with shared tags
            if (sourceTagIds.Count > 0)
            {
                foreach (var tagId in sourceTagIds.Take(3))
                {
                    var tagPosts = await _tags.GetPostsByTagAsync(tagId, userId, 1, actualSize);
                    foreach (var p in tagPosts.Items.Where(p => p.Id != id))
                    {
                        var candidateTagIds = p.Tags.Select(t => t.Id).ToHashSet();
                        var intersection = sourceTagIds.Intersect(candidateTagIds).Count();
                        var union = sourceTagIds.Union(candidateTagIds).Count();
                        var jaccard = union > 0 ? (double)intersection / union : 0.0;

                        if (!candidateMap.TryGetValue(p.Id, out var existing) || jaccard * 10.0 > existing.Score)
                        {
                            candidateMap[p.Id] = (p, jaccard * 10.0);
                        }
                    }

                    if (candidateMap.Count >= actualSize * 2) break;
                }
            }

            // Strategy 2: Semantic search only if insufficient candidates from tags
            if (candidateMap.Count < actualSize && !string.IsNullOrEmpty(post.Caption))
            {
                try
                {
                    var semanticResult = await _search.SemanticSearchAsync(
                        new SemanticSearchRequest(post.Caption, 1, actualSize - candidateMap.Count, 20),
                        userId ?? Guid.Empty);

                    foreach (var searchPost in semanticResult.Posts.Where(p => p.Id != id))
                    {
                        if (!candidateMap.ContainsKey(searchPost.Id))
                        {
                            var relatedPost = await _mediator.Send(new GetPostByIdQuery(searchPost.Id, userId));
                            if (relatedPost is not null)
                            {
                                var mapped = MapToPostResponse(relatedPost, EmptyReactions);
                                candidateMap[searchPost.Id] = (mapped, 1.0);
                                if (candidateMap.Count >= actualSize) break;
                            }
                        }
                    }
                }
                catch
                {
                    // Fallback gracefully on semantic search timeout/error
                }
            }

            var ranked = candidateMap.Values
                .OrderByDescending(x => x.Score)
                .Select(x => x.Post)
                .ToList();

            var paginated = ranked
                .Skip((page - 1) * actualSize)
                .Take(actualSize)
                .ToList();

            return Ok(PaginationResult<PostResponse>.Create(paginated, page, actualSize, ranked.Count));
        }

        // ======================
        // POST: Tạo post
        // ======================
        [Authorize]
        [HttpPost]
        public async Task<ActionResult<PostResponse>> Create(
            [FromForm] CreatePostRequest dto, [FromForm] List<IFormFile>? mediaFiles)
        {
            var authorId = User.GetUserId();
            if (string.IsNullOrWhiteSpace(dto.Caption) && (dto.Tags == null || !dto.Tags.Any()))
                return BadRequest(new { code = "EMPTY_POST", message = "Bài viết trống. Cần có caption hoặc ít nhất 1 tag." });

            try
            {
                var uploadedItems = new List<UploadedMediaItem>();
                if (mediaFiles is { Count: > 0 })
                {
                    foreach (var file in mediaFiles)
                    {
                        var uploaded = await _cloudinary.UploadAsyncOrThrow(file, folder: "favi_posts");
                        uploadedItems.Add(new UploadedMediaItem(
                            uploaded.Url, uploaded.ThumbnailUrl, uploaded.PublicId,
                            uploaded.Width, uploaded.Height, uploaded.Format));
                    }
                }

                var result = await _mediator.Send(new CreatePostCommand(
                    AuthorId: authorId,
                    Caption: dto.Caption,
                    Privacy: (PostPrivacy)(int)(dto.PrivacyLevel),
                    LocationName: dto.Location?.Name,
                    LocationFullAddress: dto.Location?.FullAddress,
                    LocationLatitude: dto.Location?.Latitude,
                    LocationLongitude: dto.Location?.Longitude,
                    TagNames: dto.Tags?.ToList(),
                    MediaItems: uploadedItems
                ));

                if (!result.Success)
                    return BadRequest(new { code = result.ErrorCode, message = result.ErrorMessage });

                var created = await _mediator.Send(new GetPostByIdQuery(result.PostId!.Value, authorId));
                if (created is null)
                    return StatusCode(500, new { code = "POST_CREATION_FAILED", message = "Failed to reload created post." });

                var reactions = await _mediator.Send(new GetPostReactionsQuery(result.PostId.Value, authorId));
                return CreatedAtAction(nameof(GetById), new { id = result.PostId }, MapToPostResponse(created, reactions));
            }
            catch (InvalidOperationException ex) when (ex.Message.Contains("Failed to upload"))
            {
                return BadRequest(new { code = "MEDIA_UPLOAD_FAILED", message = ex.Message });
            }
            catch (Exception ex)
            {
                return StatusCode(500, new { code = "POST_CREATION_FAILED", message = "Failed to create post.", details = ex.Message });
            }
        }

        // ======================
        // PUT: Cập nhật caption
        // ======================
        [Authorize]
        [HttpPut("{id:guid}")]
        public async Task<IActionResult> Update(Guid id, UpdatePostRequest dto)
        {
            var requesterId = User.GetUserId();
            var result = await _mediator.Send(new UpdatePostCommand(id, requesterId, dto.Caption, null, dto.Version));
            if (!result.Success)
            {
                if (result.ErrorCode == "CONCURRENCY_CONFLICT")
                    return Conflict(new { code = result.ErrorCode, message = result.ErrorMessage });
                if (result.ErrorCode == "POST_NOT_FOUND")
                    return NotFound(new { code = result.ErrorCode, message = result.ErrorMessage });
                return StatusCode(403, new { code = result.ErrorCode ?? "POST_FORBIDDEN_OR_NOT_FOUND", message = result.ErrorMessage ?? "Không thể chỉnh sửa bài viết." });
            }
            return Ok(new { message = "Đã cập nhật bài viết." });
        }

        // ======================
        // DELETE: Xoá post (soft delete)
        // ======================
        [Authorize]
        [HttpDelete("{id:guid}")]
        public async Task<IActionResult> Delete(Guid id)
        {
            var requesterId = User.GetUserId();
            var result = await _mediator.Send(new DeletePostCommand(id, requesterId));
            return result.Success
                ? Ok(new { message = "Bài viết đã được chuyển vào thùng rác." })
                : StatusCode(403, new { code = result.ErrorCode ?? "POST_FORBIDDEN_OR_NOT_FOUND", message = result.ErrorMessage ?? "Không thể xoá bài viết." });
        }

        // ======================
        // POST: Restore from recycle bin
        // ======================
        [Authorize]
        [HttpPost("{id:guid}/restore")]
        public async Task<IActionResult> Restore(Guid id)
        {
            var requesterId = User.GetUserId();
            var result = await _mediator.Send(new RestorePostCommand(id, requesterId));
            return result.Success
                ? Ok(new { message = "Bài viết đã được khôi phục." })
                : StatusCode(403, new { code = result.ErrorCode ?? "POST_RESTORE_FAILED", message = result.ErrorMessage ?? "Không thể khôi phục bài viết." });
        }

        // ======================
        // DELETE: Permanently delete
        // ======================
        [Authorize]
        [HttpDelete("{id:guid}/permanent")]
        public async Task<IActionResult> PermanentDelete(Guid id)
        {
            var requesterId = User.GetUserId();
            var result = await _mediator.Send(new PermanentDeletePostCommand(id, requesterId));
            return result.Success
                ? Ok(new { message = "Bài viết đã được xoá vĩnh viễn." })
                : StatusCode(403, new { code = result.ErrorCode ?? "POST_PERMANENT_DELETE_FAILED", message = result.ErrorMessage ?? "Không thể xoá vĩnh viễn bài viết." });
        }

        // ======================
        // GET: Recycle bin
        // ======================
        [Authorize]
        [HttpGet("recycle-bin")]
        public async Task<ActionResult<PaginationResult<PostResponse>>> GetRecycleBin(
            [FromQuery] int page = 1, [FromQuery] int size = 10, [FromQuery] int? pageSize = null)
        {
            var actualSize = pageSize.HasValue && pageSize.Value > 0 ? pageSize.Value : (size > 0 ? size : 10);
            var userId = User.GetUserId();
            var (items, total) = await _mediator.Send(new GetRecycleBinQuery(userId, page, actualSize));
            var responses = new List<PostResponse>();
            foreach (var p in items)
            {
                var reactions = await _mediator.Send(new GetPostReactionsQuery(p.Id, userId));
                responses.Add(MapToPostResponse(p, reactions));
            }
            return Ok(PaginationResult<PostResponse>.Create(responses, page, actualSize, total));
        }

        // ======================
        // POST: Archive
        // ======================
        [Authorize]
        [HttpPost("{id:guid}/archive")]
        public async Task<IActionResult> Archive(Guid id)
        {
            var requesterId = User.GetUserId();
            var result = await _mediator.Send(new ArchivePostCommand(id, requesterId, true));
            return result.Success
                ? Ok(new { message = "Bài viết đã được lưu trữ." })
                : StatusCode(403, new { code = result.ErrorCode ?? "POST_ARCHIVE_FAILED", message = result.ErrorMessage ?? "Không thể lưu trữ bài viết." });
        }

        // ======================
        // POST: Unarchive
        // ======================
        [Authorize]
        [HttpPost("{id:guid}/unarchive")]
        public async Task<IActionResult> Unarchive(Guid id)
        {
            var requesterId = User.GetUserId();
            var result = await _mediator.Send(new ArchivePostCommand(id, requesterId, false));
            return result.Success
                ? Ok(new { message = "Bài viết đã được bỏ lưu trữ." })
                : StatusCode(403, new { code = result.ErrorCode ?? "POST_UNARCHIVE_FAILED", message = result.ErrorMessage ?? "Không thể bỏ lưu trữ bài viết." });
        }

        // ======================
        // GET: Archived posts
        // ======================
        [Authorize]
        [HttpGet("archived")]
        public async Task<ActionResult<PaginationResult<PostResponse>>> GetArchived(
            [FromQuery] int page = 1, [FromQuery] int size = 10, [FromQuery] int? pageSize = null)
        {
            var actualSize = pageSize.HasValue && pageSize.Value > 0 ? pageSize.Value : (size > 0 ? size : 10);
            var userId = User.GetUserId();
            var (items, total) = await _mediator.Send(new GetArchivedPostsQuery(userId, page, actualSize));
            var responses = new List<PostResponse>();
            foreach (var p in items)
            {
                var reactions = await _mediator.Send(new GetPostReactionsQuery(p.Id, userId));
                responses.Add(MapToPostResponse(p, reactions));
            }
            return Ok(PaginationResult<PostResponse>.Create(responses, page, actualSize, total));
        }

        // ======================
        // POST: Upload Media
        // ======================
        [Authorize]
        [HttpPost("{id:guid}/media")]
        public async Task<ActionResult<IEnumerable<PostMediaResponse>>> UploadMedia(
            Guid id, [FromForm] List<IFormFile> files)
        {
            if (files == null || files.Count == 0)
                return BadRequest(new { code = "NO_FILE", message = "Không có file nào được gửi." });

            var requesterId = User.GetUserId();
            var post = await _mediator.Send(new GetPostByIdQuery(id, requesterId));
            if (post is null)
                return NotFound(new { code = "POST_NOT_FOUND", message = "Bài viết không tồn tại." });

            if (post.AuthorProfileId != requesterId)
                return StatusCode(403, new { code = "NOT_OWNER", message = "Chỉ chủ bài viết mới được upload media." });

            var uploadedItems = new List<UploadedMediaItem>();
            var mediaResponses = new List<PostMediaResponse>();

            foreach (var file in files)
            {
                var uploaded = await _cloudinary.UploadAsyncOrThrow(file, folder: "favi_posts");
                uploadedItems.Add(new UploadedMediaItem(
                    uploaded.Url, uploaded.ThumbnailUrl, uploaded.PublicId,
                    uploaded.Width, uploaded.Height, uploaded.Format));
                mediaResponses.Add(new PostMediaResponse(
                    Guid.NewGuid(), id, uploaded.Url, uploaded.PublicId,
                    uploaded.Width, uploaded.Height, uploaded.Format,
                    post.Medias.Count + mediaResponses.Count,
                    uploaded.ThumbnailUrl));
            }

            var result = await _mediator.Send(new AddPostMediaCommand(id, requesterId, uploadedItems));
            if (!result.Success)
                return BadRequest(new { code = result.ErrorCode, message = result.ErrorMessage });

            return Ok(mediaResponses);
        }

        // ======================
        // POST: Toggle Reaction
        // ======================
        [Authorize]
        [HttpPost("{id:guid}/reactions")]
        public async Task<ActionResult> ToggleReaction(Guid id, [FromQuery] string type)
        {
            var userId = User.GetUserId();

            if (!Enum.TryParse<ReactionType>(type, true, out var legacyType))
                return BadRequest(new { code = "INVALID_REACTION_TYPE", message = $"Giá trị reaction '{type}' không hợp lệ." });

            var result = await _mediator.Send(new TogglePostReactionCommand(
                id, userId, (EngagementReactionType)(int)legacyType));

            if (!result.IsSuccess)
                return NotFound(new { code = result.ErrorCode, message = result.ErrorMessage });

            if (result.Removed)
                return Ok(new { removed = true, message = "Reaction đã được gỡ." });

            return Ok(new { type = result.Type!.ToString(), message = "Reaction đã được cập nhật." });
        }

        // ======================
        // GET: Reactors
        // ======================
        [Authorize]
        [HttpGet("{id:guid}/reactors")]
        public async Task<ActionResult<PaginationResult<PostReactorResponse>>> GetReactors(
            Guid id, [FromQuery] int page = 1, [FromQuery] int size = 10, [FromQuery] int? pageSize = null)
        {
            var actualSize = pageSize.HasValue && pageSize.Value > 0 ? pageSize.Value : (size > 0 ? size : 10);
            var reactors = await _mediator.Send(new GetPostReactorsQuery(id));
            var dtos = reactors.Select(r => new PostReactorResponse(
                r.ProfileId,
                r.Username,
                r.DisplayName,
                r.AvatarUrl,
                (ReactionType)(int)r.ReactionType,
                r.ReactedAt)).ToList();

            var paginated = dtos.Skip((page - 1) * actualSize).Take(actualSize).ToList();
            return Ok(PaginationResult<PostReactorResponse>.Create(paginated, page, actualSize, dtos.Count));
        }

        // ======================
        // POST: Share/Repost
        // ======================
        [Authorize]
        [HttpPost("{id:guid}/share")]
        public async Task<ActionResult<RepostResponse>> SharePost(Guid id, [FromBody] CreateRepostRequest dto)
        {
            var userId = User.GetUserId();

            var postExists = await _mediator.Send(new GetPostByIdQuery(id, userId));
            if (postExists is null)
                return NotFound(new { code = "POST_NOT_FOUND", message = "Bài viết không tồn tại." });

            var result = await _mediator.Send(new SharePostCommand(id, userId, dto.Caption));
            if (!result.Success)
                return StatusCode(403, new { code = result.ErrorCode, message = result.ErrorMessage ?? "Không thể chia sẻ bài viết này." });

            var repost = await _mediator.Send(new GetRepostByIdQuery(result.RepostId!.Value, userId));
            if (repost is null)
                return StatusCode(500, new { code = "REPOST_LOAD_FAILED", message = "Failed to reload repost." });

            var reactions = await _mediator.Send(new GetPostReactionsQuery(repost.OriginalPostId, userId));
            return Ok(MapToRepostResponse(repost, reactions));
        }

        // ======================
        // DELETE: Unshare
        // ======================
        [Authorize]
        [HttpDelete("{id:guid}/share")]
        public async Task<IActionResult> UnsharePost(Guid id)
        {
            var userId = User.GetUserId();
            var result = await _mediator.Send(new UnsharePostCommand(id, userId));
            return result.Success
                ? Ok(new { message = "Đã bỏ chia sẻ bài viết." })
                : NotFound(new { code = result.ErrorCode, message = result.ErrorMessage ?? "Bạn chưa chia sẻ bài viết này." });
        }

        // ======================
        // GET: Get reposts by profile
        // ======================
        [HttpGet("profile/{profileId:guid}/shares")]
        public async Task<ActionResult<PaginationResult<RepostResponse>>> GetProfileShares(
            Guid profileId, [FromQuery] int page = 1, [FromQuery] int size = 10, [FromQuery] int? pageSize = null)
        {
            var actualSize = pageSize.HasValue && pageSize.Value > 0 ? pageSize.Value : (size > 0 ? size : 10);
            var currentUserId = TryGetUserId();
            var (items, total) = await _mediator.Send(new GetRepostsByProfileQuery(profileId, currentUserId, page, actualSize));
            var responses = new List<RepostResponse>();
            foreach (var r in items)
            {
                var reactions = await _mediator.Send(new GetPostReactionsQuery(r.OriginalPostId, currentUserId));
                responses.Add(MapToRepostResponse(r, reactions));
            }
            return Ok(PaginationResult<RepostResponse>.Create(responses, page, actualSize, total));
        }

        // ======================
        // GET: Get repost by ID
        // ======================
        [HttpGet("shares/{repostId:guid}")]
        public async Task<ActionResult<RepostResponse>> GetRepost(Guid repostId)
        {
            var currentUserId = TryGetUserId();
            var repost = await _mediator.Send(new GetRepostByIdQuery(repostId, currentUserId));
            if (repost is null)
                return NotFound(new { code = "REPOST_NOT_FOUND", message = "Bài chia sẻ không tồn tại." });

            var reactions = await _mediator.Send(new GetPostReactionsQuery(repost.OriginalPostId, currentUserId));
            return Ok(MapToRepostResponse(repost, reactions));
        }

        // ── Mappers ──────────────────────────────────────────────────────────

        private static readonly Favi_BE.Modules.Engagement.Application.Contracts.ReadModels.ReactionSummaryQueryDto EmptyReactions =
            new(0, new Dictionary<EngagementReactionType, int>(), null);

        private static PostResponse MapToPostResponse(PostReadModel post,
            Favi_BE.Modules.Engagement.Application.Contracts.ReadModels.ReactionSummaryQueryDto reactions)
        {
            var byType = reactions.ByType.ToDictionary(
                kvp => (ReactionType)(int)kvp.Key,
                kvp => kvp.Value);
            ReactionType? current = reactions.CurrentUserReaction is { } t ? (ReactionType)(int)t : null;

            return new PostResponse(
                post.Id,
                post.AuthorProfileId,
                post.Caption,
                post.CreatedAt,
                post.UpdatedAt,
                (PrivacyLevel)post.Privacy,
                post.Medias.Select(m => new PostMediaResponse(
                    m.Id, m.PostId, m.Url, m.PublicId ?? string.Empty,
                    m.Width, m.Height, m.Format ?? string.Empty, m.Position, m.ThumbnailUrl)),
                post.Tags.Select(t => new TagDto(t.Id, t.Name)),
                new ReactionSummaryDto(reactions.Total, byType, current),
                post.CommentsCount,
                post.Location is not null
                    ? new LocationDto(post.Location.Name, post.Location.FullAddress, post.Location.Latitude, post.Location.Longitude)
                    : null,
                post.IsNSFW,
                post.Version,
                post.AuthorUsername,
                post.AuthorDisplayName,
                post.AuthorAvatarUrl, post.Reason, post.RepostsCount);
        }

        private static RepostResponse MapToRepostResponse(
            RepostReadModel repost,
            Favi_BE.Modules.Engagement.Application.Contracts.ReadModels.ReactionSummaryQueryDto reactions)
        {
            var byType = reactions.ByType.ToDictionary(
                kvp => (ReactionType)(int)kvp.Key,
                kvp => kvp.Value);
            ReactionType? current = reactions.CurrentUserReaction is { } t ? (ReactionType)(int)t : null;

            return new RepostResponse(
                repost.Id,
                repost.ProfileId,
                repost.Username,
                repost.DisplayName,
                repost.AvatarUrl,
                repost.OriginalPostId,
                repost.OriginalCaption,
                repost.OriginalAuthorProfileId,
                repost.OriginalAuthorUsername,
                repost.OriginalAuthorDisplayName,
                repost.OriginalAuthorAvatarUrl,
                repost.OriginalPostMedias.Select(m => new PostMediaResponse(
                    m.Id, m.PostId, m.Url, m.PublicId ?? string.Empty,
                    m.Width, m.Height, m.Format ?? string.Empty, m.Position, m.ThumbnailUrl)),
                repost.Caption,
                repost.CreatedAt,
                repost.UpdatedAt,
                repost.CommentsCount,
                new ReactionSummaryDto(reactions.Total, byType, current),
                repost.RepostsCount,
                repost.IsRepostedByCurrentUser);
        }
    }
}
