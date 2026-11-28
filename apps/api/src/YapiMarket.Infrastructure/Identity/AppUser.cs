using Microsoft.AspNetCore.Identity;

namespace YapiMarket.Infrastructure.Identity;

/// <summary>
/// Application user (ADR-038). ASP.NET Core Identity user keyed by Guid. Users are deactivated
/// (<see cref="IsActive"/>), never hard-deleted. UserName is the login identifier: ASCII
/// <c>[a-z0-9._-]</c>, 1..64 chars, stored lower-case (enforced by a CHECK constraint; the caller
/// must lower-case before creating). Email is optional and not unique.
/// </summary>
public class AppUser : IdentityUser<Guid>
{
    public const int UserNameMaxLength = 64;
    public const int DisplayNameMaxLength = 100;

    public string DisplayName { get; set; } = string.Empty;

    /// <summary>False = deactivated: every request of this user's sessions is rejected (D1).</summary>
    public bool IsActive { get; set; } = true;

    public DateTimeOffset CreatedAt { get; set; }

    public DateTimeOffset? DeactivatedAt { get; set; }

    /// <summary>True after a Manager sets or resets the password: only me, changeOwnPassword and logout are allowed (ADR-055 D3).</summary>
    public bool MustChangePassword { get; set; }

    /// <summary>SQL Server rowversion; ETag source and optimistic concurrency token for user writes (ADR-055).</summary>
    public int AdminVersion { get; set; }
}
