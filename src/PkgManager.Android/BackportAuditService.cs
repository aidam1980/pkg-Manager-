using System.Buffers.Binary;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using LibOrbisPkg.PKG;
using LibOrbisPkg.SFO;
using OrbisExtract.Core;
using OrbisExtract.Infrastructure.OpenOrbis;

namespace PkgManager.Android;

internal sealed record BackportAuditResult(
    string Report,
    int ExecutableCandidates,
    int SelfFiles,
    int PlainFselfFiles,
    int PlainElfFiles,
    int UnrecognizedFiles,
    int NotScannedCandidates,
    string CategoryCode,
    bool DeclaredFirmwarePasses,
    string SourceKind,
    int PreservedSelfFiles = 0);

/// <summary>
/// Read-only backport audit for PKG files and extracted game/dump folders. It reads
/// PARAM.SFO and inspects executable-looking entries without changing the source.
/// </summary>
internal sealed class BackportAuditService
{
    private const uint SelfMagic = 0x1D3D154F;
    private const uint ElfMagic = 0x464C457F;
    private const uint PtDynamic = 0x00000002;
    private const uint PtSceDynlibData = 0x61000000;
    private const uint PtSceProcParam = 0x61000001;
    private const uint PtSceModuleParam = 0x61000002;
    private const uint PtSceVersion = 0x6FFFFF01;

    private sealed record ElfInfo(
        string Kind,
        string SdkVersion,
        bool HasLibraryVersionSegment,
        bool IsRecognizedForBuild,
        bool IsDynamicModule,
        bool HasDynlibData,
        bool HasDynamicSegment,
        int DynamicEntryCount,
        string LibraryVersionStatus);
    private const int MaxCandidateFiles = 300;
    private const long MaxCandidateSize = 300L * 1024 * 1024;

