using Xoard.Core.Library;

namespace Xoard.Core.Tests.Library;

/// <summary>Группы звуков — подпапки папки звуков.</summary>
public sealed class GroupTests : IDisposable
{
    private readonly string root = Directory.CreateTempSubdirectory("sb-groups-").FullName;
    private readonly FakeRecycleBin bin = new();

    public void Dispose() => Directory.Delete(root, recursive: true);

    private sealed class FakeRecycleBin : IRecycleBin
    {
        public List<string> Deleted { get; } = [];

        public void Delete(string path)
        {
            Deleted.Add(path);
            if (Directory.Exists(path))
                Directory.Delete(path, recursive: true);
            else
                File.Delete(path);
        }
    }

    private string Sounds => Path.Combine(root, "Sounds");

    private SoundLibrary NewLibrary() => new(Sounds, bin);

    /// <summary>Файл в папке звуков (group null) или в подпапке; содержимое — чтобы отличать копии.</summary>
    private string Put(string? group, string name, byte marker = 1)
    {
        var dir = group is null ? Sounds : Path.Combine(Sounds, group);
        Directory.CreateDirectory(dir);
        var path = Path.Combine(dir, name);
        File.WriteAllBytes(path, [marker, 2, 3]);
        return path;
    }

    [Fact]
    public void Subfolders_with_sounds_are_groups_and_keys_include_the_folder()
    {
        Put(null, "a.mp3");
        Put("Мемы", "b.wav");
        Put("Мемы", "c.ogg");
        Put("Картинки", "cover.png");          // только не звуки — не группа
        Directory.CreateDirectory(Path.Combine(Sounds, "Пустая"));   // пустая — группа (только что создали)
        Directory.CreateDirectory(Path.Combine(Sounds, ".git"));
        var lib = NewLibrary();

        Assert.Equal(["Мемы", "Пустая"], lib.Groups());
        var files = lib.Scan([]);
        Assert.Equal(["a.mp3", "Мемы\\b.wav", "Мемы\\c.ogg"], files.Select(f => f.Key));
        Assert.Equal([null, "Мемы", "Мемы"], files.Select(f => f.Group));
    }

    [Fact]
    public void Scan_order_uses_keys_so_old_settings_still_work()
    {
        Put(null, "a.mp3");
        Put(null, "b.mp3");
        Put("Мемы", "c.mp3");
        var lib = NewLibrary();

        var files = lib.Scan(["Мемы\\c.mp3", "b.mp3"]);

        Assert.Equal(["Мемы\\c.mp3", "b.mp3", "a.mp3"], files.Select(f => f.Key));
    }

    [Fact]
    public void Import_into_a_group_and_files_already_inside_are_not_copied()
    {
        var lib = NewLibrary();
        var outside = Path.Combine(root, "boom.mp3");
        File.WriteAllBytes(outside, [1]);
        var inside = Put("Мемы", "already.mp3");

        var (added, _) = lib.Import([outside, inside], "Фразы");

        Assert.Equal("Фразы\\boom.mp3", added[0].Key);
        Assert.True(File.Exists(Path.Combine(Sounds, "Фразы", "boom.mp3")));
        Assert.Equal("Мемы\\already.mp3", added[1].Key);
        Assert.Equal(2, Directory.GetFiles(Sounds, "*", SearchOption.AllDirectories).Length);
    }

    [Fact]
    public void Move_to_group_and_back_keeps_name_unless_taken()
    {
        var lib = NewLibrary();
        Put("Мемы", "boom.mp3", marker: 9);
        var file = lib.FileAt(Put(null, "boom.mp3", marker: 1));

        var moved = lib.MoveToGroup(file, "Мемы");
        Assert.Equal("Мемы\\boom (2).mp3", moved.Key);
        Assert.Equal("Мемы", moved.Group);
        Assert.False(File.Exists(file.Path));
        Assert.Equal(1, File.ReadAllBytes(moved.Path)[0]);

        var back = lib.MoveToGroup(moved, null);
        Assert.Equal("boom (2).mp3", back.Key);
        Assert.Null(back.Group);
        Assert.Same(back, lib.MoveToGroup(back, null));
    }

