using LibOrbisPkg.PKG;
using OrbisExtract.Core;

namespace OrbisExtract.Infrastructure.OpenOrbis;

public sealed class OpenOrbisPkgMetadataReader : IPkgMetadataReader
{
    public async Task<PackageMetadata> ReadAsync(Stream package, CancellationToken cancellationToken = default)
    {
        if (!package.CanSeek)
            throw new PkgExtractionException("Reading metadata requires a seekable source.");

        var pkg = await Task.Run(() => new PkgReader(package).ReadPkg(), cancellationToken).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();

        static string ReadValue(Pkg pkg, string key, string fallback)
        {
            var value = pkg.ParamSfo?.ParamSfo?[key];
            return value?.ToString()?.TrimEnd('\0') ?? fallback;
        }

        // APP_VER is the game/update version (e.g. 01.04). VERSION usually stays 01.00 in updates.
        var appVersion = ReadValue(pkg, "APP_VER", "");
        var version = string.IsNullOrWhiteSpace(appVersion) ? ReadValue(pkg, "VERSION", "Version unavailable") : appVersion;
        var category = ReadValue(pkg, "CATEGORY", "").Trim().ToLowerInvariant() switch
        {
            "gd" => "Base game (gd)",
            "gp" => "Update (gp)",
            "ac" => "DLC (ac)",
            "" => "Unknown",
            var other => other
        };

        return new PackageMetadata(
            ReadValue(pkg, "TITLE", "Title unavailable"),
            version,
            pkg.Header.content_id ?? "Content ID unavailable")
        {
            TitleId = ReadValue(pkg, "TITLE_ID", "Title ID unavailable"),
            Category = category,
            PackageType = pkg.GetEkpfs() is not null
                ? $"FPKG · {pkg.Header.content_type}"
                : $"Encrypted or unsupported · {pkg.Header.content_type}"
        };
    }
}