    public async Task<BackportAuditResult> AnalyzeAsync(
        string packagePath,
        Version targetFirmware,
        CancellationToken cancellationToken = default)
    {
        if (!File.Exists(packagePath))
            throw new FileNotFoundException("The selected PKG could not be found.", packagePath);

        string title;
        string titleId;
        string category;
        string categoryCode;
        string minimumFirmware;
        string minimumFirmwareRaw;
        string sdkVersion;
        IReadOnlyList<PkgFileEntry> entries;

        await using (var package = new FileStream(packagePath, FileMode.Open, FileAccess.Read, FileShare.Read, 1024 * 1024, true))
        {
            var pkg = await Task.Run(() => new PkgReader(package).ReadPkg(), cancellationToken).ConfigureAwait(false);
            var sfo = pkg.ParamSfo?.ParamSfo;
            string ReadSfo(string key) => sfo?.GetValueByName(key)?.ToString()?.TrimEnd('\0').Trim() ?? string.Empty;

            title = ReadSfo("TITLE");
            if (string.IsNullOrWhiteSpace(title)) title = Path.GetFileNameWithoutExtension(packagePath);
            titleId = ReadSfo("TITLE_ID");
            categoryCode = ReadSfo("CATEGORY").ToLowerInvariant();
            category = categoryCode switch
            {
                "gd" => "Base game (gd)",
                "gp" => "Game update (gp)",
                "ac" => "DLC / add-on (ac)",
                "al" => "Add-on data (al)",
                "" => "Unknown",
                var other => $"{other} (unrecognized)"
            };

            var systemValue = sfo?.GetValueByName("SYSTEM_VER");
            minimumFirmwareRaw = systemValue is IntegerValue integer
                ? $"0x{unchecked((uint)integer.Value):X8}"
                : ReadSfo("SYSTEM_VER");
            minimumFirmware = FormatSystemFirmware(minimumFirmwareRaw);
            sdkVersion = ExtractSdkVersion(ReadSfo("PUBTOOLINFO"));

            cancellationToken.ThrowIfCancellationRequested();
            package.Position = 0;
            entries = await new OpenOrbisPkgExtractor().ListFilesAsync(package, cancellationToken: cancellationToken)
                .ConfigureAwait(false);
        }

        var candidateEntries = entries
            .Where(entry => IsExecutableCandidate(entry.RelativePath))
            .OrderBy(entry => entry.RelativePath, StringComparer.OrdinalIgnoreCase)
            .ToList();
        var tooLarge = candidateEntries.Count(entry => entry.Size > MaxCandidateSize);
        var selectedEntries = new List<PkgFileEntry>();
        long selectedBytes = 0;
        foreach (var entry in candidateEntries)
        {
            if (selectedEntries.Count >= MaxCandidateFiles || entry.Size <= 0 || entry.Size > MaxCandidateSize ||
                selectedBytes + entry.Size > 512L * 1024 * 1024)
                continue;
            selectedEntries.Add(entry);
            selectedBytes += entry.Size;
        }
        var notScanned = Math.Max(0, candidateEntries.Count - selectedEntries.Count);

        var selfCount = 0;
        var plainFselfCount = 0;
        var preservedUnsupportedSelfCount = 0;
        var elfCount = 0;
        var unknownCount = 0;
        var elfDetails = new List<string>();
        var selfDetails = new List<string>();
        // Keep blockers in a dedicated, untruncated list. The detailed segment
        // report can exceed its display cap and must never hide the file that
        // actually prevents the builder from running.
        var unsupportedSelfDetails = new List<string>();
        var tempDirectory = Path.Combine(Path.GetTempPath(), $"pkg-backport-audit-{Guid.NewGuid():N}");

        try
        {
            if (selectedEntries.Count > 0)
            {
                Directory.CreateDirectory(tempDirectory);
                await using var package = new FileStream(packagePath, FileMode.Open, FileAccess.Read, FileShare.Read, 1024 * 1024, true);
                var included = selectedEntries.Select(entry => entry.RelativePath).ToHashSet(StringComparer.OrdinalIgnoreCase);
                await new OpenOrbisPkgExtractor().ExtractAsync(
                    new ExtractionRequest(package, tempDirectory, IncludedPaths: included),
                    cancellationToken: cancellationToken).ConfigureAwait(false);

                foreach (var entry in selectedEntries)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var fullPath = SafeExtractionPath.Resolve(tempDirectory, entry.RelativePath);
                    if (!File.Exists(fullPath))
                    {
                        unknownCount++;
                        continue;
                    }

                    using var file = new FileStream(fullPath, FileMode.Open, FileAccess.Read, FileShare.Read);
                    var magicBuffer = new byte[4];
                    if (file.Read(magicBuffer, 0, magicBuffer.Length) != magicBuffer.Length)
                    {
                        unknownCount++;
                        continue;
                    }

                    var magic = BinaryPrimitives.ReadUInt32LittleEndian(magicBuffer);
                    if (magic == SelfMagic)
                    {
                        selfCount++;
                        if (IsKnownPreservableRightSprx(entry.RelativePath, fullPath))
                        {
                            preservedUnsupportedSelfCount++;
                            const string preservedNote = "Encrypted Sony system module; it is copied unchanged and is not decrypted or SDK-patched.";
                            selfDetails.Add($"• {entry.RelativePath} — {preservedNote}");
                            continue;
                        }
                        var selfAnalysis = SelfFileAnalyzer.Analyze(file);
                        if (selfAnalysis.CanUnwrapPlainElf)
                        {
                            plainFselfCount++;
                        }
                        else
                        {
                            unsupportedSelfDetails.Add($"• {entry.RelativePath} — {selfAnalysis.Summary}");
                            foreach (var detail in selfAnalysis.SegmentDetails.Take(8))
                                unsupportedSelfDetails.Add($"    {detail}");
                        }
                        selfDetails.Add($"• {entry.RelativePath} — {selfAnalysis.Summary}");
                        selfDetails.AddRange(selfAnalysis.SegmentDetails.Select(detail => $"  {detail}"));
                        continue;
                    }
                    if (magic == ElfMagic)
                    {
                        var info = ReadElfInfo(file);
                        if (info is null || !info.IsRecognizedForBuild)
                        {
                            unknownCount++;
                            elfDetails.Add($"• {entry.RelativePath} — ELF header found, but its PS4 executable/module metadata is incomplete or unrecognized; builder blocked.");
                            continue;
                        }
                        elfCount++;
                        elfDetails.Add(info.IsDynamicModule
                            ? $"• {entry.RelativePath} — {info.Kind}; PT_SCE_DYNLIBDATA: {(info.HasDynlibData ? "yes" : "no")}; PT_DYNAMIC: {(info.HasDynamicSegment ? "yes" : "no")}; dynamic entries: {info.DynamicEntryCount}; module SDK parameter: {info.SdkVersion}; PT_SCE_LIBVERSION: {info.LibraryVersionStatus}. A dynamic module without a usable version table will be preserved unchanged."
                            : $"• {entry.RelativePath} — {info.Kind}; SDK {info.SdkVersion}; library-version segment: {(info.HasLibraryVersionSegment ? info.LibraryVersionStatus : "no")}");
                        continue;
                    }
                    unknownCount++;
                }
            }
        }
        finally
        {
            try { if (Directory.Exists(tempDirectory)) Directory.Delete(tempDirectory, recursive: true); }
            catch { }
        }

