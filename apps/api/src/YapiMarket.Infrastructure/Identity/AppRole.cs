using Microsoft.AspNetCore.Identity;

namespace YapiMarket.Infrastructure.Identity;

/// <summary>Application role (ADR-026): five fixed, seeded rows; see <see cref="AppRoles"/>.</summary>
public class AppRole : IdentityRole<Guid>
{
}
