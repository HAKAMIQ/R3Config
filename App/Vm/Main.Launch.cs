using System;
using System.IO;
using System.Threading.Tasks;
using R3Config.Application;
using R3Config.Lang;
using R3Config.Mdl;
using R3Config.Svc;

namespace R3Config.Vm;

public sealed partial class MainVm
{
    private HashLaunchState _hashLaunchState;
    private string? _hashLaunchDetail;

    public bool NeedsHashEvidence =>
        GameList.SelGame is { InR3: true } selected &&
        !HasHash(selected.Game);

    public bool ShowHashLaunchAction =>
        NeedsHashEvidence &&
        !RunUi &&
        _hashLaunchState != HashLaunchState.Started;

    public bool ShowHashRefreshAction =>
        NeedsHashEvidence &&
        (RunUi || _hashLaunchState == HashLaunchState.Started);

    public string HashLaunchHint
    {
        get
        {
            var selected = GameList.SelGame;
            return _hashLaunchState switch
            {
                HashLaunchState.Started when selected is not null =>
                    UiText.Fmt(
                        "PatchReadiness.LaunchStarted",
                        selected.Title),
                HashLaunchState.AlreadyRunning =>
                    UiText.GetText("PatchReadiness.LaunchAlreadyRunning"),
                HashLaunchState.StillRunning =>
                    UiText.GetText("PatchReadiness.LaunchStillRunning"),
                HashLaunchState.Failed =>
                    UiText.Fmt(
                        "PatchReadiness.LaunchFailed",
                        _hashLaunchDetail ?? string.Empty),
                HashLaunchState.Ready when RunUi =>
                    UiText.GetText("PatchReadiness.LaunchAlreadyRunning"),
                _ => UiText.GetText("PatchReadiness.LaunchHint")
            };
        }
    }

    // Normal game launch. Eligibility is deliberately independent of hash
    // evidence and of any patch system. Three surfaces use the same checks: the
    // play button of the main window and the question after a change was applied
    // (PlayCmd, owner decision of 2026-12-19), the NCL dialog (through
    // INclEvidenceHost) and the discovery window (Main.DiscoveryHost.cs).
    // Fingerprint capture (FingerprintCaptureCmd) stays the separate
    // verification action.
    internal Func<Rpcs3InstallDescriptor, Rpcs3GameDescriptor, GameLaunchResult>? DirectLaunch { get; set; }

    internal Func<string, string, bool>? AskPlay { get; set; }

    // The library scan at startup is enough: a game can be started before
    // RPCS3 was analyzed.
    private Rpcs3InstallDescriptor? LaunchInstall =>
        _install ?? (File.Exists(ExePath) ? Rpcs3InstallService.FromExe(ExePath) : null);

    // Kept here, not in Main.cs, which the architecture contract bounds below
    // 500 lines. Created on first use on the UI thread like the other commands.
    private RelayCmd? _playCmd;

    public RelayCmd PlayCmd =>
        _playCmd ??= new RelayCmd(Play, () => CanLaunchSelectedGame(LaunchInstall));

    // The game alone, without the RPCS3 window where this RPCS3 allows it.
    private void Play() =>
        LaunchSelectedGame(LaunchInstall, DirectLaunch ?? _flow.LaunchGameDirect);

    // Reports a successful change and offers to start the game with it. Where
    // no game could start, it only reports.
    internal void ReportApplied(string message, string title)
    {
        if (!CanLaunchSelectedGame(LaunchInstall))
        {
            _info(message, title);
        }
        else if ((AskPlay ?? UiDlg.Confirm)(UiText.Fmt("Play.Ask", message), title))
        {
            Play();
        }
    }

    private bool CanLaunchSelectedGame() =>
        CanLaunchSelectedGame(_install);

    private bool CanLaunchSelectedGame(Rpcs3InstallDescriptor? install)
    {
        return !_disposed &&
               install is not null &&
               File.Exists(install.ExePath) &&
               GameList.SelGame is { InR3: true } &&
               !IsBusy &&
               !RunUi &&
               !IsFingerprintCaptureRunning;
    }

    private void LaunchSelectedGame() =>
        LaunchSelectedGame(_install, _launchGame);

