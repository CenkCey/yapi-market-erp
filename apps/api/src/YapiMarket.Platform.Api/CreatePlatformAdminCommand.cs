using Microsoft.EntityFrameworkCore;
using YapiMarket.Domain.Auth;
using YapiMarket.Platform.Infrastructure;

namespace YapiMarket.Platform.Api;

/// <summary>Terminal abstraction of the CLI (real console in production use, a fake in tests). Copied from the company host on purpose: the two hosts share no code.</summary>
public interface IInteractiveConsole
{
    /// <summary>True when standard input is not an interactive terminal. Passwords are never accepted then.</summary>
    bool IsInputRedirected { get; }

    bool IsOutputRedirected { get; }

    /// <summary>Prompts and reads one line WITHOUT echo. Returns null when the user aborts (Ctrl+C) or input ends.</summary>
    string? ReadHidden(string prompt);

    /// <summary>Prompts and reads one visible line (confirmations). Default: hidden read, for test doubles.</summary>
    string? ReadLine(string prompt) => ReadHidden(prompt);

    void WriteLine(string text);

    void WriteError(string text);
}

/// <summary>The real terminal. Hidden input uses <see cref="Console.ReadKey(bool)"/> with interception: nothing is echoed, not even mask characters.</summary>
public sealed class SystemConsole : IInteractiveConsole
{
    public bool IsInputRedirected => Console.IsInputRedirected;

    public bool IsOutputRedirected => Console.IsOutputRedirected;

    public void WriteLine(string text) => Console.Out.WriteLine(text);

    public void WriteError(string text) => Console.Error.WriteLine(text);

    public string? ReadLine(string prompt)
    {
        Console.Out.Write(prompt);
        return Console.ReadLine();
    }

    public string? ReadHidden(string prompt)
    {
        Console.Out.Write(prompt);
        var buffer = new List<char>();
        var previousCtrlC = Console.TreatControlCAsInput;
        Console.TreatControlCAsInput = true;
        try
        {
            while (true)
            {
                var key = Console.ReadKey(intercept: true);
                if (key.Key == ConsoleKey.Enter)
                {
                    return new string(buffer.ToArray());
                }

                if (key.Key == ConsoleKey.C && key.Modifiers.HasFlag(ConsoleModifiers.Control))
                {
                    return null;
                }

                if (key.Key == ConsoleKey.Backspace)
                {
                    if (buffer.Count > 0)
                    {
                        var pair = buffer.Count >= 2 && char.IsLowSurrogate(buffer[^1]) && char.IsHighSurrogate(buffer[^2]);
                        buffer.RemoveRange(buffer.Count - (pair ? 2 : 1), pair ? 2 : 1);
                    }
                }
                else if (!char.IsControl(key.KeyChar))
                {
                    buffer.Add(key.KeyChar);
                }
            }
        }
        finally
        {
            Console.TreatControlCAsInput = previousCtrlC;
            Console.Out.WriteLine();
            for (var i = 0; i < buffer.Count; i++) buffer[i] = '\0';
            buffer.Clear();
        }
    }
}

/// <summary>
/// Development-only bootstrap of a vendor support admin (ADR-057, P3 S1):
/// <c>dotnet run --project src/YapiMarket.Platform.Api -- --create-platform-admin --user-name &lt;name&gt; --display-name &lt;text&gt;</c>.
/// The password is typed twice at a hidden prompt; there is no password option, environment variable, file or pipe path. The new admin must change the
/// password at the first sign-in (<c>MustChangePassword</c>). Runs without starting the web host and never migrates.
/// <para>Order of checks (nothing touches configuration or a database before step 3): 1 environment, 2 arguments, 3 interactive terminal, 4 names,
/// 5 database ready (<c>OBJECT_ID('platform.PlatformUsers')</c>), 6 password twice with policy, 7 creation. Output never contains the password or its hash.</para>
/// </summary>
public static class CreatePlatformAdminCommand
{
    public const string Argument = "--create-platform-admin";
    public const string UserNameOption = "--user-name";
    public const string DisplayNameOption = "--display-name";
    public const string ConnectionStringName = "YapiMarketPlatform";

