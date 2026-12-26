using System.Buffers.Binary;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using LibOrbisPkg.GP4;
using LibOrbisPkg.PKG;
using LibOrbisPkg.SFO;
using OrbisExtract.Core;
using OrbisExtract.Infrastructure.OpenOrbis;

namespace PkgManager.Android;

internal sealed record BackportBuildResult(
    string OutputPath,
    int PatchedElfFiles,
    int UnmodifiedDynamicModuleFiles,
    long OutputSize,
    string Report);

/// <summary>
/// Constrained base-game backport builder. It accepts either a source PKG or an extracted
/// base-game folder. Recognized PS4 executables have their process parameters patched;
/// dynamic modules are processed through SCE dynamic-link metadata and retained unchanged
/// when no supported library-version table is present. Plaintext fake-SELF payloads are
/// unwrapped/rebuilt; retail or encrypted SELF, updates, DLC and
/// firmware targets below 6.00 remain blocked.
/// </summary>
internal sealed class BackportBuildService
{
    private const uint SelfMagic = 0x1D3D154F;
    private const uint ElfMagic = 0x464C457F;
    private const long MaxElfBytes = 512L * 1024 * 1024;
    private const int MaxCandidateFiles = 300;
    private const string FakePasscode = "00000000000000000000000000000000";

