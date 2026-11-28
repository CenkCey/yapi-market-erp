using Microsoft.EntityFrameworkCore;
using YapiMarket.Domain.Auth;
using YapiMarket.Platform.Infrastructure;

namespace YapiMarket.Platform.Api;

/// <summary>
/// Development-only vendor admin maintenance (ADR-057 P3 [Ö] items, accepted 2026-11-27):
/// <c>--disable-platform-user --user-name &lt;name&gt;</c> (inactive, new stamp, every session revoked) and
/// <c>--reset-platform-password --user-name &lt;name&gt;</c> (new password typed twice, hidden; new stamp, MustChangePassword, lockout cleared, every session revoked).
/// Same refusals as <see cref="CreatePlatformAdminCommand"/>: Development only, interactive terminal only, no password option, never migrates, output never contains a password or hash.
/// </summary>
public static class PlatformUserCommands
{
    public const string DisableArgument = "--disable-platform-user";
    public const string ResetArgument = "--reset-platform-password";
    public const string ResetMfaArgument = "--reset-platform-mfa";
    public const int UserNotFound = 14;
    public const int AlreadyDisabled = 15;

    public static Task<int> DisableAsync(string[] args, string environmentName, Func<IConfiguration> loadConfiguration, IInteractiveConsole console, TimeProvider time, CancellationToken ct = default) =>
        RunAsync(DisableArgument, args, environmentName, loadConfiguration, console, time, ct);

    public static Task<int> ResetMfaAsync(string[] args, string environmentName, Func<IConfiguration> loadConfiguration, IInteractiveConsole console, TimeProvider time, CancellationToken ct = default) =>
        RunAsync(ResetMfaArgument, args, environmentName, loadConfiguration, console, time, ct);

    public static Task<int> ResetPasswordAsync(string[] args, string environmentName, Func<IConfiguration> loadConfiguration, IInteractiveConsole console, TimeProvider time, CancellationToken ct = default) =>
        RunAsync(ResetArgument, args, environmentName, loadConfiguration, console, time, ct);

    private static async Task<int> RunAsync(
        string command, string[] args, string environmentName, Func<IConfiguration> loadConfiguration, IInteractiveConsole console, TimeProvider time, CancellationToken ct)
    {
        if (!string.Equals(environmentName, Environments.Development, StringComparison.OrdinalIgnoreCase))
        {
            console.WriteError($"{command} refused: it only runs when the environment is '{Environments.Development}'. No configuration was read and no database was touched.");
            return CreatePlatformAdminCommand.RefusedWrongEnvironment;
        }

        if (!TryParse(args, console, out var userName))
        {
            console.WriteError($"Usage: dotnet run --project src/YapiMarket.Platform.Api -- {command} --user-name <name>\n  Development only, interactive terminal only. There is no password option.");
            return CreatePlatformAdminCommand.BadArguments;
        }

        if (console.IsInputRedirected || console.IsOutputRedirected)
        {
            console.WriteError($"{command} refused: it needs an interactive terminal (standard input/output must not be redirected). Nothing was changed.");
            return CreatePlatformAdminCommand.RefusedRedirectedInput;
        }

        if (!PlatformAdminProvisioner.IsPlausibleUserName(userName))
        {
            console.WriteError("Invalid user name: use 1 to 64 ASCII letters, digits, '.', '_' or '-'.");
            return CreatePlatformAdminCommand.InvalidUserName;
        }

        try
        {
            var connectionString = loadConfiguration().GetConnectionString(CreatePlatformAdminCommand.ConnectionStringName);
            if (string.IsNullOrWhiteSpace(connectionString))
            {
                console.WriteError($"ConnectionStrings:{CreatePlatformAdminCommand.ConnectionStringName} is not configured (user-secrets or environment). Nothing was changed.");
                return CreatePlatformAdminCommand.DatabaseNotReady;
            }

            await using var db = new PlatformDbContext(new DbContextOptionsBuilder<PlatformDbContext>().UseSqlServer(connectionString).Options);
            if (!await CreatePlatformAdminCommand.IsReadyAsync(db, ct))
            {
                console.WriteError("The database is not reachable or the support schema is missing. Apply the company migrations first; this command never migrates. Nothing was changed.");
                return CreatePlatformAdminCommand.DatabaseNotReady;
            }

            return command switch
            {
                DisableArgument => await DisableCoreAsync(db, userName, console, time, ct),
                ResetMfaArgument => await ResetMfaCoreAsync(db, userName, console, time, ct),
                _ => await ResetCoreAsync(db, userName, console, time, ct),
            };
        }
        catch (OperationCanceledException)
        {
            console.WriteError("Cancelled. Nothing was changed.");
            return CreatePlatformAdminCommand.Aborted;
        }
        catch (Exception ex)
        {
            console.WriteError($"{command} failed unexpectedly ({ex.GetType().Name}). Check the connection string and that the database is migrated."); // type name only: messages can carry connection details
            return CreatePlatformAdminCommand.Failed;
        }
    }

