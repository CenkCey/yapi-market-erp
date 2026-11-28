using YapiMarket.Domain.Auth;
using Microsoft.EntityFrameworkCore;
using YapiMarket.Infrastructure;
using YapiMarket.Infrastructure.Identity;
using YapiMarket.Infrastructure.Persistence;

namespace YapiMarket.Api;

/// <summary>Terminal abstraction of the <c>--create-manager</c> command (real console in production, a fake in tests).</summary>
public interface IInteractiveConsole
{
    /// <summary>True when standard input is not an interactive terminal (pipe, file, closed). Passwords are never accepted then.</summary>
    bool IsInputRedirected { get; }

    /// <summary>True when standard output is not a terminal (the prompts would not be visible).</summary>
    bool IsOutputRedirected { get; }

    /// <summary>Prompts and reads one line WITHOUT echo. Returns null when the user aborts (Ctrl+C) or input ends.</summary>
    string? ReadHidden(string prompt);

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

    public string? ReadHidden(string prompt)
    {
        Console.Out.Write(prompt);
        var buffer = new List<char>();
        var previousCtrlC = Console.TreatControlCAsInput;
        Console.TreatControlCAsInput = true; // Ctrl+C arrives as a key so it can be handled (abort) without a default process kill mid-read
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
                    Backspace(buffer);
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
            for (var i = 0; i < buffer.Count; i++) buffer[i] = '\0'; // best effort: do not leave the characters in the list's array
            buffer.Clear();
        }
    }

    private static void Backspace(List<char> buffer)
    {
        if (buffer.Count == 0)
        {
            return;
        }

        // A character outside the BMP arrives as a surrogate pair: remove both halves.
        var removePair = buffer.Count >= 2 && char.IsLowSurrogate(buffer[^1]) && char.IsHighSurrogate(buffer[^2]);
        buffer.RemoveRange(buffer.Count - (removePair ? 2 : 1), removePair ? 2 : 1);
    }
}

/// <summary>
/// Development-only bootstrap of the first Manager (ADR-038 D11 as amended, Phase B):
/// <c>dotnet run --project src/YapiMarket.Api -- --create-manager --user-name &lt;name&gt; --display-name &lt;text&gt;</c>
/// (ASPNETCORE_ENVIRONMENT=Development, interactive terminal). The password is read twice from hidden terminal input; there is no
/// password option, no environment variable and no file or pipe path. Runs without starting the web host, performs no startup checks and
/// never migrates: the database must already be migrated. Creates a Manager only while no ACTIVE Manager exists and never changes or
/// elevates an existing account (enforced by <see cref="ManagerAccountProvisioner"/>).
/// <para>Order of checks (nothing touches configuration or a database before step 3): 1 environment, 2 arguments, 3 interactive terminal,
/// 4 user/display name plausibility, 5 database reachable and migrated, 6 password prompt, policy pre-check, confirmation prompt, 7 provisioning.</para>
/// <para>Output never contains the password, its hash or argument values other than what the operator typed for user/display name.</para>
/// </summary>
public static class CreateManagerCommand
{
    public const string Argument = "--create-manager";
    public const string UserNameOption = "--user-name";
    public const string DisplayNameOption = "--display-name";

    public const string Usage =
        "Usage: dotnet run --project src/YapiMarket.Api -- --create-manager --user-name <name> --display-name <text>\n"
        + "  Development only (ASPNETCORE_ENVIRONMENT=Development), interactive terminal only. The password is typed twice (hidden).\n"
        + "  There is no password option; passwords cannot be piped, passed in arguments, environment variables or files.\n"
        + "  The database must already be migrated. Refuses while an active Manager exists or when the user name is taken.";

    // ---- exit codes ----
    public const int Created = 0;
    public const int RefusedWrongEnvironment = 2;       // same code as --seed-demo
    public const int BadArguments = 3;                  // missing/unknown/duplicate option, or --password
    public const int RefusedRedirectedInput = 4;        // stdin or stdout is not an interactive terminal
    public const int PasswordMismatch = 5;
    public const int PasswordPolicyRejected = 6;
    public const int InvalidUserName = 7;
    public const int InvalidDisplayName = 8;
    public const int UserNameTaken = 9;
    public const int ActiveManagerExists = 10;
    public const int DatabaseNotReady = 11;             // unreachable, not existing, or migrations pending
    public const int Failed = 12;                       // unexpected failure
    public const int Aborted = 13;                      // Ctrl+C / end of input at a prompt

    private const int DisplayNameMaxLength = AppUser.DisplayNameMaxLength;

