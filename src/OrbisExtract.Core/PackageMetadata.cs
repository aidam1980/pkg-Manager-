namespace OrbisExtract.Core;

public sealed record PackageMetadata(string Title, string Version, string ContentId)
{
    public string TitleId { get; init; } = "Title ID unavailable";
    public string PackageType { get; init; } = "Unknown";
    public string Category { get; init; } = "Unknown";
}

public interface IPkgMetadataReader
{
    Task<PackageMetadata> ReadAsync(Stream package, CancellationToken cancellationToken = default);
}
