using ByggepladsSafety.Api.Services;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Options;

namespace ByggepladsSafety.Api.Controllers;

[ApiController]
[Route("api/push")]
public sealed class PushController : ControllerBase
{
    private readonly WebPushOptions options;

    public PushController(IOptions<WebPushOptions> options)
    {
        this.options = options.Value;
    }

    [HttpGet("public-key")]
    public ActionResult<PushPublicKeyResponse> GetPublicKey()
    {
        if (string.IsNullOrWhiteSpace(options.PublicKey))
        {
            return Problem(
                title: "Web Push is not configured",
                detail: "Configure WebPush:PublicKey before subscribing a device.",
                statusCode: StatusCodes.Status503ServiceUnavailable);
        }

        return Ok(new PushPublicKeyResponse(options.PublicKey));
    }
}

public sealed record PushPublicKeyResponse(string PublicKey);
