using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using RacingHub.App.ViewModels;
using RacingHub.App.Views.Controls;
using RacingPedals.Core;

namespace RacingHub.App.Views;

/// <summary>
/// Calibration window 540×290 (brake/gas × zero/max). Stage machine and
/// transaction semantics ported from the original dialogs: Collecting only
/// on START/RETRY ACK, auto-COMMIT on candidate, Preview only via the
/// session preview gate, Save outcomes from the session verification,
/// heartbeat while open, Cancel on close except Ready/Saved.
/// </summary>
public partial class CalibrationDialog : Window
{
    private enum Stage { Ready, Collecting, Committing, Preview, Saved, Error, Refused, NotConfirmed }

    private readonly PedalsViewModel _vm;
    private readonly bool _isGas;
    private readonly bool _zeroKind;
    private readonly bool _isMulti;
    private readonly int _total;

    private Stage _stage = Stage.Ready;
    private int _candidateZero;
    private int _candidateSpan;
    private uint _attemptId;
    private bool _suppressCancel;
    private bool _saveInFlight;
    private DispatcherTimer? _closeTimer;

    private int _holdTotalMs;
    private int _holdStageKey = -1;
    private string _prevPhase = "";
    private string _lastPhase = "";
    private string _lastAttempt = "none";
    private string _lastReject = "";
    private bool _liveSeen;
    private DateTimeOffset _liveAt;

    private Brush Accent => _isGas
        ? (Brush)TryFindResource("AccentBrush")!
        : (Brush)TryFindResource("DangerBrush")!;
    private Brush TextBrushRes => (Brush)TryFindResource("TextBrush")!;
    private Brush DangerBrushRes => (Brush)TryFindResource("DangerBrush")!;

    private bool PreviewLocked => _stage is Stage.Preview or Stage.Saved or Stage.Refused or Stage.NotConfirmed;

    public CalibrationDialog(PedalsViewModel viewModel, bool isGas, bool zeroKind)
    {
        InitializeComponent();
        _vm = viewModel;
        _isGas = isGas;
        _zeroKind = zeroKind;
        _isMulti = isGas && !zeroKind;
        _total = _isMulti ? 5 : 1;

        Ring.AccentBrush = Accent;
        Strip.AccentBrush = Accent;
        MeasureBar.FillBrush = Accent;
        PreviewBar.FillBrush = Accent;
        ReadyArt.AccentBrush = Accent;
        MeasurePercent.Foreground = Accent;
        PreviewValue.Foreground = Accent;
        StyleActionButton(StartButton, Accent, isGas
            ? (Brush)TryFindResource("OnAccentBrush")!
            : (Brush)TryFindResource("TextBrush")!);
        StyleActionButton(SaveButton,
            (Brush)TryFindResource("AccentBrush")!,
            (Brush)TryFindResource("OnAccentBrush")!);
        StyleNeutralButton(RetryButton);
        StyleNeutralButton(CancelButton);
        StripRow.Visibility = _isMulti ? Visibility.Visible : Visibility.Collapsed;

        var session = _vm.Session;
        if (session is not null)
        {
            session.CalibrationStarted += OnStarted;
            session.CalibrationProgress += OnProgressEvent;
            session.CalibrationCandidate += OnCandidateEvent;
            session.CalibrationErrorLine += OnErrorLine;
            session.CalibrationSaveCompleted += OnSaveCompleted;
            session.CalibrationClosedByDevice += OnClosedByDevice;
            session.CalibrationPreviewReady += OnPreviewReady;
            session.SnapshotChanged += OnSnapshot;
        }

        _vm.Loc.PropertyChanged += OnLocChanged;

        Loaded += (_, _) =>
        {
            RefreshTexts();
            EnterReady();
            _vm.StartCalibrationHeartbeat();
        };
        Closed += OnClosed;
    }

    private void StyleActionButton(Button button, Brush background, Brush foreground)
    {
        button.Background = background;
        button.BorderBrush = background;
        button.BorderThickness = new Thickness(1);
        button.Foreground = foreground;
        button.FontFamily = new FontFamily("Segoe UI");
        button.FontSize = 14;
        button.FontWeight = FontWeights.SemiBold;
    }

