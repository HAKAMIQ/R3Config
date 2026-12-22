using System.IO;
using System.Net;
using System.Net.Sockets;
using R3Config.Mdl;
using R3Config.Svc;
using R3Config.Svc.Discovery;

namespace R3Config.Application;

public enum GameLaunchError
{
    None,
    Rpcs3Missing,
    GameIdentityMissing,
    LaunchFailed
}

public sealed record GameLaunchResult(
    bool Started,
    GameLaunchError Error,
    string? BootTarget = null,
    string? Detail = null,
    int ProcessId = 0,
    int WatchPort = 0);

public interface IRpcs3GameProcessLauncher
{
    int Start(
        string executablePath,
        string workingDirectory,
        string bootTarget,
        bool noGui,
        string? configPath = null);
}

public sealed class GameLaunchUseCase
{
    private readonly Rpcs3BootPathResolver _bootResolver;
    private readonly IRpcs3GameProcessLauncher _launcher;
    private readonly string _watchConfigPath;

    public GameLaunchUseCase(
        Rpcs3BootPathResolver bootResolver,
        IRpcs3GameProcessLauncher launcher,
        string? watchConfigPath = null)
    {
        _watchConfigPath = watchConfigPath ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "R3Config",
            "watch-boot.yml");
        _bootResolver = bootResolver ??
            throw new ArgumentNullException(nameof(bootResolver));
        _launcher = launcher ??
            throw new ArgumentNullException(nameof(launcher));
    }

    // A boot on which the instruction that writes a value can be checked (R3-W):
    // the game's own settings with the PPU interpreter and the loopback GDB
    // server. They go into a file of R3Config's own that RPCS3 is given for this
    // boot only; no RPCS3 setting is changed.
    public GameLaunchResult LaunchForWatch(
        Rpcs3InstallDescriptor install,
        Rpcs3GameDescriptor game)
    {
        ArgumentNullException.ThrowIfNull(install);
        ArgumentNullException.ThrowIfNull(game);
        int port;
        try
        {
            port = FreePort();
            var yaml = WatchBootConfig.Build(
                ReadConfig(Path.Combine(install.CfgPath, "config.yml")),
                ReadConfig(Path.Combine(install.CustPath, $"config_{game.Serial}.yml")),
                DatabaseSettings(install, game.Serial),
                port);
            Directory.CreateDirectory(Path.GetDirectoryName(_watchConfigPath)!);
            File.WriteAllText(_watchConfigPath, yaml);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or
                                       SocketException or YamlDotNet.Core.YamlException)
        {
            return new GameLaunchResult(
                false,
                GameLaunchError.LaunchFailed,
                Detail: ex.Message);
        }

        var result = Launch(install, game, direct: true, _watchConfigPath);
        return result.Started ? result with { WatchPort = port } : result;
    }

    private static string? ReadConfig(string path)
    {
        var file = new FileInfo(path);
        if (!file.Exists)
        {
            return null;
        }

        return file.Length <= R3Limits.CfgByte
            ? File.ReadAllText(path)
            : throw new InvalidDataException($"{file.Name} is too large.");
    }

    // RPCS3 adds its database entry to a game without a custom config
    // (System.cpp, m_add_database_config). A copy it could not read either adds
    // nothing.
    private static IReadOnlyList<RecSyncSetting> DatabaseSettings(
        Rpcs3InstallDescriptor install,
        string serial)
    {
        if (ConfigApiParser.LocalDatabasePath(install) is not { } path ||
            new FileInfo(path) is not { Exists: true, Length: <= ConfigApiParser.MaxResponseBytes })
        {
            return [];
        }

        try
        {
            return ConfigApiParser.Parse(File.ReadAllBytes(path)).Games
                .FirstOrDefault(entry => entry.Serial.Equals(serial, StringComparison.OrdinalIgnoreCase))?.Settings ?? [];
        }
        catch (InvalidDataException)
        {
            return [];
        }
    }

    private static int FreePort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }

    public GameLaunchResult Launch(
        Rpcs3InstallDescriptor install,
        Rpcs3GameDescriptor game,
        bool direct = false) =>
        Launch(install, game, direct, configPath: null);

    private GameLaunchResult Launch(
        Rpcs3InstallDescriptor install,
        Rpcs3GameDescriptor game,
        bool direct,
        string? configPath)
    {
        ArgumentNullException.ThrowIfNull(install);
        ArgumentNullException.ThrowIfNull(game);

        if (!File.Exists(install.ExePath))
        {
            return new GameLaunchResult(
                false,
                GameLaunchError.Rpcs3Missing,
                Detail: install.ExePath);
        }

        var bootTarget = _bootResolver.Resolve(game);
        if (bootTarget is null)
        {
            return new GameLaunchResult(
                false,
                GameLaunchError.GameIdentityMissing,
                Detail: game.Serial);
        }

        try
        {
            // A direct start shows the game alone. An RPCS3 that does not know
            // the option starts the same game with its window.
            var processId = _launcher.Start(
                Path.GetFullPath(install.ExePath),
                Path.GetFullPath(install.RootPath),
                bootTarget,
                direct && Rpcs3CommandLine.SupportsNoGui(install.ExePath),
                configPath);
            return new GameLaunchResult(
                true,
                GameLaunchError.None,
                bootTarget,
                ProcessId: processId);
        }
        catch (Exception ex)
        {
            return new GameLaunchResult(
                false,
                GameLaunchError.LaunchFailed,
                bootTarget,
                ex.Message);
        }
    }
}
