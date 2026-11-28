namespace YapiMarket.Platform.Api;

/// <summary>
/// Entry point of the vendor host. An explicit class (not top-level statements) so the assembly has no type named <c>Program</c>: the company host has one and
/// the integration tests reference both hosts. <c>--create-platform-admin</c>, <c>--disable-platform-user</c> and <c>--reset-platform-password</c> (anywhere in
/// the arguments) are the Development-only CLI and never start the host.
/// </summary>
internal static class PlatformEntry
{
    internal static async Task<int> Main(string[] args)
    {
        if (NormalizeCliArguments(args) is { } cli)
        {
            var console = new SystemConsole();
            Func<IConfiguration> config = () => WebApplication.CreateBuilder([]).Configuration;
            var environment = CreatePlatformAdminCommand.ResolveEnvironment();
            return cli[0] switch
            {
                PlatformUserCommands.DisableArgument => await PlatformUserCommands.DisableAsync(cli, environment, config, console, TimeProvider.System),
                PlatformUserCommands.ResetArgument => await PlatformUserCommands.ResetPasswordAsync(cli, environment, config, console, TimeProvider.System),
                PlatformUserCommands.ResetMfaArgument => await PlatformUserCommands.ResetMfaAsync(cli, environment, config, console, TimeProvider.System),
                _ => await CreatePlatformAdminCommand.RunAsync(cli, environment, config, console, TimeProvider.System),
            };
        }

        await PlatformHost.Build(args).RunAsync();
        return 0;
    }

    /// <summary>The CLI argument list with the command first (the parser expects it there), or null when no command is present.</summary>
    internal static string[]? NormalizeCliArguments(string[] args)
    {
        var index = Array.FindIndex(args, a => a is CreatePlatformAdminCommand.Argument or PlatformUserCommands.DisableArgument or PlatformUserCommands.ResetArgument or PlatformUserCommands.ResetMfaArgument);
        return index < 0 ? null : [args[index], .. args.Where((_, i) => i != index)];
    }
}
