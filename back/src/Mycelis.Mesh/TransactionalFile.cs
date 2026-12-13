namespace Mycelis.Mesh;

/// <summary>
/// Replaces a file so that a crash at any point leaves either the old or the new content, never a partial one:
/// <list type="number">
/// <item>the new content goes to <c>file.tmp</c>, flushed to the disk;</item>
/// <item>the current file, if any, is renamed <c>file.bak</c>;</item>
/// <item><c>file.tmp</c> is renamed to the final name;</item>
/// <item>only then is <c>file.bak</c> deleted.</item>
/// </list>
/// <see cref="Read"/> repairs what an interrupted write left: a <c>.tmp</c> is deleted (the old content is still in
/// place), a <c>.bak</c> without the final file is renamed back (the crash came between steps 2 and 3), and a
/// <c>.bak</c> next to the final file is deleted (the crash came between steps 3 and 4).
/// </summary>
public static class TransactionalFile
{
    /// <summary>Replaces <paramref name="path"/> with <paramref name="content"/>; see <see cref="TransactionalFile"/>.</summary>
    public static void Write(string path, ReadOnlySpan<byte> content)
    {
        ArgumentException.ThrowIfNullOrEmpty(path);
        var temporary = path + ".tmp";
        var backup = path + ".bak";
        using (var stream = new FileStream(temporary, FileMode.Create, FileAccess.Write, FileShare.None))
        {
            stream.Write(content);
            stream.Flush(flushToDisk: true);
        }

        if (File.Exists(path))
        {
            File.Move(path, backup, overwrite: true);
        }

        File.Move(temporary, path);
        File.Delete(backup);
    }

    /// <summary>
    /// The content of <paramref name="path"/>, after repairing an interrupted <see cref="Write"/>; null if there is no
    /// such file.
    /// </summary>
    public static byte[]? Read(string path)
    {
        Recover(path);
        return File.Exists(path) ? File.ReadAllBytes(path) : null;
    }

    /// <summary>Deletes <paramref name="path"/> and whatever an interrupted <see cref="Write"/> left next to it.</summary>
    public static void Delete(string path)
    {
        ArgumentException.ThrowIfNullOrEmpty(path);
        File.Delete(path);
        File.Delete(path + ".bak");
        File.Delete(path + ".tmp");
    }

    /// <summary>The file a name left by <see cref="Write"/> belongs to: <c>file</c> for <c>file.tmp</c> and <c>file.bak</c>.</summary>
    public static string TargetOf(string path) =>
        path.EndsWith(".tmp", StringComparison.Ordinal) || path.EndsWith(".bak", StringComparison.Ordinal) ? path[..^4] : path;

    private static void Recover(string path)
    {
        ArgumentException.ThrowIfNullOrEmpty(path);
        var backup = path + ".bak";
        File.Delete(path + ".tmp");
        if (!File.Exists(backup))
        {
            return;
        }

        if (File.Exists(path))
        {
            File.Delete(backup);
        }
        else
        {
            File.Move(backup, path);
        }
    }
}
