using System.Buffers.Binary;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using LibOrbisPkg.PKG;
using LibOrbisPkg.SFO;
using OrbisExtract.Core;
using OrbisExtract.Infrastructure.OpenOrbis;

namespace PkgManager.Android;

internal sealed record BackportPackageComparisonResult(string Report, bool TitleIdsMatch, bool RolesMatch, bool ScanComplete);

/// <summary>
/// Read-only comparison of a PS4 base-game PKG and its update PKG.
/// It compares package metadata plus hashes of executable-looking files.
/// It does not validate Sony package-link digests or make either package buildable.
/// </summary>
internal sealed class BackportPackageComparisonService
{
    private const uint SelfMagic = 0x1D3D154F;
    private const uint ElfMagic = 0x464C457F;
    private const int MaxCandidateFiles = 300;
    private const long MaxCandidateSize = 300L * 1024 * 1024;
    private const long MaxTotalCandidateBytes = 512L * 1024 * 1024;

    private sealed record PackageMetadata(
        string Path,
        string Title,
        string TitleId,
        string CategoryCode,
        string AppVersion,
        string Version,
        string MinimumFirmware,
        string MinimumFirmwareRaw,
        string SdkVersion);

    private sealed record ExecutableFile(string RelativePath, long Size, string Format, string Sha256);

    private sealed record PackageSnapshot(
        PackageMetadata Metadata,
        IReadOnlyList<ExecutableFile> Files,
        int CandidateCount,
        int NotScannedCount,
        int SelfCount,
        int ElfCount,
        int UnknownCount);

    public async Task<BackportPackageComparisonResult> CompareAsync(
        string baseGamePackagePath,
        string updatePackagePath,
        Version targetFirmware,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(baseGamePackagePath) || !File.Exists(baseGamePackagePath))
            throw new FileNotFoundException("The selected base-game PKG could not be found.", baseGamePackagePath);
        if (string.IsNullOrWhiteSpace(updatePackagePath) || !File.Exists(updatePackagePath))
            throw new FileNotFoundException("The selected update PKG could not be found.", updatePackagePath);
        if (string.Equals(Path.GetFullPath(baseGamePackagePath), Path.GetFullPath(updatePackagePath), StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Choose two different files: one base-game PKG and one update PKG.");

        var baseSnapshot = await ReadSnapshotAsync(baseGamePackagePath, cancellationToken).ConfigureAwait(false);
        var updateSnapshot = await ReadSnapshotAsync(updatePackagePath, cancellationToken).ConfigureAwait(false);
        return BuildReport(baseSnapshot, updateSnapshot, targetFirmware);
    }

    private static async Task<PackageSnapshot> ReadSnapshotAsync(string packagePath, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        PackageMetadata metadata;
        IReadOnlyList<PkgFileEntry> entries;

        await using (var packageStream = new FileStream(packagePath, FileMode.Open, FileAccess.Read, FileShare.Read, 1024 * 1024, true))
        {
            var pkg = await Task.Run(() => new PkgReader(packageStream).ReadPkg(), cancellationToken).ConfigureAwait(false);
            var sfo = pkg.ParamSfo?.ParamSfo;
            string ReadSfo(string key) => sfo?.GetValueByName(key)?.ToString()?.TrimEnd('\0').Trim() ?? string.Empty;

            var title = ReadSfo("TITLE");
            if (string.IsNullOrWhiteSpace(title)) title = Path.GetFileNameWithoutExtension(packagePath);
            var systemValue = sfo?.GetValueByName("SYSTEM_VER");
            var minimumRaw = systemValue is IntegerValue integer
                ? $"0x{unchecked((uint)integer.Value):X8}"
                : ReadSfo("SYSTEM_VER");

            metadata = new PackageMetadata(
                packagePath,
                title,
                ReadSfo("TITLE_ID"),
                ReadSfo("CATEGORY").ToLowerInvariant(),
                ReadSfo("APP_VER"),
                ReadSfo("VERSION"),
                BackportAuditService.FormatSystemFirmware(minimumRaw),
                minimumRaw,
                BackportAuditService.ExtractSdkVersion(ReadSfo("PUBTOOLINFO")));

            packageStream.Position = 0;
            entries = await new OpenOrbisPkgExtractor()
                .ListFilesAsync(packageStream, cancellationToken: cancellationToken)
                .ConfigureAwait(false);
        }

        var candidates = entries
            .Where(entry => IsExecutableCandidate(entry.RelativePath))
            .OrderBy(entry => entry.RelativePath, StringComparer.OrdinalIgnoreCase)
            .ToList();

        var selected = new List<PkgFileEntry>();
        long selectedBytes = 0;
        foreach (var candidate in candidates)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (selected.Count >= MaxCandidateFiles || candidate.Size <= 0 || candidate.Size > MaxCandidateSize ||
                selectedBytes + candidate.Size > MaxTotalCandidateBytes)
                continue;
            selected.Add(candidate);
            selectedBytes += candidate.Size;
        }

        var notScanned = Math.Max(0, candidates.Count - selected.Count);
        var files = new List<ExecutableFile>(selected.Count);
        var selfCount = 0;
        var elfCount = 0;
        var unknownCount = 0;
        var tempDirectory = Path.Combine(Path.GetTempPath(), $"pkg-compare-{Guid.NewGuid():N}");

        try
        {
            if (selected.Count > 0)
            {
                Directory.CreateDirectory(tempDirectory);
                var includePaths = selected.Select(entry => entry.RelativePath).ToHashSet(StringComparer.OrdinalIgnoreCase);
                await using var packageStream = new FileStream(packagePath, FileMode.Open, FileAccess.Read, FileShare.Read, 1024 * 1024, true);
                await new OpenOrbisPkgExtractor().ExtractAsync(
                    new ExtractionRequest(packageStream, tempDirectory, IncludedPaths: includePaths),
                    cancellationToken: cancellationToken).ConfigureAwait(false);

                foreach (var entry in selected)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var extractedPath = SafeExtractionPath.Resolve(tempDirectory, entry.RelativePath);
                    if (!File.Exists(extractedPath))
                    {
                        unknownCount++;
                        files.Add(new ExecutableFile(entry.RelativePath, entry.Size, "unreadable", ""));
                        continue;
                    }

                    await using var input = new FileStream(extractedPath, FileMode.Open, FileAccess.Read, FileShare.Read, 1024 * 1024, true);
                    var magicBuffer = new byte[4];
                    var bytesRead = await input.ReadAsync(magicBuffer.AsMemory(), cancellationToken).ConfigureAwait(false);
                    var magic = bytesRead == 4 ? BinaryPrimitives.ReadUInt32LittleEndian(magicBuffer) : 0U;
                    var format = magic switch
                    {
                        SelfMagic => "SELF",
                        ElfMagic => "ELF",
                        _ => "other / unreadable"
                    };
                    if (format == "SELF") selfCount++;
                    else if (format == "ELF") elfCount++;
                    else unknownCount++;

                    input.Position = 0;
                    var digest = Convert.ToHexString(await SHA256.HashDataAsync(input, cancellationToken).ConfigureAwait(false));
                    files.Add(new ExecutableFile(entry.RelativePath, entry.Size, format, digest));
                }
            }
        }
        finally
        {
            try { if (Directory.Exists(tempDirectory)) Directory.Delete(tempDirectory, recursive: true); }
            catch { }
        }

