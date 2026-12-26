using Android.Content;
using Android.Database;
using Android.Net;
using Android.Provider;
using Android.Runtime;
using OrbisExtract.Core;
using Uri = Android.Net.Uri;

namespace PkgManager.Android;

/// <summary>Writes each extracted file to a temporary SAF document and renames it on commit.</summary>
internal sealed class SafExtractionDestination : IExtractionDestination
{
    private const string DirectoryMime = "vnd.android.document/directory";
    private readonly ContentResolver resolver;
    private readonly Uri treeUri;
    private readonly Uri rootUri;
    private readonly Dictionary<string, Uri> folders = new(StringComparer.Ordinal);
    private readonly Dictionary<Stream, PendingDocument> pending = new(ReferenceEqualityComparer.Instance);

    public SafExtractionDestination(ContentResolver resolver, Uri treeUri)
    {
        this.resolver = resolver;
        this.treeUri = treeUri;
        var rootId = DocumentsContract.GetTreeDocumentId(treeUri);
        rootUri = DocumentsContract.BuildDocumentUriUsingTree(treeUri, rootId)!;
        folders[string.Empty] = rootUri;
    }

    public Task<Stream> CreateTemporaryFileAsync(string relativePath, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var segments = ValidatePath(relativePath);
        var name = segments[^1];
        var parentPath = string.Join('/', segments.Take(segments.Length - 1));
        var parent = GetOrCreateFolder(parentPath);
        if (FindChild(parent, name) is not null)
            throw new IOException($"A destination file already exists: {relativePath}");

        var temporaryName = $".{name}.{Guid.NewGuid():N}.tmp";
        var temporaryUri = DocumentsContract.CreateDocument(resolver, parent, "application/octet-stream", temporaryName)
            ?? throw new IOException($"The storage provider could not create a temporary file for {relativePath}.");
        var javaStream = resolver.OpenOutputStream(temporaryUri, "wt");
        if (javaStream is null)
        {
            try { DocumentsContract.DeleteDocument(resolver, temporaryUri); } catch { }
            throw new IOException($"The storage provider could not open {relativePath} for writing.");
        }
        Stream output = javaStream;
        pending.Add(output, new PendingDocument(temporaryUri, parent, name));
        return Task.FromResult(output);
    }

    public async Task CommitAsync(Stream temporaryFile, string relativePath, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!pending.TryGetValue(temporaryFile, out var item))
            throw new PkgExtractionException("SAF destination received an unknown temporary document.");
        await temporaryFile.FlushAsync(cancellationToken).ConfigureAwait(false);
        await temporaryFile.DisposeAsync().ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        if (FindChild(item.Parent, item.FinalName) is not null)
            throw new IOException($"A destination file already exists: {relativePath}");

        var renamed = DocumentsContract.RenameDocument(resolver, item.TemporaryUri, item.FinalName);
        if (renamed is null)
            throw new IOException($"The selected storage provider cannot safely commit {relativePath}.");
        pending.Remove(temporaryFile);
    }

    public Task DeleteTemporaryFileAsync(Stream temporaryFile, CancellationToken cancellationToken = default)
    {
        if (pending.Remove(temporaryFile, out var item))
        {
            try { temporaryFile.Dispose(); } catch { }
            try { DocumentsContract.DeleteDocument(resolver, item.TemporaryUri); } catch { }
        }
        return Task.CompletedTask;
    }

    private Uri GetOrCreateFolder(string relativePath)
    {
        if (folders.TryGetValue(relativePath, out var cached))
            return cached;

        var parentPath = Path.GetDirectoryName(relativePath.Replace('/', Path.DirectorySeparatorChar))?.Replace(Path.DirectorySeparatorChar, '/') ?? string.Empty;
        var name = relativePath[(parentPath.Length == 0 ? 0 : parentPath.Length + 1)..];
        var parent = GetOrCreateFolder(parentPath);
        var existing = FindChild(parent, name);
        if (existing is not null)
        {
            if (GetMimeType(existing) != DirectoryMime)
                throw new IOException($"A file blocks the required destination folder: {relativePath}");
            folders[relativePath] = existing;
            return existing;
        }

        var created = DocumentsContract.CreateDocument(resolver, parent, DirectoryMime, name)
            ?? throw new IOException($"The storage provider could not create folder {relativePath}.");
        folders[relativePath] = created;
        return created;
    }

    private Uri? FindChild(Uri parent, string name)
    {
        var parentId = DocumentsContract.GetDocumentId(parent);
        var childrenUri = DocumentsContract.BuildChildDocumentsUriUsingTree(treeUri, parentId);
        using var cursor = resolver.Query(childrenUri, [DocumentsContract.Document.ColumnDocumentId, DocumentsContract.Document.ColumnDisplayName], null, null, null);
        if (cursor is null) return null;
        while (cursor.MoveToNext())
        {
            var displayName = cursor.GetString(cursor.GetColumnIndexOrThrow(DocumentsContract.Document.ColumnDisplayName));
            if (!string.Equals(displayName, name, StringComparison.Ordinal)) continue;
            var documentId = cursor.GetString(cursor.GetColumnIndexOrThrow(DocumentsContract.Document.ColumnDocumentId));
            return DocumentsContract.BuildDocumentUriUsingTree(treeUri, documentId);
        }
        return null;
    }

    private string? GetMimeType(Uri document)
    {
        using var cursor = resolver.Query(document, [DocumentsContract.Document.ColumnMimeType], null, null, null);
        return cursor is not null && cursor.MoveToFirst()
            ? cursor.GetString(cursor.GetColumnIndexOrThrow(DocumentsContract.Document.ColumnMimeType))
            : null;
    }

    private static string[] ValidatePath(string path)
    {
        var normalized = path.Replace('\\', '/');
        var segments = normalized.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (normalized.StartsWith('/') || segments.Length == 0 || segments.Any(s => s is "." or ".." || s.Contains(':')))
            throw new PkgExtractionException($"Unsafe package path: {path}");
        return segments;
    }

    private sealed record PendingDocument(Uri TemporaryUri, Uri Parent, string FinalName);
}
