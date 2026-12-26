using System.Buffers.Binary;
using System.Security.Cryptography;

namespace PkgManager.Android;

/// <summary>
/// Handles only PS4 fake SELF (FSELF) containers whose payload segments are already
/// plaintext and uncompressed. This is not a retail SELF decryptor and never attempts
/// to bypass Sony encryption or authentication.
/// </summary>
internal static class SelfFileProcessor
{
    private const uint SelfMagic = 0x1D3D154F;
    private const uint ElfMagic = 0x464C457F;
    private const int FixedHeaderSize = 0x20;
    private const int EntrySize = 0x20;
    private const int MaxEntries = 128;
    private const int MaxProgramHeaders = 256;
    private const long MaxElfLength = 512L * 1024 * 1024;
    private const ulong FlagEncrypted = 0x2;
    private const ulong FlagCompressed = 0x8;
    private const ulong FlagHasBlocks = 0x800;
    private const ulong FlagHasDigests = 0x10000;
    private const uint PtLoad = 0x00000001;
    private const uint PtSceRelro = 0x61000010;
    private const uint PtSceDynlibData = 0x61000000;
    private const uint PtSceComment = 0x6FFFFF00;
    private const uint PtSceVersion = 0x6FFFFF01;
    private const uint BlockSize = 0x4000;

    internal sealed record FselfMetadata(ulong Paid, ulong ProgramType, ulong AppVersion, ulong FirmwareVersion, byte[]? OriginalElfSha256 = null);

    private sealed record SelfEntry(ulong Flags, ulong Offset, ulong Size, ulong MemorySize)
    {
        public bool HasBlockData => (Flags & FlagHasBlocks) != 0;
        public int SegmentIndex => (int)((Flags >> 20) & 0xFFFF);
    }

    private sealed record ProgramHeader(uint Type, uint Flags, ulong Offset, ulong FileSize, ulong MemorySize, ulong Alignment);
    private sealed record ParsedSelf(
        long FileLength,
        ulong DeclaredFileSize,
        ushort HeaderSize,
        ushort MetadataSize,
        SelfEntry[] Entries,
        ProgramHeader[] ProgramHeaders,
        long ElfHeaderOffset,
        int ElfHeaderCopySize,
        FselfMetadata Metadata,
        byte[] ElfHeaderAndProgramHeaders,
        int VersionProgramHeaderIndex,
        long VersionTailOffset,
        int VersionTailLength,
        IReadOnlyList<(int EntryIndex, int ProgramHeaderIndex)> DataEntries);

    private sealed record OutputSegment(int ProgramHeaderIndex, ProgramHeader Header, long DigestSize, long DigestOffset, long DataOffset);

    public static SelfFileAnalysis Analyze(Stream stream)
    {
        try
        {
            // Some PS4 SELF variants expose an ELF header but store encrypted payload
            // segments. Diagnose these separately; never pass them to the plaintext
            // FSELF unwrap/patch path.
            if (TryDescribeEncryptedSelfVariant(stream, out var encryptedAnalysis))
                return encryptedAnalysis!;

            if (!TryParse(stream, out var parsed, out var reason, out var details))
                return new SelfFileAnalysis(reason, details, false, false, false, reason);

            var dataCount = parsed!.DataEntries.Count;
            var summary = $"FSELF container parsed; {dataCount} plaintext/uncompressed payload segment(s); ELF64 x86-64 header and program-header table validated; payload can be unwrapped without a decryption key.";
            return new SelfFileAnalysis(summary, details, true, true, true, string.Empty);
        }
        catch (Exception ex) when (ex is IOException or ArgumentException or OverflowException)
        {
            var reason = $"FSELF inspection failed safely: {ex.Message}";
            return new SelfFileAnalysis(reason, Array.Empty<string>(), false, false, false, reason);
        }
    }

