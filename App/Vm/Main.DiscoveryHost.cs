using System.IO;
using R3Config.Application;
using R3Config.Mdl;
using R3Config.Svc;

namespace R3Config.Vm;

// Lets the discovery window start the selected game through the launch path the
// NCL dialog uses. The library scan at startup is enough for it: a game can be
// started before RPCS3 was analyzed.
public sealed partial class MainVm
{
    internal Func<Rpcs3InstallDescriptor, Rpcs3GameDescriptor, GameLaunchResult>? WatchLaunch { get; set; }

    internal IDiscoveryLaunchHost CreateDiscoveryLaunchHost() => new DiscoveryLaunchHost(this);

    private sealed class DiscoveryLaunchHost(MainVm vm) : IDiscoveryLaunchHost
    {
        public string? EmulatorFolder => Path.GetDirectoryName(vm.LaunchInstall?.ExePath);

        public bool Scanning => vm.IsBusy || vm.GameList.LibraryScanState == GameLibraryScanState.Scanning;

        public IReadOnlyList<GameVm> Games => vm.GameList.Installed;

        public GameVm? Selected
        {
            get => vm.GameList.SelGame is { InR3: true } game ? game : null;
            set
            {
                if (value is { InR3: true } && CanSelect)
                {
                    vm.GameList.SelGame = value;
                }
            }
        }

        public bool CanSelect => vm.CanSelectGame;

        public bool CanLaunch => vm.CanLaunchSelectedGame(vm.LaunchInstall);

        public GameLaunchResult? Launch(bool forWatch) =>
            vm.LaunchSelectedGame(vm.LaunchInstall, forWatch
                ? vm.WatchLaunch ?? vm._flow.LaunchGameForWatch
                : vm.DirectLaunch ?? vm._flow.LaunchGameDirect);

        public void Refresh() => vm.LoadR3Ui();
    }
}
