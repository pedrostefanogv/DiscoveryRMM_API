using Discovery.Api.Filters;
using Discovery.Core.Cqrs.ApiTokens.Commands;
using Discovery.Core.Cqrs.ApiTokens.Queries;
using Discovery.Core.Enums.Identity;
using Mediator;
using Microsoft.AspNetCore.Mvc;

using Discovery.Api;

namespace Discovery.Api.Controllers;

[ApiController]
[Route("api/v{version:apiVersion}/api-tokens")]
public class ApiTokensController(IMediator mediator) : ControllerBase
{
    [HttpGet]
    [RequirePermission(ResourceType.Users, ActionType.View, ScopeSource.Global)]
    public async Task<IActionResult> GetAll([FromQuery] Guid userId)
    {
        var result = await mediator.Send(new ListApiTokensQuery(userId));
        return result.ToActionResult();
    }

    [HttpPost]
    [RequirePermission(ResourceType.Users, ActionType.Create, ScopeSource.Global)]
    public async Task<IActionResult> Create([FromBody] CreateApiTokenCommand cmd)
    {
        var result = await mediator.Send(cmd);
        return result.Match<IActionResult>(success: dto => Created("", dto), failure: errors => BadRequest(new { errors = errors.Select(e => new { e.Code, e.Message, e.Field }) }));
    }

    [HttpDelete("{id:guid}")]
    [RequirePermission(ResourceType.Users, ActionType.Delete, ScopeSource.Global)]
    public async Task<IActionResult> Revoke(Guid id, [FromQuery] Guid userId)
    {
        var result = await mediator.Send(new RevokeApiTokenCommand(id, userId));
        return result.Match<IActionResult>(success: _ => NoContent(), failure: errors => BadRequest(new { errors = errors.Select(e => new { e.Code, e.Message }) }));
    }
}