    public async Task<BackportBuildResult> BuildAsync(
        string packagePath,
        string outputDirectory,
        string workRoot,
        string targetFirmware,
        IProgress<string>? progress = null,
        CancellationToken cancellationToken = default)
    {
        if (!File.Exists(packagePath)) throw new FileNotFoundException("The input PKG was not found.", packagePath);
        if (!Directory.Exists(outputDirectory)) throw new DirectoryNotFoundException("Choose an existing output folder.");

        var workDirectory = Path.Combine(workRoot, $"backport-work-{Guid.NewGuid():N}");
        try
        {
            Directory.CreateDirectory(workDirectory);
            progress?.Report("Extracting source PKG into a separate backport workspace…");
            await using (var package = new FileStream(packagePath, FileMode.Open, FileAccess.Read, FileShare.Read, 1024 * 1024, true))
            {
                await new OpenOrbisPkgExtractor().ExtractAsync(
                    new ExtractionRequest(package, workDirectory),
                    cancellationToken: cancellationToken).ConfigureAwait(false);
            }

            return await BuildPreparedWorkspaceAsync(
                workDirectory, outputDirectory, targetFirmware, "PKG source", progress, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            try { if (Directory.Exists(workDirectory)) Directory.Delete(workDirectory, recursive: true); } catch { }
        }
    }

    public async Task<BackportBuildResult> BuildFromFolderAsync(
        string sourceFolder,
        string outputDirectory,
        string workRoot,
        string targetFirmware,
        IProgress<string>? progress = null,
        CancellationToken cancellationToken = default)
    {
        if (!Directory.Exists(sourceFolder)) throw new DirectoryNotFoundException("The extracted game / dump folder was not found.");
        if (!Directory.Exists(outputDirectory)) throw new DirectoryNotFoundException("Choose an existing output folder.");

        var contentRoot = await Task.Run(() => BackportWorkspace.ResolveContentRoot(sourceFolder), cancellationToken).ConfigureAwait(false);
        if (BackportWorkspace.IsSameOrChild(outputDirectory, contentRoot))
            throw new InvalidOperationException("Choose an output folder outside the selected game folder. The source must remain untouched.");

        var workDirectory = Path.Combine(workRoot, $"backport-folder-work-{Guid.NewGuid():N}");
        try
        {
            Directory.CreateDirectory(workDirectory);
            progress?.Report("Copying the extracted game into a separate writable workspace. The selected source will not be modified…");
            await Task.Run(
                () => BackportWorkspace.CopyDirectorySafe(contentRoot, workDirectory, cancellationToken, progress),
                cancellationToken).ConfigureAwait(false);

            return await BuildPreparedWorkspaceAsync(
                workDirectory, outputDirectory, targetFirmware, "Extracted folder / PS4 dump", progress, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            try { if (Directory.Exists(workDirectory)) Directory.Delete(workDirectory, recursive: true); } catch { }
        }
    }

    private async Task<BackportBuildResult> BuildPreparedWorkspaceAsync(
        string workDirectory,
        string outputDirectory,
        string targetFirmware,
        string sourceDescription,
        IProgress<string>? progress,
        CancellationToken cancellationToken)
    {
        var target = ParseTarget(targetFirmware);
        if (target.DisplayVersion < new Version(6, 0))
            throw new InvalidOperationException("Targets below firmware 6.00 are blocked in this first builder. They need additional legacy memory-segment fixes before a safe build can be offered.");

        var stagedOutput = Path.Combine(outputDirectory, $".backport-{Guid.NewGuid():N}.tmp");
        string? finalOutput = null;
        var outputCommitted = false;
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            var sfoPath = Path.Combine(workDirectory, "sce_sys", "param.sfo");
            if (!File.Exists(sfoPath))
                throw new InvalidDataException("The source workspace does not contain sce_sys/param.sfo.");

            ParamSfo sfo;
            using (var sfoStream = new FileStream(sfoPath, FileMode.Open, FileAccess.Read, FileShare.Read))
                sfo = ParamSfo.FromStream(sfoStream);

            string ReadSfo(string key) => sfo.GetValueByName(key)?.ToString()?.TrimEnd('\0').Trim() ?? string.Empty;
            var category = ReadSfo("CATEGORY").ToLowerInvariant();
            if (category != "gd")
            {
                if (category == "gp")
                    throw new InvalidOperationException("This source is a game update (CATEGORY=gp). Update backports need the exact matching base-game PKG and digest/linkage data; this builder supports base games only.");
                throw new InvalidOperationException($"CATEGORY '{category}' is not a supported base game. This builder supports CATEGORY=gd; DLC/add-on packages are blocked.");
            }

            var contentId = ReadSfo("CONTENT_ID").ToUpperInvariant();
            if (string.IsNullOrWhiteSpace(contentId))
                throw new InvalidDataException("PARAM.SFO is missing CONTENT_ID. This source cannot be rebuilt as a PS4 base-game package without a valid content ID.");
            if (!Regex.IsMatch(contentId, @"^[A-Z0-9]{6}-CUSA[0-9]{5}_00-[A-Z0-9]{16}$", RegexOptions.CultureInvariant))
                throw new InvalidDataException($"PARAM.SFO CONTENT_ID has an unexpected format: '{contentId}'. Refusing to generate a package with an invalid content ID.");

            var title = ReadSfo("TITLE");
            var originalPubtoolInfo = ReadSfo("PUBTOOLINFO");
            var hadPubtoolSdkVersion = Regex.IsMatch(originalPubtoolInfo, @"(?i)sdk_ver=[0-9a-f]{8}");
            var systemValue = sfo.GetValueByName("SYSTEM_VER") as IntegerValue
                ?? throw new InvalidDataException("PARAM.SFO SYSTEM_VER is missing or is not a UINT32 value.");

            var allSourceFiles = BackportWorkspace.EnumerateFilesSafe(workDirectory).ToArray();
            var candidateFiles = allSourceFiles
                .Where(path => IsExecutableCandidate(path))
                .Select(path => new BuildCandidate(
                    Path.GetRelativePath(workDirectory, path).Replace('\\', '/'), path, new FileInfo(path).Length))
                .OrderBy(candidate => candidate.RelativePath, StringComparer.OrdinalIgnoreCase)
                .ToArray();
            if (candidateFiles.Length == 0)
                throw new InvalidDataException("No executable candidates were found. The builder cannot prove which files need patching.");
            if (candidateFiles.Length > MaxCandidateFiles)
                throw new InvalidDataException($"Found {candidateFiles.Length} executable candidates; the safety limit is {MaxCandidateFiles}. No package was created.");
            if (candidateFiles.Any(entry => entry.Size <= 0 || entry.Size > MaxElfBytes))
                throw new InvalidDataException("At least one executable candidate is empty or exceeds the 512 MiB safety limit.");

            var patchedElfFiles = 0;
            var processedFselfFiles = 0;
            var unmodifiedDynamicModules = 0;
            var patchedLibraries = 0;
            var preservedUnsupportedSelfFiles = 0;
            foreach (var entry in candidateFiles)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var filePath = SafeExtractionPath.Resolve(workDirectory, entry.RelativePath);
                if (!File.Exists(filePath))
                    throw new FileNotFoundException($"Executable candidate is missing from the staging workspace: {entry.RelativePath}", filePath);

                var magic = ReadMagic(filePath);
                if (magic == SelfMagic)
                {
                    // Keep the encrypted system module right.sprx as it is.
                    // Its payload is not decrypted, authenticated or SDK-patched.
                    if (IsKnownPreservableRightSprx(entry.RelativePath, filePath))
                    {
                        preservedUnsupportedSelfFiles++;
                        progress?.Report($"Preserving encrypted system SELF byte-for-byte (not decrypted or patched): {entry.RelativePath}");
                        continue;
                    }
                    progress?.Report($"Unwrapping and validating plaintext FSELF ({processedFselfFiles + 1}/{candidateFiles.Length}): {entry.RelativePath}");
                    var selfPatch = SelfFileProcessor.PatchSelfFile(filePath, target.SdkVersion);
                    if (!selfPatch.IsSupported)
                        throw new InvalidDataException($"FSELF executable {entry.RelativePath} could not be safely patched: {selfPatch.Note}");
                    processedFselfFiles++;
                    if (selfPatch.FileModified) patchedElfFiles++;
                    if (selfPatch.DynamicModulePreservedUnmodified) unmodifiedDynamicModules++;
                    patchedLibraries += selfPatch.PatchedLibraryVersions;
                    continue;
                }
                if (magic != ElfMagic)
                    throw new InvalidDataException($"Unrecognized executable candidate: {entry.RelativePath}. The builder will not skip unknown executable content.");

                progress?.Report($"Patching ELF metadata for target SDK {target.SdkLabel} ({patchedElfFiles + 1}/{candidateFiles.Length}): {entry.RelativePath}");
                var patch = BackportElfPatcher.PatchFile(filePath, target.SdkVersion);
                if (!patch.IsSupported)
                    throw new InvalidDataException($"The PS4 ELF structure in {entry.RelativePath} is not supported: {patch.Note}");
                if (patch.FileModified) patchedElfFiles++;
                if (patch.DynamicModulePreservedUnmodified) unmodifiedDynamicModules++;
                patchedLibraries += patch.PatchedLibraryVersions;
            }

            var oldSystemVersion = unchecked((uint)systemValue.Value);
            if (oldSystemVersion > target.SystemVersion)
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

            progress?.Report("Preparing a new GP4 structure from the staged base game…");
            var project = Gp4Project.Create(VolumeType.pkg_ps4_app);
            project.volume.Package.ContentId = contentId;
            project.volume.Package.Passcode = FakePasscode;
            project.volume.TimeStamp = DateTime.UtcNow;

            foreach (var filePath in allSourceFiles.OrderBy(path => path, StringComparer.OrdinalIgnoreCase))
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

            var properties = PkgProperties.FromGp4(project, workDirectory);
            var targetLabel = target.FirmwareLabel.Replace('.', '-');
            var baseName = $"{contentId}_backport_{targetLabel}";
            finalOutput = Path.Combine(outputDirectory, baseName + ".pkg");
            var suffix = 1;
            while (File.Exists(finalOutput))
                finalOutput = Path.Combine(outputDirectory, $"{baseName}_{suffix++}.pkg");

            progress?.Report("Building a new HEN/fake PKG and calculating package digests…");
            try
            {
                _ = new PkgBuilder(properties).Write(stagedOutput, message => progress?.Report(message));
            }
            catch (PlatformNotSupportedException)
            {
                TryDelete(stagedOutput);
                await using var output = new FileStream(stagedOutput, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None, 1024 * 1024, true);
                _ = new PkgBuilder(properties).Write(output, message => progress?.Report(message));
                await output.FlushAsync(cancellationToken).ConfigureAwait(false);
                output.Flush(true);
            }

            progress?.Report("Re-opening the output PKG and validating its internal hashes…");
            using (var verifyStream = new FileStream(stagedOutput, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                var builtPackage = new PkgReader(verifyStream).ReadPkg();
                verifyStream.Position = 0;
                var failures = new PkgValidator(builtPackage).Validations(verifyStream)
                    .Where(validation => validation.Type == PkgValidator.ValidationType.Hash)
                    .Where(validation => validation.Validate() != PkgValidator.ValidationResult.Ok)
                    .Select(validation => validation.Name)
                    .ToArray();
                if (failures.Length > 0)
                    throw new InvalidDataException("Output PKG hash validation failed: " + string.Join(", ", failures));
                var outputSfo = builtPackage.ParamSfo?.ParamSfo;
                var outputSystem = outputSfo?.GetValueByName("SYSTEM_VER") as IntegerValue
                    ?? throw new InvalidDataException("The output PKG has no readable SYSTEM_VER.");
                if (unchecked((uint)outputSystem.Value) > target.SystemVersion)
                    throw new InvalidDataException("The output PKG still declares a SYSTEM_VER higher than the selected target.");
                if (hadPubtoolSdkVersion)
                {
                    var outputPubtoolInfo = (outputSfo.GetValueByName("PUBTOOLINFO") as Utf8Value)?.Value ?? string.Empty;
                    var outputSdkMatch = Regex.Match(outputPubtoolInfo, @"(?i)sdk_ver=([0-9a-f]{8})");
                    if (!outputSdkMatch.Success ||
                        !uint.TryParse(outputSdkMatch.Groups[1].Value, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var outputSdk) ||
                        outputSdk > target.SdkVersion)
                        throw new InvalidDataException("The output PKG did not preserve a valid PUBTOOLINFO sdk_ver at or below the selected target.");
                }
            }

            File.Move(stagedOutput, finalOutput);
            outputCommitted = true;
            var outputSize = new FileInfo(finalOutput).Length;
            var report = new StringBuilder();
            report.AppendLine("Backport build completed and the output PKG passed internal hash validation.");
            report.AppendLine($"Source: {sourceDescription}");
            report.AppendLine($"Title: {title}");
            report.AppendLine($"Content ID: {contentId}");
            report.AppendLine($"Target firmware: {target.FirmwareLabel}");
            report.AppendLine($"Mapped target SDK: {target.SdkLabel} (0x{target.SdkVersion:X8})");
            report.AppendLine($"ELF / FSELF executables modified: {patchedElfFiles}");
            report.AppendLine($"Plaintext FSELF containers rebuilt and round-trip verified: {processedFselfFiles}");
            report.AppendLine($"Dynamic modules retained unchanged (no metadata edit applied): {unmodifiedDynamicModules}");
            report.AppendLine($"Known encrypted system SELF files preserved byte-for-byte: {preservedUnsupportedSelfFiles}");
            if (preservedUnsupportedSelfFiles > 0)
                report.AppendLine("Warning: sce_sys/about/right.sprx is an encrypted system module. It was copied unchanged; its payload was not decrypted, authenticated, or SDK-patched. Runtime compatibility is unknown.");
            report.AppendLine($"Patched library SDK entries: {patchedLibraries}");
            report.AppendLine($"Output: {finalOutput}");
            report.AppendLine();
            report.Append("The result is a fake PKG for GoldHEN/HEN. Only fake SELF containers with validated, plaintext, uncompressed payloads were processed; retail/encrypted SELF is still unsupported. Hash and FSELF round-trip validation do not prove runtime compatibility; test on a backed-up jailbroken PS4. Source files were not modified.");
            progress?.Report("Build and internal validation complete.");
            return new BackportBuildResult(finalOutput, patchedElfFiles, unmodifiedDynamicModules, outputSize, report.ToString());
        }
        catch
        {
            if (outputCommitted && finalOutput is not null && File.Exists(finalOutput)) TryDelete(finalOutput);
            throw;
        }
        finally
        {
            TryDelete(stagedOutput);
        }
    }

    // sce_sys/about/right.sprx is a Sony system module that ships encrypted in every dump.
    // It is not part of the game's executables, so it is copied unchanged (never decrypted or patched).
    private static bool IsKnownPreservableRightSprx(string relativePath, string filePath) =>
        string.Equals(relativePath.Replace('\\', '/'), "sce_sys/about/right.sprx", StringComparison.OrdinalIgnoreCase)
        && File.Exists(filePath);

    private sealed record BuildCandidate(string RelativePath, string FullPath, long Size);

    private static uint ReadMagic(string path)
    {
        Span<byte> magic = stackalloc byte[4];
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (stream.Read(magic) != magic.Length) return 0;
        return BinaryPrimitives.ReadUInt32LittleEndian(magic);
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

    // Firmware numbers and PS4 SDK numbers are not interchangeable. In particular,
    // firmware 8.00 maps to SDK 8.008.041, not 8.000.001. These packed values use
    // the same major/minor/patch layout as Flatz's ELF tooling and the PS4 SDK list.
    // Targets are intentionally explicit: an unknown mapping must fail closed rather
    // than silently writing a fabricated SDK version into every executable.
    private static readonly IReadOnlyDictionary<string, uint> TargetSdkByFirmware =
        new Dictionary<string, uint>(StringComparer.Ordinal)
        {
            ["6.00"] = 0x06008021, // 6.008.021
            ["6.02"] = 0x06020001, // 6.020.001
            ["6.20"] = 0x06200011, // 6.200.011
            ["6.50"] = 0x06510011, // 6.510.011
            ["6.51"] = 0x06510011, // 6.510.011
            ["6.70"] = 0x06700061, // 6.700.061
            ["6.71"] = 0x06710001, // 6.710.001
            ["6.72"] = 0x06720001, // 6.720.001
            ["7.00"] = 0x07008021, // 7.008.021
            ["7.01"] = 0x07010001, // 7.010.001
            ["7.02"] = 0x07020001, // 7.020.001
            ["7.50"] = 0x07508011, // 7.508.011
            ["7.51"] = 0x07510001, // 7.510.001
            ["7.55"] = 0x07550001, // 7.550.001
            ["8.00"] = 0x08008041, // 8.008.041
            ["9.00"] = 0x09008001, // 9.008.001
            ["9.50"] = 0x09508001, // 9.508.001
            ["10.00"] = 0x0A008001 // 10.008.001
        };

    private static TargetInfo ParseTarget(string value)
    {
        var parts = value.Trim().Split('.', StringSplitOptions.TrimEntries);
        if (parts.Length is < 1 or > 2 || parts.Any(part => part.Length == 0 || part.Length > 2 || !part.All(char.IsDigit)))
            throw new FormatException("Target must look like 8.00 or 9.00.");

        if (!int.TryParse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture, out var majorDisplay) ||
            majorDisplay < 0 || majorDisplay > 255)
            throw new FormatException("Target firmware major version is out of range.");

        var minorText = (parts.Length == 2 ? parts[1] : "0").PadLeft(2, '0');
        if (!int.TryParse(minorText, NumberStyles.None, CultureInfo.InvariantCulture, out var minorDisplay) ||
            minorDisplay < 0 || minorDisplay > 99)
            throw new FormatException("Target firmware minor version is out of range.");

        // SYSTEM_VER stores the major byte as a numeric byte and the two-digit
        // firmware suffix as its hexadecimal byte representation (e.g. 7.55 -> 07 55 00 00).
        if (!byte.TryParse(minorText, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var minorByte))
            throw new FormatException("Target firmware minor version cannot be encoded in SYSTEM_VER.");

        var firmwareLabel = $"{majorDisplay}.{minorText}";
        if (!TargetSdkByFirmware.TryGetValue(firmwareLabel, out var sdkVersion))
        {
            var supported = string.Join(", ", TargetSdkByFirmware.Keys);
            throw new NotSupportedException(
                $"No verified PS4 SDK mapping is configured for firmware {firmwareLabel}. Supported targets: {supported}.");
        }

        var majorByte = checked((byte)majorDisplay);
        var systemVersion = ((uint)majorByte << 24) | ((uint)minorByte << 16);
        var sdkLabel = FormatSdkVersion(sdkVersion);
        return new TargetInfo(new Version(majorDisplay, minorDisplay), firmwareLabel, systemVersion, sdkVersion, sdkLabel);
    }

    private static string FormatSdkVersion(uint value)
    {
        var major = (value >> 24) & 0xFF;
        var minor = (value >> 12) & 0xFFF;
        var patch = value & 0xFFF;
        return $"{major:X2}.{minor:X3}.{patch:X3}";
    }

    private static void TryDelete(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); } catch { }
    }

    private sealed record TargetInfo(Version DisplayVersion, string FirmwareLabel, uint SystemVersion, uint SdkVersion, string SdkLabel);
}

