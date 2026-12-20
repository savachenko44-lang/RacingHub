using System.Windows;

namespace RacingHub.App.Views;

/// <summary>
/// E15.3 compact first-run dialog (same WindowChrome/panel treatment as the
/// other Racing Hub dialogs; not a setup wizard). All texts bind live to
/// the LocalizationService via the MainViewModel DataContext, so switching
/// RU/EN here retranslate the dialog immediately. The four behavior
/// toggles are dialog-local temporary values (all off by default): nothing
/// is persisted or activated while the dialog is open — App applies them
/// only after the dialog closes. X/Esc (IsCancel) returns false and is
/// handled by App exactly like the start button except that the options
/// stay off.
/// </summary>
public partial class WelcomeDialog : Window
{
    public static readonly DependencyProperty StartWithWindowsProperty =
        DependencyProperty.Register(nameof(StartWithWindows), typeof(bool), typeof(WelcomeDialog), new PropertyMetadata(false));

    public static readonly DependencyProperty StartInTrayProperty =
        DependencyProperty.Register(nameof(StartInTray), typeof(bool), typeof(WelcomeDialog), new PropertyMetadata(false));

    public static readonly DependencyProperty MinimizeToTrayProperty =
        DependencyProperty.Register(nameof(MinimizeToTray), typeof(bool), typeof(WelcomeDialog), new PropertyMetadata(false));

    public static readonly DependencyProperty CloseToTrayProperty =
        DependencyProperty.Register(nameof(CloseToTray), typeof(bool), typeof(WelcomeDialog), new PropertyMetadata(false));

    public WelcomeDialog()
    {
        InitializeComponent();
    }

    public bool StartWithWindows
    {
        get => (bool)GetValue(StartWithWindowsProperty);
        set => SetValue(StartWithWindowsProperty, value);
    }

    public bool StartInTray
    {
        get => (bool)GetValue(StartInTrayProperty);
        set => SetValue(StartInTrayProperty, value);
    }

    public bool MinimizeToTray
    {
        get => (bool)GetValue(MinimizeToTrayProperty);
        set => SetValue(MinimizeToTrayProperty, value);
    }

    public bool CloseToTray
    {
        get => (bool)GetValue(CloseToTrayProperty);
        set => SetValue(CloseToTrayProperty, value);
    }

    private void Start_Click(object sender, RoutedEventArgs e) => DialogResult = true;

    private void Cancel_Click(object sender, RoutedEventArgs e) => DialogResult = false;
}