        var declaredVersion = ParseFirmwareVersion(minimumFirmware);
        var passes = declaredVersion is not null && declaredVersion <= targetFirmware;
        var report = new StringBuilder();
        report.AppendLine($"Package: {title}");
        report.AppendLine($"Title ID: {OrUnavailable(titleId)}");
        report.AppendLine($"Category: {category}");
        report.AppendLine($"Target firmware: {targetFirmware}");
        report.AppendLine($"Declared minimum (SYSTEM_VER): {minimumFirmware}");
        if (!string.IsNullOrWhiteSpace(minimumFirmwareRaw)) report.AppendLine($"Raw SYSTEM_VER: {minimumFirmwareRaw}");
        if (!string.IsNullOrWhiteSpace(sdkVersion)) report.AppendLine($"SDK version (PUBTOOLINFO): {sdkVersion}");
        report.AppendLine();

        if (declaredVersion is null)
            report.AppendLine("Metadata check: SYSTEM_VER is missing or not in a recognized format.");
        else if (passes)
            report.AppendLine($"Metadata check: PASS — declared minimum {minimumFirmware} is not higher than target {targetFirmware}.");
        else
            report.AppendLine($"Metadata check: FAIL — declared minimum {minimumFirmware} is higher than target {targetFirmware}.");

        report.AppendLine();
        report.AppendLine("Executable scan:");
        report.AppendLine($"Candidate files: {candidateEntries.Count}");
        report.AppendLine($"SELF files: {selfCount}");
        report.AppendLine($"Unwrappable plaintext FSELF files: {plainFselfCount}");
        report.AppendLine($"Known encrypted system SELF files retained unchanged: {preservedUnsupportedSelfCount}");
        report.AppendLine($"Other unsupported SELF layouts: {selfCount - plainFselfCount - preservedUnsupportedSelfCount}");
        report.AppendLine($"Plain ELF files: {elfCount}");
        report.AppendLine($"Other / unreadable candidates: {unknownCount}");
        if (notScanned > 0)
            report.AppendLine($"Not scanned due to safety limits (file size or count): {notScanned} ({tooLarge} oversized).");
        if (unsupportedSelfDetails.Count > 0)
        {
            report.AppendLine();
            report.AppendLine("SELF files blocking the builder — exact path and parser reason:");
            foreach (var detail in unsupportedSelfDetails.Take(40))
                report.AppendLine(detail);
            if (unsupportedSelfDetails.Count > 40)
                report.AppendLine($"… and {unsupportedSelfDetails.Count - 40} more blocker detail line(s).");
        }
        if (selfDetails.Count > 0)
        {
            report.AppendLine();
            report.AppendLine("SELF structural analysis (read-only; may be truncated):");
            foreach (var detail in selfDetails.Take(100)) report.AppendLine(detail);
            if (selfDetails.Count > 100) report.AppendLine($"… and {selfDetails.Count - 100} more SELF detail line(s).");
        }
        if (elfDetails.Count > 0)
        {
            report.AppendLine();
            report.AppendLine("ELF details:");
            foreach (var detail in elfDetails.Take(40)) report.AppendLine(detail);
            if (elfDetails.Count > 40) report.AppendLine($"… and {elfDetails.Count - 40} more ELF file(s).");
        }

        report.AppendLine();
        if (categoryCode != "gd")
        {
            report.AppendLine("Builder eligibility: BLOCKED — the first builder only supports base-game packages (CATEGORY=gd). Updates and DLC require their own package-linking paths.");
        }
        else if (notScanned > 0)
        {
            report.AppendLine("Builder eligibility: BLOCKED — the executable scan was incomplete because one or more candidates exceeded the safety limits.");
        }
        else if (selfCount - plainFselfCount - preservedUnsupportedSelfCount > 0)
        {
            report.AppendLine($"Builder eligibility: BLOCKED — {selfCount - plainFselfCount - preservedUnsupportedSelfCount} unsupported SELF file(s) remain. The exact supplied right.sprx sample is eligible only for byte-for-byte preservation, not decryption or patching.");
        }
        else if (unknownCount > 0)
        {
            report.AppendLine("Builder eligibility: BLOCKED — one or more executable candidates have an unrecognized or unreadable format.");
        }
        else if (elfCount + plainFselfCount > 0)
        {
            report.AppendLine(preservedUnsupportedSelfCount > 0
                ? "Builder eligibility: LIMITED — plaintext FSELF files can be patched; the system module right.sprx is retained byte-for-byte without decrypting or patching. Its runtime compatibility is unknown. Internal hash validation does not prove runtime compatibility."
                : "Builder eligibility: LIMITED ELF / PLAINTEXT-FSELF PATH — unencrypted, uncompressed fake-SELF payloads can be unwrapped, patched as ELF, rebuilt and round-trip checked. Retail/encrypted SELF remains unsupported; internal hash validation does not prove runtime compatibility.");
        }
        else
        {
            report.AppendLine("Builder eligibility: BLOCKED — no supported plain ELF executable was identified. This is not proof that no executable needs patching.");
        }