internal sealed record ElfBackportPatchResult(
    bool IsSupported,
    bool FileModified,
    bool DynamicModulePreservedUnmodified,
    int PatchedLibraryVersions,
    string Note);

/// <summary>
/// Applies only known PS4 ELF metadata edits. ET_SCE_DYNAMIC modules are recognized by
/// their PT_SCE_DYNLIBDATA + PT_DYNAMIC pair; they do not require PT_SCE_MODULE_PARAM.
/// A module with no readable PT_SCE_LIBVERSION table is preserved unchanged and reported
/// as unverified rather than being modified at an assumed offset.
/// </summary>
internal static class BackportElfPatcher
{
    private const uint PtDynamic = 0x00000002;
    private const uint PtSceDynlibData = 0x61000000;
    private const uint PtSceProcParam = 0x61000001;
    private const uint PtSceModuleParam = 0x61000002;
    private const uint PtSceVersion = 0x6FFFFF01;
    private const long MaxSupportedLength = 512L * 1024 * 1024;
    private const ulong MaxDynamicDataBytes = 64UL * 1024 * 1024;
    private const ulong MaxLibraryVersionBytes = 16UL * 1024 * 1024;

    public static ElfBackportPatchResult PatchFile(string path, uint targetSdkVersion)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        if (stream.Length < 0x40 || stream.Length > MaxSupportedLength)
            throw new InvalidDataException($"Unsupported ELF file size: {stream.Length} bytes.");