    public const string Usage =
        "Usage: dotnet run --project src/YapiMarket.Platform.Api -- --create-platform-admin --user-name <name> --display-name <text>\n"
        + "  Development only (ASPNETCORE_ENVIRONMENT=Development), interactive terminal only. The password is typed twice (hidden).\n"
        + "  There is no password option; passwords cannot be piped, passed in arguments, environment variables or files.\n"
        + "  The connection string ConnectionStrings:YapiMarketPlatform comes from user-secrets or the environment. The database must already be migrated.";

    public const int Created = 0;
    public const int RefusedWrongEnvironment = 2;
    public const int BadArguments = 3;
    public const int RefusedRedirectedInput = 4;
    public const int PasswordMismatch = 5;
    public const int PasswordPolicyRejected = 6;
    public const int InvalidUserName = 7;
    public const int InvalidDisplayName = 8;
    public const int UserNameTaken = 9;
    public const int DatabaseNotReady = 11;
    public const int Failed = 12;
    public const int Aborted = 13;

    public static async Task<int> RunAsync(
        string[] args, string environmentName, Func<IConfiguration> loadConfiguration, IInteractiveConsole console, TimeProvider time, CancellationToken ct = default)
    {
        if (!string.Equals(environmentName, Environments.Development, StringComparison.OrdinalIgnoreCase))
        {
            console.WriteError($"{Argument} refused: it only runs when the environment is '{Environments.Development}'. No configuration was read and no database was touched.");
            return RefusedWrongEnvironment;
        }

        if (!TryParse(args, console, out var userName, out var displayName))
        {
            console.WriteError(Usage);
            return BadArguments;
        }

        if (console.IsInputRedirected || console.IsOutputRedirected)
        {
            console.WriteError($"{Argument} refused: it needs an interactive terminal (standard input/output must not be redirected). Nothing was created.");
            return RefusedRedirectedInput;
        }

        if (!PlatformAdminProvisioner.IsPlausibleUserName(userName))
        {
            console.WriteError("Invalid user name: use 1 to 64 ASCII letters, digits, '.', '_' or '-'.");
            return InvalidUserName;
        }

        displayName = displayName.Trim();
        if (!PlatformAdminProvisioner.IsValidDisplayName(displayName))
        {
            console.WriteError("Invalid display name: 1 to 100 characters without control or format characters.");
            return InvalidDisplayName;
        }

        try
        {
            var connectionString = loadConfiguration().GetConnectionString(ConnectionStringName);
            if (string.IsNullOrWhiteSpace(connectionString))
            {
                console.WriteError($"ConnectionStrings:{ConnectionStringName} is not configured (user-secrets or environment). Nothing was created.");
                return DatabaseNotReady;
            }

            await using var db = new PlatformDbContext(new DbContextOptionsBuilder<PlatformDbContext>().UseSqlServer(connectionString).Options);
            if (!await IsReadyAsync(db, ct))
            {
                console.WriteError("The database is not reachable or the support schema is missing. Apply the company migrations first; this command never migrates. Nothing was created.");
                return DatabaseNotReady;
            }

            var password = console.ReadHidden("Password: ");
            if (password is null)
            {
                console.WriteError("Aborted. Nothing was created.");
                return Aborted;
            }

            var reasons = ManagerPasswordPolicy.Evaluate(userName.ToLowerInvariant(), password);
            if (reasons.Count > 0)
            {
                console.WriteError("Password rejected: " + string.Join(", ", reasons) + ". Nothing was created.");
                return PasswordPolicyRejected;
            }

            var confirmation = console.ReadHidden("Repeat password: ");
            if (confirmation is null)
            {
                console.WriteError("Aborted. Nothing was created.");
                return Aborted;
            }

            if (!string.Equals(password, confirmation, StringComparison.Ordinal))
            {
                console.WriteError("The passwords do not match. Nothing was created.");
                return PasswordMismatch;
            }

            switch (await PlatformAdminProvisioner.CreateAsync(db, userName, displayName, password, time.GetUtcNow(), ct: ct))
            {
                case PlatformAdminResult.Created created:
                    console.WriteLine($"Platform admin created. User id: {created.UserId}. The password must be changed at the first sign-in.");
                    return Created;
                case PlatformAdminResult.UserNameTaken:
                    console.WriteError("Refused: that user name cannot be used. Nothing was changed.");
                    return UserNameTaken;
                case PlatformAdminResult.PasswordRejected rejected:
                    console.WriteError("Password rejected: " + string.Join(", ", rejected.Reasons) + ". Nothing was created.");
                    return PasswordPolicyRejected;
                case PlatformAdminResult.InvalidUserName:
                    console.WriteError("Invalid user name.");
                    return InvalidUserName;
                case PlatformAdminResult.InvalidDisplayName:
                    console.WriteError("Invalid display name.");
                    return InvalidDisplayName;
                default:
                    console.WriteError("Unexpected result. Nothing was created.");
                    return Failed;
            }
        }
        catch (OperationCanceledException)
        {
            console.WriteError("Cancelled. Nothing was created.");
            return Aborted;
        }
        catch (Exception ex)
        {
            // Type name only: exception messages can carry connection details.
            console.WriteError($"{Argument} failed unexpectedly ({ex.GetType().Name}). Check the connection string and that the database is migrated.");
            return Failed;
        }
    }