    private void StyleNeutralButton(Button button)
    {
        button.Background = (Brush)TryFindResource("ActiveSurfaceBrush")!;
        button.BorderBrush = (Brush)TryFindResource("BorderBrush")!;
        button.BorderThickness = new Thickness(1);
        button.Foreground = TextBrushRes;
        button.FontFamily = new FontFamily("Segoe UI");
        button.FontSize = 14;
    }

    private string L(string key) => _vm.Loc[key];

    private string TitleKey => _zeroKind
        ? _isGas ? "Cal_TitleZeroGas" : "Cal_TitleZeroBrake"
        : _isGas ? "Cal_TitleMaxGas" : "Cal_TitleMaxBrake";

    private void OnLocChanged(object? sender, EventArgs e) => Ui(RefreshTexts);

    private void RefreshTexts()
    {
        TitleText.Text = L(TitleKey);
        Ring.UnitText = L("Cal_Seconds");
        StartButton.Content = L("Cal_Start");
        SaveButton.Content = L("Cal_Save");
        RetryButton.Content = L("Cal_Retry");
        CancelButton.Content = L("Common_Cancel");
        ReadyStageCount.Text = _isMulti ? $"0 / {_total}" : string.Empty;
        ReadyLine1.Text = _zeroKind ? L("Cal_PrepareZero1") : _isGas ? L("Cal_PrepareMaxGas1") : L("Cal_PrepareMaxBrake1");
        ReadyLine2.Text = _zeroKind ? L("Cal_PrepareZero2") : _isGas ? L("Cal_PrepareMaxGas2") : L("Cal_PrepareMaxBrake2");

        switch (_stage)
        {
            case Stage.Collecting:
            case Stage.Committing:
                RenderPhaseTexts();
                break;
            case Stage.Error:
                PhaseTitle.Text = L("Cal_ErrorTitle");
                break;
            case Stage.Preview:
                PreviewTitle.Text = L(_zeroKind ? "Cal_ResultZeroTitle" : "Cal_ResultMaxTitle");
                PreviewText.Text = _isMulti
                    ? L("Cal_GasAllAccepted") + "\n" + L("Cal_ResultCheckText")
                    : L("Cal_ResultCheckText");
                break;
            case Stage.Saved:
                PreviewTitle.Text = L("Cal_Saved");
                break;
            case Stage.Refused:
                PreviewTitle.Text = L("Cal_SaveRefused");
                PreviewText.Text = L("Cal_SaveRefusedText");
                break;
            case Stage.NotConfirmed:
                PreviewTitle.Text = L("Cal_SaveNotConfirmed");
                PreviewText.Text = L("Cal_ResultCheckText");
                break;
        }
    }

    // ---- screens ----

    private void ShowScreen(int which)
    {
        ReadyPanel.Visibility = which == 0 ? Visibility.Visible : Visibility.Collapsed;
        MeasurePanel.Visibility = which == 1 ? Visibility.Visible : Visibility.Collapsed;
        PreviewPanel.Visibility = which == 2 ? Visibility.Visible : Visibility.Collapsed;
    }

    private static void Place(Button button, double left, double width, bool visible)
    {
        button.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
        Canvas.SetLeft(button, left);
        button.Width = width;
    }

    private void SetButtons()
    {
        (StartButton.Visibility, SaveButton.Visibility, RetryButton.Visibility, CancelButton.Visibility) =
            (Visibility.Collapsed, Visibility.Collapsed, Visibility.Collapsed, Visibility.Collapsed);
        StartButton.IsDefault = false;
        switch (_stage)
        {
            case Stage.Ready:
                Place(StartButton, 0, 243, true);
                Place(CancelButton, 253, 243, true);
                StartButton.IsDefault = true;
                break;
            case Stage.Collecting:
            case Stage.Committing:
                Place(CancelButton, 0, 496, true);
                break;
            case Stage.Error:
                Place(RetryButton, 0, 243, true);
                Place(CancelButton, 253, 243, true);
                break;
            case Stage.Preview:
            case Stage.Refused:
            case Stage.NotConfirmed:
                Place(SaveButton, 0, 158, true);
                Place(RetryButton, 166, 160, true);
                Place(CancelButton, 334, 158, true);
                SaveButton.IsEnabled = !_saveInFlight;
                RetryButton.IsEnabled = !_saveInFlight;
                break;
            case Stage.Saved:
                break;
        }
    }