        var header = ReadAt(stream, 0, 0x40);
        if (header[0] != 0x7F || header[1] != (byte)'E' || header[2] != (byte)'L' || header[3] != (byte)'F' || header[4] != 2 || header[5] != 1)
            throw new InvalidDataException("Only ELF64 little-endian files are supported.");

        var elfType = BinaryPrimitives.ReadUInt16LittleEndian(header.AsSpan(0x10, 2));
        var machine = BinaryPrimitives.ReadUInt16LittleEndian(header.AsSpan(0x12, 2));
        if (machine != 0x3E)
            throw new InvalidDataException($"Unsupported ELF machine 0x{machine:X4}; only x86-64 PS4 ELF files are accepted.");

        var isDynamicModule = elfType == 0xFE18;
        if (!isDynamicModule && elfType is not (0xFE00 or 0xFE10))
            throw new InvalidDataException($"Unsupported PS4 ELF type 0x{elfType:X4}.");

        var phOffset = BinaryPrimitives.ReadUInt64LittleEndian(header.AsSpan(0x20, 8));
        var phEntrySize = BinaryPrimitives.ReadUInt16LittleEndian(header.AsSpan(0x36, 2));
        var phCount = BinaryPrimitives.ReadUInt16LittleEndian(header.AsSpan(0x38, 2));
        if (phEntrySize < 0x38 || phCount == 0 || phCount > 256 || phOffset > (ulong)stream.Length ||
            (ulong)phEntrySize * phCount > (ulong)stream.Length - phOffset)
            throw new InvalidDataException("The ELF program-header table is invalid or truncated.");

