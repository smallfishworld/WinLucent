using System.Globalization;
using System.Windows;
using System.Windows.Data;
using WinLucent.App.ViewModels;
using WinLucent.Core.Diagnostics;
using WinLucent.Core.Telemetry;

namespace WinLucent.App.Converters;

public sealed class BoolToVisibilityConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture) =>
        value is true ? Visibility.Visible : Visibility.Collapsed;

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) =>
        value is Visibility.Visible;
}

public sealed class NonEmptyStringToVisibilityConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture) =>
        value is string s && !string.IsNullOrWhiteSpace(s) ? Visibility.Visible : Visibility.Collapsed;

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) =>
        Binding.DoNothing;
}

public sealed class BytesToHumanConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture) => value switch
    {
        ulong u => ByteFormatHelper.FormatBytes(u),
        long l when l >= 0 => ByteFormatHelper.FormatBytes((ulong)l),
        double d => ByteFormatHelper.FormatBytesPerSec(d),
        _ => "--"
    };

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) =>
        Binding.DoNothing;
}

public sealed class ProcessCategoryConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture) => value switch
    {
        ProcessCategory.ForegroundApp => "前台应用",
        ProcessCategory.BackgroundProcess => "后台进程",
        ProcessCategory.SystemOrProtected => "系统/受保护",
        _ => "--"
    };

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) =>
        Binding.DoNothing;
}

public sealed class SuggestedCleanupVisibilityConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture) =>
        value is DiagnosticSuggestedAction.OpenCleanupPreview ? Visibility.Visible : Visibility.Collapsed;

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) =>
        Binding.DoNothing;
}
