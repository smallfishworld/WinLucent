using System.Globalization;
using System.Windows;
using System.Windows.Data;
using System.Windows.Media;
using WinLucent.App.ViewModels;
using WinLucent.Core.Diagnostics;
using WinLucent.Core.Journal;
using WinLucent.Core.Optimization;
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

public sealed class IopsFormatConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        if (value is not double d || d <= 0.5)
        {
            return "0";
        }
        return d >= 1000.0 ? $"{d / 1000.0:F1}k/s" : $"{d:F0}/s";
    }

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) =>
        Binding.DoNothing;
}

public sealed class ProcessCategoryConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture) => value switch
    {
        ProcessCategory.ForegroundApp => "前台",
        ProcessCategory.BackgroundProcess => "后台",
        ProcessCategory.SystemOrProtected => "系统",
        _ => "--"
    };

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) =>
        Binding.DoNothing;
}

public sealed class ProcessCategoryBrushConverter : IValueConverter
{
    private static readonly SolidColorBrush ForegroundBrush = Freeze(Color.FromArgb(0x28, 0x00, 0x78, 0xD4));
    private static readonly SolidColorBrush BackgroundBrush = Freeze(Color.FromArgb(0x1E, 0x80, 0x80, 0x80));
    private static readonly SolidColorBrush SystemBrush = Freeze(Color.FromArgb(0x28, 0xD9, 0x77, 0x06));

    public object Convert(object value, Type targetType, object parameter, CultureInfo culture) => value switch
    {
        ProcessCategory.ForegroundApp => ForegroundBrush,
        ProcessCategory.SystemOrProtected => SystemBrush,
        _ => BackgroundBrush
    };

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) =>
        Binding.DoNothing;

    private static SolidColorBrush Freeze(Color c) { var b = new SolidColorBrush(c); b.Freeze(); return b; }
}

public sealed class SuggestedCleanupVisibilityConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture) =>
        value is DiagnosticSuggestedAction.OpenCleanupPreview ? Visibility.Visible : Visibility.Collapsed;

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) =>
        Binding.DoNothing;
}

public sealed class SuggestedRestartExplorerVisibilityConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture) =>
        value is DiagnosticSuggestedAction.RestartExplorer ? Visibility.Visible : Visibility.Collapsed;

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) =>
        Binding.DoNothing;
}

public sealed class SeverityToBrushConverter : IValueConverter
{
    private static readonly SolidColorBrush CriticalBrush = Freeze(Color.FromRgb(0xE8, 0x11, 0x23));
    private static readonly SolidColorBrush WarningBrush = Freeze(Color.FromRgb(0xD9, 0x77, 0x06));
    private static readonly SolidColorBrush InfoBrush = Freeze(Color.FromRgb(0x10, 0xB9, 0x81));
    private static readonly SolidColorBrush NeutralBrush = Freeze(Color.FromRgb(0x6B, 0x72, 0x80));

    public object Convert(object value, Type targetType, object parameter, CultureInfo culture) => value switch
    {
        DiagnosticSeverity.Critical => CriticalBrush,
        DiagnosticSeverity.Warning => WarningBrush,
        DiagnosticSeverity.Info => InfoBrush,
        _ => NeutralBrush
    };

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) =>
        Binding.DoNothing;

    private static SolidColorBrush Freeze(Color c) { var b = new SolidColorBrush(c); b.Freeze(); return b; }
}

public sealed class SeverityToLabelConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture) => value switch
    {
        DiagnosticSeverity.Critical => "严重",
        DiagnosticSeverity.Warning => "警告",
        DiagnosticSeverity.Info => "正常",
        DiagnosticSeverity.InsufficientData => "数据不足",
        _ => "--"
    };

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) =>
        Binding.DoNothing;
}

public sealed class HealthLevelToBrushConverter : IValueConverter
{
    private static readonly SolidColorBrush NormalBrush = Freeze(Color.FromRgb(0x10, 0xB9, 0x81));
    private static readonly SolidColorBrush WarningBrush = Freeze(Color.FromRgb(0xF5, 0x9E, 0x0B));
    private static readonly SolidColorBrush CriticalBrush = Freeze(Color.FromRgb(0xEF, 0x44, 0x44));

    public object Convert(object value, Type targetType, object parameter, CultureInfo culture) => (value as string) switch
    {
        "Critical" => CriticalBrush,
        "Warning" => WarningBrush,
        _ => NormalBrush
    };

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) =>
        Binding.DoNothing;

    private static SolidColorBrush Freeze(Color c) { var b = new SolidColorBrush(c); b.Freeze(); return b; }
}

