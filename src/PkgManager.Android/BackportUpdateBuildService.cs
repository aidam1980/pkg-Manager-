using System.Buffers.Binary;
using System.Globalization;
using System.Text.RegularExpressions;
using LibOrbisPkg.GP4;
using LibOrbisPkg.PKG;
using LibOrbisPkg.SFO;
using OrbisExtract.Core;
using OrbisExtract.Infrastructure.OpenOrbis;

namespace PkgManager.Android;

internal sealed record BackportUpdateBuildResult(
    string OutputPath,
    int PatchedElfFiles,
    int PatchedLibraryVersions,
    int UnmodifiedDynamicModuleFiles,
    long OutputSize,
    string Report);

/// <summary>
/// Builds a fake PS4 update package (CATEGORY=gp / regular GD content type) against an exact
/// base-game PKG. This service does not decrypt retail SELF files. It patches recognized
/// PS4 executable parameters and readable library-version tables; valid dynamic modules
/// without a patchable version table are retained unchanged and reported as unverified.
/// </summary>
internal sealed class BackportUpdateBuildService
{
    private const string FakePasscode = "00000000000000000000000000000000";
    private const int MaxCandidateFiles = 300;
    private const long MaxCandidateBytes = 512L * 1024 * 1024;
    private const int MaxPlaygoChunkBytes = 32 * 1024 * 1024;
    private const uint SelfMagic = 0x1D3D154F;
    private const uint ElfMagic = 0x464C457F;