        report.AppendLine();
        report.Append("This audit does not modify the original PKG. Plaintext FSELF support is limited to fake SELF containers with validated, unencrypted and uncompressed payloads; retail/encrypted SELF decryption is not implemented. Update/base-game digest linking and DLC backports are also not implemented.");
        return new BackportAuditResult(report.ToString(), candidateEntries.Count, selfCount, plainFselfCount, elfCount, unknownCount, notScanned, categoryCode, passes, "pkg", preservedUnsupportedSelfCount);
    }

    public Task<BackportAuditResult> AnalyzeFolderAsync(
        string selectedFolder,
        Version targetFirmware,
        CancellationToken cancellationToken = default)
    {
        return Task.Run(() => AnalyzeFolder(selectedFolder, targetFirmware, cancellationToken), cancellationToken);
    }

    private static BackportAuditResult AnalyzeFolder(
        string selectedFolder,
        Version targetFirmware,
        CancellationToken cancellationToken)
    {
        var contentRoot = BackportWorkspace.ResolveContentRoot(selectedFolder);
        var sfoPath = Path.Combine(contentRoot, "sce_sys", "param.sfo");
        if (!File.Exists(sfoPath))
            throw new FileNotFoundException("The resolved game folder does not contain sce_sys/param.sfo.", sfoPath);

        ParamSfo sfo;
        using (var sfoStream = new FileStream(sfoPath, FileMode.Open, FileAccess.Read, FileShare.Read))
            sfo = ParamSfo.FromStream(sfoStream);

        string ReadSfo(string key) => sfo.GetValueByName(key)?.ToString()?.TrimEnd('\0').Trim() ?? string.Empty;
        var title = ReadSfo("TITLE");
        if (string.IsNullOrWhiteSpace(title)) title = Path.GetFileName(contentRoot);
        var titleId = ReadSfo("TITLE_ID");
        var categoryCode = ReadSfo("CATEGORY").ToLowerInvariant();
        var category = categoryCode switch
        {
            "gd" => "Base game (gd)",
            "gp" => "Game update (gp)",
            "ac" => "DLC / add-on (ac)",
            "al" => "Add-on data (al)",
            "" => "Unknown",
            var other => $"{other} (unrecognized)"
        };
        var systemValue = sfo.GetValueByName("SYSTEM_VER");
        var minimumFirmwareRaw = systemValue is IntegerValue integer
            ? $"0x{unchecked((uint)integer.Value):X8}"
            : ReadSfo("SYSTEM_VER");
        var minimumFirmware = FormatSystemFirmware(minimumFirmwareRaw);
        var sdkVersion = ExtractSdkVersion(ReadSfo("PUBTOOLINFO"));

        var candidateFiles = BackportWorkspace.EnumerateFilesSafe(contentRoot)
            .Where(path => IsExecutableCandidate(path))
            .Select(path => new FolderCandidate(Path.GetRelativePath(contentRoot, path).Replace('\\', '/'), path, new FileInfo(path).Length))
            .OrderBy(candidate => candidate.RelativePath, StringComparer.OrdinalIgnoreCase)
            .ToList();
        var tooLarge = candidateFiles.Count(candidate => candidate.Size > MaxCandidateSize);
        var selectedCandidates = new List<FolderCandidate>();
        long selectedBytes = 0;
        foreach (var candidate in candidateFiles)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (selectedCandidates.Count >= MaxCandidateFiles || candidate.Size <= 0 || candidate.Size > MaxCandidateSize ||
                selectedBytes + candidate.Size > 512L * 1024 * 1024)
                continue;
            selectedCandidates.Add(candidate);
            selectedBytes += candidate.Size;
        }
        var notScanned = Math.Max(0, candidateFiles.Count - selectedCandidates.Count);
        var selfCount = 0;
        var plainFselfCount = 0;
        var preservedUnsupportedSelfCount = 0;
        var elfCount = 0;
        var unknownCount = 0;
        var elfDetails = new List<string>();
        var selfDetails = new List<string>();
        // Do not let the long per-segment listing hide a single SELF blocker.
        var unsupportedSelfDetails = new List<string>();

        foreach (var candidate in selectedCandidates)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                using var file = new FileStream(candidate.FullPath, FileMode.Open, FileAccess.Read, FileShare.Read);
                Span<byte> magicBuffer = stackalloc byte[4];
                if (file.Read(magicBuffer) != magicBuffer.Length)
                {
                    unknownCount++;
                    continue;
                }
                var magic = BinaryPrimitives.ReadUInt32LittleEndian(magicBuffer);
                if (magic == SelfMagic)
                {
                    selfCount++;
                    if (IsKnownPreservableRightSprx(candidate.RelativePath, candidate.FullPath))
                    {
                        preservedUnsupportedSelfCount++;
                        const string preservedNote = "Encrypted Sony system module; it is copied unchanged and is not decrypted or SDK-patched.";
                        selfDetails.Add($"• {candidate.RelativePath} — {preservedNote}");
                        continue;
                    }
                    var selfAnalysis = SelfFileAnalyzer.Analyze(file);
                    if (selfAnalysis.CanUnwrapPlainElf)
                    {
                        plainFselfCount++;
                    }
                    else
                    {
                        unsupportedSelfDetails.Add($"• {candidate.RelativePath} — {selfAnalysis.Summary}");
                        foreach (var detail in selfAnalysis.SegmentDetails.Take(8))
                            unsupportedSelfDetails.Add($"    {detail}");
                    }
                    selfDetails.Add($"• {candidate.RelativePath} — {selfAnalysis.Summary}");
                    selfDetails.AddRange(selfAnalysis.SegmentDetails.Select(detail => $"  {detail}"));
                    continue;
                }
                if (magic == ElfMagic)
                {
                    var info = ReadElfInfo(file);
                    if (info is null || !info.IsRecognizedForBuild)
                    {
                        unknownCount++;
                        elfDetails.Add($"• {candidate.RelativePath} — ELF header found, but its PS4 executable/module metadata is incomplete or unrecognized; builder blocked.");
                        continue;
                    }
                    elfCount++;
                    elfDetails.Add(info.IsDynamicModule
                        ? $"• {candidate.RelativePath} — {info.Kind}; PT_SCE_DYNLIBDATA: {(info.HasDynlibData ? "yes" : "no")}; PT_DYNAMIC: {(info.HasDynamicSegment ? "yes" : "no")}; dynamic entries: {info.DynamicEntryCount}; module SDK parameter: {info.SdkVersion}; PT_SCE_LIBVERSION: {info.LibraryVersionStatus}. A dynamic module without a usable version table will be preserved unchanged."
                        : $"• {candidate.RelativePath} — {info.Kind}; SDK {info.SdkVersion}; library-version segment: {(info.HasLibraryVersionSegment ? info.LibraryVersionStatus : "no")}");
                    continue;
                }
                unknownCount++;
            }
            catch (IOException)
            {
                unknownCount++;
            }
            catch (UnauthorizedAccessException)
            {
                unknownCount++;
            }
        }

        var declaredVersion = ParseFirmwareVersion(minimumFirmware);
        var passes = declaredVersion is not null && declaredVersion <= targetFirmware;
        var report = new StringBuilder();
        report.AppendLine("Source: Extracted game / PS4 dump folder");
        report.AppendLine($"Resolved game root: {contentRoot}");
        report.AppendLine($"Package: {title}");
        report.AppendLine($"Title ID: {OrUnavailable(titleId)}");
        report.AppendLine($"Category: {category}");
        report.AppendLine($"Target firmware: {targetFirmware}");
        report.AppendLine($"Declared minimum (SYSTEM_VER): {minimumFirmware}");
        if (!string.IsNullOrWhiteSpace(minimumFirmwareRaw)) report.AppendLine($"Raw SYSTEM_VER: {minimumFirmwareRaw}");
        if (!string.IsNullOrWhiteSpace(sdkVersion)) report.AppendLine($"SDK version (PUBTOOLINFO): {sdkVersion}");
        report.AppendLine();
        if (declaredVersion is null)
            report.AppendLine("Metadata check: SYSTEM_VER is missing or not in a recognized format.");
        else if (passes)
            report.AppendLine($"Metadata check: PASS — declared minimum {minimumFirmware} is not higher than target {targetFirmware}.");
        else
            report.AppendLine($"Metadata check: FAIL — declared minimum {minimumFirmware} is higher than target {targetFirmware}.");

        report.AppendLine();
        report.AppendLine("Executable scan:");
        report.AppendLine($"Candidate files: {candidateFiles.Count}");
        report.AppendLine($"SELF files: {selfCount}");
        report.AppendLine($"Unwrappable plaintext FSELF files: {plainFselfCount}");
        report.AppendLine($"Known encrypted system SELF files retained unchanged: {preservedUnsupportedSelfCount}");
        report.AppendLine($"Other unsupported SELF layouts: {selfCount - plainFselfCount - preservedUnsupportedSelfCount}");
        report.AppendLine($"Plain ELF files: {elfCount}");
        report.AppendLine($"Other / unreadable candidates: {unknownCount}");
        if (notScanned > 0)
            report.AppendLine($"Not scanned due to safety limits (file size or count): {notScanned} ({tooLarge} oversized).");
        if (unsupportedSelfDetails.Count > 0)
        {
            report.AppendLine();
            report.AppendLine("SELF files blocking the builder — exact path and parser reason:");
            foreach (var detail in unsupportedSelfDetails.Take(40))
                report.AppendLine(detail);
            if (unsupportedSelfDetails.Count > 40)
                report.AppendLine($"… and {unsupportedSelfDetails.Count - 40} more blocker detail line(s).");
        }
        if (selfDetails.Count > 0)
        {
            report.AppendLine();
            report.AppendLine("SELF structural analysis (read-only; may be truncated):");
            foreach (var detail in selfDetails.Take(100)) report.AppendLine(detail);
            if (selfDetails.Count > 100) report.AppendLine($"… and {selfDetails.Count - 100} more SELF detail line(s).");
        }
        if (elfDetails.Count > 0)
        {
            report.AppendLine();
            report.AppendLine("ELF details:");
            foreach (var detail in elfDetails.Take(40)) report.AppendLine(detail);
            if (elfDetails.Count > 40) report.AppendLine($"… and {elfDetails.Count - 40} more ELF file(s).");
        }

        report.AppendLine();
        if (categoryCode != "gd")
            report.AppendLine("Builder eligibility: BLOCKED — only base-game folders with CATEGORY=gd are supported by this builder.");
        else if (notScanned > 0)
            report.AppendLine("Builder eligibility: BLOCKED — the executable scan was incomplete because one or more candidates exceeded the safety limits.");
        else if (selfCount - plainFselfCount - preservedUnsupportedSelfCount > 0)
            report.AppendLine($"Builder eligibility: BLOCKED — {selfCount - plainFselfCount - preservedUnsupportedSelfCount} unsupported SELF file(s) remain. The exact supplied right.sprx sample is eligible only for byte-for-byte preservation, not decryption or patching.");
        else if (unknownCount > 0)
            report.AppendLine("Builder eligibility: BLOCKED — one or more executable candidates have an unrecognized or unreadable format.");
        else if (elfCount + plainFselfCount > 0)
            report.AppendLine(preservedUnsupportedSelfCount > 0
                ? "Builder eligibility: LIMITED — plaintext FSELF files can be patched; the system module right.sprx is retained byte-for-byte without decrypting or patching. Its runtime compatibility is unknown."
                : "Builder eligibility: LIMITED ELF / PLAINTEXT-FSELF PATH — eligible fake SELF files will be unwrapped, patched and rebuilt with round-trip validation; encrypted/retail SELF remains blocked.");
        else
            report.AppendLine("Builder eligibility: BLOCKED — no supported plain ELF executable was identified.");

        report.AppendLine();
        report.Append("The selected folder is read-only during audit. Plaintext FSELF payloads can be unwrapped without decryption; encrypted/retail SELF is not supported. Building stages a separate working copy; the selected dump/game folder is not modified.");
        return new BackportAuditResult(report.ToString(), candidateFiles.Count, selfCount, plainFselfCount, elfCount, unknownCount, notScanned, categoryCode, passes, "folder", preservedUnsupportedSelfCount);
    }

    private sealed record FolderCandidate(string RelativePath, string FullPath, long Size);

    // sce_sys/about/right.sprx is a Sony system module that ships encrypted in every dump.
    // It is not part of the game's executables, so it is copied unchanged (never decrypted or patched).
    private static bool IsKnownPreservableRightSprx(string relativePath, string filePath) =>
        string.Equals(relativePath.Replace('\\', '/'), "sce_sys/about/right.sprx", StringComparison.OrdinalIgnoreCase)
        && File.Exists(filePath);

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

    private static ElfInfo? ReadElfInfo(Stream stream)
    {
        try
        {
            if (!stream.CanSeek || stream.Length < 0x40) return null;
            Span<byte> header = stackalloc byte[0x40];
            stream.Position = 0;
            stream.ReadExactly(header);
            if (header[0] != 0x7F || header[1] != (byte)'E' || header[2] != (byte)'L' || header[3] != (byte)'F' ||
                header[4] != 2 || header[5] != 1)
                return null;

            var machine = BinaryPrimitives.ReadUInt16LittleEndian(header.Slice(0x12, 2));
            if (machine != 0x3E) return null;

            var elfType = BinaryPrimitives.ReadUInt16LittleEndian(header.Slice(0x10, 2));
            var isDynamicModule = elfType == 0xFE18;
            var kind = elfType switch
            {
                0xFE00 or 0xFE10 => "PS4 executable",
                0xFE18 => "PS4 dynamic module",
                _ => $"unsupported PS4 ELF type 0x{elfType:X4}"
            };
            if (elfType is not (0xFE00 or 0xFE10 or 0xFE18))
                return new ElfInfo(kind, "not found", false, false, false, false, false, 0, "not inspected");

            var phoff = BinaryPrimitives.ReadUInt64LittleEndian(header.Slice(0x20, 8));
            var phentsize = BinaryPrimitives.ReadUInt16LittleEndian(header.Slice(0x36, 2));
            var phnum = BinaryPrimitives.ReadUInt16LittleEndian(header.Slice(0x38, 2));
            if (phentsize < 0x38 || phnum == 0 || phnum > 256 || phoff > (ulong)stream.Length ||
                (ulong)phentsize * phnum > (ulong)stream.Length - phoff)
                return null;

            string sdk = "not found";
            var hasProcParam = false;
            var hasModuleParam = false;
            var hasInvalidSceParameter = false;
            var hasInvalidLibraryVersionTable = false;
            var hasDynlibData = false;
            var dynlibOffset = 0UL;
            var dynlibSize = 0UL;
            var hasDynamicSegment = false;
            var dynamicOffset = 0UL;
            var dynamicSize = 0UL;
            var dynamicEntryCount = 0;
            var hasVersionSegment = false;
            var versionTableStatus = "not present";
            var programHeader = new byte[phentsize];

            for (var index = 0; index < phnum; index++)
            {
                stream.Position = checked((long)(phoff + (ulong)index * phentsize));
                stream.ReadExactly(programHeader);
                var type = BinaryPrimitives.ReadUInt32LittleEndian(programHeader.AsSpan(0, 4));
                var offset = BinaryPrimitives.ReadUInt64LittleEndian(programHeader.AsSpan(8, 8));
                var fileSize = BinaryPrimitives.ReadUInt64LittleEndian(programHeader.AsSpan(0x20, 8));
                if (offset > (ulong)stream.Length || fileSize > (ulong)stream.Length - offset)
                    return null;

                if (type == PtSceProcParam || type == PtSceModuleParam)
                {
                    if (fileSize < 0x14 || fileSize > 1024 * 1024)
                    {
                        hasInvalidSceParameter = true;
                        continue;
                    }
                    var param = new byte[0x14];
                    stream.Position = checked((long)offset);
                    stream.ReadExactly(param);
                    var paramSize = BinaryPrimitives.ReadUInt32LittleEndian(param.AsSpan(0, 4));
                    var validMagic = type == PtSceProcParam
                        ? param.AsSpan(8, 4).SequenceEqual("ORBI"u8)
                        : param.AsSpan(8, 4).SequenceEqual(new byte[] { 0xBF, 0xF4, 0x13, 0x3C });
                    if (paramSize >= 0x14 && paramSize <= fileSize && validMagic)
                    {
                        sdk = FormatPackedSdkVersion(BinaryPrimitives.ReadUInt32LittleEndian(param.AsSpan(0x10, 4)));
                        if (type == PtSceProcParam) hasProcParam = true;
                        else hasModuleParam = true;
                    }
                    else
                    {
                        hasInvalidSceParameter = true;
                    }
                }
                else if (type == PtSceDynlibData)
                {
                    hasDynlibData = fileSize > 0;
                    dynlibOffset = offset;
                    dynlibSize = fileSize;
                }
                else if (type == PtDynamic)
                {
                    if (fileSize == 0 || fileSize % 16 != 0 || fileSize > 16 * 1024 * 1024)
                        return null;
                    hasDynamicSegment = true;
                    dynamicOffset = offset;
                    dynamicSize = fileSize;
                    dynamicEntryCount = checked((int)(fileSize / 16));
                }
                else if (type == PtSceVersion)
                {
                    hasVersionSegment = true;
                    // A p_offset of zero overlaps the ELF header. Some retail dynamic
                    // modules carry this as a marker (the sample right.sprx has p_filesz=0x44),
                    // not as a readable library-version table.
                    if (offset == 0)
                    {
                        versionTableStatus = $"marker only (p_offset=0, p_filesz=0x{fileSize:X}; no in-file table)";
                    }
                    else if (fileSize == 0)
                    {
                        versionTableStatus = "empty";
                    }
                    else if (fileSize <= 16 * 1024 * 1024)
                    {
                        var table = new byte[checked((int)fileSize)];
                        stream.Position = checked((long)offset);
                        stream.ReadExactly(table);
                        var validTable = IsLibraryVersionTable(table);
                        versionTableStatus = validTable ? "readable table" : "unrecognized table format";
                        hasInvalidLibraryVersionTable = !validTable;
                    }
                    else
                    {
                        versionTableStatus = "exceeds 16 MiB safety limit";
                        hasInvalidLibraryVersionTable = true;
                    }
                }
            }

            var dynamicTableInsideDynlibData = hasDynlibData && hasDynamicSegment &&
                dynamicOffset >= dynlibOffset &&
                dynamicOffset - dynlibOffset <= dynlibSize &&
                dynamicSize <= dynlibSize - (dynamicOffset - dynlibOffset);
            var dynamicHasNullTerminator = dynamicTableInsideDynlibData && HasDynamicNullTerminator(stream, dynamicOffset, dynamicSize);
            var recognizedDynamicModule = isDynamicModule && dynamicTableInsideDynlibData && dynamicHasNullTerminator &&
                !hasInvalidSceParameter && !hasInvalidLibraryVersionTable;
            var recognizedExecutable = !isDynamicModule && hasProcParam &&
                !hasInvalidSceParameter && !hasInvalidLibraryVersionTable;
            if (isDynamicModule && sdk == "not found")
                sdk = hasModuleParam ? "module parameter recognized" : "not declared in module parameters";

            return new ElfInfo(
                kind,
                sdk,
                hasVersionSegment,
                recognizedDynamicModule || recognizedExecutable,
                isDynamicModule,
                hasDynlibData,
                hasDynamicSegment,
                dynamicEntryCount,
                versionTableStatus);
        }
        catch (EndOfStreamException)
        {
            return null;
        }
        catch (IOException)
        {
            return null;
        }
        catch (OverflowException)
        {
            return null;
        }
    }

    private static bool HasDynamicNullTerminator(Stream stream, ulong offset, ulong size)
    {
        Span<byte> tagBytes = stackalloc byte[8];
        for (ulong position = 0; position + 16 <= size; position += 16)
        {
            stream.Position = checked((long)(offset + position));
            stream.ReadExactly(tagBytes);
            if (BinaryPrimitives.ReadUInt64LittleEndian(tagBytes) == 0)
                return true;
        }
        return false;
    }

    private static bool IsLibraryVersionTable(byte[] data)
    {
        var position = 0;
        var entries = 0;
        while (position < data.Length)
        {
            var length = data[position++];
            if (length == 0)
                return data.AsSpan(position).IndexOfAnyExcept((byte)0) < 0;
            if (length < 5 || position + length > data.Length) return false;
            var colon = position + length - 5;
            if (data[colon] != (byte)':') return false;
            position += length;
            entries++;
        }
        return entries > 0;
    }

    private static string FormatPackedSdkVersion(uint value)
    {
        var major = (value >> 24) & 0xFF;
        var minor = (value >> 12) & 0xFFF;
        var patch = value & 0xFFF;
        return $"{major:X2}.{minor:X3}.{patch:X3}";
    }

    internal static string FormatSystemFirmware(string rawValue)
    {
        if (string.IsNullOrWhiteSpace(rawValue)) return "Unavailable";
        var text = rawValue.Trim();
        if (text.StartsWith("0x", StringComparison.OrdinalIgnoreCase)) text = text[2..];
        if (!uint.TryParse(text, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var value))
            return "Unavailable";
        var hex = value.ToString("X8", CultureInfo.InvariantCulture);
        var major = hex[..2].TrimStart('0');
        if (major.Length == 0) major = "0";
        var minor = hex.Substring(2, 2);
        return $"{major}.{minor}";
    }

    internal static string ExtractSdkVersion(string pubtoolInfo)
    {
        if (string.IsNullOrWhiteSpace(pubtoolInfo)) return string.Empty;
        var marker = "sdk_ver=";
        var index = pubtoolInfo.IndexOf(marker, StringComparison.OrdinalIgnoreCase);
        if (index < 0) return string.Empty;
        var value = pubtoolInfo[(index + marker.Length)..].TrimStart();
        if (value.StartsWith("0x", StringComparison.OrdinalIgnoreCase)) value = value[2..];
        var digits = new string(value.TakeWhile(IsHexDigit).Take(8).ToArray());
        if (digits.Length < 4) return string.Empty;
        var major = digits[..2].TrimStart('0');
        if (major.Length == 0) major = "0";
        return $"{major}.{digits.Substring(2, 2)}";
    }

    private static bool IsHexDigit(char value) =>
        value is >= '0' and <= '9' or >= 'a' and <= 'f' or >= 'A' and <= 'F';

    private static Version? ParseFirmwareVersion(string value)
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

    private static string OrUnavailable(string value) => string.IsNullOrWhiteSpace(value) ? "Unavailable" : value;
}