    [Fact]
    public void Rename_and_duplicate_stay_in_the_group()
    {
        var lib = NewLibrary();
        var file = lib.FileAt(Put("Мемы", "old.mp3"));

        var renamed = lib.Rename(file, "Новое");
        var copy = lib.Duplicate(renamed);

        Assert.Equal("Мемы\\Новое.mp3", renamed.Key);
        Assert.Equal("Мемы\\Новое - копия.mp3", copy.Key);
        Assert.Equal(Path.Combine(Sounds, "Мемы"), Path.GetDirectoryName(copy.Path));
    }

    [Fact]
    public void Create_and_rename_groups_check_names()
    {
        var lib = NewLibrary();

        Assert.Equal("Мемы", lib.CreateGroup("  Мемы "));
        Assert.Throws<SoundLibraryException>(() => lib.CreateGroup("мемы"));
        Assert.Throws<SoundLibraryException>(() => lib.CreateGroup("a/b"));
        Assert.Throws<SoundLibraryException>(() => lib.CreateGroup(" "));
        lib.CreateGroup("Фразы");
        Put("Мемы", "x.mp3");

        Assert.Throws<SoundLibraryException>(() => lib.RenameGroup("Мемы", "Фразы"));
        Assert.Equal("МЕМЫ", lib.RenameGroup("Мемы", "МЕМЫ"));          // только регистр
        Assert.Equal("Приколы", lib.RenameGroup("МЕМЫ", "Приколы"));
        Assert.Equal(["Приколы", "Фразы"], lib.Groups());
        Assert.Equal("Приколы\\x.mp3", Assert.Single(lib.Scan([])).Key);
    }

    [Fact]
    public void Deleting_a_group_moves_sounds_out_and_removes_the_folder()
    {
        var lib = NewLibrary();
        Put(null, "boom.mp3", marker: 1);
        Put("Мемы", "boom.mp3", marker: 2);
        Put("Мемы", "wow.mp3");

        var result = lib.DeleteGroup("Мемы");

        Assert.Empty(result.Failed);
        Assert.Equal(["Мемы\\boom.mp3", "Мемы\\wow.mp3"], result.Moved.Select(m => m.OldKey).Order());
        Assert.Equal(["boom (2).mp3", "wow.mp3"], result.Moved.Select(m => m.File.Key).Order());
        Assert.False(Directory.Exists(Path.Combine(Sounds, "Мемы")));
        Assert.Empty(bin.Deleted);                     // пустая папка просто удалена
        Assert.Equal(2, File.ReadAllBytes(Path.Combine(Sounds, "boom (2).mp3"))[0]);
    }

    [Fact]
    public void Group_folder_with_other_files_goes_to_the_recycle_bin()
    {
        var lib = NewLibrary();
        Put("Мемы", "boom.mp3");
        Put("Мемы", "readme.txt");

        lib.DeleteGroup("Мемы");

        Assert.Equal([Path.Combine(Sounds, "Мемы")], bin.Deleted);
        Assert.Equal("boom.mp3", Assert.Single(lib.Scan([])).Key);
        Assert.Empty(lib.Groups());
    }

    [Fact]
    public void Locked_sound_keeps_the_group()
    {
        var lib = NewLibrary();
        var locked = Put("Мемы", "busy.mp3");
        Put("Мемы", "free.mp3");

        GroupRemoval result;
        using (new FileStream(locked, FileMode.Open, FileAccess.Read, FileShare.None))
            result = lib.DeleteGroup("Мемы");

        Assert.Equal(["busy"], result.Failed);
        Assert.Equal("free.mp3", Assert.Single(result.Moved).File.Key);
        Assert.True(Directory.Exists(Path.Combine(Sounds, "Мемы")));
    }

    [Fact]
    public void FileAt_finds_the_group_by_folder()
    {
        var lib = NewLibrary();

        Assert.Null(lib.FileAt(Put(null, "a.mp3")).Group);
        Assert.Equal("Мемы", lib.FileAt(Put("Мемы", "b.mp3")).Group);
        Assert.Equal("Мемы\\b.mp3", lib.FileAt(Path.Combine(Sounds, "Мемы", "b.mp3")).Key);
    }
}
