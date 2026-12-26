using System.Globalization;
using System.Windows;
using System.Windows.Data;
using System.Windows.Media;

namespace RacingHub.App.Converters;

/// <summary>Maps a status-kind token ("ok" / "error" / "warn" / "neutral") to the design
/// brush: success green for confirmed/saved, danger red for errors/unconfirmed,
/// warning amber for unsaved session changes, secondary text brush otherwise.</summary>
public sealed class StatusBrushConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        string kind = value as string ?? "neutral";
        string key = kind switch
        {
            "ok" => "SuccessBrush",
            "error" => "DangerBrush",
            "warn" => "WarningBrush",
            _ => "SecondaryTextBrush",
        };
        object? brush = Application.Current?.TryFindResource(key);
        return brush ?? kind switch
        {
            "ok" => Brushes.LimeGreen,
            "error" => Brushes.Red,
            "warn" => Brushes.Gold,
            _ => Brushes.Gray,
        };
    }

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) =>
        value is Brush brush && brush == Brushes.Red ? "error" : "neutral";
}
