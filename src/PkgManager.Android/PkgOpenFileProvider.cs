using Android.Content;
using Android.Database;
using Android.Net;
using Android.OS;
using Android.Provider;
using Android.Webkit;
using Uri = Android.Net.Uri;
using System.IO;
using System.Linq;

namespace PkgManager.Android;

[ContentProvider(new[] { "org.orbis.pkgmanager.pkgfiles" }, Exported = false, GrantUriPermissions = true)]
public sealed class PkgOpenFileProvider : ContentProvider
{
    private const string ProviderAuthority = "org.orbis.pkgmanager.pkgfiles";

    public static Uri RegisterFile(Context context, string filePath)
    {
        var cacheRoot = Path.GetFullPath(Path.Combine(context.CacheDir!.AbsolutePath, "pkg-open"));
        var fullPath = Path.GetFullPath(filePath);
        var relative = Path.GetRelativePath(cacheRoot, fullPath);
        if (relative == "." || relative == ".." || relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal) ||
            Path.IsPathRooted(relative) || !File.Exists(fullPath))
            throw new FileNotFoundException("The temporary PKG entry is outside the provider cache.", fullPath);

        var builder = new Uri.Builder()
            .Scheme("content")
            .Authority(ProviderAuthority)
            .AppendPath("open");
        foreach (var segment in relative.Replace('\\', '/').Split('/', StringSplitOptions.RemoveEmptyEntries))
            builder.AppendPath(segment);
        return builder.Build();
    }

    public override bool OnCreate() => true;

    public override string? GetType(Uri uri)
    {
        try
        {
            var path = ResolvePath(uri);
            var extension = Path.GetExtension(path).TrimStart('.').ToLowerInvariant();
            return MimeTypeMap.Singleton?.GetMimeTypeFromExtension(extension) ?? "application/octet-stream";
        }
        catch
        {
            return "application/octet-stream";
        }
    }

    public override ICursor? Query(Uri uri, string[]? projection, string? selection, string[]? selectionArgs, string? sortOrder)
    {
        var path = ResolvePath(uri);
        var info = new FileInfo(path);
        var columns = projection ?? new[] { OpenableColumns.DisplayName, OpenableColumns.Size };
        var cursor = new MatrixCursor(columns);
        var values = new Java.Lang.Object[columns.Length];
        for (var i = 0; i < columns.Length; i++)
        {
            values[i] = columns[i] switch
            {
                OpenableColumns.DisplayName => new Java.Lang.String(info.Name),
                OpenableColumns.Size => Java.Lang.Long.ValueOf(info.Length),
                _ => new Java.Lang.String(string.Empty)
            };
        }
        cursor.AddRow(values);
        return cursor;
    }

    public override ParcelFileDescriptor? OpenFile(Uri uri, string mode)
    {
        if (!string.Equals(mode, "r", StringComparison.Ordinal))
            throw new FileNotFoundException("The PKG content provider is read-only.");
        var path = ResolvePath(uri);
        return ParcelFileDescriptor.Open(new Java.IO.File(path), ParcelFileMode.ReadOnly);
    }

    public override Uri? Insert(Uri uri, ContentValues? values) => throw new NotSupportedException("Read-only provider.");
    public override int Delete(Uri uri, string? selection, string[]? selectionArgs) => 0;
    public override int Update(Uri uri, ContentValues? values, string? selection, string[]? selectionArgs) => 0;

    private string ResolvePath(Uri uri)
    {
        var segments = uri.PathSegments;
        if (segments is null || segments.Count < 3 || !string.Equals(segments[0], "open", StringComparison.Ordinal))
            throw new FileNotFoundException("Invalid PKG content URI.");

        var cacheRoot = Path.GetFullPath(Path.Combine(Context!.CacheDir!.AbsolutePath, "pkg-open"));
        var relative = Path.Combine(segments.Skip(1).ToArray());
        var fullPath = Path.GetFullPath(Path.Combine(cacheRoot, relative));
        var prefix = cacheRoot.EndsWith(Path.DirectorySeparatorChar)
            ? cacheRoot
            : cacheRoot + Path.DirectorySeparatorChar;
        if (!fullPath.StartsWith(prefix, StringComparison.Ordinal) || !File.Exists(fullPath))
            throw new FileNotFoundException("The temporary PKG entry no longer exists.");
        return fullPath;
    }
}
