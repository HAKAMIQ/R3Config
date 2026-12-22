using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using R3Config.Mdl;
using R3Config.Svc;

namespace R3Config.Vm;

// Lets the modal NCL dialog use the existing launch, fingerprint-capture and
// analyze-again commands. Nothing here decides conversion eligibility: the
// host only forwards availability and tells the dialog when its snapshot of
// the game may be stale.
public sealed partial class MainVm
{
    private bool _nclEvidenceDemand;

    internal event EventHandler? NclEvidenceStateChanged;

    internal event EventHandler? NclEvidenceRefreshed;

    internal INclEvidenceHost CreateNclEvidenceHost() => new NclEvidenceHostAdapter(this);

    private void RaiseNclEvidenceStateChanged() =>
        NclEvidenceStateChanged?.Invoke(this, EventArgs.Empty);

    private void RaiseNclEvidenceRefreshed()
    {
        NclEvidenceRefreshed?.Invoke(this, EventArgs.Empty);
        RaiseNclEvidenceStateChanged();
    }

    private void SetNclEvidenceDemand(bool demanded)
    {
        if (_nclEvidenceDemand == demanded)
        {
            return;
        }

        _nclEvidenceDemand = demanded;
        OnChange(nameof(NeedsNclFingerprint));
        OnChange(nameof(ShowFingerprintCaptureAction));
        FingerprintCaptureCmd.RaiseCan();
        RaiseNclEvidenceStateChanged();
    }

    // Synthetic hosts supply a process start without probing the machine.
    internal Func<DateTime?>? Rpcs3StartedUtc { get; set; }

    private NclRunningState IdentifyRpcs3Process()
    {
        if (Rpcs3StartedUtc is { } fixture)
        {
            return new NclRunningState(true, fixture());
        }

        var unknown = new NclRunningState(true, null);
        if (_install is not { } install)
        {
            return unknown;
        }

        var configured = Path.GetFullPath(install.ExePath);
        var found = unknown;
        var ambiguous = false;
        foreach (var process in Process.GetProcessesByName("rpcs3"))
        {
            using (process)
            {
                try
                {
                    var match = ProcessImagePath.Compare(process, configured);
                    if (match == ProcessImageMatch.Unreadable)
                    {
                        ambiguous = true;
                    }
                    else if (match == ProcessImageMatch.Match)
                    {
                        ambiguous |= found.ProcessId is not null;
                        found = new NclRunningState(true, process.StartTime.ToUniversalTime()) { ProcessId = process.Id };
                    }
                }
                catch (Exception ex) when (
                    ex is InvalidOperationException or
                    System.ComponentModel.Win32Exception or
                    NotSupportedException)
                {
                    ambiguous = true;
                }
            }
        }

        return ambiguous ? unknown : found;
    }

    private bool IsSelectedGame(string serial, string? version)
    {
        return GameList.SelGame is { } selected &&
               string.Equals(
                   selected.Game.Serial,
                   serial,
                   StringComparison.OrdinalIgnoreCase) &&
               PatVer.Equals(selected.Game.Version, version);
    }

    // Exactly one match, or none: an ambiguous identity is never guessed.
    private Rpcs3GameDescriptor? FindExactGame(string serial, string? version)
    {
        var matches = GameList.Games
            .Where(item =>
                string.Equals(
                    item.Game.Serial,
                    serial,
                    StringComparison.OrdinalIgnoreCase) &&
                PatVer.Equals(item.Game.Version, version))
            .Take(2)
            .ToArray();
        return matches.Length == 1
            ? matches[0].Game
            : null;
    }

    private sealed class NclEvidenceHostAdapter : INclEvidenceHost
    {
        private readonly MainVm _vm;

        public NclEvidenceHostAdapter(MainVm vm)
        {
            _vm = vm;
        }

        public bool IsBusy =>
            _vm.IsBusy ||
            _vm.IsFingerprintCaptureRunning;

        public bool IsRpcs3Running => _vm.RunUi;

        public NclRunningState QueryRunning()
        {
            var before = _vm.RunUi;
            _vm.LoadR3Ui();
            if (before != _vm.RunUi)
            {
                _vm.RaiseNclEvidenceStateChanged();
            }

            return _vm.RunUi
                ? _vm.IdentifyRpcs3Process()
                : new NclRunningState(false, null);
        }

        public bool IsBoundTo(string serial, string? version) =>
            _vm.IsSelectedGame(serial, version);

        public Rpcs3GameDescriptor? FindGame(string serial, string? version) =>
            _vm.FindExactGame(serial, version);

        // Launch is offered whenever the game is installed in RPCS3 and RPCS3
        // is not already running; whether evidence helps is the dialog's call.
        public bool ShowLaunch =>
            _vm.GameList.SelGame is { InR3: true } &&
            !_vm.RunUi &&
            _vm._hashLaunchState != HashLaunchState.Started;

        public bool ShowCapture => _vm.ShowFingerprintCaptureAction;

        public bool ShowRefresh =>
            _vm.GameList.SelGame is { InR3: true } &&
            (_vm.RunUi ||
             _vm._hashLaunchState == HashLaunchState.Started);

        // Only the state messages (started, still running, failed). The idle
        // launch hint belongs to no dialog.
        public string Hint =>
            _vm._hashLaunchState != HashLaunchState.Ready || _vm.RunUi
                ? _vm.HashLaunchHint
                : string.Empty;

        public string CaptureStatus => _vm.ShowFingerprintCaptureStatus
            ? _vm.FingerprintCaptureStatus
            : string.Empty;

        public RelayCmd LaunchCmd => _vm.LaunchGameCmd;

        public AsyncCmd CaptureCmd => _vm.FingerprintCaptureCmd;

        public AsyncCmd RefreshCmd => _vm.HashRefreshCmd;

        public void SetEvidenceDemand(bool demanded) =>
            _vm.SetNclEvidenceDemand(demanded);

        public event EventHandler? StateChanged
        {
            add => _vm.NclEvidenceStateChanged += value;
            remove => _vm.NclEvidenceStateChanged -= value;
        }

        public event EventHandler? EvidenceRefreshed
        {
            add => _vm.NclEvidenceRefreshed += value;
            remove => _vm.NclEvidenceRefreshed -= value;
        }
    }
}
