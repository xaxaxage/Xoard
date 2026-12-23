using System.Runtime.InteropServices;

namespace Xoard.Core.Library;

/// <summary>Звук в папке библиотеки.</summary>
/// <param name="Path">Полный путь.</param>
/// <param name="Name">Отображаемое имя (имя файла без расширения).</param>
/// <param name="Group">Группа — подпапка папки звуков, где лежит файл; null — прямо в папке звуков.</param>
public sealed record SoundFile(string Path, string Name, string? Group = null)
{
    /// <summary>Имя файла с расширением.</summary>
    public string FileName => System.IO.Path.GetFileName(Path);

    /// <summary>
    /// Ключ звука (порядок плиток, горячие клавиши): путь от папки звуков — «Бум.wav» или «Мемы\Бум.wav».
    /// У звуков без группы это просто имя файла, как было до групп.
    /// </summary>
    public string Key => Group is null ? FileName : Group + "\\" + FileName;
}

/// <summary>Ошибка операции с библиотекой (сообщение — для пользователя).</summary>
public sealed class SoundLibraryException : Exception
{
    public SoundLibraryException()
    {
    }

    public SoundLibraryException(string message)
        : base(message)
    {
    }

    public SoundLibraryException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}

/// <summary>Удаление в корзину (подменяется в тестах).</summary>
public interface IRecycleBin
{
    /// <summary>Переместить файл или папку в корзину.</summary>
    void Delete(string path);
}

/// <summary>Что стало со звуками удалённой группы.</summary>
/// <param name="Moved">Перенесённые в папку звуков: прежний ключ → новый файл.</param>
/// <param name="Failed">Файлы, которые не удалось перенести (заняты и т. п.); тогда папка группы остаётся.</param>
public sealed record GroupRemoval(IReadOnlyList<(string OldKey, SoundFile File)> Moved, IReadOnlyList<string> Failed);

/// <summary>
/// Папка звуков (Документы\Xoard\Sounds): список, добавление (копирование), переименование,
/// копия, удаление в корзину. Группы — подпапки (один уровень): «Sounds\Мемы\Бум.wav».
/// Порядок кнопок и клавиши хранятся в настройках по ключам звуков (<see cref="SoundFile.Key"/>).
/// </summary>
public sealed class SoundLibrary
{
    /// <summary>Поддерживаемые форматы (декодирует NAudio / Media Foundation).</summary>
    public static readonly IReadOnlyList<string> SupportedExtensions =
        [".mp3", ".wav", ".flac", ".m4a", ".aac", ".wma", ".aiff", ".aif", ".ogg", ".opus"];

    private readonly IRecycleBin recycleBin;