        var procParamRecognized = false;
        var moduleParamRecognized = false;
        var hasDynlibData = false;
        var dynlibOffset = 0UL;
        var dynlibSize = 0UL;
        var hasDynamicSegment = false;
        var dynamicOffset = 0UL;
        var dynamicSize = 0UL;
        var hasLibraryVersionMarker = false;
        var hasUsableLibraryVersionTable = false;
        var libraryVersionStatus = "not present";
        var patchedLibraries = 0;
        var fileModified = false;
        var phdr = new byte[phEntrySize];

        for (var index = 0; index < phCount; index++)
        {
            stream.Position = checked((long)(phOffset + (ulong)index * phEntrySize));
            stream.ReadExactly(phdr);
            var segmentType = BinaryPrimitives.ReadUInt32LittleEndian(phdr.AsSpan(0, 4));
            var segmentOffset = BinaryPrimitives.ReadUInt64LittleEndian(phdr.AsSpan(8, 8));
            var segmentSize = BinaryPrimitives.ReadUInt64LittleEndian(phdr.AsSpan(0x20, 8));
            if (segmentOffset > (ulong)stream.Length || segmentSize > (ulong)stream.Length - segmentOffset)
                throw new InvalidDataException("An ELF program-header segment points outside the file.");

            if (segmentType == PtSceProcParam || segmentType == PtSceModuleParam)
            {
                if (segmentSize < 0x14 || segmentSize > 1024 * 1024)
                    throw new InvalidDataException("The SCE process/module parameter segment has an invalid size.");
                var param = ReadAt(stream, segmentOffset, 0x14);
                var paramSize = BinaryPrimitives.ReadUInt32LittleEndian(param.AsSpan(0, 4));
                var isProcessParam = segmentType == PtSceProcParam;
                var magicOk = isProcessParam
                    ? param.AsSpan(8, 4).SequenceEqual("ORBI"u8)
                    : param.AsSpan(8, 4).SequenceEqual(new byte[] { 0xBF, 0xF4, 0x13, 0x3C });
                if (paramSize < 0x14 || paramSize > segmentSize || !magicOk)
                    throw new InvalidDataException("The SCE process/module parameter structure is not recognized.");

                var oldSdk = BinaryPrimitives.ReadUInt32LittleEndian(param.AsSpan(0x10, 4));
                if (oldSdk > targetSdkVersion)
                {
                    BinaryPrimitives.WriteUInt32LittleEndian(param.AsSpan(0x10, 4), targetSdkVersion);
                    stream.Position = checked((long)segmentOffset);
                    stream.Write(param, 0, param.Length);
                    fileModified = true;
                }
                if (isProcessParam) procParamRecognized = true;
                else moduleParamRecognized = true;
            }
            else if (segmentType == PtSceDynlibData)
            {
                if (segmentSize == 0 || segmentSize > MaxDynamicDataBytes)
                    throw new InvalidDataException("PT_SCE_DYNLIBDATA has an invalid or excessive size.");
                hasDynlibData = true;
                dynlibOffset = segmentOffset;
                dynlibSize = segmentSize;
            }
            else if (segmentType == PtDynamic)
            {
                // ELF64 dynamic entries are 16 bytes each. A malformed table must not
                // be used to infer a valid dynamic module.
                if (segmentSize == 0 || segmentSize % 16 != 0 || segmentSize > MaxDynamicDataBytes)
                    throw new InvalidDataException("PT_DYNAMIC has an invalid ELF64 entry-table size.");
                hasDynamicSegment = true;
                dynamicOffset = segmentOffset;
                dynamicSize = segmentSize;
            }
            else if (segmentType == PtSceVersion)
            {
                hasLibraryVersionMarker = true;
                if (segmentSize == 0)
                {
                    libraryVersionStatus = "empty marker";
                    continue;
                }
                if (segmentOffset == 0)
                {
                    // The supplied Core Keeper right.sprx has p_offset=0 and p_filesz=0x44.
                    // That range is the ELF header itself, not a length-prefixed library table.
                    libraryVersionStatus = $"marker only (p_offset=0, p_filesz=0x{segmentSize:X}); preserved without editing";
                    continue;
                }
                if (segmentSize > MaxLibraryVersionBytes)
                    throw new InvalidDataException("The SCE library-version segment exceeds the 16 MiB safety limit.");

                var data = ReadAt(stream, segmentOffset, checked((int)segmentSize));
                if (!TryPatchLibraryVersionEntries(data, targetSdkVersion, out var changed))
                    throw new InvalidDataException("The PT_SCE_LIBVERSION segment does not contain the recognized length-prefixed library/version table.");
                hasUsableLibraryVersionTable = true;
                libraryVersionStatus = "readable table";
                if (changed > 0)
                {
                    stream.Position = checked((long)segmentOffset);
                    stream.Write(data, 0, data.Length);
                    patchedLibraries += changed;
                    fileModified = true;
                }
            }
        }

