using AutomateX.Common;
using AutomateX.WorkflowService.Infrastructure;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace AutomateX.WorkflowService.Controllers;

public sealed record TokenRequest(string Username, string Password);

[ApiController, DevelopmentOnly, AllowAnonymous]
[Route("api/dev/token")]
public sealed class DevTokenController(DevTokenIssuer issuer) : ControllerBase
{
    [HttpPost]
    [ProducesResponseType<IssuedToken>(StatusCodes.Status200OK)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status401Unauthorized)]
    public ActionResult<IssuedToken> Issue(TokenRequest request) =>
        issuer.TryIssue(request.Username, request.Password) is { } token ? token : Unauthorized();
}
