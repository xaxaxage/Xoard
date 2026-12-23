using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Xoard.App.ViewModels;

namespace Xoard.App.Views;

/// <summary>Туннели одной строкой: для раскладок, где нет колонки справа («Док» и «Лента»).</summary>
public sealed partial class TunnelsBar : UserControl
{
    public static readonly DependencyProperty VmProperty = DependencyProperty.Register(
        nameof(Vm), typeof(MainViewModel), typeof(TunnelsBar), new PropertyMetadata(null, (d, _) => ((TunnelsBar)d).Bindings.Update()));

    public TunnelsBar()
    {
        InitializeComponent();
    }

    public MainViewModel? Vm
    {
        get => (MainViewModel?)GetValue(VmProperty);
        set => SetValue(VmProperty, value);
    }
}