public sealed class TabIndexEqualsConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture) =>
        value is int idx && parameter is string s && int.TryParse(s, out var target) && idx == target;

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) =>
        value is true && parameter is string s && int.TryParse(s, out var target) ? target : Binding.DoNothing;
}

public sealed class TabIndexToVisibilityConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture) =>
        value is int idx && parameter is string s && int.TryParse(s, out var target) && idx == target
            ? Visibility.Visible
            : Visibility.Collapsed;

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) =>
        Binding.DoNothing;
}

public sealed class BoolToStatusBadgeBrushConverter : IValueConverter
{
    private static readonly SolidColorBrush PositiveBrush = Freeze(Color.FromArgb(0x28, 0x10, 0xB9, 0x81));
    private static readonly SolidColorBrush MutedBrush = Freeze(Color.FromArgb(0x20, 0x80, 0x80, 0x80));
    private static readonly SolidColorBrush DangerBrush = Freeze(Color.FromArgb(0x2A, 0xE8, 0x11, 0x23));

    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        var isDangerWhenFalse = string.Equals(parameter as string, "danger", StringComparison.OrdinalIgnoreCase);
        return value is true ? PositiveBrush : (isDangerWhenFalse ? DangerBrush : MutedBrush);
    }

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) =>
        Binding.DoNothing;

    private static SolidColorBrush Freeze(Color c) { var b = new SolidColorBrush(c); b.Freeze(); return b; }
}

public sealed class ActionKindLabelConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture) => value switch
    {
        ActionKind.Cleanup => "空间清理",
        ActionKind.StartupDisable => "禁用启动项",
        ActionKind.StartupEnable => "启用启动项",
        ActionKind.StartupUndo => "撤销启动项",
        ActionKind.GracefulCloseApp => "关闭应用",
        ActionKind.IoPriorityLower => "降级 I/O",
        ActionKind.IoPriorityRestore => "恢复 I/O",
        ActionKind.RestartExplorer => "重启资源管理器",
        ActionKind.ServiceStartModeChange => "调整服务",
        ActionKind.ServiceStartModeUndo => "撤销服务",
        ActionKind.ScheduledTaskToggle => "计划任务",
        ActionKind.ScheduledTaskUndo => "撤销计划任务",
        ActionKind.PowerPlanSwitch => "电源计划",
        ActionKind.SystemTweakToggle => "系统微调",
        ActionKind.HibernateToggle => "休眠设置",
        _ => value?.ToString() ?? "--"
    };

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) =>
        Binding.DoNothing;
}

public sealed class ServiceTierBrushConverter : IValueConverter
{
    private static readonly SolidColorBrush ThirdPartyBrush = Freeze(Color.FromArgb(0x28, 0x00, 0x78, 0xD4));
    private static readonly SolidColorBrush OptionalBrush = Freeze(Color.FromArgb(0x28, 0xD9, 0x77, 0x06));
    private static readonly SolidColorBrush CoreBrush = Freeze(Color.FromArgb(0x1E, 0x80, 0x80, 0x80));

    public object Convert(object value, Type targetType, object parameter, CultureInfo culture) => value switch
    {
        ServiceSafetyTier.ThirdParty => ThirdPartyBrush,
        ServiceSafetyTier.SafeOptionalWindows => OptionalBrush,
        _ => CoreBrush
    };

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) =>
        Binding.DoNothing;

    private static SolidColorBrush Freeze(Color c) { var b = new SolidColorBrush(c); b.Freeze(); return b; }
}

public sealed class ServiceRunningBrushConverter : IValueConverter
{
    private static readonly SolidColorBrush RunningBrush = Freeze(Color.FromArgb(0x28, 0x10, 0xB9, 0x81));
    private static readonly SolidColorBrush StoppedBrush = Freeze(Color.FromArgb(0x1E, 0x80, 0x80, 0x80));

    public object Convert(object value, Type targetType, object parameter, CultureInfo culture) =>
        value is ServiceRunningStateKind.Running ? RunningBrush : StoppedBrush;

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) =>
        Binding.DoNothing;

    private static SolidColorBrush Freeze(Color c) { var b = new SolidColorBrush(c); b.Freeze(); return b; }
}

public sealed class ActionStatusLabelConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture) => value switch
    {
        ActionStatus.Completed => "已完成",
        ActionStatus.CompletedRecovered => "已核实完成",
        ActionStatus.PartialSuccess => "部分完成",
        ActionStatus.Failed => "失败",
        ActionStatus.ConflictAborted => "冲突中止",
        ActionStatus.NotApplied => "未生效",
        ActionStatus.Interrupted => "已中断",
        ActionStatus.VerificationRequired => "待核实",
        ActionStatus.Pending => "待执行",
        _ => value?.ToString() ?? "--"
    };

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) =>
        Binding.DoNothing;
}
