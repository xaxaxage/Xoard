using System.Collections.ObjectModel;
using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.UI.Xaml.Controls;
using Xoard.Core.Library;

namespace Xoard.App.ViewModels;

/// <summary>Окно спрашивает имя: <paramref name="Apply"/> возвращает текст ошибки или null (тогда окно закрывается).</summary>
public sealed record NamePrompt(string Title, string Initial, string Action, Func<string, string?> Apply);

/// <summary>Окно спрашивает подтверждение.</summary>
public sealed record ConfirmPrompt(string Title, string Text, string Action, Action Confirmed);

/// <summary>Вкладка над звуками: «Все», группа (подпапка папки звуков) или «Без группы».</summary>
public sealed partial class GroupTab : ObservableObject
{
    private readonly MainViewModel host;

    public GroupTab(MainViewModel host, string? key, string title)
    {
        this.host = host;
        Key = key;
        Title = title;
    }

    /// <summary>null — «Все», "" — «Без группы», иначе имя группы.</summary>
    public string? Key { get; }

    public string Title { get; }

    /// <summary>Настоящая группа (её можно переименовать, удалить, перетащить в неё звук).</summary>
    public bool IsGroup => Key is { Length: > 0 };

    /// <summary>В неё можно перетащить звук: группа или «Без группы».</summary>
    public bool AcceptsSounds => Key is not null;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CountText), nameof(AutomationName))]
    public partial int Count { get; set; }

    [ObservableProperty]
    public partial bool IsSelected { get; set; }

    public string CountText => Count.ToString(CultureInfo.InvariantCulture);

    public string AutomationName => $"{Title}, {Count}";

    [RelayCommand]
    private void Rename() => host.RequestRenameGroup(this);

    [RelayCommand]
    private void Delete() => host.RequestDeleteGroup(this);
}

/// <summary>Группы звуков: вкладки над плитками, перенос звуков, создание, переименование и удаление групп.</summary>
public sealed partial class MainViewModel
{
    private const string NoGroupTitle = "Без группы";

    /// <summary>Открытая вкладка: null — «Все», "" — «Без группы», иначе имя группы.</summary>
    private string? selectedGroup;

    public event Action<NamePrompt>? NamePromptRequested;

    public event Action<ConfirmPrompt>? ConfirmRequested;

    public ObservableCollection<GroupTab> GroupTabs { get; } = [];

    /// <summary>Плитка, которую сейчас тащат (чтобы бросить её на вкладку группы).</summary>
    public SoundItem? DraggedSound { get; set; }

    /// <summary>Имена групп по алфавиту.</summary>
    public IReadOnlyList<string> GroupNames => [.. GroupTabs.Where(t => t.IsGroup).Select(t => t.Key!)];

    /// <summary>Открыта пустая группа (и поиск пуст) — показать подсказку, как её наполнить.</summary>
    public bool IsGroupEmpty => IsSearchEmpty && selectedGroup is not null && Sounds.Count > 0 && VisibleSounds.Count == 0;

    public string EmptyGroupText => selectedGroup == ""
        ? "Все звуки разложены по группам."
        : "В группе пока пусто. Перетащите сюда звук или выберите «В группу» в его меню.";

    /// <summary>Куда класть новые звуки из окна (добавленные, сохранённые клипы): в открытую группу.</summary>
    private string? TargetGroup => selectedGroup is { Length: > 0 } g ? g : null;

