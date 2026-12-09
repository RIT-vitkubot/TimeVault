using System.Windows;
using System.Windows.Controls;
using Wpf.Ui.Controls;

namespace TimeVault.Tray.Controls;

/// <summary>Windows 11 Settings-style row: icon, header + description on the left, control on the right, optional content below.</summary>
public sealed class SettingRow : ContentControl
{
    public static readonly DependencyProperty HeaderProperty = DependencyProperty.Register(nameof(Header), typeof(string), typeof(SettingRow), new PropertyMetadata(""));
    public static readonly DependencyProperty DescriptionProperty = DependencyProperty.Register(nameof(Description), typeof(string), typeof(SettingRow), new PropertyMetadata(null));
    public static readonly DependencyProperty IconProperty = DependencyProperty.Register(nameof(Icon), typeof(SymbolRegular), typeof(SettingRow), new PropertyMetadata(SymbolRegular.Empty));
    public static readonly DependencyProperty BottomProperty = DependencyProperty.Register(nameof(Bottom), typeof(object), typeof(SettingRow), new PropertyMetadata(null));

    public string Header { get => (string)GetValue(HeaderProperty); set => SetValue(HeaderProperty, value); }
    public string? Description { get => (string?)GetValue(DescriptionProperty); set => SetValue(DescriptionProperty, value); }
    public SymbolRegular Icon { get => (SymbolRegular)GetValue(IconProperty); set => SetValue(IconProperty, value); }
    public object? Bottom { get => GetValue(BottomProperty); set => SetValue(BottomProperty, value); }
}