    private void EnterReady()
    {
        if (_vm.Session is not null) _vm.Session.AwaitingCalibrationPreview = false;
        _stage = Stage.Ready;
        ShowScreen(0);
        SetButtons();
    }

    private void EnterMeasuring()
    {
        // E8 I-2: the session-global preview flag lives only between a
        // candidate and its preview confirmation (original lifecycle).
        if (_vm.Session is not null) _vm.Session.AwaitingCalibrationPreview = false;
        _stage = Stage.Collecting;
        ShowScreen(1);
        SetButtons();
        PhaseTitle.Foreground = TextBrushRes;
        PhaseTitle.Text = L("Cal_Preparing");
        PhaseText.Text = string.Empty;
        if (_isMulti)
        {
            Strip.Set(_total, 0, 0, false);
            StageCount.Text = $"0 / {_total}";
            StageLabel.Text = L("Cal_GasStageFmt").Replace("{0}", "1");
            StageLabel.Foreground = (Brush)TryFindResource("SecondaryTextBrush")!;
        }

        Ring.Reset();
        Ring.Visibility = Visibility.Visible;
        MeasureMark.Visibility = Visibility.Collapsed;
        MeasureBar.Value = 0;
        MeasurePercent.Text = "0%";
        _lastPhase = "";
        _lastAttempt = "none";
        _lastReject = "";
    }

    private void EnterCommitting()
    {
        _stage = Stage.Committing;
        ShowScreen(1);
        SetButtons();
        PhaseTitle.Foreground = TextBrushRes;
        PhaseTitle.Text = L("Cal_Committing");
        PhaseText.Text = string.Empty;
        Ring.Reset();
        MeasureMark.Visibility = Visibility.Collapsed;
        Ring.Visibility = Visibility.Visible;
    }

    private void EnterPreview()
    {
        if (_vm.Session is not null) _vm.Session.AwaitingCalibrationPreview = false;
        _stage = Stage.Preview;
        _saveInFlight = false;
        ShowScreen(2);
        SetButtons();
        PreviewMark.Cross = false;
        PreviewMark.MarkBrush = (Brush)TryFindResource("AccentBrush")!;
        PreviewTitle.Foreground = (Brush)TryFindResource("AccentBrush")!;
        PreviewTitle.Text = L(_zeroKind ? "Cal_ResultZeroTitle" : "Cal_ResultMaxTitle");
        PreviewText.Text = _isMulti
            ? L("Cal_GasAllAccepted") + "\n" + L("Cal_ResultCheckText")
            : L("Cal_ResultCheckText");
    }

    private void EnterError()
    {
        if (_vm.Session is not null) _vm.Session.AwaitingCalibrationPreview = false;
        _stage = Stage.Error;
        ShowScreen(1);
        SetButtons();
        Ring.Reset();
        Ring.Visibility = Visibility.Collapsed;
        MeasureMark.Cross = true;
        MeasureMark.MarkBrush = DangerBrushRes;
        MeasureMark.Visibility = Visibility.Visible;
        PhaseTitle.Foreground = DangerBrushRes;
        PhaseTitle.Text = L("Cal_ErrorTitle");
        PhaseText.Text = string.Empty;
    }

