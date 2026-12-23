using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Xoard.App.ViewModels;

namespace Xoard.App.Views;

/// <summary>
/// Туннели между программой и Discord: в «Пульте» — карточка справа, в «Доке» и «Ленте» — то же во
/// всплывающем окошке строки <see cref="TunnelsBar"/>.
/// </summary>
public sealed partial class TunnelsView : UserControl
{
    public static readonly DependencyProperty VmProperty = DependencyProperty.Register(
        nameof(Vm), typeof(MainViewModel), typeof(TunnelsView), new PropertyMetadata(null, (d, _) => ((TunnelsView)d).Bindings.Update()));

    public TunnelsView()
    {
        InitializeComponent();
    }

    public MainViewModel? Vm
    {
        get => (MainViewModel?)GetValue(VmProperty);
        set => SetValue(VmProperty, value);
    }
}
