using System.Collections.Generic;

namespace PkgManager.Android;

/// <summary>Path-safe helpers for inspecting and staging extracted PS4 game folders.</summary>
internal static class BackportWorkspace
{
    public static string ResolveContentRoot(string selectedFolder)
    {
        if (string.IsNullOrWhiteSpace(selectedFolder) || !Directory.Exists(selectedFolder))
            throw new DirectoryNotFoundException("Choose an existing extracted game or PS4 dump folder.");

        var root = Path.GetFullPath(selectedFolder);
        var rootAttributes = File.GetAttributes(root);
        if ((rootAttributes & FileAttributes.ReparsePoint) != 0)
            throw new InvalidDataException("The selected source folder is a symbolic link or reparse point. Select the actual game directory.");

        var directSfo = Path.Combine(root, "sce_sys", "param.sfo");
        if (File.Exists(directSfo)) return root;

        // Dumps are often wrapped in a title-id or export directory. Resolve only when
        // exactly one sce_sys/param.sfo is present; never guess between multiple games.
        var matches = new List<string>(2);
        foreach (var file in EnumerateFilesSafe(root))
        {
            var relative = Path.GetRelativePath(root, file).Replace('\\', '/');
            if (relative.EndsWith("/sce_sys/param.sfo", StringComparison.OrdinalIgnoreCase))
            {
                matches.Add(Path.GetDirectoryName(Path.GetDirectoryName(file)!)!);
                if (matches.Count > 1) break;
            }
        }

        if (matches.Count == 0)
            throw new FileNotFoundException("Could not find sce_sys/param.sfo. Select the game root, not a parent that does not contain an extracted PS4 title.");
        if (matches.Count > 1)
            throw new InvalidDataException("More than one sce_sys/param.sfo was found. Select the specific game directory so the app does not mix multiple titles.");
        return Path.GetFullPath(matches[0]);
    }

    public static IEnumerable<string> EnumerateFilesSafe(string root)
    {
        var fullRoot = Path.GetFullPath(root);
        var pending = new Stack<string>();
        pending.Push(fullRoot);
        var visited = 0;
        while (pending.Count > 0)
        {
            var directory = pending.Pop();
            foreach (var entry in Directory.EnumerateFileSystemEntries(directory))
            {
                if (++visited > 1_000_000)
                    throw new InvalidDataException("The selected source contains more than one million filesystem entries; refusing an unbounded scan.");

                var attributes = File.GetAttributes(entry);
                if ((attributes & FileAttributes.ReparsePoint) != 0)
                    throw new InvalidDataException($"The selected source contains a symbolic link or reparse point: {Path.GetRelativePath(fullRoot, entry)}. Remove it or select a clean dump folder.");

                if ((attributes & FileAttributes.Directory) != 0)
                    pending.Push(entry);
                else
                    yield return entry;
            }
        }
    }

    public static void CopyDirectorySafe(string sourceRoot, string destinationRoot, CancellationToken cancellationToken, IProgress<string>? progress = null)
    {
        var source = Path.GetFullPath(sourceRoot);
        var destination = Path.GetFullPath(destinationRoot);
        if (!Directory.Exists(source)) throw new DirectoryNotFoundException(source);
        if (IsSameOrChild(destination, source))
            throw new InvalidOperationException("The output/work directory cannot be inside the selected source folder.");

        Directory.CreateDirectory(destination);
        long copied = 0;
        foreach (var file in EnumerateFilesSafe(source))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var relative = Path.GetRelativePath(source, file);
            if (Path.IsPathRooted(relative) || relative == ".." || relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal))
                throw new InvalidDataException($"Unsafe source path: {relative}");

            var target = Path.GetFullPath(Path.Combine(destination, relative));
            if (!IsSameOrChild(target, destination))
                throw new InvalidDataException($"Source path escapes the staging directory: {relative}");

            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            using (var input = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Read, 1024 * 1024, FileOptions.SequentialScan))
            using (var output = new FileStream(target, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1024 * 1024, FileOptions.SequentialScan))
                input.CopyTo(output, 1024 * 1024);

            copied++;
            if (copied % 500 == 0) progress?.Report($"Staged {copied:N0} files from the selected game folder…");
        }
        progress?.Report($"Staged {copied:N0} files from the selected game folder.");
    }

    public static bool IsSameOrChild(string candidate, string parent)
    {
        var fullCandidate = Path.GetFullPath(candidate)
            .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var fullParent = Path.GetFullPath(parent)
            .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        if (string.Equals(fullCandidate, fullParent, StringComparison.Ordinal)) return true;
        return fullCandidate.StartsWith(fullParent + Path.DirectorySeparatorChar, StringComparison.Ordinal);
    }
}