    public async Task<BackportUpdateBuildResult> BuildAsync(
        string updatePackagePath,
        string basePackagePath,
        string outputDirectory,
        string workRoot,
        string targetFirmware,
        IProgress<string>? progress = null,
        CancellationToken cancellationToken = default)
    {
        if (!File.Exists(updatePackagePath))
            throw new FileNotFoundException("The update PKG was not found.", updatePackagePath);
        if (!File.Exists(basePackagePath))
            throw new FileNotFoundException("The matching base-game PKG was not found.", basePackagePath);
        if (!Directory.Exists(outputDirectory))
            throw new DirectoryNotFoundException("Choose an existing output folder.");

        var target = ParseTarget(targetFirmware);
        if (target.DisplayVersion < new Version(6, 0))
            throw new InvalidOperationException("Targets below firmware 6.00 are not supported by this update builder.");

        progress?.Report("Reading base-game package linkage data…");
        var baseLink = await Task.Run(() => ReadBaseLinkage(basePackagePath), cancellationToken).ConfigureAwait(false);
        var workDirectory = Path.Combine(workRoot, $"backport-update-work-{Guid.NewGuid():N}");
        try
        {
            Directory.CreateDirectory(workDirectory);
            progress?.Report("Extracting the update PKG into a separate workspace…");
            await using (var package = new FileStream(updatePackagePath, FileMode.Open, FileAccess.Read, FileShare.Read, 1024 * 1024, true))
            {
                await new OpenOrbisPkgExtractor().ExtractAsync(
                    new ExtractionRequest(package, workDirectory),
                    cancellationToken: cancellationToken).ConfigureAwait(false);
            }

            return await BuildPreparedUpdateAsync(
                workDirectory, baseLink, outputDirectory, target, progress, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            TryDeleteDirectory(workDirectory);
        }
    }

    public async Task<BackportUpdateBuildResult> BuildFromFolderAsync(
        string updateFolderPath,
        string basePackagePath,
        string outputDirectory,
        string workRoot,
        string targetFirmware,
        IProgress<string>? progress = null,
        CancellationToken cancellationToken = default)
    {
        if (!Directory.Exists(updateFolderPath))
            throw new DirectoryNotFoundException("The extracted update folder was not found.");
        if (!File.Exists(basePackagePath))
            throw new FileNotFoundException("The matching base-game PKG was not found.", basePackagePath);
        if (!Directory.Exists(outputDirectory))
            throw new DirectoryNotFoundException("Choose an existing output folder.");

        var target = ParseTarget(targetFirmware);
        if (target.DisplayVersion < new Version(6, 0))
            throw new InvalidOperationException("Targets below firmware 6.00 are not supported by this update builder.");

        progress?.Report("Reading base-game package linkage data…");
        var baseLink = await Task.Run(() => ReadBaseLinkage(basePackagePath), cancellationToken).ConfigureAwait(false);
        var contentRoot = await Task.Run(
            () => BackportWorkspace.ResolveContentRoot(updateFolderPath), cancellationToken).ConfigureAwait(false);
        if (BackportWorkspace.IsSameOrChild(outputDirectory, contentRoot))
            throw new InvalidOperationException("Choose an output folder outside the selected update folder. The source must remain untouched.");

        var workDirectory = Path.Combine(workRoot, $"backport-update-folder-work-{Guid.NewGuid():N}");
        try
        {
            Directory.CreateDirectory(workDirectory);
            progress?.Report("Copying the update into a separate writable workspace…");
            await Task.Run(
                () => BackportWorkspace.CopyDirectorySafe(contentRoot, workDirectory, cancellationToken, progress),
                cancellationToken).ConfigureAwait(false);

            return await BuildPreparedUpdateAsync(
                workDirectory, baseLink, outputDirectory, target, progress, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            TryDeleteDirectory(workDirectory);
        }
    }

    private static async Task<BackportUpdateBuildResult> BuildPreparedUpdateAsync(
        string workDirectory,
        BaseGameLinkage baseLink,
        string outputDirectory,
        TargetInfo target,
        IProgress<string>? progress,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var sfoPath = Path.Combine(workDirectory, "sce_sys", "param.sfo");
        if (!File.Exists(sfoPath))
            throw new InvalidDataException("The update workspace does not contain sce_sys/param.sfo.");

        ParamSfo sfo;
        using (var sfoStream = new FileStream(sfoPath, FileMode.Open, FileAccess.Read, FileShare.Read))
            sfo = ParamSfo.FromStream(sfoStream);

        string ReadSfo(string key) => sfo.GetValueByName(key)?.ToString()?.TrimEnd('\0').Trim() ?? string.Empty;
        var category = ReadSfo("CATEGORY").ToLowerInvariant();
        if (category != "gp")
            throw new InvalidDataException($"The selected update source has CATEGORY={category}; this builder requires CATEGORY=gp.");
        progress?.Report("Validated CATEGORY=gp; checking exact base-game identity and patch contents…");

        var updateTitleId = ReadSfo("TITLE_ID");
        if (string.IsNullOrWhiteSpace(updateTitleId) ||
            !string.Equals(updateTitleId, baseLink.TitleId, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException($"Base/update Title ID mismatch. Base={baseLink.TitleId}, update={updateTitleId}.");

        var contentId = ReadSfo("CONTENT_ID").ToUpperInvariant();
        if (!Regex.IsMatch(contentId, @"^[A-Z0-9]{6}-CUSA[0-9]{5}_00-[A-Z0-9]{16}$", RegexOptions.CultureInvariant))
            throw new InvalidDataException($"Update PARAM.SFO has a missing or unexpected CONTENT_ID: '{contentId}'.");

        var systemValue = sfo.GetValueByName("SYSTEM_VER") as IntegerValue
            ?? throw new InvalidDataException("Update PARAM.SFO SYSTEM_VER is missing or is not a UINT32 value.");
        var originalSystemVersion = unchecked((uint)systemValue.Value);
        if (originalSystemVersion < target.SystemVersion)
            progress?.Report("The update already declares a minimum firmware at or below the selected target; executable checks are still required…");

        var files = BackportWorkspace.EnumerateFilesSafe(workDirectory).ToArray();
        var candidates = files.Where(IsExecutableCandidate)
            .Select(path => new BuildCandidate(Path.GetRelativePath(workDirectory, path).Replace('\\', '/'), path, new FileInfo(path).Length))
            .OrderBy(candidate => candidate.RelativePath, StringComparer.OrdinalIgnoreCase)
            .ToArray();
        if (candidates.Length == 0)
            throw new InvalidDataException("No executable candidates were found in the update. No package was created.");
        if (candidates.Length > MaxCandidateFiles)
            throw new InvalidDataException($"Found {candidates.Length} executable candidates; the limit is {MaxCandidateFiles}.");
        if (candidates.Any(candidate => candidate.Size <= 0 || candidate.Size > MaxCandidateBytes))
            throw new InvalidDataException("An update executable is empty or exceeds the 512 MiB safety limit.");

        var patchedElfFiles = 0;
        var unmodifiedDynamicModules = 0;
        var patchedLibraries = 0;
        foreach (var candidate in candidates)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var path = SafeExtractionPath.Resolve(workDirectory, candidate.RelativePath);
            var magic = ReadMagic(path);
            if (magic == SelfMagic)
                throw new InvalidOperationException($"Update executable is SELF: {candidate.RelativePath}. Retail SELF decryption/repack is not available in this app; no output PKG was created.");
            if (magic != ElfMagic)
                throw new InvalidDataException($"Update executable has an unknown/non-ELF header: {candidate.RelativePath} (magic 0x{magic:X8}). Check the source extraction; no output PKG was created.");

            progress?.Report($"Patching update ELF ({patchedElfFiles + 1}/{candidates.Length}): {candidate.RelativePath}");
            var result = BackportElfPatcher.PatchFile(path, target.SdkVersion);
            if (!result.IsSupported)
                throw new InvalidDataException($"The PS4 ELF structure in {candidate.RelativePath} is not supported: {result.Note}");
            if (result.FileModified) patchedElfFiles++;
            if (result.DynamicModulePreservedUnmodified) unmodifiedDynamicModules++;
            patchedLibraries += result.PatchedLibraryVersions;
        }

        if (originalSystemVersion > target.SystemVersion)
            systemValue.Value = unchecked((int)target.SystemVersion);
        if (sfo.GetValueByName("PUBTOOLINFO") is Utf8Value pubtoolInfo)
        {
            var regex = new Regex("(?i)(sdk_ver=)([0-9a-f]{8})", RegexOptions.CultureInvariant);
            pubtoolInfo.Value = regex.Replace(pubtoolInfo.Value, match =>
            {
                if (!uint.TryParse(match.Groups[2].Value, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var oldSdk) || oldSdk <= target.SdkVersion)
                    return match.Value;
                return match.Groups[1].Value + target.SdkVersion.ToString("X8", CultureInfo.InvariantCulture);
            }, 1);
        }
        using (var outputSfo = new FileStream(sfoPath, FileMode.Create, FileAccess.Write, FileShare.None))
            sfo.Write(outputSfo);

        progress?.Report("Preparing a GP4 patch project linked to the selected base game…");
        var project = Gp4Project.Create(VolumeType.pkg_ps4_patch);
        project.volume.Package.ContentId = contentId;
        project.volume.Package.Passcode = FakePasscode;
        project.volume.TimeStamp = DateTime.UtcNow;
        foreach (var filePath in files.OrderBy(path => path, StringComparer.OrdinalIgnoreCase))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var relative = Path.GetRelativePath(workDirectory, filePath).Replace('\\', '/');
            if (relative.StartsWith("../", StringComparison.Ordinal) || Path.IsPathRooted(relative))
                throw new InvalidDataException($"Unsafe staged path: {relative}");
            var parts = relative.Split('/', StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length == 0) continue;
            Dir? parent = null;
            for (var index = 0; index < parts.Length - 1; index++)
                parent = project.AddDir(parent, parts[index]);
            project.files.Items.Add(new Gp4File { OrigPath = relative, TargetPath = relative });
        }

        var properties = PkgProperties.FromGp4(
            project,
            workDirectory,
            isUpdate: true,
            originContentDigest: baseLink.ContentDigest,
            originGameDigest: baseLink.GameDigest,
            originPlaygoChunkDat: baseLink.PlaygoChunkDat);
        properties.SkipKeystone = true;

        var targetLabel = target.FirmwareLabel.Replace('.', '-');
        var baseName = $"{contentId}_update_backport_{targetLabel}";
        var finalPath = Path.Combine(outputDirectory, baseName + ".pkg");
        var suffix = 1;
        while (File.Exists(finalPath))
            finalPath = Path.Combine(outputDirectory, $"{baseName}_{suffix++}.pkg");
        var stagedPath = Path.Combine(outputDirectory, $".{Guid.NewGuid():N}.update.tmp");
        try
        {
            progress?.Report("Building linked fake Update PKG and calculating package digests…");
            await using (var output = new FileStream(stagedPath, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None, 1024 * 1024, true))
            {
                _ = new PkgBuilder(properties).Write(output, message => progress?.Report(message));
                await output.FlushAsync(cancellationToken).ConfigureAwait(false);
                output.Flush(true);
            }

            progress?.Report("Re-opening and validating the generated Update PKG…");
            long outputSize;
            using (var verify = new FileStream(stagedPath, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                var pkg = new PkgReader(verify).ReadPkg();
                // Regular PS4 game updates use the GD content type; DP (0x1E) is
                // reserved for delta-patch package variants and is not the normal GP4 update path.
                if (pkg.Header.content_type != ContentType.GD)
                    throw new InvalidDataException($"Output package has content type {pkg.Header.content_type}; expected GD for a regular game update.");
                var outputSfo = pkg.ParamSfo?.ParamSfo ?? throw new InvalidDataException("The generated Update PKG has no readable PARAM.SFO.");
                var outputCategory = outputSfo.GetValueByName("CATEGORY")?.ToString()?.TrimEnd('\0').Trim();
                var outputTitleId = outputSfo.GetValueByName("TITLE_ID")?.ToString()?.TrimEnd('\0').Trim();
                if (!string.Equals(outputCategory, "gp", StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException("The generated Update PKG does not declare CATEGORY=gp.");
                if (!string.Equals(outputTitleId, baseLink.TitleId, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException("The generated Update PKG Title ID does not match the base game.");
                var outputSystem = outputSfo.GetValueByName("SYSTEM_VER") as IntegerValue
                    ?? throw new InvalidDataException("The generated Update PKG has no readable SYSTEM_VER.");
                if (unchecked((uint)outputSystem.Value) > target.SystemVersion)
                    throw new InvalidDataException("The generated Update PKG still declares a SYSTEM_VER above the selected target.");
                var updateDigests = pkg.GeneralDigests
                    ?? throw new InvalidDataException("The generated Update PKG has no GENERAL_DIGESTS entry.");
                var linkedOriginDigest = updateDigests.Digests[GeneralDigest.OriginDigest];
                if (!linkedOriginDigest.SequenceEqual(baseLink.ContentDigest))
                    throw new InvalidDataException("The generated Update PKG OriginDigest does not match the selected base package ContentDigest.");
                var linkedOriginGameDigest = updateDigests.Digests[GeneralDigest.OriginGameDigest];
                if (!linkedOriginGameDigest.SequenceEqual(baseLink.GameDigest))
                    throw new InvalidDataException("The generated Update PKG OriginGameDigest does not match the selected base package GameDigest.");
                var linkedTargetDigest = updateDigests.Digests[GeneralDigest.TargetDigest];
                if (linkedTargetDigest.Any(value => value != 0))
                    throw new InvalidDataException("The first Update PKG must have an empty TargetDigest because no previous patch was selected.");
                if (!updateDigests.set_digests.HasFlag(GeneralDigest.OriginDigest) ||
                    !updateDigests.set_digests.HasFlag(GeneralDigest.TargetDigest) ||
                    !updateDigests.set_digests.HasFlag(GeneralDigest.OriginGameDigest))
                    throw new InvalidDataException("The generated Update PKG is missing required base-game linkage digest flags.");
                if (!pkg.Metas.Metas.Any(meta => meta.id == EntryId.APP__PLAYGO_CHUNK_DAT))
                    throw new InvalidDataException("The generated Update PKG is missing app/playgo-chunk.dat from the base game.");

                verify.Position = 0;
                var hashFailures = new PkgValidator(pkg).Validations(verify)
                    .Where(validation => validation.Type == PkgValidator.ValidationType.Hash)
                    .Where(validation => validation.Validate() != PkgValidator.ValidationResult.Ok)
                    .Select(validation => validation.Name)
                    .ToArray();
                if (hashFailures.Length > 0)
                    throw new InvalidDataException("Update PKG hash validation failed: " + string.Join(", ", hashFailures));
                outputSize = verify.Length;
            }

            File.Move(stagedPath, finalPath);
            var report =
                "UPDATE FAKE PKG BUILD COMPLETED AND PACKAGE HASHES VERIFIED\n\n" +
                $"Base Title ID: {baseLink.TitleId}\n" +
                $"Update Title ID: {updateTitleId}\n" +
                $"Update Content ID: {contentId}\n" +
                $"Target firmware metadata: {target.FirmwareLabel}\n" +
                $"ELF files modified: {patchedElfFiles}\n" +
                $"Dynamic modules retained unchanged (no metadata edit applied): {unmodifiedDynamicModules}\n" +
                $"Patched library-version entries: {patchedLibraries}\n" +
                $"Base content digest linked: {Convert.ToHexString(baseLink.ContentDigest)}\n" +
                $"Output: {finalPath}\nSize: {outputSize:N0} bytes\n\n" +
                "Package structure and internal hashes were verified. This does not prove that every game feature or executable is compatible with the target firmware.";
            return new BackportUpdateBuildResult(finalPath, patchedElfFiles, patchedLibraries, unmodifiedDynamicModules, outputSize, report);
        }
        finally
        {
            TryDeleteFile(stagedPath);
        }
    }

    private static BaseGameLinkage ReadBaseLinkage(string packagePath)
    {
        using var stream = new FileStream(packagePath, FileMode.Open, FileAccess.Read, FileShare.Read, 1024 * 1024, true);
        var pkg = new PkgReader(stream).ReadPkg();
        if (pkg.Header.content_type != ContentType.GD)
            throw new InvalidDataException($"Selected base package has content type {pkg.Header.content_type}; expected GD.");
        var sfo = pkg.ParamSfo?.ParamSfo ?? throw new InvalidDataException("The selected base PKG has no readable PARAM.SFO.");
        string ReadSfo(string key) => sfo.GetValueByName(key)?.ToString()?.TrimEnd('\0').Trim() ?? string.Empty;
        var category = ReadSfo("CATEGORY");
        var titleId = ReadSfo("TITLE_ID");
        if (!string.Equals(category, "gd", StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException($"Selected base package PARAM.SFO has CATEGORY={category}; expected gd.");
        if (string.IsNullOrWhiteSpace(titleId))
            throw new InvalidDataException("Selected base-game PKG is missing TITLE_ID.");
        var digests = pkg.GeneralDigests?.Digests ?? throw new InvalidDataException("The base-game PKG has no GENERAL_DIGESTS entry.");
        if (!digests.TryGetValue(GeneralDigest.ContentDigest, out var contentDigest) || contentDigest.Length != 32 || contentDigest.All(value => value == 0))
            throw new InvalidDataException("The base-game PKG does not expose a usable content digest; update linkage cannot be created.");
        if (!digests.TryGetValue(GeneralDigest.GameDigest, out var foundGameDigest) ||
            foundGameDigest.Length != 32 || foundGameDigest.All(value => value == 0))
            throw new InvalidDataException("The base-game PKG does not expose a usable GameDigest; update linkage cannot be created.");
        var gameDigest = foundGameDigest.ToArray();

        var playgoMeta = pkg.Metas.Metas.FirstOrDefault(meta => meta.id == EntryId.PLAYGO_CHUNK_DAT)
            ?? throw new InvalidDataException("The base-game PKG is missing its PLAYGO_CHUNK_DAT entry.");
        if (playgoMeta.DataSize == 0 || playgoMeta.DataSize > MaxPlaygoChunkBytes)
            throw new InvalidDataException($"The base game's playgo-chunk.dat has an invalid size ({playgoMeta.DataSize} bytes).");
        var playgoData = ReadPkgMetaEntry(stream, pkg, playgoMeta);
        if (playgoData.Length != playgoMeta.DataSize)
            throw new InvalidDataException("The base game's playgo-chunk.dat could not be read completely.");
        return new BaseGameLinkage(titleId, contentDigest.ToArray(), gameDigest, playgoData);
    }

    private static byte[] ReadPkgMetaEntry(Stream stream, Pkg pkg, MetaEntry entry)
    {
        var dataSize = checked((int)entry.DataSize);
        var storedSize = entry.Encrypted ? checked((dataSize + 15) & ~15) : dataSize;
        if (entry.DataOffset > stream.Length || storedSize > stream.Length - entry.DataOffset)
            throw new InvalidDataException($"PKG entry {entry.id} points outside the package file.");
        var bytes = new byte[storedSize];
        stream.Position = entry.DataOffset;
        stream.ReadExactly(bytes);
        if (!entry.Encrypted) return bytes;
        if (entry.KeyIndex == 3)
            return Entry.Decrypt(bytes, pkg, entry).AsSpan(0, dataSize).ToArray();
        var zeroPasscode = new string('0', 32);
        if (pkg.CheckPasscode(zeroPasscode))
            return Entry.Decrypt(bytes, pkg.Header.content_id, zeroPasscode, entry).AsSpan(0, dataSize).ToArray();
        throw new InvalidDataException($"Base PKG entry {entry.id} uses encryption key index {entry.KeyIndex}; this app cannot derive that entry key from the selected package.");
    }

    private static bool IsExecutableCandidate(string path)
    {
        var normalized = path.Replace('\\', '/');
        var name = Path.GetFileName(normalized);
        var extension = Path.GetExtension(name);
        return name.Equals("eboot.bin", StringComparison.OrdinalIgnoreCase) ||
               extension.Equals(".self", StringComparison.OrdinalIgnoreCase) ||
               extension.Equals(".sprx", StringComparison.OrdinalIgnoreCase) ||
               extension.Equals(".prx", StringComparison.OrdinalIgnoreCase) ||
               extension.Equals(".sdll", StringComparison.OrdinalIgnoreCase) ||
               extension.Equals(".sexe", StringComparison.OrdinalIgnoreCase) ||
               extension.Equals(".elf", StringComparison.OrdinalIgnoreCase);
    }

    private static uint ReadMagic(string path)
    {
        Span<byte> bytes = stackalloc byte[4];
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        return stream.Read(bytes) == bytes.Length ? BinaryPrimitives.ReadUInt32LittleEndian(bytes) : 0;
    }

    private static TargetInfo ParseTarget(string value)
    {
        var parts = value.Trim().Split('.', StringSplitOptions.TrimEntries);
        if (parts.Length is < 1 or > 2 || parts.Any(part => part.Length == 0 || part.Length > 2 || !part.All(char.IsDigit)))
            throw new FormatException("Target must look like 9.00 or 7.55.");
        var majorText = parts[0].PadLeft(2, '0');
        var minorText = (parts.Length == 2 ? parts[1] : "0").PadLeft(2, '0');
        if (!byte.TryParse(majorText, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var majorByte) ||
            !byte.TryParse(minorText, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var minorByte))
            throw new FormatException("Target firmware components are out of range.");
        var major = int.Parse(majorText, CultureInfo.InvariantCulture);
        var minor = int.Parse(minorText, CultureInfo.InvariantCulture);
        var systemVersion = ((uint)majorByte << 24) | ((uint)minorByte << 16);
        var sdkVersion = ((uint)majorByte << 24) | ((uint)minorByte << 12) | 1u;
        return new TargetInfo(new Version(major, minor), $"{major}.{minorText}", systemVersion, sdkVersion);
    }

    private static void TryDeleteFile(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); } catch { }
    }

    private static void TryDeleteDirectory(string path)
    {
        try { if (Directory.Exists(path)) Directory.Delete(path, recursive: true); } catch { }
    }

    private sealed record BuildCandidate(string RelativePath, string FullPath, long Size);
    private sealed record BaseGameLinkage(string TitleId, byte[] ContentDigest, byte[] GameDigest, byte[] PlaygoChunkDat);
    private sealed record TargetInfo(Version DisplayVersion, string FirmwareLabel, uint SystemVersion, uint SdkVersion);
}