    /// <param name="args">The complete argument list (first element is <see cref="Argument"/>).</param>
    /// <param name="environmentName">Resolved hosting environment (from environment variables, before any configuration is read).</param>
    /// <param name="loadConfiguration">Called only after the environment, argument and terminal checks passed.</param>
    /// <param name="configureServices">Test hook (extra logging providers etc.).</param>
    public static async Task<int> RunAsync(
        string[] args,
        string environmentName,
        Func<IConfiguration> loadConfiguration,
        IInteractiveConsole console,
        TimeProvider time,
        Action<IServiceCollection>? configureServices = null,
        CancellationToken ct = default)
    {
        // 1. environment: before anything else
        if (!string.Equals(environmentName, Environments.Development, StringComparison.OrdinalIgnoreCase))
        {
            console.WriteError(
                $"{Argument} refused: it only runs when the environment is '{Environments.Development}'. No configuration was read and no database was touched.");
            return RefusedWrongEnvironment;
        }

        // 2. arguments
        if (!TryParse(args, console, out var userName, out var displayName))
        {
            console.WriteError(Usage);
            return BadArguments;
        }

        // 3. interactive terminal only (prevents passwords being piped in from files, history or scripts)
        if (console.IsInputRedirected || console.IsOutputRedirected)
        {
            console.WriteError($"{Argument} refused: it needs an interactive terminal (standard input/output must not be redirected). Nothing was created.");
            return RefusedRedirectedInput;
        }

        // 4. cheap name checks before the operator types a password (the provisioner re-validates authoritatively)
        if (!UserAuthenticator.IsPlausibleUserName(userName))
        {
            console.WriteError("Invalid user name: use 1 to 64 ASCII letters, digits, '.', '_' or '-'.");
            return InvalidUserName;
        }

        displayName = displayName.Trim();
        if (displayName.Length is 0 or > DisplayNameMaxLength || displayName.Any(char.IsControl))
        {
            console.WriteError($"Invalid display name: 1 to {DisplayNameMaxLength} characters without control characters.");
            return InvalidDisplayName;
        }

        try
        {
            // 5. database: reachable and already migrated (nothing is applied, nothing is created)
            var services = new ServiceCollection();
            services.AddLogging();
            services.AddInfrastructure(loadConfiguration());
            services.AddSingleton(time);
            configureServices?.Invoke(services);
            await using var provider = services.BuildServiceProvider();
            await using var scope = provider.CreateAsyncScope();

            var db = scope.ServiceProvider.GetRequiredService<YapiMarketDbContext>();
            if (!await IsMigratedAsync(db, ct))
            {
                console.WriteError("The database is not reachable or not migrated. Apply the migrations first; this command never migrates. Nothing was created.");
                return DatabaseNotReady;
            }

            // 6. password: twice, hidden
            var password = console.ReadHidden("Password: ");
            if (password is null)
            {
                console.WriteError("Aborted. Nothing was created.");
                return Aborted;
            }

            var reasons = ManagerPasswordPolicy.Evaluate(userName, password);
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

            // 7. provisioning
            var provisioner = scope.ServiceProvider.GetRequiredService<ManagerAccountProvisioner>();
            var result = await provisioner.CreateFirstManagerAsync(userName, displayName, password, time.GetUtcNow(), ct);
            return Report(result, console);
        }
        catch (OperationCanceledException)
        {
            console.WriteError("Cancelled. Nothing was created.");
            return Aborted;
        }
        catch (Exception ex)
        {
            // Type name only: exception messages can carry connection details.
            console.WriteError($"{Argument} failed unexpectedly ({ex.GetType().Name}). Check that the database exists and is migrated.");
            return Failed;
        }
    }

    private static int Report(ManagerProvisioningResult result, IInteractiveConsole console)
    {
        switch (result)
        {
            case ManagerProvisioningResult.Created created:
                console.WriteLine($"Manager created. User id: {created.UserId}");
                return Created;
            case ManagerProvisioningResult.UserNameTaken:
                console.WriteError("Refused: that user name cannot be used. Nothing was changed.");
                return UserNameTaken;
            case ManagerProvisioningResult.ActiveManagerExists:
                console.WriteError("Refused: an active Manager already exists. Nothing was created.");
                return ActiveManagerExists;
            case ManagerProvisioningResult.InvalidUserName:
                console.WriteError("Invalid user name.");
                return InvalidUserName;
            case ManagerProvisioningResult.InvalidDisplayName:
                console.WriteError("Invalid display name.");
                return InvalidDisplayName;
            case ManagerProvisioningResult.PasswordRejected rejected:
                console.WriteError("Password rejected: " + string.Join(", ", rejected.Reasons) + ". Nothing was created.");
                return PasswordPolicyRejected;
            default:
                console.WriteError("Unexpected provisioning result. Nothing was created.");
                return Failed;
        }
    }

    private static async Task<bool> IsMigratedAsync(YapiMarketDbContext db, CancellationToken ct)
    {
        try
        {
            // CanConnect never creates a database; pending migrations are only listed, never applied.
            return await db.Database.CanConnectAsync(ct) && !(await db.Database.GetPendingMigrationsAsync(ct)).Any();
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return false;
        }
    }

    /// <summary>
    /// Accepts exactly <c>--create-manager --user-name X --display-name Y</c> (also <c>--option=value</c>). Everything else is an error;
    /// error messages name at most the option, never its value, and a password option is called out as unsupported.
    /// </summary>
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

            ref var target = ref (name == UserNameOption ? ref user : ref display);
            if (target is not null)
            {
                console.WriteError($"Option {name} was given more than once.");
                return false;
            }

            target = value;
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

    /// <summary>Environment name as the host would resolve it, read from environment variables only (no configuration files).</summary>
    public static string ResolveEnvironment() =>
        Environment.GetEnvironmentVariable("ASPNETCORE_ENVIRONMENT")
        ?? Environment.GetEnvironmentVariable("DOTNET_ENVIRONMENT")
        ?? Environments.Production;
}