        if (isDynamicModule)
        {
            // ET_SCE_DYNAMIC is a dynamic module. It uses PT_SCE_DYNLIBDATA and
            // PT_DYNAMIC for imports/exports; PT_SCE_MODULE_PARAM is optional and
            // must not be fabricated from PT_SCE_DYNLIBDATA.
            var dynamicTableInsideDynlibData = hasDynlibData && hasDynamicSegment &&
                dynamicOffset >= dynlibOffset &&
                dynamicOffset - dynlibOffset <= dynlibSize &&
                dynamicSize <= dynlibSize - (dynamicOffset - dynlibOffset);
            if (!dynamicTableInsideDynlibData || !HasDynamicNullTerminator(stream, dynamicOffset, dynamicSize))
                throw new InvalidDataException("ET_SCE_DYNAMIC is missing a valid PT_SCE_DYNLIBDATA/PT_DYNAMIC pair or its dynamic table has no DT_NULL terminator.");

            if (!moduleParamRecognized && !hasUsableLibraryVersionTable)
            {
                libraryVersionStatus = hasLibraryVersionMarker
                    ? libraryVersionStatus
                    : "not present; dynamic module retained unchanged";
            }
        }
        else if (!procParamRecognized)
        {
            throw new InvalidDataException("The executable is missing a valid PT_SCE_PROCPARAM segment; no SDK version can be safely downgraded.");
        }

