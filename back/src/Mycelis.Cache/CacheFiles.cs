using System.Globalization;
using System.Text;

namespace Mycelis.Cache;

/// <summary>
/// Where one cache collection keeps its files, under the node's cache folder: one folder per collection, with a random
/// name, so a rename only rewrites its <c>name</c> file (the segments of a mapped file can not be moved), and inside it
/// one folder per generation (<c>g1</c>, <c>g2</c>, ...; a feed, a full copy or a compaction makes a new one) and a
/// <c>current</c> file naming the generation in use, replaced in one step once the new one is complete.
/// <para>
/// A folder without a <c>name</c> file is garbage (a removed collection, or one whose creation did not complete): the
/// next search deletes it.
/// </para>
/// </summary>
internal sealed class CacheFiles(string root, string name, bool flushToDisk, int segmentSize)
{
    private const string NameFile = "name";
    private const string CurrentFile = "current";

    // Searches and creations of every store of the process, so a search never deletes a folder being created.
    private static readonly Lock FoldersSync = new();

    public string Root { get; } = root;

    /// <summary>The collection's name, the one its folder is found by.</summary>
    public string Name { get; private set; } = name;

    public bool FlushToDisk { get; } = flushToDisk;

    public int SegmentSize { get; } = segmentSize;

    /// <summary>The collection's folder, once found (<see cref="Find"/>) or made (<see cref="CreateFresh"/>).</summary>
    public string? Directory { get; private set; }

    /// <summary>Finds the folder saved for <see cref="Name"/>; null if none.</summary>
    public string? Find()
    {
        lock (FoldersSync)
        {
            Directory = Search().FirstOrDefault();
            return Directory;
        }
    }

    /// <summary>A new, empty folder for <see cref="Name"/>, after deleting any folder saved for it.</summary>
    public string CreateFresh()
    {
        lock (FoldersSync)
        {
            foreach (var stale in Search())
            {
                Forget(stale);
            }

            var folder = Path.Combine(Root, Guid.NewGuid().ToString("N"));
            System.IO.Directory.CreateDirectory(folder);
            WriteFile(Path.Combine(folder, NameFile), Name);
            Directory = folder;
            return folder;
        }
    }

    /// <summary>Deletes every folder saved for <see cref="Name"/> (a removal of a collection never restored).</summary>
    public void DeleteAll()
    {
        lock (FoldersSync)
        {
            foreach (var folder in Search())
            {
                Forget(folder);
            }
        }
    }

    /// <summary>Records the collection's new name.</summary>
    public void Rename(string newName)
    {
        lock (FoldersSync)
        {
            if (Directory is not null)
            {
                WriteFile(Path.Combine(Directory, NameFile), newName);
            }

            Name = newName;
        }
    }

    /// <summary>Marks the folder as garbage (its files may still be mapped), then tries to delete it.</summary>
    public void Forget()
    {
        lock (FoldersSync)
        {
            if (Directory is not null)
            {
                Forget(Directory);
            }
        }
    }

    /// <summary>Deletes the folder, already marked as garbage, if nothing holds its files any more.</summary>
    public void TryDelete()
    {
        if (Directory is not null)
        {
            TryDeleteFolder(Directory);
        }
    }

    /// <summary>The generation in use (0 if none).</summary>
    public int ReadCurrent()
    {
        var path = Path.Combine(Directory!, CurrentFile);
        return File.Exists(path) && int.TryParse(File.ReadAllText(path), NumberStyles.None, CultureInfo.InvariantCulture, out var number) ? number : 0;
    }

    /// <summary>Makes <paramref name="generation"/> the one in use, in one step.</summary>
    public void WriteCurrent(int generation) =>
        WriteFile(Path.Combine(Directory!, CurrentFile), generation.ToString(CultureInfo.InvariantCulture));

    public string GenerationPath(int generation) => Path.Combine(Directory!, "g" + generation.ToString(CultureInfo.InvariantCulture));

    /// <summary>Deletes the generation folders other than <paramref name="keep"/> (left by a crash, or replaced).</summary>
    public void DeleteGenerationsBut(int keep)
    {
        foreach (var folder in System.IO.Directory.EnumerateDirectories(Directory!, "g*"))
        {
            if (folder != GenerationPath(keep))
            {
                TryDeleteFolder(folder);
            }
        }
    }

    public static bool TryDeleteFolder(string folder)
    {
        try
        {
            System.IO.Directory.Delete(folder, recursive: true);
            return true;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    /// <summary>The folders saved for <see cref="Name"/>, deleting the garbage ones on the way.</summary>
    private List<string> Search()
    {
        List<string> found = [];
        if (!System.IO.Directory.Exists(Root))
        {
            return found;
        }

        foreach (var folder in System.IO.Directory.EnumerateDirectories(Root))
        {
            var nameFile = Path.Combine(folder, NameFile);
            if (!File.Exists(nameFile))
            {
                TryDeleteFolder(folder);
            }
            else if (File.ReadAllText(nameFile, Encoding.UTF8) == Name)
            {
                found.Add(folder);
            }
        }

        return found;
    }

    private static void Forget(string folder)
    {
        File.Delete(Path.Combine(folder, NameFile));
        TryDeleteFolder(folder);
    }

    /// <summary>Writes a small file in one step: a temporary file, flushed, then moved over the old one.</summary>
    private void WriteFile(string path, string content)
    {
        var temporary = path + ".tmp";
        using (var stream = new FileStream(temporary, FileMode.Create, FileAccess.Write, FileShare.None))
        {
            stream.Write(Encoding.UTF8.GetBytes(content));
            stream.Flush(FlushToDisk);
        }

        File.Move(temporary, path, overwrite: true);
    }
}
