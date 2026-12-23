using CommunityToolkit.Mvvm.Input;
using Microsoft.UI.Xaml.Controls;
using Xoard.Core.Library;

namespace Xoard.App.ViewModels;

/// <summary>Своя папка звуков: выбрать другую (с переносом звуков или без) или вернуть обычную.</summary>
public sealed partial class MainViewModel
{
    /// <summary>
    /// Попросить окно сменить папку: null — выбрать папку в проводнике, путь — сразу эту
    /// (например, обычную «Документы\Xoard\Sounds»). Окно спросит, переносить ли звуки.
    /// </summary>
    public event Action<string?>? SoundsFolderChangeRequested;

    public bool IsCustomSoundsFolder => !SameFolder(library.Folder, defaultSoundsFolder);

    public string DefaultSoundsFolder => defaultSoundsFolder;

    [RelayCommand]
    private void ChooseSoundsFolder() => SoundsFolderChangeRequested?.Invoke(null);

    [RelayCommand]
    private void ResetSoundsFolder() => SoundsFolderChangeRequested?.Invoke(defaultSoundsFolder);

    /// <summary>Сколько звуков сейчас в папке (для вопроса «перенести N звуков?»).</summary>
    public int SoundCount => Sounds.Count;

    public bool IsCurrentSoundsFolder(string folder) => SameFolder(folder, library.Folder);

    /// <summary>
    /// Сменить папку звуков. <paramref name="move"/> — перенести файлы звуков из старой папки
    /// (одноимённые в новой не трогаются). Клавиши звуков привязаны к именам файлов и сохраняются.
    /// Возвращает текст ошибки или null.
    /// </summary>
    public async Task<string?> ChangeSoundsFolderAsync(string folder, bool move)
    {
        folder = Path.GetFullPath(folder);
        if (SameFolder(folder, library.Folder))
            return null;

        try
        {
            Directory.CreateDirectory(folder);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return $"Не удалось открыть папку: {ex.Message}";
        }

        engine.StopAll();
        var oldFolder = library.Folder;
        var (moved, kept) = move
            ? await Task.Run(() => MoveSounds(oldFolder, folder)).ConfigureAwait(true)
            : (0, 0);

        // Снять клавиши звуков старой папки, загрузить новую
        foreach (var item in Sounds)
            hotkeys?.Unregister(SoundHotkeyPrefix + item.File.Key);
        Sounds.Clear();
        VisibleSounds.Clear();
        byFile.Clear();
        byKey.Clear();

        library = new SoundLibrary(folder, new WindowsRecycleBin());
        config = config with { SoundsFolder = SameFolder(folder, defaultSoundsFolder) ? null : folder };
        ScheduleSave();

        foreach (var file in library.Scan(config.SoundOrder))
        {
            var item = new SoundItem(this, file);
            Sounds.Add(item);
            byFile[file.Key] = item;
        }

        RegisterSoundHotkeys();
        RebuildGroups();
        RefreshVisible();
        foreach (var item in Sounds.ToList())
            _ = LoadAsync(item);

        OnPropertyChanged(nameof(SoundsFolder));
        OnPropertyChanged(nameof(IsCustomSoundsFolder));
        ShowToast(move
            ? $"Папка звуков сменена, перенесено звуков: {moved}" + (kept > 0 ? $" (не перенесено {kept} — такие имена уже были в новой папке или файл занят)." : ".")
            : "Папка звуков сменена.", InfoBarSeverity.Success);
        return null;
    }

