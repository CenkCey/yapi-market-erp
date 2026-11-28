using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;
using YapiMarket.Application.Auth;

namespace YapiMarket.Api.Auth;

/// <summary>
/// <see cref="IAccessTokenIssuer"/> (ADR-038 D2): HS256 with the active key's <c>kid</c>, <c>typ=at+jwt</c>, claims
/// iss, aud, sub, sid, jti, iat, nbf, exp. No roles, permissions or PII. Pure CPU work.
/// </summary>
public sealed class JwtAccessTokenIssuer(JwtSettings settings, JwtKeyRing keys, AuthSessionOptions options) : IAccessTokenIssuer
{
    private readonly JsonWebTokenHandler _handler = new() { SetDefaultTimesOnTokenCreation = false };

    public IssuedAccessToken Issue(Guid userId, Guid sessionId, DateTimeOffset issuedAt)
    {
        // JWT times are whole seconds; expose exactly what the token says.
        var iat = DateTimeOffset.FromUnixTimeSeconds(issuedAt.ToUnixTimeSeconds());
        var exp = iat + options.AccessTokenLifetime;

        var descriptor = new SecurityTokenDescriptor
        {
            Issuer = settings.Issuer,
            Audience = settings.Audience,
            TokenType = AuthConstants.AccessTokenType,
            IssuedAt = iat.UtcDateTime,
            NotBefore = iat.UtcDateTime,
            Expires = exp.UtcDateTime,
            Claims = new Dictionary<string, object>
            {
                [AuthConstants.SubjectClaim] = userId.ToString("D"),
                [AuthConstants.SessionClaim] = sessionId.ToString("D"),
                [AuthConstants.JwtIdClaim] = Guid.NewGuid().ToString("D"),
            },
            SigningCredentials = new SigningCredentials(keys.Active, SecurityAlgorithms.HmacSha256),
        };

        return new IssuedAccessToken(_handler.CreateToken(descriptor), exp);
    }
}