    private void EnterSavedOutcome(PedalSaveOutcome outcome)
    {
        ShowScreen(2);
        if (outcome == PedalSaveOutcome.Saved)
        {
            _stage = Stage.Saved;
            SetButtons();
            PreviewMark.Cross = false;
            PreviewMark.MarkBrush = (Brush)TryFindResource("AccentBrush")!;
            PreviewTitle.Foreground = (Brush)TryFindResource("AccentBrush")!;
            PreviewTitle.Text = L("Cal_Saved");
            _vm.StopCalibrationHeartbeat();
            _closeTimer?.Stop();
            _closeTimer = new DispatcherTimer(DispatcherPriority.Normal) { Interval = TimeSpan.FromMilliseconds(1300) };
            _closeTimer.Tick += (_, _) =>
            {
                _closeTimer.Stop();
                if (IsVisible)
                {
                    try { DialogResult = true; } catch (InvalidOperationException) { }
                }
            };
            _closeTimer.Start();
        }
        else if (outcome == PedalSaveOutcome.ProvenRefused)
        {
            _stage = Stage.Refused;
            _saveInFlight = false;
            SetButtons();
            PreviewMark.Cross = true;
            PreviewMark.MarkBrush = DangerBrushRes;
            PreviewTitle.Foreground = DangerBrushRes;
            PreviewTitle.Text = L("Cal_SaveRefused");
            PreviewText.Text = L("Cal_SaveRefusedText");
        }
        else
        {
            _stage = Stage.NotConfirmed;
            _saveInFlight = false;
            SetButtons();
            PreviewMark.Cross = true;
            PreviewMark.MarkBrush = DangerBrushRes;
            PreviewTitle.Foreground = DangerBrushRes;
            PreviewTitle.Text = L("Cal_SaveNotConfirmed");
            PreviewText.Text = L("Cal_ResultCheckText");
        }
    }

    // ---- progress rendering (original UpdateProgress semantics) ----

    private bool LivePercentFresh()
        => _liveSeen && DateTimeOffset.UtcNow - _liveAt < TimeSpan.FromMilliseconds(400);

    private string MapPhase(string phase) => phase switch
    {
        "WAIT_IDLE" => _zeroKind ? L("Cal_ZeroTitle") : L("Cal_PhaseWaitIdle"),
        "WAIT_PRESS" => L("Cal_PhaseWaitPress"),
        "HOLD" => _zeroKind ? L("Cal_ZeroTitle") : L("Cal_MaxHoldTitle"),
        "WAIT_RELEASE" => L("Cal_PhaseWaitRelease"),
        "WAIT_RELEASE_BEFORE_RETRY" => L("Cal_PhaseWaitReleaseRetry"),
        _ => _stage == Stage.Collecting && _lastPhase == "" ? L("Cal_Preparing") : L("Cal_PhaseDefault"),
    };

    private string PhaseInstruction(string phase)
    {
        if (phase == "WAIT_IDLE" && _zeroKind)
            return L("Cal_ZeroHold1") + "\n" + L("Cal_ZeroHold2");
        if (phase == "HOLD" && !_zeroKind)
            return L("Cal_MaxHold1");
        return string.Empty;
    }

    private void RenderPhaseTexts()
    {
        bool accepted = _lastAttempt == "accepted";
        bool rejected = _lastAttempt == "rejected";
        if (rejected)
        {
            PhaseTitle.Foreground = DangerBrushRes;
            PhaseTitle.Text = _lastReject == "unstable" ? L("Cal_RejectedUnstable")
                : _lastReject == "early_release" ? L("Cal_RejectedEarly")
                : _lastPhase == "WAIT_PRESS" ? L("Cal_RejectedPressAgain")
                : L("Cal_RejectedReleaseFirst");
            PhaseText.Text = _isMulti ? L("Cal_RejectedText") : string.Empty;
        }
        else if (accepted)
        {
            PhaseTitle.Foreground = Accent;
            PhaseTitle.Text = L("Cal_AcceptedTitle");
            PhaseText.Text = L("Cal_AcceptedText");
        }
        else if (_stage == Stage.Collecting)
        {
            PhaseTitle.Foreground = TextBrushRes;
            PhaseTitle.Text = MapPhase(_lastPhase);
            PhaseText.Text = PhaseInstruction(_lastPhase);
        }
    }

