using System.Collections.Specialized;
using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using RacingHub.App.ViewModels;

namespace RacingHub.App.Views;

/// <summary>
/// E8.4 Diagnostics page (real session counters + bounded journal, newest first).
/// Scroll behaviour (E8.4-fix1): while the user sits at the top of the journal,
/// new entries appear immediately; while they are reading older entries, their
/// position is preserved by shifting the offset by the added content height.
/// Filter changes reset the view to the top.
/// </summary>
public partial class DiagnosticsPage : UserControl
{
    private DiagnosticsViewModel? _diagnostics;
    private bool _adjustScheduled;
    private bool _resetPending;
    private double _pendingOffset;
    private double _pendingExtent;

    public DiagnosticsPage()
    {
        InitializeComponent();
        DataContextChanged += OnDataContextChanged;
    }

    // E12.2/E12.3 addition: opens the public issue form in the system browser.
    // Nothing (logs, settings, device data) is sent automatically — the user
    // composes the report themselves in the browser.
    private void ReportProblem_Click(object sender, RoutedEventArgs e)
        => BrowserLauncher.TryOpen(RepositoryInfo.NewIssueUrl);

    private void OnDataContextChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (_diagnostics is not null)
        {
            _diagnostics.VisibleEntries.CollectionChanged -= OnVisibleEntriesChanged;
            _diagnostics.PropertyChanged -= OnDiagnosticsPropertyChanged;
            _diagnostics = null;
        }

        if (e.NewValue is MainViewModel vm)
        {
            _diagnostics = vm.Diagnostics;
            _diagnostics.VisibleEntries.CollectionChanged += OnVisibleEntriesChanged;
            _diagnostics.PropertyChanged += OnDiagnosticsPropertyChanged;
        }
    }

    private void OnDiagnosticsPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(DiagnosticsViewModel.SelectedFilter))
        {
            _resetPending = true;
        }
    }

    private void OnVisibleEntriesChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        if (LogViewer is null)
        {
            return;
        }

        if (_resetPending)
        {
            _resetPending = false;
            ScheduleScroll(resetToTop: true);
            return;
        }

        if (_adjustScheduled)
        {
            return;
        }

        _pendingOffset = LogViewer.VerticalOffset;
        _pendingExtent = LogViewer.ExtentHeight;
        _adjustScheduled = true;
        ScheduleScroll(resetToTop: false);
    }

    private void ScheduleScroll(bool resetToTop)
    {
        double targetOffset = resetToTop ? 0 : _pendingOffset;
        double oldExtent = _pendingExtent;
        bool wasAtTop = resetToTop || targetOffset <= 0.5;

        Dispatcher.BeginInvoke(() =>
        {
            _adjustScheduled = false;
            if (LogViewer is null)
            {
                return;
            }

            if (wasAtTop)
            {
                LogViewer.ScrollToTop();
                return;
            }

            double delta = LogViewer.ExtentHeight - oldExtent;
            double target = Math.Max(0, targetOffset + delta);
            LogViewer.ScrollToVerticalOffset(target);
        }, DispatcherPriority.Background);
    }
}
