using System.Security.Claims;
using System.Security.Cryptography;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;

namespace Lab.Tests;

/// Tokens signed with a key only the tests know. LabFactory makes each app trust it instead of Keycloak's keys.
public static class TestTokens
{
    public const string Issuer = "http://localhost:8117/realms/lab";
    public const string Sam = "ffa9fbec-0a71-4336-8f05-a0ddeb5b03c1";

    public static readonly RsaSecurityKey Key = new(RSA.Create(2048)) { KeyId = "test-key" };

    public static string Make(
        string audience,
        string azp = "payments-web",
        string sub = Sam,
        string? org = "acme",
        DateTime? expires = null,
        string[]? groups = null,
        IDictionary<string, object>? claims = null)
    {
        var now = DateTime.UtcNow;
        var exp = expires ?? now.AddMinutes(5);
        var extra = new Dictionary<string, object>(claims ?? new Dictionary<string, object>());
        if (groups != null) extra["groups"] = groups;
        return new JsonWebTokenHandler().CreateToken(new SecurityTokenDescriptor
        {
            Issuer = Issuer,
            Audience = extra.ContainsKey("aud") ? null : audience, // an "aud" claim given by the test wins (several audiences)
            IssuedAt = exp.AddMinutes(-5),
            NotBefore = exp.AddMinutes(-5),
            Expires = exp,
            Subject = new ClaimsIdentity(org == null
                ? [new Claim("sub", sub), new Claim("azp", azp)]
                : [new Claim("sub", sub), new Claim("azp", azp), new Claim("org", org)]),
            // Keycloak writes groups as a JSON array, even with one group.
            Claims = extra.Count == 0 ? null : extra,
            SigningCredentials = new SigningCredentials(Key, SecurityAlgorithms.RsaSha256),
        });
    }
}
