using Favi_BE.Common;
using Favi_BE.Modules.ContentDiscovery.Application.Contracts;
using MediatR;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace Favi_BE.Controllers;

[ApiController]
[Authorize]
[TasteInput]
[Route("api/taste")]
public sealed class TasteProfileController(IMediator mediator) : ControllerBase
{
    public sealed record PatchRequest(string? Label, bool? Locked);
    public sealed record ImagesRequest(Guid[]? PostIds);
    public sealed record KeywordRequest(string? Text);

    [HttpGet("profile")]
    public Task<IActionResult> Profile(CancellationToken ct)
        => Execute(async () => await mediator.Send(new TasteProfileQuery(User.GetUserId()), ct), ct);

    [HttpDelete("clusters/{id}")]
    [Consumes("application/json")]
    public Task<IActionResult> Delete(Guid id, CancellationToken ct)
        => Edit(new(User.GetUserId(), TasteEdit.Delete, id), ct);

    [HttpPatch("clusters/{id}")]
    public Task<IActionResult> Patch(Guid id, PatchRequest request, CancellationToken ct)
        => Edit(new(User.GetUserId(), TasteEdit.Patch, id, request.Label, request.Locked), ct);

    [HttpPost("clusters/from-images")]
    public Task<IActionResult> Images(ImagesRequest request, CancellationToken ct)
        => Edit(new(User.GetUserId(), TasteEdit.Images, PostIds: request.PostIds), ct);

    [HttpPost("clusters/{id}/images")]
    public Task<IActionResult> AddImages(Guid id, ImagesRequest request, CancellationToken ct)
        => Edit(new(User.GetUserId(), TasteEdit.AddImages, id, PostIds: request.PostIds), ct);

    [HttpPost("clusters/match")]
    public Task<IActionResult> Match(ImagesRequest request, CancellationToken ct)
        => Execute(async () => await mediator.Send(new TasteMatchQuery(User.GetUserId(), request.PostIds), ct), ct);

    [HttpPost("clusters/from-keyword")]
    public Task<IActionResult> Keyword(KeywordRequest request, CancellationToken ct)
        => Edit(new(User.GetUserId(), TasteEdit.Keyword, Text: request.Text), ct);

    private Task<IActionResult> Edit(EditTasteCommand command, CancellationToken ct)
        => Execute(async () => {
            var profile = await mediator.Send(command, ct);
            return TasteProfileView.From(profile);
        }, ct);

    private ObjectResult Error(int status, string code, string message)
        => StatusCode(status, new { statusCode = status, code, message });

    private async Task<IActionResult> Execute(Func<Task<object>> action, CancellationToken ct)
    {
        try { return Ok(await action()); }
        catch (TasteEditException e) { return Error(e.StatusCode, e.Code, e.Message); }
        catch (DbUpdateConcurrencyException)
        { return Error(409, "CONCURRENCY_CONFLICT", "Gu đã thay đổi ở phiên khác. Vui lòng tải lại."); }
        catch (DbUpdateException e) when (e.InnerException is PostgresException { SqlState: "23505" })
        { return Error(409, "CONCURRENCY_CONFLICT", "Gu đã thay đổi ở phiên khác. Vui lòng tải lại."); }
        catch (HttpRequestException)
        { return Error(503, "TASTE_UNAVAILABLE", "Dịch vụ gu tạm thời không khả dụng."); }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        { return Error(503, "TASTE_UNAVAILABLE", "Dịch vụ gu tạm thời không khả dụng."); }
    }
}

// Run before ApiController's automatic model-state response to retain the document/08 envelope.
public sealed class TasteInputAttribute : ActionFilterAttribute
{
    public TasteInputAttribute() => Order = -3000;
    public override void OnActionExecuting(ActionExecutingContext context)
    {
        if (!context.ModelState.IsValid)
            context.Result = new BadRequestObjectResult(new { statusCode = 400, code = "INVALID_TASTE_INPUT",
                message = "Dữ liệu sửa gu không hợp lệ." });
    }
}
