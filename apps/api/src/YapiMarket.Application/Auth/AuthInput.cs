namespace YapiMarket.Application.Auth;

/// <summary>Small input rules shared by the use cases (the Api validates first; these are defence in depth and normalisation).</summary>
public static class AuthInput
{
    public const int DeviceLabelMaxLength = 100;
    public const int ClientIpMaxLength = 45;

    /// <summary>
    /// Lower-case form of a login name (ADR-038 D8: ASCII, case-insensitive input). Invariant lower-casing on purpose: a
    /// culture-sensitive one would turn Turkish 'I' into a dotless i.
    /// </summary>
    public static string NormalizeUserName(string userName)
    {
        ArgumentNullException.ThrowIfNull(userName);
        return userName.ToLowerInvariant();
    }

    /// <summary>Blank becomes null; longer values are truncated to the column size (45) rather than failing a login.</summary>
    public static string? ClientIp(string? clientIp)
    {
        if (string.IsNullOrWhiteSpace(clientIp))
        {
            return null;
        }

        return clientIp.Length <= ClientIpMaxLength ? clientIp : clientIp[..ClientIpMaxLength];
    }

    /// <summary>
    /// Device label rule of the contract: null allowed; otherwise 1..100 characters and no control characters. Violations are a
    /// programming error here (the Api answers 400 first), so they throw <see cref="ArgumentException"/>.
    /// </summary>
    public static string? DeviceLabel(string? deviceLabel)
    {
        if (deviceLabel is null)
        {
            return null;
        }

        if (deviceLabel.Length is < 1 or > DeviceLabelMaxLength || deviceLabel.Any(char.IsControl))
        {
            throw new ArgumentException("Device label must be 1..100 characters without control characters.", nameof(deviceLabel));
        }

        return deviceLabel;
    }
}
