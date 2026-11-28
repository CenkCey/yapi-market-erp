using App = YapiMarket.Application.Auth;

namespace YapiMarket.Infrastructure.Identity;

/// <summary>
/// Explicit mapping between the Application enums and the persistence enums of the same name (the Application must not reference
/// Infrastructure, so both exist). A new member on either side fails loudly here instead of being mapped by accident.
/// </summary>
public static class AuthEnumMapping
{
    public static AuthChannel ToEntity(App.AuthChannel channel) => channel switch
    {
        App.AuthChannel.Web => AuthChannel.Web,
        App.AuthChannel.Mobile => AuthChannel.Mobile,
        _ => throw new ArgumentOutOfRangeException(nameof(channel), channel, "Unmapped auth channel."),
    };

    public static App.AuthChannel ToApplication(AuthChannel channel) => channel switch
    {
        AuthChannel.Web => App.AuthChannel.Web,
        AuthChannel.Mobile => App.AuthChannel.Mobile,
        _ => throw new ArgumentOutOfRangeException(nameof(channel), channel, "Unmapped auth channel."),
    };

    public static SessionRevocationReason ToEntity(App.SessionRevocationReason reason) => reason switch
    {
        App.SessionRevocationReason.Logout => SessionRevocationReason.Logout,
        App.SessionRevocationReason.TokenReuse => SessionRevocationReason.TokenReuse,
        App.SessionRevocationReason.UserDeactivated => SessionRevocationReason.UserDeactivated,
        App.SessionRevocationReason.PasswordChanged => SessionRevocationReason.PasswordChanged,
        App.SessionRevocationReason.AdminRevoked => SessionRevocationReason.AdminRevoked,
        App.SessionRevocationReason.Superseded => SessionRevocationReason.Superseded,
        _ => throw new ArgumentOutOfRangeException(nameof(reason), reason, "Unmapped revocation reason."),
    };

    public static App.SessionRevocationReason ToApplication(SessionRevocationReason reason) => reason switch
    {
        SessionRevocationReason.Logout => App.SessionRevocationReason.Logout,
        SessionRevocationReason.TokenReuse => App.SessionRevocationReason.TokenReuse,
        SessionRevocationReason.UserDeactivated => App.SessionRevocationReason.UserDeactivated,
        SessionRevocationReason.PasswordChanged => App.SessionRevocationReason.PasswordChanged,
        SessionRevocationReason.AdminRevoked => App.SessionRevocationReason.AdminRevoked,
        SessionRevocationReason.Superseded => App.SessionRevocationReason.Superseded,
        _ => throw new ArgumentOutOfRangeException(nameof(reason), reason, "Unmapped revocation reason."),
    };
}