        return new PackageSnapshot(metadata, files, candidates.Count, notScanned, selfCount, elfCount, unknownCount);
    }

    private static BackportPackageComparisonResult BuildReport(
        PackageSnapshot baseGame,
        PackageSnapshot update,
        Version targetFirmware)
    {
        var baseId = baseGame.Metadata.TitleId.Trim();
        var updateId = update.Metadata.TitleId.Trim();
        var titleIdsMatch = !string.IsNullOrWhiteSpace(baseId) &&
                            string.Equals(baseId, updateId, StringComparison.OrdinalIgnoreCase);
        var rolesMatch = baseGame.Metadata.CategoryCode == "gd" && update.Metadata.CategoryCode == "gp";
        var baseFiles = baseGame.Files.ToDictionary(file => NormalizePath(file.RelativePath), StringComparer.OrdinalIgnoreCase);
        var updateFiles = update.Files.ToDictionary(file => NormalizePath(file.RelativePath), StringComparer.OrdinalIgnoreCase);
        var common = baseFiles.Keys.Intersect(updateFiles.Keys, StringComparer.OrdinalIgnoreCase).OrderBy(path => path, StringComparer.OrdinalIgnoreCase).ToList();
        var baseOnly = baseFiles.Keys.Except(updateFiles.Keys, StringComparer.OrdinalIgnoreCase).OrderBy(path => path, StringComparer.OrdinalIgnoreCase).ToList();
        var updateOnly = updateFiles.Keys.Except(baseFiles.Keys, StringComparer.OrdinalIgnoreCase).OrderBy(path => path, StringComparer.OrdinalIgnoreCase).ToList();
        var identical = new List<string>();
        var changed = new List<string>();
        foreach (var path in common)
        {
            var baseFile = baseFiles[path];
            var updateFile = updateFiles[path];
            if (!string.IsNullOrWhiteSpace(baseFile.Sha256) &&
                string.Equals(baseFile.Sha256, updateFile.Sha256, StringComparison.OrdinalIgnoreCase))
                identical.Add(path);
            else
                changed.Add(path);
        }

        // Detect byte-identical executable candidates whose internal path changed between packages.
        var relocated = new List<(string BasePath, string UpdatePath)>();
        var usedUpdateOnlyPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var basePath in baseOnly)
        {
            var digest = baseFiles[basePath].Sha256;
            if (string.IsNullOrWhiteSpace(digest)) continue;
            var match = updateOnly.FirstOrDefault(updatePath =>
                !usedUpdateOnlyPaths.Contains(updatePath) &&
                string.Equals(updateFiles[updatePath].Sha256, digest, StringComparison.OrdinalIgnoreCase));
            if (match is null) continue;
            usedUpdateOnlyPaths.Add(match);
            relocated.Add((basePath, match));
        }

        var scanComplete = baseGame.NotScannedCount == 0 && update.NotScannedCount == 0 &&
                           baseGame.UnknownCount == 0 && update.UnknownCount == 0;
        var report = new StringBuilder();
        report.AppendLine("BASE GAME ↔ UPDATE COMPARISON (READ-ONLY)");
        report.AppendLine();
        AppendPackage(report, "Base game", baseGame, targetFirmware);
        report.AppendLine();
        AppendPackage(report, "Update", update, targetFirmware);
        report.AppendLine();
        report.AppendLine("Package relationship:");
        report.AppendLine($"Title ID: {(titleIdsMatch ? "MATCH" : "MISMATCH / unavailable")} — base {OrUnavailable(baseId)}, update {OrUnavailable(updateId)}");
        report.AppendLine($"Package roles: {(rolesMatch ? "EXPECTED" : "UNEXPECTED")} — base CATEGORY={OrUnavailable(baseGame.Metadata.CategoryCode)}, update CATEGORY={OrUnavailable(update.Metadata.CategoryCode)}");
        report.AppendLine(titleIdsMatch && rolesMatch
            ? "Identity check: the Title IDs and gd/gp roles match. This is necessary but does not prove package-link digest compatibility."
            : "Identity check: the selected files do not form a confirmed base-game/update pair.");
        report.AppendLine();
        report.AppendLine("Executable candidate comparison (path + SHA-256):");
        report.AppendLine($"Common paths: {common.Count}");
        report.AppendLine($"Same content (same path and SHA-256): {identical.Count}");
        report.AppendLine($"Changed content (same path, different SHA-256): {changed.Count}");
        report.AppendLine($"Base-game-only paths: {baseOnly.Count}");
        report.AppendLine($"Update-only paths: {updateOnly.Count}");
        report.AppendLine($"Byte-identical files moved/renamed to another path: {relocated.Count}");
        AppendPathList(report, "Changed paths", changed, baseFiles, updateFiles);
        if (relocated.Count > 0)
        {
            report.AppendLine();
            report.AppendLine("Same bytes at different paths:");
            foreach (var item in relocated.Take(30))
                report.AppendLine($"  base: {item.BasePath} → update: {item.UpdatePath}");
            if (relocated.Count > 30) report.AppendLine($"  … and {relocated.Count - 30} more relocated file(s).");
        }
        AppendPathList(report, "Update-only paths", updateOnly, baseFiles, updateFiles);
        AppendPathList(report, "Base-game-only paths", baseOnly, baseFiles, updateFiles);
        if (!scanComplete)
        {
            report.AppendLine();
            report.AppendLine("COMPARISON INCOMPLETE — one or more candidates were unreadable or skipped by the safety limits. Do not treat missing paths as proof that a package does not contain them.");
        }
        report.AppendLine();
        report.AppendLine("Update-build status: BLOCKED — this comparison does not decrypt/unpack/repack SELF files and does not validate or rebuild Sony update/base-game package-link digests (including GENERAL_DIGESTS / PlayGo linkage). No PKG was modified or produced.");
        report.AppendLine("Firmware note: SYSTEM_VER is package metadata only. A lower value in a rebuilt SFO would not make encrypted SELF executables or their imports compatible with the target firmware.");

        return new BackportPackageComparisonResult(report.ToString(), titleIdsMatch, rolesMatch, scanComplete);
    }

    private static void AppendPackage(StringBuilder report, string label, PackageSnapshot snapshot, Version targetFirmware)
    {
        var metadata = snapshot.Metadata;
        report.AppendLine($"{label}: {metadata.Title}");
        report.AppendLine($"  File: {Path.GetFileName(metadata.Path)}");
        report.AppendLine($"  Title ID: {OrUnavailable(metadata.TitleId)}");
        report.AppendLine($"  Category: {CategoryLabel(metadata.CategoryCode)}");
        report.AppendLine($"  APP_VER: {OrUnavailable(metadata.AppVersion)}; VERSION: {OrUnavailable(metadata.Version)}");
        report.AppendLine($"  SYSTEM_VER: {metadata.MinimumFirmware} (raw {OrUnavailable(metadata.MinimumFirmwareRaw)}); SDK: {OrUnavailable(metadata.SdkVersion)}");
        var required = ParseFirmware(metadata.MinimumFirmware);
        var status = required is null ? "unknown" : required <= targetFirmware ? "not higher than target" : "higher than target";
        report.AppendLine($"  Target firmware {targetFirmware}: declared minimum is {status}");
        report.AppendLine($"  Candidates: {snapshot.CandidateCount}; SELF: {snapshot.SelfCount}; ELF: {snapshot.ElfCount}; other/unreadable: {snapshot.UnknownCount}; skipped: {snapshot.NotScannedCount}");
    }

    private static void AppendPathList(
        StringBuilder report,
        string heading,
        IReadOnlyList<string> paths,
        IReadOnlyDictionary<string, ExecutableFile> baseFiles,
        IReadOnlyDictionary<string, ExecutableFile> updateFiles)
    {
        if (paths.Count == 0) return;
        report.AppendLine();
        report.AppendLine($"{heading}:");
        foreach (var path in paths.Take(50))
        {
            baseFiles.TryGetValue(path, out var baseFile);
            updateFiles.TryGetValue(path, out var updateFile);
            if (baseFile is not null && updateFile is not null)
            {
                var baseHash = ShortHash(baseFile.Sha256);
                var updateHash = ShortHash(updateFile.Sha256);
                report.AppendLine($"  {path} — base {baseFile.Format} {FormatSize(baseFile.Size)} SHA256 {baseHash}; update {updateFile.Format} {FormatSize(updateFile.Size)} SHA256 {updateHash}");
            }
            else
            {
                var file = baseFile ?? updateFile;
                report.AppendLine($"  {path} — {file!.Format}, {FormatSize(file.Size)}");
            }
        }
        if (paths.Count > 50) report.AppendLine($"  … and {paths.Count - 50} more path(s).");
    }

    private static bool IsExecutableCandidate(string path)
    {
        var normalized = path.Replace('\\', '/');
        var fileName = Path.GetFileName(normalized);
        var extension = Path.GetExtension(fileName);
        return fileName.Equals("eboot.bin", StringComparison.OrdinalIgnoreCase) ||
               extension.Equals(".self", StringComparison.OrdinalIgnoreCase) ||
               extension.Equals(".sprx", StringComparison.OrdinalIgnoreCase) ||
               extension.Equals(".prx", StringComparison.OrdinalIgnoreCase) ||
               extension.Equals(".sdll", StringComparison.OrdinalIgnoreCase) ||
               extension.Equals(".sexe", StringComparison.OrdinalIgnoreCase) ||
               extension.Equals(".elf", StringComparison.OrdinalIgnoreCase);
    }

    private static string NormalizePath(string path) => path.Replace('\\', '/').TrimStart('/');

    private static string CategoryLabel(string code) => code switch
    {
        "gd" => "Base game (gd)",
        "gp" => "Game update (gp)",
        "ac" => "DLC / add-on (ac)",
        "al" => "Add-on data (al)",
        "" => "Unavailable",
        _ => $"{code} (unrecognized)"
    };

    private static Version? ParseFirmware(string value)
    {
        if (string.IsNullOrWhiteSpace(value) || value == "Unavailable") return null;
        var parts = value.Split('.', StringSplitOptions.TrimEntries);
        if (parts.Length is < 1 or > 2 ||
            !int.TryParse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture, out var major)) return null;
        var minor = 0;
        if (parts.Length == 2)
        {
            if (!int.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out minor)) return null;
            if (parts[1].Length == 1) minor *= 100;
            else if (parts[1].Length == 2) minor *= 10;
        }
        return new Version(major, minor);
    }

    private static string FormatSize(long value)
    {
        string[] units = ["B", "KB", "MB", "GB"];
        double size = value;
        var index = 0;
        while (size >= 1024 && index < units.Length - 1) { size /= 1024; index++; }
        return $"{size:0.##} {units[index]}";
    }

    private static string ShortHash(string value) => string.IsNullOrWhiteSpace(value)
        ? "unavailable"
        : value.Length <= 16 ? value : value[..16] + "…";

    private static string OrUnavailable(string value) => string.IsNullOrWhiteSpace(value) ? "Unavailable" : value;
}
