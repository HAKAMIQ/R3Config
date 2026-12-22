using System;
using R3Config.Lang;
using R3Config.Svc;
using R3Config.View;

namespace R3Config.Vm;

public sealed partial class MainVm : VmBase
{
    private bool CanOpenNclImport()
    {
        return !_disposed &&
               _install is not null &&
               GameList.SelGame is { InR3: true } &&
               !IsBusy &&
               !IsFingerprintCaptureRunning;
    }

    private void OpenNclImport()
    {
        var install = _install;
        var selected = GameList.SelGame;

        if (install is null ||
            selected is null)
        {
            return;
        }

        LoadR3Ui();

        var viewModel = new NclImportVm(
            _flow,
            install,
            selected.Game,
            selected.Game.Title,
            Preview.Enabled(),
            _isRun,
            _confirm,
            host: CreateNclEvidenceHost());
        var applied = false;

        try
        {
            if (UiDlg.ShowNclImport(viewModel))
            {
                if (!string.IsNullOrWhiteSpace(
                        viewModel.ResMsg))
                {
                    Log(viewModel.ResMsg);
                }

                LoadBkp();
                LoadPat();
                MakePrev();
                RefreshGameSetupPlan();
                applied = true;
            }
        }
        catch (Exception ex)
        {
            UiDlg.Error(
                ex.Message,
                UiText.GetText("Patch.Ncl.Title"));
        }
        finally
        {
            // The dialog is modal and gone: drop its subscriptions and its
            // evidence demand so nothing outlives it.
            viewModel.Detach();
            LoadR3Ui();
        }

        // Only a question: the window itself already said what was applied.
        if (applied && CanLaunchSelectedGame(LaunchInstall))
        {
            ReportApplied(viewModel.ResMsg, UiText.GetText("Patch.Ncl.Title"));
        }
    }
}
