using YapiMarket.Application.Auth;
using YapiMarket.Infrastructure.Identity;

namespace YapiMarket.Api.Auth;

/// <summary>
/// <see cref="ISecurityEventLog"/> over <see cref="ILogger"/> (ADR-038 D15): structured fields with stable EventIds. The event type has
/// no secret-capable members (no password, token, hash, cookie, header, body, user name); only the user id, a short one-way reference of the session id (never the raw sid, which is a credential component), enums and the client IP are logged.
/// </summary>
public sealed class LoggerSecurityEventLog(ILogger<LoggerSecurityEventLog> logger) : ISecurityEventLog
{
    private const int BaseEventId = 5000;

    public void Write(SecurityEvent e)
    {
        try
        {
            var id = new EventId(BaseEventId + (int)e.Type, "Security." + e.Type);
            var level = e.Type switch
            {
                SecurityEventType.LoginSucceeded or SecurityEventType.TokenRefreshed or SecurityEventType.SessionRevoked => LogLevel.Information,
                SecurityEventType.RefreshTokenReuseDetected or SecurityEventType.AccountLockedOut
                    or SecurityEventType.CsrfRejected or SecurityEventType.RateLimitRejected => LogLevel.Warning,
                _ => LogLevel.Information,
            };

            logger.Log(
                level,
                id,
                "Security event {SecurityEventType} user={UserId} session={SessionRef} channel={Channel} reason={RevocationReason} ip={ClientIp} op={Operation} at={OccurredAt:O}",
                e.Type, e.UserId, e.SessionId is { } sid ? SessionIdLogHash.Short(sid) : null, e.Channel, e.RevocationReason, e.ClientIp, e.Operation, e.OccurredAt);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // Logging must never fail a request (port contract).
        }
    }
}

/// <summary>Builds and writes the security events the Api itself raises (CSRF and rate-limit rejections). Carries ids and fixed enums only.</summary>
public static class ApiSecurityEvents
{
    /// <summary>The contract operation of the matched endpoint (from routing metadata), or null for unknown routes. Never derived from request text.</summary>
    public static SecurityOperation? OperationOf(HttpContext context)
    {
        var name = context.GetEndpoint()?.Metadata.GetMetadata<Microsoft.AspNetCore.Routing.IEndpointNameMetadata>()?.EndpointName;
        if (name is null || !Enum.GetNames<SecurityOperation>().Contains(name, StringComparer.OrdinalIgnoreCase))
        {
            return null;
        }

        return Enum.Parse<SecurityOperation>(name, ignoreCase: true);
    }

    public static void Rejected(HttpContext context, SecurityEventType type, YapiMarket.Application.Auth.AuthChannel? channel)
    {
        var log = context.RequestServices.GetService<ISecurityEventLog>();
        if (log is null)
        {
            return;
        }

        Guid? sessionId = SessionPrincipal.TryRead(context.User, out _, out var sid) ? sid : null;
        Guid? userId = SessionPrincipal.TryRead(context.User, out var uid, out _) ? uid : null;
        var time = context.RequestServices.GetService<TimeProvider>() ?? TimeProvider.System;
        log.Write(new SecurityEvent(
            type, time.GetUtcNow(), userId, sessionId, channel, null,
            context.Connection.RemoteIpAddress?.ToString(), OperationOf(context)));
    }
}