    /// <summary>Перечитать список групп (подпапок) и обновить вкладки.</summary>
    private void RebuildGroups()
    {
        IReadOnlyList<string> folders;
        try
        {
            folders = library.Groups();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            folders = [];
        }

        var names = folders
            .Union(Sounds.Select(s => s.File.Group).OfType<string>(), StringComparer.OrdinalIgnoreCase)
            .OrderBy(n => n, StringComparer.CurrentCultureIgnoreCase)
            .ToList();

        if (selectedGroup is { Length: > 0 } open && !names.Contains(open, StringComparer.OrdinalIgnoreCase))
            selectedGroup = null;
        if (selectedGroup is { Length: > 0 } same)
            selectedGroup = names.First(n => string.Equals(n, same, StringComparison.OrdinalIgnoreCase));
        if (selectedGroup == "" && names.Count == 0)
            selectedGroup = null;

        var wanted = new List<(string? Key, string Title)> { (null, "Все") };
        wanted.AddRange(names.Select(n => ((string?)n, n)));
        if (names.Count > 0)
            wanted.Add(("", NoGroupTitle));

        if (!GroupTabs.Select(t => t.Key).SequenceEqual(wanted.Select(w => w.Key), StringComparer.Ordinal))
        {
            GroupTabs.Clear();
            foreach (var (key, title) in wanted)
                GroupTabs.Add(new GroupTab(this, key, title));
        }

        UpdateGroupTabs();
    }

    /// <summary>Числа на вкладках и какая открыта.</summary>
    private void UpdateGroupTabs()
    {
        foreach (var tab in GroupTabs)
        {
            tab.Count = tab.Key switch
            {
                null => Sounds.Count,
                "" => Sounds.Count(s => s.File.Group is null),
                var g => Sounds.Count(s => string.Equals(s.File.Group, g, StringComparison.OrdinalIgnoreCase)),
            };
            tab.IsSelected = string.Equals(tab.Key, selectedGroup, StringComparison.Ordinal);
        }

        OnPropertyChanged(nameof(IsGroupEmpty));
        OnPropertyChanged(nameof(EmptyGroupText));
    }

    /// <summary>Звук на открытой вкладке.</summary>
    private bool InSelectedGroup(SoundItem item) => selectedGroup switch
    {
        null => true,
        "" => item.File.Group is null,
        var g => string.Equals(item.File.Group, g, StringComparison.OrdinalIgnoreCase),
    };

    /// <summary>Открыть вкладку. Поиск при этом сбрасывается — он ищет по всем группам.</summary>
    public void SelectGroup(string? key)
    {
        if (string.Equals(key, selectedGroup, StringComparison.Ordinal) && IsSearchEmpty)
            return;
        selectedGroup = key;
        config = config with { SoundGroup = key };
        ScheduleSave();
        if (!IsSearchEmpty)
            SearchText = "";
        UpdateGroupTabs();
        RefreshVisible();
    }

    /// <summary>Перенести звук в группу (null — «Без группы»).</summary>
    public void MoveToGroup(SoundItem item, string? group)
    {
        if (string.Equals(item.File.Group, group, StringComparison.OrdinalIgnoreCase))
            return;
        try
        {
            var oldKey = item.File.Key;
            var file = library.MoveToGroup(item.File, group);
            ApplyMove(item, oldKey, file);
            RefreshVisible();
            SaveOrder();
            ShowToast($"«{item.Name}» — в группе «{group ?? NoGroupTitle}».", InfoBarSeverity.Success);
        }
        catch (SoundLibraryException ex)
        {
            ShowToast(ex.Message, InfoBarSeverity.Error);
        }
    }

    /// <summary>Файл звука переехал: ключ, клавиша и загрузка — по новому пути; место в списке то же.</summary>
    private void ApplyMove(SoundItem item, string oldKey, SoundFile file)
    {
        byFile.TryRemove(oldKey, out _);
        byFile[file.Key] = item;
        MoveHotkey(oldKey, file.Key);
        item.File = file;
        item.Name = file.Name;

        // Старый ключ движка остаётся за плиткой, пока звук доигрывает; загрузка — уже из нового места
        item.Handle = null;
        item.IsLoading = true;
        _ = LoadAsync(item);
    }

    [RelayCommand]
    private void NewGroup() => RequestNewGroup();