    private void OnProgress(PedalCalibrationProgress p)
    {
        if (PreviewLocked) return;
        bool accepted = p.Attempt == "accepted";
        bool rejected = p.Attempt == "rejected";
        int acceptedNow = Math.Clamp(p.Stage + (accepted ? 1 : 0), 0, _total);
        _lastPhase = p.Phase;
        _lastAttempt = p.Attempt;
        _lastReject = p.RejectReason;

        bool holdActive = p.Phase == "HOLD" && p.HoldMs > 0;
        if (holdActive)
        {
            if (_prevPhase != "HOLD" || _holdStageKey != p.Stage)
            {
                _holdTotalMs = p.HoldMs;
                _holdStageKey = p.Stage;
            }
        }
        else
        {
            _holdStageKey = -1;
        }

        _prevPhase = p.Phase;

        if (!LivePercentFresh())
        {
            int shown = Math.Clamp(p.Percent, 0, 100);
            MeasurePercent.Text = shown.ToString(CultureInfo.InvariantCulture) + "%";
            MeasureBar.Value = shown;
        }

        if (_isMulti)
        {
            int activeIndex = accepted ? -1 : Math.Min(_total - 1, Math.Max(0, p.Stage));
            Strip.Set(_total, acceptedNow, activeIndex, rejected);
            StageCount.Text = $"{acceptedNow} / {_total}";
            string stageText;
            if (rejected)
                stageText = string.Format(CultureInfo.InvariantCulture, L("Cal_GasRetryStageFmt"), Math.Clamp(p.Stage + 1, 1, _total));
            else if (accepted)
                stageText = L("Cal_GasWaitRelease");
            else
                stageText = string.Format(CultureInfo.InvariantCulture, L("Cal_GasStageFmt"), Math.Clamp(p.Stage + 1, 1, _total));
            StageLabel.Text = stageText;
            StageLabel.Foreground = rejected
                ? DangerBrushRes
                : (Brush)TryFindResource("SecondaryTextBrush")!;
        }

        if (accepted || rejected)
        {
            Ring.Reset();
            MeasureMark.Cross = rejected;
            MeasureMark.MarkBrush = rejected ? DangerBrushRes : (Brush)TryFindResource("AccentBrush")!;
            MeasureMark.Visibility = Visibility.Visible;
            Ring.Visibility = Visibility.Collapsed;
        }
        else
        {
            MeasureMark.Visibility = Visibility.Collapsed;
            Ring.Visibility = Visibility.Visible;
            if (holdActive) Ring.StartHold(p.HoldMs, _holdTotalMs);
            else Ring.Reset();
        }

        RenderPhaseTexts();
    }

    // ---- session events (marshaled) ----

    private void Ui(Action action)
    {
        if (Dispatcher.CheckAccess()) action();
        else Dispatcher.BeginInvoke(action);
    }

    private void OnStarted(object? sender, PedalCalibrationStarted e) => Ui(() =>
    {
        bool zeroKind = e.Op.StartsWith("CAL0_", StringComparison.Ordinal);
        if (zeroKind != _zeroKind) return;
        char expected = _isGas ? 'T' : 'B';
        if (e.Channel != expected) return;
        _attemptId = e.AttemptId;
        if (_stage is Stage.Ready or Stage.Preview or Stage.Error or Stage.Refused or Stage.NotConfirmed)
            EnterMeasuring();
    });

    private void OnProgressEvent(object? sender, PedalCalibrationProgress e) => Ui(() =>
    {
        if (e.IsGas == _isGas && e.ZeroKind == _zeroKind && e.AttemptId == _attemptId)
            OnProgress(e);
    });

    private void OnCandidateEvent(object? sender, PedalCalibrationCandidate e) => Ui(() =>
    {
        if (e.IsGas != _isGas || e.ZeroKind != _zeroKind || e.AttemptId != _attemptId) return;
        if (_stage != Stage.Collecting) return;
        _candidateZero = e.CandidateZero;
        _candidateSpan = e.CandidateSpan;
        EnterCommitting();
        if (_vm.Session is not null) _vm.Session.AwaitingCalibrationPreview = true;
        _vm.SendCalibrationAttempt(_zeroKind, _isGas, "COMMIT");
    });