    private static async Task<int> DisableCoreAsync(PlatformDbContext db, string userName, IInteractiveConsole console, TimeProvider time, CancellationToken ct)
    {
        switch (await PlatformAdminProvisioner.DisableAsync(db, userName, time.GetUtcNow(), ct))
        {
            case PlatformUserChange.Done:
                console.WriteLine("Platform user disabled. Every open session was revoked.");
                return CreatePlatformAdminCommand.Created;
            case PlatformUserChange.NoChange:
                console.WriteError("The user is already disabled. Nothing was changed.");
                return AlreadyDisabled;
            default:
                console.WriteError("No such platform user. Nothing was changed.");
                return UserNotFound;
        }
    }


    private static async Task<int> ResetMfaCoreAsync(PlatformDbContext db, string userName, IInteractiveConsole console, TimeProvider time, CancellationToken ct)
    {
        if (await new PlatformUserStore(db).FindByNormalizedNameAsync(userName.ToUpperInvariant(), ct) is null)
        {
            console.WriteError("No such platform user. Nothing was changed.");
            return UserNotFound;
        }

        var typed = console.ReadLine($"This removes the authenticator and recovery codes of '{userName}'. Type the user name to confirm: ");
        if (typed is null || !string.Equals(typed.Trim(), userName, StringComparison.OrdinalIgnoreCase))
        {
            console.WriteError("Not confirmed. Nothing was changed.");
            return CreatePlatformAdminCommand.Aborted;
        }

        if (await PlatformAdminProvisioner.ResetMfaAsync(db, userName, time.GetUtcNow(), ct) != PlatformUserChange.Done)
        {
            console.WriteError("No such platform user. Nothing was changed.");
            return UserNotFound;
        }

        console.WriteLine("MFA reset. The user must enrol again at the next sign-in. Every open session was revoked.");
        return CreatePlatformAdminCommand.Created;
    }

    private static async Task<int> ResetCoreAsync(PlatformDbContext db, string userName, IInteractiveConsole console, TimeProvider time, CancellationToken ct)
    {
        var normalized = userName.ToUpperInvariant();
        if (await new PlatformUserStore(db).FindByNormalizedNameAsync(normalized, ct) is null)
        {
            console.WriteError("No such platform user. Nothing was changed.");
            return UserNotFound;
        }

        var password = console.ReadHidden("New password: ");
        if (password is null)
        {
            console.WriteError("Aborted. Nothing was changed.");
            return CreatePlatformAdminCommand.Aborted;
        }

        var reasons = ManagerPasswordPolicy.Evaluate(userName.ToLowerInvariant(), password);
        if (reasons.Count > 0)
        {
            console.WriteError("Password rejected: " + string.Join(", ", reasons) + ". Nothing was changed.");
            return CreatePlatformAdminCommand.PasswordPolicyRejected;
        }

        var confirmation = console.ReadHidden("Repeat password: ");
        if (confirmation is null)
        {
            console.WriteError("Aborted. Nothing was changed.");
            return CreatePlatformAdminCommand.Aborted;
        }

        if (!string.Equals(password, confirmation, StringComparison.Ordinal))
        {
            console.WriteError("The passwords do not match. Nothing was changed.");
            return CreatePlatformAdminCommand.PasswordMismatch;
        }

        if (await PlatformAdminProvisioner.ResetPasswordAsync(db, userName, password, time.GetUtcNow(), ct: ct) != PlatformUserChange.Done)
        {
            console.WriteError("No such platform user. Nothing was changed.");
            return UserNotFound;
        }

        console.WriteLine("Password reset. The user must change it at the next sign-in. Every open session was revoked.");
        return CreatePlatformAdminCommand.Created;
    }

    /// <summary>Exactly <c>&lt;command&gt; --user-name X</c> (also <c>--user-name=X</c>). Error messages never repeat values.</summary>
    internal static bool TryParse(string[] args, IInteractiveConsole console, out string userName)
    {
        userName = string.Empty;
        string? user = null;
        for (var i = 1; i < args.Length; i++)
        {
            var token = args[i];
            var eq = token.IndexOf('=');
            var name = token.StartsWith("--", StringComparison.Ordinal) ? (eq > 0 ? token[..eq] : token) : null;
            if (name is null)
            {
                console.WriteError($"Unexpected argument at position {i}.");
                return false;
            }

            if (name.Contains("password", StringComparison.OrdinalIgnoreCase) || name.Contains("pwd", StringComparison.OrdinalIgnoreCase) || name.Contains("secret", StringComparison.OrdinalIgnoreCase))
            {
                console.WriteError("Passwords are never accepted as arguments. The password is typed at the hidden prompt.");
                return false;
            }

            if (name != CreatePlatformAdminCommand.UserNameOption)
            {
                console.WriteError($"Unknown option '{(name.Length <= 24 ? name : name[..24])}'.");
                return false;
            }

            var value = eq > 0 ? token[(eq + 1)..] : i + 1 < args.Length ? args[++i] : null;
            if (string.IsNullOrWhiteSpace(value) || user is not null)
            {
                console.WriteError($"Option {name} needs one non-empty value.");
                return false;
            }

            user = value;
        }

        if (user is null)
        {
            console.WriteError($"{CreatePlatformAdminCommand.UserNameOption} is required.");
            return false;
        }

        userName = user;
        return true;
    }
}
