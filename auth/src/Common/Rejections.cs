using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.IdentityModel.Tokens;

namespace Lab.Common;

/// A 401 is answered by the service itself, and it logs why, so the page can show the reason next to the call.
public static class Rejections
{
    public static JwtBearerEvents Logged(string where) => new()
    {
        OnChallenge = context =>
        {
            var log = context.HttpContext.RequestServices.GetRequiredService<ILogger<JwtBearerEvents>>();
            log.LogWarning("401 at the {Where}: {Reason}", where, Reason(context.AuthenticateFailure));
            return Task.CompletedTask;
        },
    };

    public static string Reason(Exception? failure) => failure switch
    {
        null => "no token",
        SecurityTokenInvalidSignatureException => "bad signature", // includes "signed by a key we do not know"
        SecurityTokenExpiredException => "expired",
        SecurityTokenInvalidAudienceException => "wrong audience",
        _ => $"invalid token ({failure.GetType().Name})",
    };
}
