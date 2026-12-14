using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using ByggepladsSafety.Api.Data;
using ByggepladsSafety.Api.Services;
using Microsoft.AspNetCore.Authentication;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace ByggepladsSafety.Api.Authentication;

public sealed class OperatorKeyAuthenticationHandler : AuthenticationHandler<AuthenticationSchemeOptions>
{
    private readonly IConfiguration configuration;
    private readonly TotpPinService totpPinService;

    public OperatorKeyAuthenticationHandler(
        IOptionsMonitor<AuthenticationSchemeOptions> options,
        ILoggerFactory logger,
        UrlEncoder encoder,
        IConfiguration configuration,
        TotpPinService totpPinService)
        : base(options, logger, encoder)
    {
        this.configuration = configuration;
        this.totpPinService = totpPinService;
    }

    protected override async Task<AuthenticateResult> HandleAuthenticateAsync()
    {
        if (Request.Headers.TryGetValue("X-Operator-Key", out var operatorKeys))
        {
            var expected = configuration["Security:OperatorApiKey"];
            if (!string.IsNullOrWhiteSpace(expected)
                && operatorKeys.Count == 1
                && CryptographicOperations.FixedTimeEquals(
                    Encoding.UTF8.GetBytes(operatorKeys[0]!),
                    Encoding.UTF8.GetBytes(expected)))
            {
                return AuthenticateResult.Success(CreateTicket("Operator"));
            }
        }

        if ((Request.Path.StartsWithSegments("/api/incidents") || Request.Path.StartsWithSegments("/api/shifts"))
            && Request.Method.Equals(HttpMethods.Post, StringComparison.OrdinalIgnoreCase))
        {
            if (Request.Headers.TryGetValue("X-Worker-Pin", out var workerPins)
                && workerPins.Count == 1
                && !string.IsNullOrWhiteSpace(workerPins[0])
                && totpPinService.IsValid(workerPins[0]!, DateTimeOffset.UtcNow))
            {
                return AuthenticateResult.Success(CreateTicket("Worker"));
            }

            if (Request.Headers.TryGetValue("X-Shift-Id", out var shiftIds)
                && shiftIds.Count == 1
                && Guid.TryParse(shiftIds[0], out var shiftId))
            {
                var db = Context.RequestServices.GetRequiredService<AppDbContext>();
                var hasActiveShift = await db.Shifts
                    .AsNoTracking()
                    .AnyAsync(
                        shift => shift.Id == shiftId && shift.CheckOutTime == null,
                        Context.RequestAborted);
                if (hasActiveShift)
                {
                    return AuthenticateResult.Success(CreateTicket("Worker"));
                }
            }
        }

        return AuthenticateResult.Fail("Operator or worker authorization is required.");
    }

    private AuthenticationTicket CreateTicket(string role)
    {
        var identity = new ClaimsIdentity(
            [new Claim(ClaimTypes.Role, role)],
            Scheme.Name);
        return new AuthenticationTicket(new ClaimsPrincipal(identity), Scheme.Name);
    }
}