    public SoundLibrary(string folder, IRecycleBin recycleBin)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(folder);
        Folder = System.IO.Path.GetFullPath(folder).TrimEnd('\\');
        this.recycleBin = recycleBin;
    }

    /// <summary>Папка по умолчанию: Документы\Xoard\Sounds.</summary>
    public static string DefaultFolder { get; } = System.IO.Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "Xoard", "Sounds");

    /// <summary>Папка звуков.</summary>
    public string Folder { get; }

    /// <summary>Формат поддерживается.</summary>
    public static bool IsSupported(string path) =>
        SupportedExtensions.Contains(System.IO.Path.GetExtension(path), StringComparer.OrdinalIgnoreCase);

    /// <summary>Папка группы (null — сама папка звуков).</summary>
    public string FolderOf(string? group) => group is null ? Folder : System.IO.Path.Combine(Folder, group);

    /// <summary>
    /// Группы по алфавиту: подпапки, где есть звуки, и пустые (только что созданные).
    /// Скрытые, системные и папки, где лежит только что-то другое (картинки и т. п.), — не группы.
    /// </summary>
    public IReadOnlyList<string> Groups()
    {
        Directory.CreateDirectory(Folder);
        var result = new List<string>();
        foreach (var dir in SafeEnumerate(() => Directory.EnumerateDirectories(Folder)))
        {
            var name = System.IO.Path.GetFileName(dir);
            if (name.StartsWith('.') || name.StartsWith('~') || IsHiddenOrSystem(dir))
                continue;
            var entries = SafeEnumerate(() => Directory.EnumerateFileSystemEntries(dir));
            if (entries.Count == 0 || entries.Any(IsSupported))
                result.Add(name);
        }

        result.Sort(StringComparer.CurrentCultureIgnoreCase);
        return result;
    }

    /// <summary>
    /// Звуки в папке и группах: сначала в сохранённом порядке, новые — в конце по алфавиту.
    /// </summary>
    public IReadOnlyList<SoundFile> Scan(IReadOnlyList<string> order)
    {
        Directory.CreateDirectory(Folder);
        var files = FilesIn(null).ToList();
        foreach (var group in Groups())
            files.AddRange(FilesIn(group));

        var rank = order
            .Select((key, index) => (key, index))
            .GroupBy(x => x.key, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.First().index, StringComparer.OrdinalIgnoreCase);

        return files
            .OrderBy(f => rank.TryGetValue(f.Key, out var i) ? i : int.MaxValue)
            .ThenBy(f => f.Group ?? "", StringComparer.CurrentCultureIgnoreCase)
            .ThenBy(f => f.Name, StringComparer.CurrentCultureIgnoreCase)
            .ToList();
    }

    /// <summary>Звук по пути файла внутри папки звуков (группа — по подпапке).</summary>
    public SoundFile FileAt(string path)
    {
        var full = System.IO.Path.GetFullPath(path);
        var dir = System.IO.Path.GetDirectoryName(full) ?? "";
        var parent = System.IO.Path.GetDirectoryName(dir);
        var group = !SameFolder(dir, Folder) && parent is not null && SameFolder(parent, Folder)
            ? System.IO.Path.GetFileName(dir)
            : null;
        return new SoundFile(full, System.IO.Path.GetFileNameWithoutExtension(full), group);
    }

    /// <summary>
    /// Копирует файлы в папку звуков или в группу (оригиналы остаются). Неподдерживаемые пропускаются;
    /// совпадающие имена получают суффикс « (2)». Файлы, уже лежащие в папке звуков или её группе, не копируются.
    /// </summary>
    public (IReadOnlyList<SoundFile> Added, IReadOnlyList<string> Skipped) Import(IEnumerable<string> paths, string? group = null)
    {
        var folder = FolderOf(group);
        Directory.CreateDirectory(folder);
        var added = new List<SoundFile>();
        var skipped = new List<string>();

        foreach (var source in paths)
        {
            if (!IsSupported(source) || !File.Exists(source))
            {
                skipped.Add(source);
                continue;
            }

            var full = System.IO.Path.GetFullPath(source);
            if (IsInside(full))
            {
                added.Add(FileAt(full));
                continue;
            }

            var target = UniquePath(folder, System.IO.Path.GetFileNameWithoutExtension(full), System.IO.Path.GetExtension(full));
            try
            {
                File.Copy(full, target);
                added.Add(new SoundFile(target, System.IO.Path.GetFileNameWithoutExtension(target), group));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                skipped.Add(source);
            }
        }

        return (added, skipped);
    }

    /// <summary>Переименовывает звук (файл) в его же папке. Расширение сохраняется.</summary>
    public SoundFile Rename(SoundFile file, string newName)
    {
        ArgumentNullException.ThrowIfNull(file);
        var name = ValidName(newName);
        var target = System.IO.Path.Combine(DirectoryOf(file), name + System.IO.Path.GetExtension(file.Path));
        if (string.Equals(target, file.Path, StringComparison.Ordinal))
            return file;

        // Смена только регистра — разрешена (тот же файл в Windows)
        var sameFile = string.Equals(target, file.Path, StringComparison.OrdinalIgnoreCase);
        if (!sameFile && File.Exists(target))
            throw new SoundLibraryException($"Звук «{name}» уже есть.");

        try
        {
            File.Move(file.Path, target);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new SoundLibraryException($"Не удалось переименовать: {ex.Message}", ex);
        }

        return new SoundFile(target, name, file.Group);
    }

    /// <summary>
    /// Копия звука рядом с ним: «Имя - копия», а если занято — «Имя - копия (2)» и дальше.
    /// </summary>
    public SoundFile Duplicate(SoundFile file)
    {
        ArgumentNullException.ThrowIfNull(file);
        var target = UniquePath(DirectoryOf(file), file.Name + " - копия", System.IO.Path.GetExtension(file.Path));
        try
        {
            File.Copy(file.Path, target);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new SoundLibraryException($"Не удалось сделать копию «{file.Name}»: {ex.Message}", ex);
        }

        return new SoundFile(target, System.IO.Path.GetFileNameWithoutExtension(target), file.Group);
    }

    /// <summary>
    /// Переносит звук в группу (null — в саму папку звуков). Занятое имя получает суффикс « (2)».
    /// </summary>
    public SoundFile MoveToGroup(SoundFile file, string? group)
    {
        ArgumentNullException.ThrowIfNull(file);
        if (string.Equals(file.Group, group, StringComparison.OrdinalIgnoreCase))
            return file;
        var folder = FolderOf(group);
        try
        {
            Directory.CreateDirectory(folder);
            var target = UniquePath(folder, file.Name, System.IO.Path.GetExtension(file.Path));
            File.Move(file.Path, target);
            return new SoundFile(target, System.IO.Path.GetFileNameWithoutExtension(target), group);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new SoundLibraryException($"Не удалось перенести «{file.Name}»: {ex.Message}", ex);
        }
    }

    /// <summary>Новая группа (пустая подпапка). Возвращает имя без лишних пробелов.</summary>
    public string CreateGroup(string name)
    {
        var clean = ValidName(name);
        var folder = FolderOf(clean);
        if (Directory.Exists(folder))
            throw new SoundLibraryException($"Группа «{clean}» уже есть.");
        try
        {
            Directory.CreateDirectory(folder);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            throw new SoundLibraryException($"Не удалось создать группу: {ex.Message}", ex);
        }

        return clean;
    }

    /// <summary>Переименовать группу (папку). Возвращает новое имя.</summary>
    public string RenameGroup(string group, string newName)
    {
        var clean = ValidName(newName);
        if (string.Equals(clean, group, StringComparison.Ordinal))
            return group;
        var from = FolderOf(group);
        var to = FolderOf(clean);
        var caseOnly = string.Equals(clean, group, StringComparison.OrdinalIgnoreCase);
        if (!caseOnly && Directory.Exists(to))
            throw new SoundLibraryException($"Группа «{clean}» уже есть.");
        try
        {
            if (caseOnly)
            {
                var temp = FolderOf($"~{Guid.NewGuid():N}");
                Directory.Move(from, temp);
                Directory.Move(temp, to);
            }
            else
            {
                Directory.Move(from, to);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new SoundLibraryException($"Не удалось переименовать группу: {ex.Message}", ex);
        }

        return clean;
    }

    /// <summary>
    /// Удалить группу: звуки переезжают в саму папку звуков (одноимённые получают « (2)»), пустая папка
    /// удаляется, а если в ней остались другие файлы — уходит в корзину. Если какой-то звук перенести
    /// не удалось, папка остаётся.
    /// </summary>
    public GroupRemoval DeleteGroup(string group)
    {
        var folder = FolderOf(group);
        var moved = new List<(string, SoundFile)>();
        var failed = new List<string>();
        if (!Directory.Exists(folder))
            return new GroupRemoval(moved, failed);

        foreach (var file in FilesIn(group).ToList())
        {
            try
            {
                moved.Add((file.Key, MoveToGroup(file, null)));
            }
            catch (SoundLibraryException)
            {
                failed.Add(file.Name);
            }
        }

        if (failed.Count > 0)
            return new GroupRemoval(moved, failed);

        try
        {
            if (SafeEnumerate(() => Directory.EnumerateFileSystemEntries(folder)).Count == 0)
                Directory.Delete(folder);
            else
                recycleBin.Delete(folder);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception)
        {
            throw new SoundLibraryException($"Звуки перенесены, но папку группы удалить не удалось: {ex.Message}", ex);
        }

        return new GroupRemoval(moved, failed);
    }

    /// <summary>Удаляет звук в корзину.</summary>
    public void Delete(SoundFile file)
    {
        ArgumentNullException.ThrowIfNull(file);
        try
        {
            recycleBin.Delete(file.Path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception)
        {
            throw new SoundLibraryException($"Не удалось удалить «{file.Name}»: {ex.Message}", ex);
        }
    }

    private IEnumerable<SoundFile> FilesIn(string? group) =>
        SafeEnumerate(() => Directory.EnumerateFiles(FolderOf(group)))
            .Where(IsSupported)
            .Select(p => new SoundFile(p, System.IO.Path.GetFileNameWithoutExtension(p), group));

    private string DirectoryOf(SoundFile file) => System.IO.Path.GetDirectoryName(file.Path) ?? FolderOf(file.Group);

    private bool IsInside(string fullPath)
    {
        var dir = System.IO.Path.GetDirectoryName(fullPath);
        if (dir is null)
            return false;
        if (SameFolder(dir, Folder))
            return true;
        var parent = System.IO.Path.GetDirectoryName(dir);
        return parent is not null && SameFolder(parent, Folder);
    }

    /// <summary>Имя звука или группы: без пробелов по краям, без запрещённых в Windows символов.</summary>
    private static string ValidName(string? raw)
    {
        var name = (raw ?? "").Trim();
        if (name.Length == 0)
            throw new SoundLibraryException("Имя не может быть пустым.");
        if (name.IndexOfAny(System.IO.Path.GetInvalidFileNameChars()) >= 0)
            throw new SoundLibraryException("В имени есть недопустимые символы: \\ / : * ? \" < > |");
        if (name is "." or ".." || name.EndsWith('.'))
            throw new SoundLibraryException("Имя не может заканчиваться точкой.");
        return name;
    }

    private static bool SameFolder(string a, string b) =>
        string.Equals(a.TrimEnd('\\'), b.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase);

    private static bool IsHiddenOrSystem(string path)
    {
        try
        {
            return (File.GetAttributes(path) & (FileAttributes.Hidden | FileAttributes.System)) != 0;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return true;
        }
    }

    /// <summary>Список файлов или папок; недоступная папка — пусто (а не ошибка всего списка).</summary>
    private static List<string> SafeEnumerate(Func<IEnumerable<string>> enumerate)
    {
        try
        {
            return enumerate().ToList();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return [];
        }
    }

    private static string UniquePath(string folder, string name, string extension)
    {
        var candidate = System.IO.Path.Combine(folder, name + extension);
        for (var i = 2; File.Exists(candidate); i++)
            candidate = System.IO.Path.Combine(folder, $"{name} ({i}){extension}");
        return candidate;
    }
}

/// <summary>Корзина Windows (SHFileOperation с возможностью восстановления).</summary>
public sealed class WindowsRecycleBin : IRecycleBin
{
    private const uint FoDelete = 0x0003;
    private const ushort FofSilent = 0x0004;
    private const ushort FofNoConfirmation = 0x0010;
    private const ushort FofAllowUndo = 0x0040;
    private const ushort FofNoErrorUi = 0x0400;

    /// <inheritdoc />
    public void Delete(string path)
    {
        if (!File.Exists(path) && !Directory.Exists(path))
            return;

        var op = new ShFileOpStruct
        {
            Func = FoDelete,
            From = path + "\0\0",   // список путей, заканчивается двойным нулём
            Flags = (ushort)(FofAllowUndo | FofNoConfirmation | FofSilent | FofNoErrorUi),
        };
        var result = SHFileOperation(ref op);
        if (result != 0 || op.AnyOperationsAborted)
            throw new IOException($"корзина вернула код 0x{result:X}");
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct ShFileOpStruct
    {
        public IntPtr Hwnd;
        public uint Func;
        [MarshalAs(UnmanagedType.LPWStr)]
        public string From;
        [MarshalAs(UnmanagedType.LPWStr)]
        public string? To;
        public ushort Flags;
        [MarshalAs(UnmanagedType.Bool)]
        public bool AnyOperationsAborted;
        public IntPtr NameMappings;
        [MarshalAs(UnmanagedType.LPWStr)]
        public string? ProgressTitle;
    }

#pragma warning disable SYSLIB1054 // строковые поля структуры: классический DllImport проще генератора
    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern int SHFileOperation(ref ShFileOpStruct fileOp);
#pragma warning restore SYSLIB1054
}
