using R3Config.Lang;
using R3Config.Application;

namespace R3Config.Vm;

public sealed partial class MainVm
{
    public bool ShowCanaryVerificationPanel =>
        Preview.HasCan &&
        (NeedsCanaryFingerprint ||
         HasCanaryMismatchToReverify ||
         IsFingerprintCaptureRunning ||
         _fingerprintCaptureError != GameFingerprintCaptureError.None);

    public bool ShowCanaryVerificationAction =>
        Preview.HasCan &&
        NeedsCanaryFingerprint &&
        !IsFingerprintCaptureRunning;

    // Hidden, not disabled, whenever reverification cannot start: an
    // RPCS3 session is already open or a capture is in progress.
    public bool ShowCanaryReverificationAction =>
        Preview.HasCan &&
        HasCanaryMismatchToReverify &&
        !RunUi &&
        !IsFingerprintCaptureRunning;

    public bool ShowCanaryVerificationText =>
        ShowCanaryVerificationPanel;

    private bool HasCanaryMismatchToReverify =>
        Preview.HasCanaryHashMismatch &&
        HasUnmatchedCanaryFingerprint;

    public string CanaryVerificationText
    {
        get
        {
            if (_fingerprintCaptureError !=
                GameFingerprintCaptureError.None ||
                IsFingerprintCaptureRunning)
            {
                return FingerprintCaptureStatus;
            }

            if (NeedsCanaryFingerprint)
            {
                return FingerprintCaptureStatus;
            }

            return HasCanaryMismatchToReverify
                ? UiText.GetText("PatchReadiness.VerifyMismatch")
                : string.Empty;
        }
    }

    public bool ShowArtemisVerificationPanel =>
        Preview.HasCht &&
        (NeedsArtemisFingerprint ||
         IsFingerprintCaptureRunning ||
         _fingerprintCaptureError != GameFingerprintCaptureError.None);

    public bool ShowArtemisVerificationAction =>
        Preview.HasCht &&
        NeedsArtemisFingerprint &&
        !IsFingerprintCaptureRunning;

    public string ArtemisVerificationText =>
        _fingerprintCaptureError != GameFingerprintCaptureError.None ||
        IsFingerprintCaptureRunning
            ? FingerprintCaptureStatus
            : NeedsArtemisFingerprint
                ? UiText.GetText("PatchReadiness.ArtemisVerifyNeeded")
                : string.Empty;

    private void OnPatchPresentationChanged()
    {
        OnChange(nameof(ShowArtemisVerificationPanel));
        OnChange(nameof(ShowArtemisVerificationAction));
        OnChange(nameof(ArtemisVerificationText));
        OnChange(nameof(ShowCanaryVerificationPanel));
        OnChange(nameof(ShowCanaryVerificationAction));
        OnChange(nameof(ShowCanaryReverificationAction));
        OnChange(nameof(ShowCanaryVerificationText));
        OnChange(nameof(CanaryVerificationText));
    }
}