    /// <summary>
    /// Перенести файлы звуков вместе с группами (подпапками); одноимённые в новой папке и занятые файлы
    /// остаются на месте. Опустевшие папки групп в старом месте убираются.
    /// </summary>
    private static (int Moved, int Kept) MoveSounds(string from, string to)
    {
        int moved = 0, kept = 0;
        if (!Directory.Exists(from))
            return (0, 0);
        var source = new SoundLibrary(from, new WindowsRecycleBin());
        foreach (var group in source.Groups().Cast<string?>().Prepend(null).ToList())
        {
            var fromDir = source.FolderOf(group);
            var toDir = group is null ? to : Path.Combine(to, group);
            try
            {
                Directory.CreateDirectory(toDir);
                foreach (var file in Directory.EnumerateFiles(fromDir).Where(SoundLibrary.IsSupported).ToList())
                {
                    var target = Path.Combine(toDir, Path.GetFileName(file));
                    if (File.Exists(target))
                    {
                        kept++;
                        continue;
                    }

                    try
                    {
                        File.Move(file, target);
                        moved++;
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                    {
                        kept++;
                    }
                }

                if (group is not null && !Directory.EnumerateFileSystemEntries(fromDir).Any())
                    Directory.Delete(fromDir);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Группу не удалось открыть или создать — её звуки остаются в старой папке
            }
        }

        return (moved, kept);
    }

    /// <summary>
    /// Кнопка «Обновить»: перечитать папку звуков — новые файлы появляются плитками, плитки файлов,
    /// которых больше нет, убираются. Порядок, клавиши и то, что сейчас играет, остаются как были;
    /// клавиша пропавшего файла снимается, но назначение помнится — вернётся файл, вернётся и клавиша.
    /// Файл, переложенный в проводнике в другую группу (подпапку), остаётся той же плиткой с той же клавишей.
    /// </summary>
    [RelayCommand]
    private void RescanSounds()
    {
        List<SoundFile> files;
        try
        {
            files = [.. library.Scan(config.SoundOrder)];
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            ShowToast($"Не удалось прочитать папку звуков: {ex.Message}", InfoBarSeverity.Error);
            return;
        }

        var present = files.Select(f => f.Key).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var gone = Sounds.Where(s => !present.Contains(s.File.Key)).ToList();
        var fresh = files.Where(f => !byFile.ContainsKey(f.Key)).ToList();

        var relocated = 0;
        foreach (var item in gone.ToList())
        {
            var same = fresh.Where(f => string.Equals(f.FileName, item.File.FileName, StringComparison.OrdinalIgnoreCase)).ToList();
            if (same.Count != 1 || File.Exists(item.File.Path))
                continue;
            ApplyMove(item, item.File.Key, same[0]);
            gone.Remove(item);
            fresh.Remove(same[0]);
            relocated++;
        }

        foreach (var item in gone)
        {
            if (item.Handle is not null)
            {
                engine.StopSound(item.Handle);
                byKey.Remove(item.Handle.Key);
            }

            byFile.TryRemove(item.File.Key, out _);
            hotkeys?.Unregister(SoundHotkeyPrefix + item.File.Key);
            Sounds.Remove(item);
            VisibleSounds.Remove(item);
        }

        var added = new List<SoundItem>();
        foreach (var file in fresh)
        {
            var item = new SoundItem(this, file);
            Sounds.Add(item);
            byFile[file.Key] = item;
            added.Add(item);
            _ = LoadAsync(item);
            if (hotkeys is not null && config.SoundHotkeys.TryGetValue(file.Key, out var text)
                && Xoard.Core.Hotkeys.HotkeyGesture.TryParse(text, out var gesture))
            {
                item.HotkeyText = gesture.ToString();
                hotkeys.Register(SoundHotkeyPrefix + file.Key, gesture);
            }
        }

        var groupsBefore = GroupNames;
        RebuildGroups();
        RefreshVisible();
        if (added.Count > 0 || gone.Count > 0 || relocated > 0)
            SaveOrder();

        var parts = new List<string>();
        if (added.Count == 1)
            parts.Add($"появился «{added[0].Name}»");
        else if (added.Count > 1)
            parts.Add($"новых звуков: {added.Count}");
        if (relocated > 0)
            parts.Add($"переложено в другие группы: {relocated}");
        var newGroups = GroupNames.Except(groupsBefore, StringComparer.OrdinalIgnoreCase).ToList();
        if (newGroups.Count > 0)
            parts.Add(newGroups.Count == 1 ? $"новая группа «{newGroups[0]}»" : $"новых групп: {newGroups.Count}");
        if (gone.Count == 1)
            parts.Add($"убран «{gone[0].Name}» — файла больше нет");
        else if (gone.Count > 1)
            parts.Add($"убрано звуков, которых больше нет в папке: {gone.Count}");
        ShowToast(
            parts.Count == 0 ? "В папке звуков ничего нового." : string.Concat(char.ToUpperInvariant(parts[0][0]), string.Join("; ", parts)[1..]) + ".",
            parts.Count == 0 ? InfoBarSeverity.Informational : InfoBarSeverity.Success);
    }

    /// <summary>Клавиши звуков текущей папки (клавиши «Стоп всё», «Запись», «Повтор» не трогаются).</summary>
    private void RegisterSoundHotkeys()
    {
        if (hotkeys is null)
            return;
        foreach (var (file, text) in config.SoundHotkeys)
        {
            if (byFile.TryGetValue(file, out var item) && Xoard.Core.Hotkeys.HotkeyGesture.TryParse(text, out var g))
            {
                item.HotkeyText = g.ToString();
                hotkeys.Register(SoundHotkeyPrefix + file, g);
            }
        }
    }

    private static bool SameFolder(string a, string b) =>
        string.Equals(Path.GetFullPath(a).TrimEnd('\\'), Path.GetFullPath(b).TrimEnd('\\'), StringComparison.OrdinalIgnoreCase);
}
