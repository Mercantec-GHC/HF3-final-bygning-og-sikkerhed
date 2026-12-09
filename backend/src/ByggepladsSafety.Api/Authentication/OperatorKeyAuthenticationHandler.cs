using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using ByggepladsSafety.Api.Services;
using Microsoft.AspNetCore.Authentication;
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

    protected override Task<AuthenticateResult> HandleAuthenticateAsync()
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
                return Task.FromResult(AuthenticateResult.Success(CreateTicket("Operator")));
            }
        }

        if (Request.Path.StartsWithSegments("/api/incidents")
            && Request.Method.Equals(HttpMethods.Post, StringComparison.OrdinalIgnoreCase)
            && Request.Headers.TryGetValue("X-Worker-Pin", out var workerPins)
            && workerPins.Count == 1
            && totpPinService.IsValid(workerPins[0]!, DateTimeOffset.UtcNow))
        {
            return Task.FromResult(AuthenticateResult.Success(CreateTicket("Worker")));
        }

        return Task.FromResult(AuthenticateResult.Fail("Operator or worker authorization is required."));
    }

    private AuthenticationTicket CreateTicket(string role)
    {
        var identity = new ClaimsIdentity(
            [new Claim(ClaimTypes.Role, role)],
            Scheme.Name);
        return new AuthenticationTicket(new ClaimsPrincipal(identity), Scheme.Name);
    }
}