    /// <summary>Reads <c>OBJECT_ID('platform.PlatformUsers')</c> (the platform principal cannot read dbo.__EFMigrationsHistory).</summary>
    internal static async Task<bool> IsReadyAsync(PlatformDbContext db, CancellationToken ct)
    {
        try
        {
            var ids = await db.Database.SqlQueryRaw<int?>("SELECT OBJECT_ID(N'platform.PlatformUsers') AS [Value]").ToListAsync(ct);
            return ids.Count == 1 && ids[0] is not null;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return false;
        }
    }

    /// <summary>Exactly <c>--create-platform-admin --user-name X --display-name Y</c> (also <c>--option=value</c>). Error messages never repeat values.</summary>
    internal static bool TryParse(string[] args, IInteractiveConsole console, out string userName, out string displayName)
    {
        userName = displayName = string.Empty;
        string? user = null, display = null;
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

            if (name.Contains("password", StringComparison.OrdinalIgnoreCase) || name.Contains("pwd", StringComparison.OrdinalIgnoreCase)
                || name.Contains("secret", StringComparison.OrdinalIgnoreCase))
            {
                console.WriteError("Passwords are never accepted as arguments. The password is typed at the hidden prompt.");
                return false;
            }

            if (name is not (UserNameOption or DisplayNameOption))
            {
                console.WriteError($"Unknown option '{(name.Length <= 24 ? name : name[..24])}'.");
                return false;
            }

            string? value;
            if (eq > 0)
            {
                value = token[(eq + 1)..];
            }
            else if (i + 1 < args.Length)
            {
                value = args[++i];
            }
            else
            {
                console.WriteError($"Option {name} needs a value.");
                return false;
            }

            if (string.IsNullOrWhiteSpace(value))
            {
                console.WriteError($"Option {name} needs a non-empty value.");
                return false;
            }

            if ((name == UserNameOption ? user : display) is not null)
            {
                console.WriteError($"Option {name} was given more than once.");
                return false;
            }

            if (name == UserNameOption) user = value;
            else display = value;
        }

        if (user is null || display is null)
        {
            console.WriteError($"Both {UserNameOption} and {DisplayNameOption} are required.");
            return false;
        }

        userName = user;
        displayName = display;
        return true;
    }

    public static string ResolveEnvironment() =>
        Environment.GetEnvironmentVariable("ASPNETCORE_ENVIRONMENT") ?? Environment.GetEnvironmentVariable("DOTNET_ENVIRONMENT") ?? Environments.Production;
}
