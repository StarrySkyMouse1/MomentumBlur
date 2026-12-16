using System.Globalization;
using System.Windows;
using System.Windows.Data;
using System.Windows.Media;
using Mmod.App.ViewModels;
using Wpf.Ui.Controls;

namespace Mmod.App.Converters;

/// <summary>
/// 任务呈现态 → 视觉资源键。所有颜色都走 Fluent 主题资源，不硬编码十六进制。
/// ConverterParameter: border（卡片描边）/ text（状态文字）
/// </summary>
public sealed class TaskStateToBrushConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        var role = parameter as string ?? "text";
        var state = value as TaskPresentationState? ?? TaskPresentationState.Idle;
        var key = state switch
        {
            TaskPresentationState.Running => role == "border"
                ? "AccentControlElevationBorderBrush"
                : "AccentTextFillColorPrimaryBrush",
            TaskPresentationState.Paused => "SystemFillColorCautionBrush",
            TaskPresentationState.Success => "SystemFillColorSuccessBrush",
            TaskPresentationState.Danger => "SystemFillColorCriticalBrush",
            TaskPresentationState.Consuming => "SystemFillColorSuccessBrush",
            _ => role == "border" ? "ControlStrokeColorDefaultBrush" : "TextFillColorSecondaryBrush",
        };
        return Application.Current.TryFindResource(key) ?? DependencyProperty.UnsetValue;
    }

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}

/// <summary>进度条填充色：运行态主色、暂停态琥珀、其余灰。</summary>
public sealed class TaskProgressBrushConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        var state = value as TaskPresentationState? ?? TaskPresentationState.Idle;
        var key = state switch
        {
            TaskPresentationState.Running => "AccentFillColorDefaultBrush",
            TaskPresentationState.Paused => "SystemFillColorCautionBrush",
            TaskPresentationState.Success => "SystemFillColorSuccessBrush",
            TaskPresentationState.Danger => "SystemFillColorCriticalBrush",
            _ => "ControlStrongStrokeColorDefaultBrush",
        };
        return Application.Current.TryFindResource(key) ?? DependencyProperty.UnsetValue;
    }

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}

/// <summary>bool 取反后转 Visibility。</summary>
public sealed class InverseBooleanToVisibilityConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture) =>
        value is true ? Visibility.Collapsed : Visibility.Visible;

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}

/// <summary>使用强调色标记选中的分段按钮。</summary>
public sealed class BooleanToControlAppearanceConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture) =>
        value is true ? ControlAppearance.Primary : ControlAppearance.Secondary;

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}

/// <summary>
/// 配置验证状态（bool IsReady）→ Fluent 主题语义画刷。
/// ConverterParameter: indicator / text / border / background
/// </summary>
public sealed class ReadinessToBrushConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        var isReady = value is true;
        var role = parameter as string ?? "indicator";
        var primaryKey = role switch
        {
            "background" => isReady
                ? "SystemFillColorSuccessBackgroundBrush"
                : "SystemFillColorCriticalBackgroundBrush",
            _ => isReady
                ? "SystemFillColorSuccessBrush"
                : "SystemFillColorCriticalBrush",
        };

        var found = Application.Current?.TryFindResource(primaryKey);
        if (found is not null)
            return found;

        if (role == "background")
            return Application.Current?.TryFindResource("ControlFillColorDefaultBrush") ?? DependencyProperty.UnsetValue;

        return DependencyProperty.UnsetValue;
    }

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}
