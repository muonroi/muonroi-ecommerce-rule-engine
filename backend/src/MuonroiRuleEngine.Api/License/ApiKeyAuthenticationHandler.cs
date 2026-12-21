using System.Security.Claims;
using System.Text.Encodings.Web;
using Microsoft.AspNetCore.Authentication;
using Microsoft.Extensions.Options;

namespace MuonroiRuleEngine.Api.License;

/// <summary>
/// Minimal ApiKey authentication scheme so licensed .Web controllers
/// ([Authorize]) are protected by the same X-Api-Key as admin endpoints.
/// When no ApiKey is configured, authentication always fails (401) —
/// licensed surfaces are never silently anonymous.
/// </summary>
public sealed class ApiKeyAuthenticationHandler(
    IOptionsMonitor<AuthenticationSchemeOptions> options,
    ILoggerFactory logger, UrlEncoder encoder, IConfiguration configuration)
    : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
{
    public const string SchemeName = "ApiKey";

    protected override Task<AuthenticateResult> HandleAuthenticateAsync()
    {
        string? configured = configuration["ApiKey"];
        string? provided = Request.Headers["X-Api-Key"];
        if (string.IsNullOrWhiteSpace(configured) ||
            !string.Equals(provided, configured, StringComparison.Ordinal))
            return Task.FromResult(AuthenticateResult.Fail("Missing or invalid X-Api-Key."));
        var identity = new ClaimsIdentity(
            [new Claim(ClaimTypes.Name, "api-key-user"), new Claim(ClaimTypes.Role, "Admin")],
            SchemeName);
        var ticket = new AuthenticationTicket(new ClaimsPrincipal(identity), SchemeName);
        return Task.FromResult(AuthenticateResult.Success(ticket));
    }
}
