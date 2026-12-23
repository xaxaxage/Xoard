using Microsoft.UI.Xaml.Controls;
using Xoard.App.ViewModels;

namespace Xoard.App.Views;

/// <summary>Подменю «В группу» в меню плитки: группы, «Без группы», «Новая группа…». Строится при каждом открытии.</summary>
internal static class GroupMenu
{
    public const string Tag = "groups";

    public static void Fill(MenuFlyout menu, MainViewModel vm)
    {
        if (menu.Target?.DataContext is not SoundItem item
            || menu.Items.OfType<MenuFlyoutSubItem>().FirstOrDefault(i => i.Tag as string == Tag) is not { } sub)
        {
            return;
        }

        sub.Items.Clear();
        var groups = vm.GroupNames;
        foreach (var group in groups)
            sub.Items.Add(Entry(group, string.Equals(item.File.Group, group, StringComparison.OrdinalIgnoreCase), () => vm.MoveToGroup(item, group)));
        if (groups.Count > 0)
        {
            sub.Items.Add(Entry("Без группы", item.File.Group is null, () => vm.MoveToGroup(item, null)));
            sub.Items.Add(new MenuFlyoutSeparator());
        }

        var add = new MenuFlyoutItem { Text = "Новая группа…", Icon = new FontIcon { Glyph = "" } };
        add.Click += (_, _) => vm.RequestNewGroup(item);
        sub.Items.Add(add);
    }

    private static RadioMenuFlyoutItem Entry(string text, bool current, Action move)
    {
        var entry = new RadioMenuFlyoutItem { Text = text, IsChecked = current, GroupName = "SoundGroupMenu" };
        if (!current)
            entry.Click += (_, _) => move();
        return entry;
    }
}
