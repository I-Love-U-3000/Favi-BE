using Favi_BE.Common;
using Favi_BE.Modules.ContentDiscovery.Application.Onboarding;
using MediatR;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using StackExchange.Redis;

namespace Favi_BE.Controllers;

[ApiController]
[Authorize]
[Route("api/taste")]
public sealed class TasteOnboardingController(IMediator mediator) : ControllerBase
{
    public sealed record OnboardingRequest(Guid[]? PostIds);

    [HttpGet("onboarding-grid")]
    public async Task<IActionResult> Grid(CancellationToken ct)
    {
        try { return Ok(await mediator.Send(new OnboardingGridQuery(), ct)); }
        catch (HttpRequestException) { return StatusCode(503, new { code = "ONBOARDING_UNAVAILABLE" }); }
        catch (RedisException) { return StatusCode(503, new { code = "ONBOARDING_UNAVAILABLE" }); }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        { return StatusCode(503, new { code = "ONBOARDING_UNAVAILABLE" }); }
    }

    [HttpGet("onboarding-status")]
    public async Task<IActionResult> Status(CancellationToken ct)
        => Ok(new { completed = await mediator.Send(new OnboardingStatusQuery(User.GetUserId()), ct) });

    [HttpPost("onboarding")]
    public async Task<IActionResult> Submit(OnboardingRequest request, CancellationToken ct)
    {
        try
        {
            var profile = await mediator.Send(new SubmitOnboardingCommand(User.GetUserId(), request.PostIds), ct);
            return Ok(Favi_BE.Modules.ContentDiscovery.Application.Contracts.TasteProfileView.From(profile));
        }
        catch (ArgumentException) { return BadRequest(new { code = "INVALID_ONBOARDING_SELECTION" }); }
        catch (DbUpdateConcurrencyException) { return Conflict(new { code = "CONCURRENCY_CONFLICT" }); }
        catch (DbUpdateException e) when (e.InnerException is PostgresException { SqlState: "23505" })
        { return Conflict(new { code = "CONCURRENCY_CONFLICT" }); }
        catch (HttpRequestException) { return StatusCode(503, new { code = "ONBOARDING_UNAVAILABLE" }); }
        catch (RedisException) { return StatusCode(503, new { code = "ONBOARDING_UNAVAILABLE" }); }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        { return StatusCode(503, new { code = "ONBOARDING_UNAVAILABLE" }); }
    }
}
