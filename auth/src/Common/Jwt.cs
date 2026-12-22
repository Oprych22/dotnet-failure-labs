using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.Extensions.DependencyInjection;

namespace Lab.Common;

public static class Jwt
{
    public const string Issuer = "http://localhost:8117/realms/lab";

    /// Every service checks tokens the same way: Keycloak's keys, its issuer, and the one audience this service
    /// accepts (the gateway accepts payments-api, the API behind it).
    public static AuthenticationBuilder AddLabJwt(this IServiceCollection services, string audience,
        Action<JwtBearerOptions>? more = null)
    {
        var auth = services.AddAuthentication(JwtBearerDefaults.AuthenticationScheme);
        auth.AddJwtBearer(o =>
        {
            // Keys come from Keycloak inside the lab network; the issuer in the token is the address people use.
            o.MetadataAddress = "http://keycloak:8080/realms/lab/.well-known/openid-configuration";
            o.RequireHttpsMetadata = false; // a lab on a home network; never in production
            o.MapInboundClaims = false;     // keep "sub", "azp", "org" as Keycloak wrote them
            o.TokenValidationParameters.ValidIssuer = Issuer;
            o.TokenValidationParameters.ValidAudience = audience;
            o.TokenValidationParameters.ClockSkew = TimeSpan.FromSeconds(5); // the default is 5 minutes
            more?.Invoke(o);
        });
        services.AddAuthorization();
        return auth;
    }
}