    private static bool TryDescribeEncryptedSelfVariant(Stream stream, out SelfFileAnalysis? analysis)
    {
        analysis = null;
        if (!stream.CanRead || !stream.CanSeek || stream.Length < FixedHeaderSize)
            return false;

        var header = ReadBytesAt(stream, 0, FixedHeaderSize);
        if (BinaryPrimitives.ReadUInt32LittleEndian(header.AsSpan(0, 4)) != SelfMagic)
            return false;

        var version = header[4];
        var mode = header[5];
        var endian = header[6];
        var attributes = header[7];
        var keyType = BinaryPrimitives.ReadUInt32LittleEndian(header.AsSpan(8, 4));
        var headerSize = BinaryPrimitives.ReadUInt16LittleEndian(header.AsSpan(12, 2));
        var metadataSize = BinaryPrimitives.ReadUInt16LittleEndian(header.AsSpan(14, 2));
        var declaredSize = BinaryPrimitives.ReadUInt64LittleEndian(header.AsSpan(16, 8));
        var entryCount = BinaryPrimitives.ReadUInt16LittleEndian(header.AsSpan(24, 2));
        var flags = BinaryPrimitives.ReadUInt16LittleEndian(header.AsSpan(26, 2));

        // Keep this diagnostic narrow: only recognize the observed 0x501 variant.
        if (version != 0 || mode != 1 || endian != 1 || attributes != 0x12 ||
            keyType != 0x501 || flags != 0x22 || entryCount == 0 || entryCount > MaxEntries)
            return false;

        var tableEnd = checked((long)FixedHeaderSize + (long)entryCount * EntrySize);
        if (tableEnd > stream.Length || headerSize < tableEnd || headerSize > stream.Length ||
            declaredSize > (ulong)stream.Length || declaredSize < (ulong)headerSize ||
            (ulong)headerSize + metadataSize > declaredSize)
            return false;

        var encryptedEntries = 0;
        var compressedEntries = 0;
        var invalidRanges = 0;
        for (var i = 0; i < entryCount; i++)
        {
            var row = ReadBytesAt(stream, FixedHeaderSize + (long)i * EntrySize, EntrySize);
            var entryFlags = BinaryPrimitives.ReadUInt64LittleEndian(row.AsSpan(0, 8));
            var offset = BinaryPrimitives.ReadUInt64LittleEndian(row.AsSpan(8, 8));
            var size = BinaryPrimitives.ReadUInt64LittleEndian(row.AsSpan(16, 8));
            if (offset > (ulong)stream.Length || size > (ulong)stream.Length - offset)
                invalidRanges++;
            if ((entryFlags & FlagEncrypted) != 0) encryptedEntries++;
            if ((entryFlags & FlagCompressed) != 0) compressedEntries++;
        }

        var elfHeaderPresent = false;
        ushort elfType = 0;
        if (tableEnd + 64 <= stream.Length)
        {
            var elf = ReadBytesAt(stream, tableEnd, 64);
            elfHeaderPresent = BinaryPrimitives.ReadUInt32LittleEndian(elf.AsSpan(0, 4)) == ElfMagic &&
                               elf[4] == 2 && elf[5] == 1;
            if (elfHeaderPresent)
                elfType = BinaryPrimitives.ReadUInt16LittleEndian(elf.AsSpan(0x10, 2));
        }

        var details = new List<string>
        {
            $"SELF variant: keyType=0x{keyType:X}; version={version}; mode={mode}; endian={endian}; attributes=0x{attributes:X2}; flags=0x{flags:X}.",
            $"Entry table: {entryCount} entries; encrypted-marked={encryptedEntries}; compressed-marked={compressedEntries}; out-of-file ranges={invalidRanges}.",
            elfHeaderPresent
                ? $"Embedded ELF header detected: ELF64 little-endian, type=0x{elfType:X4}."
                : "No valid ELF64 little-endian header detected immediately after the SELF entry table.",
            "Payload decryption/authentication is not implemented. This file is diagnostic-readable only and must not enter the plaintext FSELF unwrap/patch/repack path."
        };

        var reason = encryptedEntries > 0
            ? $"SELF keyType 0x501 contains {encryptedEntries} entry/entries marked encrypted. The app can inspect the container metadata but cannot decrypt or safely patch its payload."
            : "SELF keyType 0x501 is not the supported plaintext FSELF layout. Payload handling remains blocked.";
        var validTable = invalidRanges == 0 && elfHeaderPresent;
        analysis = new SelfFileAnalysis(
            reason,
            details,
            true,
            validTable,
            false,
            reason);
        return true;
    }