    private void OnPreviewReady(object? sender, EventArgs e) => Ui(() =>
    {
        if (_stage == Stage.Committing) EnterPreview();
    });

    private void OnErrorLine(object? sender, string line) => Ui(() =>
    {
        bool gas = line.Contains(" ch=T", StringComparison.Ordinal) || line.EndsWith(" T", StringComparison.Ordinal);
        bool brake = line.Contains(" ch=B", StringComparison.Ordinal) || line.EndsWith(" B", StringComparison.Ordinal);
        if ((gas && !_isGas) || (brake && _isGas)) return;
        if (_stage is Stage.Saved) return;
        EnterError();
    });

    private void OnSaveCompleted(object? sender, PedalCalibrationSaveCompleted e) => Ui(() =>
    {
        if (e.IsGas != _isGas || e.ZeroKind != _zeroKind) return;
        if (_stage is Stage.Saved) return;
        EnterSavedOutcome(e.Outcome);
    });

    private void OnClosedByDevice(object? sender, EventArgs e) => Ui(() =>
    {
        _suppressCancel = true;
        if (IsVisible)
        {
            try { DialogResult = false; } catch (InvalidOperationException) { }
        }
    });

    private void OnSnapshot(object? sender, PedalSnapshot? snap) => Ui(() =>
    {
        if (snap is null) return;
        var channel = snap.For(_isGas);
        int pc = PedalProtocol.AxisPercentValue(channel.Axis);
        _liveSeen = true;
        _liveAt = DateTimeOffset.UtcNow;
        MeasurePercent.Text = pc.ToString(CultureInfo.InvariantCulture) + "%";
        MeasureBar.Value = pc;
        if (PreviewLocked)
        {
            PreviewValue.Text = pc.ToString(CultureInfo.InvariantCulture) + "%";
            PreviewBar.Value = pc;
        }
    });

    // ---- buttons / lifecycle ----

    private void Start_Click(object sender, RoutedEventArgs e) => _vm.StartCalibration(_zeroKind, _isGas);

    private void Retry_Click(object sender, RoutedEventArgs e) => _vm.SendCalibrationAttempt(_zeroKind, _isGas, "RETRY");

    private void Save_Click(object sender, RoutedEventArgs e)
    {
        if (_saveInFlight) return;
        _saveInFlight = true;
        SaveButton.IsEnabled = false;
        RetryButton.IsEnabled = false;
        if (!_vm.SaveCalibration(_zeroKind, _isGas, _candidateZero, _candidateSpan))
        {
            _saveInFlight = false;
            SaveButton.IsEnabled = true;
            RetryButton.IsEnabled = true;
        }
    }

    private void Cancel_Click(object sender, RoutedEventArgs e)
    {
        if (IsVisible)
        {
            try { DialogResult = false; } catch (InvalidOperationException) { }
        }
    }

    private void OnClosed(object? sender, EventArgs e)
    {
        _vm.StopCalibrationHeartbeat();
        var session = _vm.Session;
        if (session is not null)
        {
            session.AwaitingCalibrationPreview = false;
            session.CalibrationStarted -= OnStarted;
            session.CalibrationProgress -= OnProgressEvent;
            session.CalibrationCandidate -= OnCandidateEvent;
            session.CalibrationErrorLine -= OnErrorLine;
            session.CalibrationSaveCompleted -= OnSaveCompleted;
            session.CalibrationClosedByDevice -= OnClosedByDevice;
            session.CalibrationPreviewReady -= OnPreviewReady;
            session.SnapshotChanged -= OnSnapshot;
        }

        _vm.Loc.PropertyChanged -= OnLocChanged;
        _closeTimer?.Stop();
        Ring.Reset();
        if (!_suppressCancel
            && !_vm.SuppressCalibrationCancelForSessionEnding
            && _stage is not (Stage.Ready or Stage.Saved)
            && _vm.Session?.IsConnected == true)
        {
            _vm.SendCalibrationAttempt(_zeroKind, _isGas, "CANCEL");
        }
    }
}
