using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Windows.ApplicationModel.DataTransfer;
using Xoard.App.ViewModels;

namespace Xoard.App.Views;

/// <summary>
/// Вкладки групп над звуками (во всех трёх раскладках): клик — открыть группу, правая кнопка по группе —
/// переименовать или удалить, плитку звука можно перетащить на вкладку — звук переедет в эту группу.
/// </summary>
public sealed partial class GroupTabsView : UserControl
{
    public static readonly DependencyProperty VmProperty = DependencyProperty.Register(
        nameof(Vm), typeof(MainViewModel), typeof(GroupTabsView), new PropertyMetadata(null, (d, _) => ((GroupTabsView)d).Bindings.Update()));

    public GroupTabsView()
    {
        InitializeComponent();
    }

    public MainViewModel? Vm
    {
        get => (MainViewModel?)GetValue(VmProperty);
        set => SetValue(VmProperty, value);
    }

    /// <summary>
    /// Вкладку открыли мышью, клавишами-стрелками или через экранного диктора. Отметку, которую поставила
    /// сама привязка (вкладка уже открыта), пропускаем.
    /// </summary>
    private void OnTabChecked(object sender, RoutedEventArgs e)
    {
        if (sender is RadioButton { DataContext: GroupTab { IsSelected: false } tab })
            Vm?.SelectGroup(tab.Key);
    }

    /// <summary>Клик и по уже открытой вкладке: сбрасывает поиск.</summary>
    private void OnTabClick(object sender, RoutedEventArgs e)
    {
        if (sender is RadioButton { DataContext: GroupTab tab })
            Vm?.SelectGroup(tab.Key);
    }

    private static bool Holds(GroupTab tab, SoundItem sound) => tab.Key switch
    {
        "" => sound.File.Group is null,
        var g => string.Equals(sound.File.Group, g, StringComparison.OrdinalIgnoreCase),
    };

    private void OnTabDragOver(object sender, DragEventArgs e)
    {
        if (Vm?.DraggedSound is not { } sound || sender is not RadioButton { DataContext: GroupTab { AcceptsSounds: true } tab } button || Holds(tab, sound))
            return;
        e.AcceptedOperation = DataPackageOperation.Move;
        e.DragUIOverride.Caption = $"В «{tab.Title}»";
        e.DragUIOverride.IsGlyphVisible = false;
        button.BorderBrush = (Microsoft.UI.Xaml.Media.Brush)Application.Current.Resources["XPrimary"];
        e.Handled = true;
    }

    private void OnTabDragLeave(object sender, DragEventArgs e)
    {
        if (sender is RadioButton button)
            button.ClearValue(BorderBrushProperty);
    }

    private void OnTabDrop(object sender, DragEventArgs e)
    {
        if (sender is RadioButton button)
            button.ClearValue(BorderBrushProperty);
        if (Vm is not { DraggedSound: { } sound } vm || sender is not FrameworkElement { DataContext: GroupTab { AcceptsSounds: true } tab })
            return;
        e.Handled = true;
        vm.DraggedSound = null;

        // Перенос — когда сетка закончит своё перетаскивание
        DispatcherQueue.TryEnqueue(() => vm.MoveToGroup(sound, tab.Key is "" ? null : tab.Key));
    }

    private void OnTabContextRequested(UIElement sender, ContextRequestedEventArgs args)
    {
        if (sender is not FrameworkElement { DataContext: GroupTab { IsGroup: true } tab } element)
            return;
        args.Handled = true;
        var menu = new MenuFlyout();
        menu.Items.Add(new MenuFlyoutItem { Text = "Переименовать…", Icon = new FontIcon { Glyph = "" }, Command = tab.RenameCommand });
        menu.Items.Add(new MenuFlyoutItem { Text = "Показать в папке", Icon = new FontIcon { Glyph = "" }, Command = Vm?.ShowGroupFolderCommand, CommandParameter = tab.Key });
        menu.Items.Add(new MenuFlyoutSeparator());
        menu.Items.Add(new MenuFlyoutItem { Text = "Удалить группу", Icon = new FontIcon { Glyph = "" }, Command = tab.DeleteCommand });
        var options = new FlyoutShowOptions();
        if (args.TryGetPosition(element, out var point))
            options.Position = point;
        menu.ShowAt(element, options);
    }
}