        // Flatz's ELF patcher clears the section-table pointer/count after metadata edits.
        // Do this only when a known metadata value was actually changed.
        if (fileModified)
        {
            stream.Position = 0x28;
            stream.Write(new byte[8], 0, 8);
            stream.Position = 0x3C;
            stream.Write(new byte[4], 0, 4); // e_shnum and e_shstrndx
            stream.Flush(true);
        }

        var dynamicPreserved = isDynamicModule && !fileModified;
        var note = isDynamicModule
            ? $"Dynamic module structure recognized (PT_SCE_DYNLIBDATA + PT_DYNAMIC); module parameter: {(moduleParamRecognized ? "present" : "absent")}; library-version table: {libraryVersionStatus}. Imported-library compatibility is not independently proven."
            : $"Executable process parameter recognized; library-version table: {libraryVersionStatus}.";
        return new ElfBackportPatchResult(true, fileModified, dynamicPreserved, patchedLibraries, note);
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

    private static bool TryPatchLibraryVersionEntries(byte[] data, uint targetSdkVersion, out int patched)
    {
        patched = 0;
        var position = 0;
        var entries = 0;
        while (position < data.Length)
        {
            var length = data[position++];
            if (length == 0)
                return data.AsSpan(position).IndexOfAnyExcept((byte)0) < 0;
            if (length < 5 || position + length > data.Length)
                return false;

            var colon = position + length - 5;
            if (data[colon] != (byte)':')
                return false;
            var oldVersion = BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(colon + 1, 4));
            if (oldVersion > targetSdkVersion)
            {
                BinaryPrimitives.WriteUInt32BigEndian(data.AsSpan(colon + 1, 4), targetSdkVersion);
                patched++;
            }
            position += length;
            entries++;
        }
        return entries > 0;
    }

    private static byte[] ReadAt(Stream stream, ulong offset, int count)
    {
        if (offset > (ulong)stream.Length || (ulong)count > (ulong)stream.Length - offset)
            throw new InvalidDataException("An ELF structure points outside the file.");
        stream.Position = checked((long)offset);
        var buffer = new byte[count];
        stream.ReadExactly(buffer);
        return buffer;
    }
}