    public static void UnwrapToElf(string selfPath, string elfPath, out FselfMetadata metadata)
    {
        using var input = new FileStream(selfPath, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (!TryParse(input, out var parsed, out var reason, out _))
            throw new InvalidDataException($"FSELF cannot be safely unwrapped: {reason}");

        metadata = parsed!.Metadata;
        using var output = new FileStream(elfPath, FileMode.Create, FileAccess.ReadWrite, FileShare.None);
        long outputLength = parsed.ElfHeaderCopySize;
        foreach (var item in parsed.DataEntries)
        {
            var ph = parsed.ProgramHeaders[item.ProgramHeaderIndex];
            outputLength = Math.Max(outputLength, checked((long)(ph.Offset + ph.FileSize)));
        }
        if (parsed.VersionTailLength > 0)
        {
            var version = parsed.ProgramHeaders[parsed.VersionProgramHeaderIndex];
            outputLength = Math.Max(outputLength, checked((long)(version.Offset + version.FileSize)));
        }
        if (outputLength > MaxElfLength)
            throw new InvalidDataException($"Unwrapped ELF would exceed the {MaxElfLength / (1024 * 1024)} MiB safety limit.");

        output.SetLength(outputLength);
        output.Position = 0;
        output.Write(parsed.ElfHeaderAndProgramHeaders);
        foreach (var item in parsed.DataEntries)
        {
            var entry = parsed.Entries[item.EntryIndex];
            var ph = parsed.ProgramHeaders[item.ProgramHeaderIndex];
            CopyRange(input, checked((long)entry.Offset), output, checked((long)ph.Offset), checked((long)entry.Size));
        }
        if (parsed.VersionTailLength > 0)
        {
            var version = parsed.ProgramHeaders[parsed.VersionProgramHeaderIndex];
            CopyRange(input, parsed.VersionTailOffset, output, checked((long)version.Offset), parsed.VersionTailLength);
        }
        output.Flush(true);
        if (metadata.OriginalElfSha256 is { Length: 32 } expectedDigest)
        {
            output.Position = 0;
            var actualDigest = SHA256.HashData(output);
            if (!CryptographicOperations.FixedTimeEquals(actualDigest, expectedDigest))
                throw new InvalidDataException("FSELF embedded ELF SHA-256 does not match the reconstructed payload; refusing to patch this file.");
        }
    }

    public static void WrapElf(string elfPath, string selfPath, FselfMetadata? sourceMetadata = null)
    {
        using var elf = new FileStream(elfPath, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (!TryReadElf(elf, out var elfHeader, out var programHeaders, out var headerCopySize, out var reason))
            throw new InvalidDataException($"Patched ELF cannot be wrapped as FSELF: {reason}");

        var segments = new List<(int Index, ProgramHeader Header)>();
        var versionIndex = -1;
        for (var i = 0; i < programHeaders.Length; i++)
        {
            var ph = programHeaders[i];
            if (ph.Type == PtSceVersion)
            {
                if (versionIndex >= 0) throw new InvalidDataException("ELF contains multiple PT_SCE_VERSION segments; safe FSELF wrapping is blocked.");
                versionIndex = i;
                continue;
            }
            if (ph.FileSize == 0) continue;
            if (IsStoredProgramHeader(ph.Type)) segments.Add((i, ph));
        }
        if (segments.Count == 0)
            throw new InvalidDataException("ELF does not contain any supported PS4 load/RELRO/dynlib/comment payload segments.");
        if (segments.Count * 2 > MaxEntries)
            throw new InvalidDataException("ELF requires too many FSELF segment-table entries.");

        ValidateElfPayloadCoverage(programHeaders, segments, versionIndex, elf.Length);
        var entryCount = checked((ushort)(segments.Count * 2));
        var headerSizeLong = FixedHeaderSize + (long)entryCount * EntrySize + Align16(headerCopySize) + 64 + 48;
        var metadataSizeLong = (long)entryCount * 80 + 80 + 256;
        if (headerSizeLong > ushort.MaxValue || metadataSizeLong > ushort.MaxValue)
            throw new InvalidDataException("FSELF header/metadata would exceed the format's 16-bit size fields.");
        var headerSize = checked((ushort)headerSizeLong);
        var metadataSize = checked((ushort)metadataSizeLong);

        var outputSegments = new List<OutputSegment>(segments.Count);
        long cursor = checked((long)headerSize + metadataSize);
        for (var index = 0; index < segments.Count; index++)
        {
            var (programHeaderIndex, ph) = segments[index];
            var digestSize = checked(((long)ph.FileSize + BlockSize - 1) / BlockSize * 32);
            cursor = Align16(cursor);
            var digestOffset = cursor;
            cursor = checked(cursor + digestSize);
            cursor = Align16(cursor);
            var dataOffset = cursor;
            cursor = checked(cursor + (long)ph.FileSize);
            outputSegments.Add(new OutputSegment(programHeaderIndex, ph, digestSize, digestOffset, dataOffset));
        }
        var declaredFileSize = cursor;
        var versionTailLength = versionIndex >= 0 && programHeaders[versionIndex].Offset != 0
            ? checked((int)programHeaders[versionIndex].FileSize)
            : 0;
        var totalLength = checked(declaredFileSize + versionTailLength);
        if (totalLength > MaxElfLength + 64L * 1024 * 1024)
            throw new InvalidDataException("Wrapped FSELF would exceed the output safety limit.");

        var metadata = sourceMetadata ?? new FselfMetadata(0x3100000000000001UL, 1, 0, 0);
        var headerAndTable = new byte[FixedHeaderSize + entryCount * EntrySize];
        BinaryPrimitives.WriteUInt32LittleEndian(headerAndTable.AsSpan(0, 4), SelfMagic);
        headerAndTable[4] = 0;
        headerAndTable[5] = 1;
        headerAndTable[6] = 1;
        headerAndTable[7] = 0x12;
        BinaryPrimitives.WriteUInt32LittleEndian(headerAndTable.AsSpan(8, 4), 0x101);
        BinaryPrimitives.WriteUInt16LittleEndian(headerAndTable.AsSpan(12, 2), headerSize);
        BinaryPrimitives.WriteUInt16LittleEndian(headerAndTable.AsSpan(14, 2), metadataSize);
        BinaryPrimitives.WriteUInt64LittleEndian(headerAndTable.AsSpan(16, 8), checked((ulong)declaredFileSize));
        BinaryPrimitives.WriteUInt16LittleEndian(headerAndTable.AsSpan(24, 2), entryCount);
        BinaryPrimitives.WriteUInt16LittleEndian(headerAndTable.AsSpan(26, 2), 0x22);

        for (var index = 0; index < outputSegments.Count; index++)
        {
            var item = outputSegments[index];
            var metaFlags = 0x10004UL | ((ulong)(index * 2 + 1) << 20);
            var dataFlags = 0x2804UL | ((ulong)item.ProgramHeaderIndex << 20);
            WriteEntry(headerAndTable, index * 2, metaFlags, checked((ulong)item.DigestOffset), checked((ulong)item.DigestSize), checked((ulong)item.DigestSize));
            WriteEntry(headerAndTable, index * 2 + 1, dataFlags, checked((ulong)item.DataOffset), item.Header.FileSize, item.Header.FileSize);
        }

        var elfAreaOffset = FixedHeaderSize + entryCount * EntrySize;
        using var output = new FileStream(selfPath, FileMode.Create, FileAccess.ReadWrite, FileShare.None);
        output.SetLength(totalLength);
        output.Position = 0;
        output.Write(headerAndTable);
        output.Position = elfAreaOffset;
        output.Write(elfHeader);
        var phTableBytes = checked(programHeaders.Length * 56);
        var phTableOffset = checked((long)BinaryPrimitives.ReadUInt64LittleEndian(elfHeader.AsSpan(0x20, 8)));
        var copiedPhdrBytes = ReadBytesAt(elf, phTableOffset, phTableBytes);
        output.Position = checked((long)elfAreaOffset + phTableOffset);
        output.Write(copiedPhdrBytes);

        var extraInfoOffset = elfAreaOffset + Align16(headerCopySize);
        Span<byte> extraInfo = stackalloc byte[64];
        BinaryPrimitives.WriteUInt64LittleEndian(extraInfo.Slice(0, 8), metadata.Paid);
        BinaryPrimitives.WriteUInt64LittleEndian(extraInfo.Slice(8, 8), metadata.ProgramType);
        BinaryPrimitives.WriteUInt64LittleEndian(extraInfo.Slice(16, 8), metadata.AppVersion);
        BinaryPrimitives.WriteUInt64LittleEndian(extraInfo.Slice(24, 8), metadata.FirmwareVersion);
        elf.Position = 0;
        var digest = SHA256.HashData(elf);
        digest.AsSpan().CopyTo(extraInfo.Slice(32, 32));
        output.Position = extraInfoOffset;
        output.Write(extraInfo);
        output.Position = extraInfoOffset + 64;
        Span<byte> controlBlock = stackalloc byte[48];
        controlBlock.Clear();
        BinaryPrimitives.WriteUInt16LittleEndian(controlBlock.Slice(0, 2), 3);
        output.Write(controlBlock);

        var footerOffset = (long)headerSize + (long)entryCount * 80 + 48;
        output.Position = footerOffset;
        Span<byte> footerFlag = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32LittleEndian(footerFlag, 0x10000);
        output.Write(footerFlag);

        foreach (var item in outputSegments)
        {
            WriteZeros(output, item.DigestOffset, item.DigestSize);
            CopyRange(elf, checked((long)item.Header.Offset), output, item.DataOffset, checked((long)item.Header.FileSize));
        }
        if (versionTailLength > 0)
        {
            var version = programHeaders[versionIndex];
            CopyRange(elf, checked((long)version.Offset), output, declaredFileSize, versionTailLength);
        }
        output.Flush(true);
    }

    public static ElfBackportPatchResult PatchSelfFile(string selfPath, uint targetSdkVersion)
    {
        var folder = Path.GetDirectoryName(selfPath) ?? throw new InvalidOperationException("SELF path has no parent directory.");
        var temporaryDirectory = Path.Combine(folder, $".fself-work-{Guid.NewGuid():N}");
        Directory.CreateDirectory(temporaryDirectory);
        var elfPath = Path.Combine(temporaryDirectory, "unwrapped.elf");
        var rebuiltSelfPath = Path.Combine(temporaryDirectory, "rebuilt.self");
        var verifyElfPath = Path.Combine(temporaryDirectory, "verify.elf");
        try
        {
            UnwrapToElf(selfPath, elfPath, out var metadata);
            var patch = BackportElfPatcher.PatchFile(elfPath, targetSdkVersion);
            if (!patch.IsSupported)
                throw new InvalidDataException($"Unwrapped FSELF ELF is not supported by the current patcher: {patch.Note}");

            WrapElf(elfPath, rebuiltSelfPath, metadata);
            UnwrapToElf(rebuiltSelfPath, verifyElfPath, out _);
            if (!FilesEqual(elfPath, verifyElfPath))
                throw new InvalidDataException("FSELF round-trip validation failed: unwrapped ELF differs from the patched ELF. Original staged executable was not replaced.");

            File.Move(rebuiltSelfPath, selfPath, overwrite: true);
            return patch with { Note = "Plain FSELF unwrapped, patched as ELF, rebuilt and round-trip verified. " + patch.Note };
        }
        finally
        {
            try { if (Directory.Exists(temporaryDirectory)) Directory.Delete(temporaryDirectory, recursive: true); } catch { }
        }
    }

    private static bool TryParse(Stream stream, out ParsedSelf? parsed, out string reason, out IReadOnlyList<string> details)
    {
        parsed = null;
        var lines = new List<string>();
        details = lines;
        if (!stream.CanRead || !stream.CanSeek)
        {
            reason = "SELF stream is not readable and seekable.";
            return false;
        }
        if (stream.Length < FixedHeaderSize)
        {
            reason = "SELF fixed header is truncated.";
            return false;
        }

        var header = ReadBytesAt(stream, 0, FixedHeaderSize);
        if (BinaryPrimitives.ReadUInt32LittleEndian(header.AsSpan(0, 4)) != SelfMagic)
        {
            reason = "SELF magic does not match.";
            return false;
        }
        var version = header[4];
        var mode = header[5];
        var endian = header[6];
        var attributes = header[7];
        var contentType = header[8];
        var keyType = BinaryPrimitives.ReadUInt32LittleEndian(header.AsSpan(8, 4));
        var headerSize = BinaryPrimitives.ReadUInt16LittleEndian(header.AsSpan(12, 2));
        var metadataSize = BinaryPrimitives.ReadUInt16LittleEndian(header.AsSpan(14, 2));
        var declaredFileSize = BinaryPrimitives.ReadUInt64LittleEndian(header.AsSpan(16, 8));
        var entryCount = BinaryPrimitives.ReadUInt16LittleEndian(header.AsSpan(24, 2));
        var flags = BinaryPrimitives.ReadUInt16LittleEndian(header.AsSpan(26, 2));

        if (version != 0 || mode != 1 || endian != 1 || attributes != 0x12 || contentType != 1 || keyType != 0x101 || flags != 0x22)
        {
            reason = $"Unsupported SELF header variant (version={version}, mode={mode}, endian={endian}, contentType={contentType}, keyType=0x{keyType:X}). Only the known fake-SELF layout is accepted.";
            return false;
        }
        if (entryCount == 0 || entryCount > MaxEntries)
        {
            reason = $"SELF entry count {entryCount} is outside the supported range.";
            return false;
        }
        var tableEnd = checked((long)FixedHeaderSize + (long)entryCount * EntrySize);
        if (headerSize < tableEnd + 64 + 64 || headerSize > stream.Length || metadataSize != entryCount * 80 + 336 ||
            (ulong)headerSize + metadataSize > declaredFileSize || declaredFileSize > (ulong)stream.Length)
        {
            reason = "SELF header, metadata, entry table or declared file-size ranges are inconsistent.";
            return false;
        }

        var entries = new SelfEntry[entryCount];
        var dataEntries = new List<(int EntryIndex, int ProgramHeaderIndex)>();
        for (var index = 0; index < entryCount; index++)
        {
            var row = ReadBytesAt(stream, FixedHeaderSize + (long)index * EntrySize, EntrySize);
            var entry = new SelfEntry(
                BinaryPrimitives.ReadUInt64LittleEndian(row.AsSpan(0, 8)),
                BinaryPrimitives.ReadUInt64LittleEndian(row.AsSpan(8, 8)),
                BinaryPrimitives.ReadUInt64LittleEndian(row.AsSpan(16, 8)),
                BinaryPrimitives.ReadUInt64LittleEndian(row.AsSpan(24, 8)));
            if (entry.Offset > (ulong)stream.Length || entry.Size > (ulong)stream.Length - entry.Offset ||
                ((entry.Flags & FlagHasBlocks) != 0 && (entry.Offset > declaredFileSize || entry.Size > declaredFileSize - entry.Offset)))
            {
                reason = $"SELF table entry {index} points outside its allowed payload area.";
                return false;
            }
            entries[index] = entry;
            if (entry.HasBlockData) dataEntries.Add((index, entry.SegmentIndex));
        }
        if (dataEntries.Count == 0 || entryCount % 2 != 0 || dataEntries.Count * 2 != entryCount)
        {
            reason = "SELF does not contain the supported paired digest/payload entry layout.";
            return false;
        }
        var expectedPayloadStart = checked((ulong)headerSize + metadataSize);
        ulong previousPayloadEnd = expectedPayloadStart;
        for (var pairIndex = 0; pairIndex < entryCount; pairIndex += 2)
        {
            var digestEntry = entries[pairIndex];
            var payloadEntry = entries[pairIndex + 1];
            var expectedDigestFlags = 0x10004UL | ((ulong)(pairIndex + 1) << 20);
            if (digestEntry.Flags != expectedDigestFlags || (payloadEntry.Flags & 0xFFFFFUL) != 0x2804UL)
            {
                reason = $"SELF entry pair {pairIndex / 2} uses unsupported entry flags or ordering.";
                return false;
            }
            var expectedDigestSize = checked(((payloadEntry.Size + BlockSize - 1) / BlockSize) * 32);
            if (digestEntry.Size != expectedDigestSize || digestEntry.MemorySize != digestEntry.Size ||
                digestEntry.Offset < expectedPayloadStart || payloadEntry.Offset < expectedPayloadStart ||
                digestEntry.Offset % 16 != 0 || payloadEntry.Offset % 16 != 0 ||
                digestEntry.Offset < previousPayloadEnd || payloadEntry.Offset < digestEntry.Offset + digestEntry.Size ||
                digestEntry.Offset + digestEntry.Size > declaredFileSize || payloadEntry.Offset + payloadEntry.Size > declaredFileSize)
            {
                reason = $"SELF entry pair {pairIndex / 2} has inconsistent digest sizing, alignment or payload ranges.";
                return false;
            }
            if (!IsZeroRange(stream, checked((long)digestEntry.Offset), checked((long)digestEntry.Size)))
            {
                reason = $"SELF digest entry {pairIndex} is not an empty fake-SELF digest table; this writer does not recalculate retail signatures/digests.";
                return false;
            }
            previousPayloadEnd = checked(payloadEntry.Offset + payloadEntry.Size);
        }
        if (previousPayloadEnd != declaredFileSize)
        {
            reason = "SELF declared file size does not end at the final payload entry.";
            return false;
        }

        var elfHeaderOffset = tableEnd;
        var elfHeader = ReadBytesAt(stream, elfHeaderOffset, 64);
        if (BinaryPrimitives.ReadUInt32LittleEndian(elfHeader.AsSpan(0, 4)) != ElfMagic || elfHeader[4] != 2 || elfHeader[5] != 1 ||
            BinaryPrimitives.ReadUInt16LittleEndian(elfHeader.AsSpan(0x12, 2)) != 0x3E)
        {
            reason = "No ELF64 little-endian x86-64 header was found after the SELF entry table.";
            return false;
        }
        var elfType = BinaryPrimitives.ReadUInt16LittleEndian(elfHeader.AsSpan(0x10, 2));
        var sectionOffset = BinaryPrimitives.ReadUInt64LittleEndian(elfHeader.AsSpan(0x28, 8));
        var sectionCount = BinaryPrimitives.ReadUInt16LittleEndian(elfHeader.AsSpan(0x3C, 2));
        var sectionNameIndex = BinaryPrimitives.ReadUInt16LittleEndian(elfHeader.AsSpan(0x3E, 2));
        if (sectionOffset != 0 || sectionCount != 0 || sectionNameIndex != 0)
        {
            reason = "Embedded ELF contains a section-header table that this FSELF layout does not carry; refusing lossy reconstruction.";
            return false;
        }
        if (elfType is not (0xFE00 or 0xFE10 or 0xFE18))
        {
            reason = $"Embedded ELF type 0x{elfType:X4} is not a supported PS4 executable/module type.";
            return false;
        }
        var phOffset = BinaryPrimitives.ReadUInt64LittleEndian(elfHeader.AsSpan(0x20, 8));
        var phEntrySize = BinaryPrimitives.ReadUInt16LittleEndian(elfHeader.AsSpan(0x36, 2));
        var phCount = BinaryPrimitives.ReadUInt16LittleEndian(elfHeader.AsSpan(0x38, 2));
        var ehSize = BinaryPrimitives.ReadUInt16LittleEndian(elfHeader.AsSpan(0x34, 2));
        if (phEntrySize != 56 || phCount == 0 || phCount > MaxProgramHeaders || phOffset > int.MaxValue ||
            (ulong)phEntrySize * phCount > (ulong)headerSize || phOffset + (ulong)phEntrySize * phCount > (ulong)(headerSize - elfHeaderOffset))
        {
            reason = "Embedded ELF program-header table is invalid or extends beyond the SELF header area.";
            return false;
        }
        var copySizeLong = Math.Max((long)ehSize, checked((long)(phOffset + (ulong)phEntrySize * phCount)));
        if (copySizeLong <= 0 || copySizeLong > headerSize - elfHeaderOffset)
        {
            reason = "Embedded ELF header/program-header bytes are outside the declared SELF header.";
            return false;
        }
        var headerCopySize = checked((int)copySizeLong);
        var elfHeaderAndProgramHeaders = ReadBytesAt(stream, elfHeaderOffset, headerCopySize);
        var programHeaders = new ProgramHeader[phCount];
        for (var index = 0; index < phCount; index++)
        {
            var row = elfHeaderAndProgramHeaders.AsSpan(checked((int)phOffset + index * phEntrySize), phEntrySize);
            programHeaders[index] = new ProgramHeader(
                BinaryPrimitives.ReadUInt32LittleEndian(row.Slice(0, 4)),
                BinaryPrimitives.ReadUInt32LittleEndian(row.Slice(4, 4)),
                BinaryPrimitives.ReadUInt64LittleEndian(row.Slice(8, 8)),
                BinaryPrimitives.ReadUInt64LittleEndian(row.Slice(32, 8)),
                BinaryPrimitives.ReadUInt64LittleEndian(row.Slice(40, 8)),
                BinaryPrimitives.ReadUInt64LittleEndian(row.Slice(48, 8)));
        }

        var seenProgramHeaders = new HashSet<int>();
        var intervals = new List<(ulong Start, ulong End)>();
        foreach (var item in dataEntries)
        {
            var entry = entries[item.EntryIndex];
            if ((entry.Flags & FlagEncrypted) != 0 || (entry.Flags & FlagCompressed) != 0)
            {
                reason = $"SELF payload entry {item.EntryIndex} is marked encrypted or compressed. This build does not decrypt/decompress SELF.";
                return false;
            }
            if (item.ProgramHeaderIndex < 0 || item.ProgramHeaderIndex >= programHeaders.Length || !seenProgramHeaders.Add(item.ProgramHeaderIndex))
            {
                reason = $"SELF payload entry {item.EntryIndex} has an invalid or duplicate ELF program-header index.";
                return false;
            }
            var ph = programHeaders[item.ProgramHeaderIndex];
            var expectedPayloadFlags = 0x2804UL | ((ulong)item.ProgramHeaderIndex << 20);
            if (entry.Flags != expectedPayloadFlags || entry.Size != ph.FileSize || entry.MemorySize != entry.Size || entry.Size == 0 ||
                ph.Offset > (ulong)MaxElfLength || ph.FileSize > (ulong)MaxElfLength - ph.Offset)
            {
                reason = $"SELF payload entry {item.EntryIndex} does not match its ELF program-header size/range.";
                return false;
            }
            intervals.Add((ph.Offset, checked(ph.Offset + ph.FileSize)));
        }

        var versionIndex = -1;
        var versionTailOffset = checked((long)declaredFileSize);
        var versionTailLength = checked((int)(stream.Length - versionTailOffset));
        for (var index = 0; index < programHeaders.Length; index++)
        {
            var ph = programHeaders[index];
            if (ph.FileSize == 0) continue;
            if (ph.Offset > (ulong)MaxElfLength || ph.FileSize > (ulong)MaxElfLength - ph.Offset)
            {
                reason = $"ELF program header {index} exceeds the supported ELF range.";
                return false;
            }
            if (ph.Type == PtSceVersion)
            {
                if (versionIndex >= 0)
                {
                    reason = "Multiple PT_SCE_VERSION program headers are not supported.";
                    return false;
                }
                versionIndex = index;
                if (ph.Offset == 0 && ph.FileSize <= (ulong)headerCopySize)
                {
                    // Some dynamic modules use PT_SCE_VERSION as a marker over the
                    // ELF header itself (p_offset=0), not as a trailing version blob.
                    if (versionTailLength != 0)
                    {
                        reason = "SELF contains trailing data that does not belong to the embedded PT_SCE_VERSION marker.";
                        return false;
                    }
                    intervals.Add((ph.Offset, checked(ph.Offset + ph.FileSize)));
                }
                else
                {
                    if (ph.FileSize != (ulong)versionTailLength)
                    {
                        reason = "PT_SCE_VERSION does not match the trailing SELF data area.";
                        return false;
                    }
                    intervals.Add((ph.Offset, checked(ph.Offset + ph.FileSize)));
                }
            }
            else if (!RangeCovered(ph.Offset, ph.FileSize, intervals))
            {
                reason = $"ELF program header {index} (type 0x{ph.Type:X8}) has data not represented by a plaintext SELF payload entry.";
                return false;
            }
        }
        if (versionTailLength > 0 && versionIndex < 0)
        {
            reason = "SELF has trailing bytes but no matching PT_SCE_VERSION program header.";
            return false;
        }
        if (versionTailLength == 0 && versionIndex >= 0 &&
            programHeaders[versionIndex].Offset != 0)
        {
            reason = "PT_SCE_VERSION is present but its trailing bytes are missing.";
            return false;
        }

        var expectedHeaderSize = checked(tableEnd + Align16(headerCopySize) + 64 + 48);
        if (expectedHeaderSize != headerSize)
        {
            reason = "SELF header size does not match the validated ELF-header/program-header layout.";
            return false;
        }
        if (!IsZeroRange(stream, headerSize, (long)entryCount * 80))
        {
            reason = "SELF metadata-entry area is not the supported empty fake-SELF metadata layout.";
            return false;
        }
        var footerOffset = checked((long)headerSize + (long)entryCount * 80);
        var footer = ReadBytesAt(stream, footerOffset, 80);
        if (BinaryPrimitives.ReadUInt32LittleEndian(footer.AsSpan(48, 4)) != 0x10000)
        {
            reason = "Fake-SELF metadata footer marker is missing or unsupported.";
            return false;
        }
        for (var index = 0; index < footer.Length; index++)
        {
            if (index >= 48 && index < 52) continue;
            if (footer[index] != 0)
            {
                reason = "Fake-SELF metadata footer contains unsupported non-empty fields.";
                return false;
            }
        }
        if (!IsZeroRange(stream, footerOffset + 80, 256))
        {
            reason = "Fake-SELF signature area is not empty; signing/authentication is not implemented.";
            return false;
        }

        var exInfoOffset = checked((long)elfHeaderOffset + Align16(headerCopySize));
        if (exInfoOffset + 64 + 48 > headerSize)
        {
            reason = "Fake-SELF extended information/control block is truncated.";
            return false;
        }
        var exInfo = ReadBytesAt(stream, exInfoOffset, 64);
        var controlBlock = ReadBytesAt(stream, exInfoOffset + 64, 48);
        if (BinaryPrimitives.ReadUInt16LittleEndian(controlBlock.AsSpan(0, 2)) != 3)
        {
            reason = "Fake-SELF NPDRM control block is not the supported empty control-block variant.";
            return false;
        }
        for (var index = 2; index < controlBlock.Length; index++)
        {
            if (controlBlock[index] != 0)
            {
                reason = "Fake-SELF NPDRM control block contains unsupported non-empty fields.";
                return false;
            }
        }
        var metadata = new FselfMetadata(
            BinaryPrimitives.ReadUInt64LittleEndian(exInfo.AsSpan(0, 8)),
            BinaryPrimitives.ReadUInt64LittleEndian(exInfo.AsSpan(8, 8)),
            BinaryPrimitives.ReadUInt64LittleEndian(exInfo.AsSpan(16, 8)),
            BinaryPrimitives.ReadUInt64LittleEndian(exInfo.AsSpan(24, 8)),
            exInfo.AsSpan(32, 32).ToArray());
        if (metadata.ProgramType != 1)
        {
            reason = $"SELF program type {metadata.ProgramType} is not marked as a fake SELF. Retail SELF is not supported.";
            return false;
        }

        lines.Add($"SELF header: fake-SELF layout, key type 0x{keyType:X}, attributes 0x{attributes:X2}, flags 0x{flags:X4}.");
        lines.Add($"Entry table: {entryCount} entries; {dataEntries.Count} payload entries; declared file size 0x{declaredFileSize:X}.");
        foreach (var item in dataEntries)
        {
            var entry = entries[item.EntryIndex];
            var ph = programHeaders[item.ProgramHeaderIndex];
            lines.Add($"Payload entry {item.EntryIndex} -> ELF PHDR {item.ProgramHeaderIndex}: offset 0x{ph.Offset:X}, size 0x{entry.Size:X}; plaintext, uncompressed.");
        }
        if (versionTailLength > 0)
            lines.Add($"PT_SCE_VERSION: {versionTailLength} trailing byte(s) validated.");
        lines.Add("FSELF payload ranges cover all non-empty ELF program-header data.");

        parsed = new ParsedSelf(stream.Length, declaredFileSize, headerSize, metadataSize, entries, programHeaders,
            elfHeaderOffset, headerCopySize, metadata, elfHeaderAndProgramHeaders, versionIndex,
            versionTailOffset, versionTailLength, dataEntries);
        reason = "FSELF plaintext payload is supported.";
        return true;
    }

    private static bool TryReadElf(Stream stream, out byte[] elfHeader, out ProgramHeader[] programHeaders, out int headerCopySize, out string reason)
    {
        elfHeader = Array.Empty<byte>();
        programHeaders = Array.Empty<ProgramHeader>();
        headerCopySize = 0;
        if (!stream.CanRead || !stream.CanSeek || stream.Length < 64 || stream.Length > MaxElfLength)
        {
            reason = "ELF is not seekable or its size is outside the supported range.";
            return false;
        }
        elfHeader = ReadBytesAt(stream, 0, 64);
        if (BinaryPrimitives.ReadUInt32LittleEndian(elfHeader.AsSpan(0, 4)) != ElfMagic || elfHeader[4] != 2 || elfHeader[5] != 1 ||
            BinaryPrimitives.ReadUInt16LittleEndian(elfHeader.AsSpan(0x12, 2)) != 0x3E)
        {
            reason = "Only ELF64 little-endian x86-64 files are supported.";
            return false;
        }
        var elfType = BinaryPrimitives.ReadUInt16LittleEndian(elfHeader.AsSpan(0x10, 2));
        var sectionOffset = BinaryPrimitives.ReadUInt64LittleEndian(elfHeader.AsSpan(0x28, 8));
        var sectionCount = BinaryPrimitives.ReadUInt16LittleEndian(elfHeader.AsSpan(0x3C, 2));
        var sectionNameIndex = BinaryPrimitives.ReadUInt16LittleEndian(elfHeader.AsSpan(0x3E, 2));
        if (sectionOffset != 0 || sectionCount != 0 || sectionNameIndex != 0)
        {
            reason = "ELF contains section headers, which are not represented in this supported FSELF layout.";
            return false;
        }
        if (elfType is not (0xFE00 or 0xFE10 or 0xFE18))
        {
            reason = $"Unsupported PS4 ELF type 0x{elfType:X4}.";
            return false;
        }
        var ehSize = BinaryPrimitives.ReadUInt16LittleEndian(elfHeader.AsSpan(0x34, 2));
        var phOffset = BinaryPrimitives.ReadUInt64LittleEndian(elfHeader.AsSpan(0x20, 8));
        var phEntrySize = BinaryPrimitives.ReadUInt16LittleEndian(elfHeader.AsSpan(0x36, 2));
        var phCount = BinaryPrimitives.ReadUInt16LittleEndian(elfHeader.AsSpan(0x38, 2));
        if (phEntrySize != 56 || phCount == 0 || phCount > MaxProgramHeaders || phOffset > (ulong)stream.Length ||
            (ulong)phEntrySize * phCount > (ulong)stream.Length - phOffset)
        {
            reason = "ELF program-header table is invalid or truncated.";
            return false;
        }
        var copySize = Math.Max((long)ehSize, checked((long)(phOffset + (ulong)phEntrySize * phCount)));
        if (copySize <= 0 || copySize > stream.Length)
        {
            reason = "ELF header/program-header area is invalid.";
            return false;
        }
        headerCopySize = checked((int)copySize);
        var allHeaders = ReadBytesAt(stream, 0, headerCopySize);
        programHeaders = new ProgramHeader[phCount];
        for (var i = 0; i < phCount; i++)
        {
            var row = allHeaders.AsSpan(checked((int)phOffset + i * phEntrySize), phEntrySize);
            var ph = new ProgramHeader(
                BinaryPrimitives.ReadUInt32LittleEndian(row.Slice(0, 4)),
                BinaryPrimitives.ReadUInt32LittleEndian(row.Slice(4, 4)),
                BinaryPrimitives.ReadUInt64LittleEndian(row.Slice(8, 8)),
                BinaryPrimitives.ReadUInt64LittleEndian(row.Slice(32, 8)),
                BinaryPrimitives.ReadUInt64LittleEndian(row.Slice(40, 8)),
                BinaryPrimitives.ReadUInt64LittleEndian(row.Slice(48, 8)));
            if (ph.Offset > (ulong)stream.Length || ph.FileSize > (ulong)stream.Length - ph.Offset)
            {
                reason = $"ELF program header {i} points outside the file.";
                return false;
            }
            programHeaders[i] = ph;
        }
        elfHeader = allHeaders;
        reason = string.Empty;
        return true;
    }

    private static void ValidateElfPayloadCoverage(ProgramHeader[] headers, List<(int Index, ProgramHeader Header)> stored, int versionIndex, long elfLength)
    {
        var intervals = stored.Select(item => (item.Header.Offset, checked(item.Header.Offset + item.Header.FileSize))).ToList();
        if (versionIndex >= 0)
        {
            var version = headers[versionIndex];
            intervals.Add((version.Offset, checked(version.Offset + version.FileSize)));
        }
        for (var i = 0; i < headers.Length; i++)
        {
            var ph = headers[i];
            if (ph.FileSize == 0 || i == versionIndex) continue;
            if (ph.Offset > (ulong)elfLength || ph.FileSize > (ulong)elfLength - ph.Offset)
                throw new InvalidDataException($"ELF program header {i} points outside the input ELF.");
            if (!RangeCovered(ph.Offset, ph.FileSize, intervals))
                throw new InvalidDataException($"ELF program header {i} (type 0x{ph.Type:X8}) is not contained in a supported FSELF payload segment.");
        }
    }

    private static bool RangeCovered(ulong offset, ulong size, IReadOnlyList<(ulong Start, ulong End)> ranges)
    {
        if (size == 0) return true;
        var end = checked(offset + size);
        var cursor = offset;
        foreach (var range in ranges.OrderBy(item => item.Start))
        {
            if (range.End <= cursor) continue;
            if (range.Start > cursor) return false;
            cursor = Math.Max(cursor, range.End);
            if (cursor >= end) return true;
        }
        return false;
    }

    private static bool IsStoredProgramHeader(uint type) => type is PtLoad or PtSceRelro or PtSceDynlibData or PtSceComment;

    private static void WriteEntry(byte[] table, int index, ulong flags, ulong offset, ulong size, ulong memorySize)
    {
        var span = table.AsSpan(FixedHeaderSize + index * EntrySize, EntrySize);
        BinaryPrimitives.WriteUInt64LittleEndian(span.Slice(0, 8), flags);
        BinaryPrimitives.WriteUInt64LittleEndian(span.Slice(8, 8), offset);
        BinaryPrimitives.WriteUInt64LittleEndian(span.Slice(16, 8), size);
        BinaryPrimitives.WriteUInt64LittleEndian(span.Slice(24, 8), memorySize);
    }

    private static byte[] ReadBytesAt(Stream stream, long offset, int count)
    {
        if (offset < 0 || count < 0 || offset > stream.Length - count)
            throw new EndOfStreamException("Requested SELF/ELF range is outside the file.");
        var result = new byte[count];
        stream.Position = offset;
        var total = 0;
        while (total < count)
        {
            var read = stream.Read(result, total, count - total);
            if (read <= 0) throw new EndOfStreamException("Unexpected end of SELF/ELF header data.");
            total += read;
        }
        return result;
    }

    private static bool IsZeroRange(Stream stream, long offset, long count)
    {
        if (offset < 0 || count < 0 || offset > stream.Length - count) return false;
        var buffer = new byte[64 * 1024];
        stream.Position = offset;
        while (count > 0)
        {
            var read = stream.Read(buffer, 0, (int)Math.Min(buffer.Length, count));
            if (read <= 0) return false;
            for (var index = 0; index < read; index++)
                if (buffer[index] != 0) return false;
            count -= read;
        }
        return true;
    }

    private static void CopyRange(Stream input, long inputOffset, Stream output, long outputOffset, long count)
    {
        if (inputOffset < 0 || outputOffset < 0 || count < 0 || inputOffset > input.Length - count)
            throw new InvalidDataException("A SELF/ELF copy range is invalid.");
        output.Position = outputOffset;
        input.Position = inputOffset;
        var buffer = new byte[1024 * 1024];
        var remaining = count;
        while (remaining > 0)
        {
            var read = input.Read(buffer, 0, (int)Math.Min(buffer.Length, remaining));
            if (read <= 0) throw new EndOfStreamException("Unexpected end of SELF/ELF payload.");
            output.Write(buffer, 0, read);
            remaining -= read;
        }
    }

    private static void WriteZeros(Stream stream, long offset, long count)
    {
        stream.Position = offset;
        var zeros = new byte[8192];
        while (count > 0)
        {
            var write = (int)Math.Min(zeros.Length, count);
            stream.Write(zeros, 0, write);
            count -= write;
        }
    }

    private static bool FilesEqual(string leftPath, string rightPath)
    {
        using var left = new FileStream(leftPath, FileMode.Open, FileAccess.Read, FileShare.Read);
        using var right = new FileStream(rightPath, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (left.Length != right.Length) return false;
        var a = new byte[1024 * 1024];
        var b = new byte[1024 * 1024];
        while (true)
        {
            var readA = left.Read(a, 0, a.Length);
            var readB = right.Read(b, 0, b.Length);
            if (readA != readB) return false;
            if (readA == 0) return true;
            if (!a.AsSpan(0, readA).SequenceEqual(b.AsSpan(0, readB))) return false;
        }
    }

    private static long Align16(long value) => checked((value + 15) & ~15L);
    private static int Align16(int value) => checked((value + 15) & ~15);
}
