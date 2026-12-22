using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.WebUtilities;

namespace Lab.Bff;

public static class Pkce
{
    /// RFC 7636 4.1: a random secret kept by the client. 32 random bytes give 43 base64url characters.
    public static string NewVerifier() => WebEncoders.Base64UrlEncode(RandomNumberGenerator.GetBytes(32));

    /// RFC 7636 4.2: the challenge is BASE64URL(SHA256(verifier)), no padding. Only this hash goes in the browser.
    public static string Challenge(string verifier) =>
        WebEncoders.Base64UrlEncode(SHA256.HashData(Encoding.ASCII.GetBytes(verifier)));
}