    // Null when nothing was started and nothing failed.
    private GameLaunchResult? LaunchSelectedGame(
        Rpcs3InstallDescriptor? install,
        Func<Rpcs3InstallDescriptor, Rpcs3GameDescriptor, GameLaunchResult> launch)
    {
        var selected = GameList.SelGame;
        if (!CanLaunchSelectedGame(install) ||
            install is null ||
            selected is null)
        {
            return null;
        }

        try
        {
            if (_isRun())
            {
                SetHashLaunchState(HashLaunchState.AlreadyRunning);
                SetRunUi(isRunning: true);
                ReportLaunchFailure(
                    UiText.GetText("PatchReadiness.PlayAlreadyRunning"));
                return null;
            }
        }
        catch (Exception ex)
        {
            SetHashLaunchState(
                HashLaunchState.Failed,
                ex.Message);
            ReportLaunchFailure(
                UiText.Fmt(
                    "PatchReadiness.LaunchFailed",
                    ex.Message));
            return null;
        }

        // Cheats ticked but not yet enabled are not in patch_config.yml, so
        // RPCS3 would boot without them. Enabling itself is synchronous and
        // transactional, so any completed activation is already on disk here.
        if (Preview.SelChtOn &&
            !_confirm(
                UiText.GetText("Msg.LaunchWithPendingCheats"),
                UiText.GetText("PatchReadiness.LaunchAction")))
        {
            Log(UiText.GetText("Msg.LaunchCancelled"));
            return null;
        }

        var result = launch(
            install,
            selected.Game);
        switch (result.Error)
        {
            case GameLaunchError.None when result.Started:
                SetHashLaunchState(HashLaunchState.Started);
                SetRunUi(isRunning: true);
                Log(UiText.Fmt(
                    "PatchReadiness.PlayStarted",
                    selected.Title));
                break;
            case GameLaunchError.Rpcs3Missing:
                FailLaunch(UiText.GetText("PatchReadiness.LaunchRpcs3Missing"));
                break;
            case GameLaunchError.GameIdentityMissing:
                FailLaunch(UiText.Fmt(
                    "PatchReadiness.LaunchGameIdentityMissing",
                    result.Detail ?? selected.Serial));
                break;
            default:
                FailLaunch(result.Detail ?? UiText.GetText("Ui.Unknown"));
                break;
        }

        return result;
    }

    private void FailLaunch(string detail)
    {
        SetHashLaunchState(
            HashLaunchState.Failed,
            detail);
        ReportLaunchFailure(
            UiText.Fmt(
                "PatchReadiness.LaunchFailed",
                detail));
    }

    private void ReportLaunchFailure(string message)
    {
        Log(message);
        _info(
            message,
            UiText.GetText("PatchReadiness.LaunchAction"));
    }

    private async Task RefreshHashEvidenceAsync()
    {
        try
        {
            if (_isRun())
            {
                SetHashLaunchState(HashLaunchState.StillRunning);
                SetRunUi(isRunning: true);
                return;
            }
        }
        catch (Exception ex)
        {
            SetHashLaunchState(
                HashLaunchState.Failed,
                ex.Message);
            return;
        }

        SetRunUi(isRunning: false);
        await DoAsync();
    }

    private async void OnHCanaryHashChanged(
        object? sender,
        EventArgs e)
    {
        if (_disposed ||
            IsBusy ||
            string.IsNullOrWhiteSpace(ExePath) ||
            !File.Exists(ExePath))
        {
            return;
        }

        await DoAsync();
    }

    private bool CanRefreshHashEvidence()
    {
        return !_disposed &&
               GameList.SelGame is { InR3: true } &&
               !IsBusy &&
               File.Exists(ExePath);
    }

    private void SetRunUi(bool isRunning)
    {
        if (Set(
                ref _runUi,
                isRunning,
                nameof(RunUi)))
        {
            OnChange(nameof(CanMut));
            OnChange(nameof(CanSelectGame));
        }

        HCanary.SetAvail(
            IsBusy,
            isRunning);
        OnHashLaunchStateChanged();
        RaiseCmd();
    }

    private void ResetHashLaunchState()
    {
        _hashLaunchState = HashLaunchState.Ready;
        _hashLaunchDetail = null;
        ResetFingerprintCaptureState();
        OnHashLaunchStateChanged();
    }

    private void SetHashLaunchState(
        HashLaunchState state,
        string? detail = null)
    {
        _hashLaunchState = state;
        _hashLaunchDetail = detail;
        OnHashLaunchStateChanged();
    }

    private void OnHashLaunchStateChanged()
    {
        OnChange(nameof(NeedsHashEvidence));
        OnChange(nameof(HasCanaryDefinition));
        OnChange(nameof(HasCanaryFingerprint));
        OnChange(nameof(HasUnmatchedCanaryFingerprint));
        OnChange(nameof(NeedsCanaryFingerprint));
        OnChange(nameof(NeedsArtemisFingerprint));
        OnChange(nameof(ShowHashLaunchAction));
        OnChange(nameof(ShowHashRefreshAction));
        OnChange(nameof(HashLaunchHint));
        OnChange(nameof(ShowFingerprintCaptureAction));
        OnChange(nameof(ShowFingerprintCaptureStatus));
        OnChange(nameof(FingerprintCaptureStatus));
        OnPatchPresentationChanged();
        LaunchGameCmd.RaiseCan();
        PlayCmd.RaiseCan();
        HashRefreshCmd.RaiseCan();
        FingerprintCaptureCmd.RaiseCan();
        FingerprintReverifyCmd.RaiseCan();
        RaiseNclEvidenceStateChanged();
    }

    private enum HashLaunchState
    {
        Ready,
        Started,
        AlreadyRunning,
        StillRunning,
        Failed
    }
}