    /// <summary>Открыть папку группы в проводнике.</summary>
    [RelayCommand]
    private void ShowGroupFolder(string? group)
    {
        var folder = library.FolderOf(group is { Length: > 0 } ? group : null);
        if (Directory.Exists(folder))
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("explorer.exe", $"\"{folder}\"") { UseShellExecute = true });
    }

    /// <summary>«+ Группа» или «В группу → Новая группа…» (тогда звук сразу переносится в неё).</summary>
    public void RequestNewGroup(SoundItem? moveItem = null) =>
        NamePromptRequested?.Invoke(new NamePrompt("Новая группа", "", "Создать", name => CreateGroup(name, moveItem)));

    private string? CreateGroup(string name, SoundItem? moveItem)
    {
        string created;
        try
        {
            created = library.CreateGroup(name);
        }
        catch (SoundLibraryException ex)
        {
            return ex.Message;
        }

        RebuildGroups();
        if (moveItem is not null)
        {
            MoveToGroup(moveItem, created);
            RebuildGroups();
        }
        else
        {
            SelectGroup(created);
            ShowToast($"Группа «{created}» создана. Перетащите в неё звуки или выберите «В группу» в меню звука.", InfoBarSeverity.Success);
        }

        return null;
    }

    public void RequestRenameGroup(GroupTab tab)
    {
        if (!tab.IsGroup)
            return;
        NamePromptRequested?.Invoke(new NamePrompt("Переименовать группу", tab.Key!, "Сохранить", name => RenameGroup(tab.Key!, name)));
    }

    private string? RenameGroup(string group, string name)
    {
        string renamed;
        try
        {
            renamed = library.RenameGroup(group, name);
        }
        catch (SoundLibraryException ex)
        {
            return ex.Message;
        }

        if (string.Equals(renamed, group, StringComparison.Ordinal))
            return null;
        foreach (var item in Sounds.Where(s => string.Equals(s.File.Group, group, StringComparison.OrdinalIgnoreCase)).ToList())
        {
            var file = new SoundFile(Path.Combine(library.FolderOf(renamed), item.File.FileName), item.File.Name, renamed);
            ApplyMove(item, item.File.Key, file);
        }

        if (string.Equals(selectedGroup, group, StringComparison.OrdinalIgnoreCase))
        {
            selectedGroup = renamed;
            config = config with { SoundGroup = renamed };
        }

        RebuildGroups();
        RefreshVisible();
        SaveOrder();
        return null;
    }

    public void RequestDeleteGroup(GroupTab tab)
    {
        if (!tab.IsGroup)
            return;
        var group = tab.Key!;
        var text = tab.Count == 0
            ? "Группа пустая."
            : $"Звуки из неё ({tab.Count}) не удалятся — они переедут в «{NoGroupTitle}».";
        ConfirmRequested?.Invoke(new ConfirmPrompt($"Удалить группу «{group}»?", text, "Удалить группу", () => DeleteGroup(group)));
    }

    private void DeleteGroup(string group)
    {
        GroupRemoval result;
        try
        {
            result = library.DeleteGroup(group);
        }
        catch (SoundLibraryException ex)
        {
            RebuildGroups();
            ShowToast(ex.Message, InfoBarSeverity.Error);
            return;
        }

        foreach (var (oldKey, file) in result.Moved)
        {
            if (byFile.TryGetValue(oldKey, out var item))
                ApplyMove(item, oldKey, file);
        }

        if (string.Equals(selectedGroup, group, StringComparison.OrdinalIgnoreCase) && result.Failed.Count == 0)
        {
            selectedGroup = null;
            config = config with { SoundGroup = null };
        }

        RebuildGroups();
        RefreshVisible();
        SaveOrder();
        ShowToast(result.Failed.Count > 0
            ? $"Не удалось перенести: {string.Join(", ", result.Failed.Select(n => $"«{n}»"))} — файлы заняты. Группа осталась."
            : $"Группа «{group}» удалена, звуки — в «{NoGroupTitle}».",
            result.Failed.Count > 0 ? InfoBarSeverity.Warning : InfoBarSeverity.Success);
    }
}
