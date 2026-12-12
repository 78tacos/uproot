using System.Buffers.Binary;
using System.Text;
using System.Text.RegularExpressions;

namespace Uproot.Core;

/// <summary>
/// What an Inno Setup uninstaller's log (unins000.dat) says was installed.
///
/// Inno Setup writes every file, folder and registry key it creates into this log, and its
/// uninstaller replays the log in reverse. When the file matches Inno Setup's binary (b) log
/// format, its CRC-framed record stream is decoded by opcode so only file/folder installation
/// records (and not [Run]/[UninstallRun] commands or pre-existing files) populate
/// <see cref="Files"/>. If the binary framing cannot be verified, parsing falls back to regex
/// extraction and marks <see cref="ParsedRecords"/> as false so the scanner does not auto-select
/// unverified paths outside the install folder.
///
/// Registry records keep their hive as a separate number the extraction does not resolve here, so
/// the keys come back without one; the scanner tries them against the hive the program was
/// registered in.
/// </summary>
public sealed partial record InnoSetupLog
{
    public const string HeaderPrefix = "Inno Setup Uninstall Log";

    private const int HeaderSize = 448;
    private const int CrcHeaderSize = 12;
    private const int RecordHeaderSize = 10;
    private const int FlagDontCheckRecCrcs = 0x02;

    // Inno Setup TUninstallRecTyp opcodes (Shared.UninstallLog.pas).
    private const ushort UtDeleteDirOrFiles = 0x81;
    private const ushort UtDeleteFile = 0x82;
    private const ushort UtDeleteGroupOrItem = 0x83;
    private const ushort UtRegDeleteEntireKey = 0x86;
    private const ushort UtRegClearValue = 0x87;
    private const ushort UtRegDeleteKeyIfEmpty = 0x88;
    private const ushort UtRegDeleteValue = 0x89;

    // Inno Setup utDeleteFile ExtraData flag: file already existed before this install ran.
    private const int UtDeleteFileExistedBeforeInstall = 0x01;

    // Inno Setup utDeleteDirOrFiles ExtraData flags (Setup.UninstallLog.pas).
    private const int UtDeleteDirOrFilesExtra = 0x01;
    private const int UtDeleteDirOrFilesIsDir = 0x02;
    private const int UtDeleteDirOrFilesDeleteFiles = 0x04;
    private const int UtDeleteDirOrFilesDeleteSubdirsAlso = 0x08;

    public string? AppId { get; init; }
    public string? AppName { get; init; }
    public bool Is64Bit { get; init; }

    /// <summary>
    /// True when the log's binary records were decoded by opcode, so <see cref="Files"/> contains
    /// only file/folder installation records rather than regex-scraped paths.
    /// </summary>
    public bool ParsedRecords { get; init; }

    public IReadOnlyList<string> Files { get; init; } = [];
    public IReadOnlyList<string> RegistryKeys { get; init; } = [];

    /// <summary>The log is skipped past this size: a real one is a few megabytes at most.</summary>
    private const long MaximumSize = 64L * 1024 * 1024;

    // A path runs until a character no real path in a log would contain. Everything past Latin is
    // excluded because a stray length field decodes as CJK and would otherwise glue itself on.
    [GeneratedRegex(@"[A-Za-z]:\\[\x20-\x7E -ɏ]{2,259}")]
    private static partial Regex PathPattern();

    [GeneratedRegex(@"(?i)(?<![A-Za-z])(Software|SYSTEM)\\[\x20-\x7E -ɏ]{2,255}")]
    private static partial Regex RegistryPattern();

    /// <summary>The log beside an Inno uninstaller: unins000.exe keeps unins000.dat.</summary>
    public static string? LogPathFor(string? uninstallerPath)
    {
        if (string.IsNullOrWhiteSpace(uninstallerPath)) return null;

        var log = Path.ChangeExtension(uninstallerPath, ".dat");
        return File.Exists(log) ? log : null;
    }

    /// <summary>Reads a log. Null when the file is missing, too large, or not an Inno Setup log.</summary>
    public static InnoSetupLog? Read(string path)
    {
        try
        {
            var info = new FileInfo(path);
            if (!info.Exists || info.Length < HeaderSize || info.Length > MaximumSize) return null;

            var bytes = File.ReadAllBytes(path);
            return Parse(bytes);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    public static InnoSetupLog? Parse(byte[] bytes)
    {
        if (bytes.Length < HeaderSize) return null;

        // Header: a 64-byte ID, then the AppId and AppName as fixed 128-byte ANSI fields.
        var id = Encoding.ASCII.GetString(bytes, 0, 64).TrimEnd('\0', ' ');
        if (!id.StartsWith(HeaderPrefix, StringComparison.Ordinal)) return null;

        var appId = Encoding.ASCII.GetString(bytes, 64, 128).TrimEnd('\0', ' ');
        var appName = Encoding.ASCII.GetString(bytes, 192, 128).TrimEnd('\0', ' ');

        var files = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var keys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        var parsedRecords = TryParseBinaryRecords(bytes, files, keys);

        if (!parsedRecords)
        {
            // Fallback for older or unrecognized binary layouts: regex-scrape paths and keys,
            // leaving ParsedRecords = false so the scanner treats external paths conservatively.
            // Unicode builds store UTF-16 strings, which can start on either byte, and older ANSI
            // builds store single-byte ones; all three decodings are searched.
            var texts = new[]
            {
                Encoding.Unicode.GetString(bytes),
                Encoding.Unicode.GetString(bytes, 1, bytes.Length - 1),
                Encoding.Latin1.GetString(bytes)
            };

            foreach (var text in texts)
            {
                foreach (Match match in PathPattern().Matches(text))
                {
                    var value = CleanTail(match.Value);

                    // Wildcards are delete patterns ("new_*"), not things that were installed.
                    if (value.Length > 3 && !value.Contains('*') && !value.Contains('?')) files.Add(value);
                }

                foreach (Match match in RegistryPattern().Matches(text))
                {
                    var value = CleanTail(match.Value);
                    if (value.Contains('\\') && !value.Contains('*')) keys.Add(value);
                }
            }
        }

        return new InnoSetupLog
        {
            AppId = string.IsNullOrWhiteSpace(appId) ? null : appId,
            AppName = string.IsNullOrWhiteSpace(appName) ? null : appName,
            Is64Bit = id.Contains("64-bit", StringComparison.OrdinalIgnoreCase),
            ParsedRecords = parsedRecords,
            Files = files.Order(StringComparer.OrdinalIgnoreCase).ToList(),
            RegistryKeys = keys.Order(StringComparer.OrdinalIgnoreCase).ToList()
        };
    }

    private static bool TryParseBinaryRecords(byte[] bytes, HashSet<string> files, HashSet<string> keys)
    {
        var span = bytes.AsSpan();
        var headerCrc = BinaryPrimitives.ReadUInt32LittleEndian(span.Slice(HeaderSize - 4, 4));
        if (headerCrc != ComputeCrc32(span[..(HeaderSize - 4)])) return false;

        var numRecs = BinaryPrimitives.ReadInt32LittleEndian(span.Slice(324, 4));
        var endOffset = BinaryPrimitives.ReadUInt32LittleEndian(span.Slice(328, 4));
        var flags = BinaryPrimitives.ReadInt32LittleEndian(span.Slice(332, 4));

        if (numRecs < 0 || endOffset < HeaderSize || endOffset > (uint)bytes.Length) return false;

        var checkRecCrcs = (flags & FlagDontCheckRecCrcs) == 0;
        var stream = new List<byte>((int)(endOffset - HeaderSize));
        var offset = HeaderSize;
        var end = (int)endOffset;

        while (offset < end)
        {
            if (end - offset < CrcHeaderSize) return false;

            var blockSize = BinaryPrimitives.ReadUInt32LittleEndian(span.Slice(offset, 4));
            var notSize = BinaryPrimitives.ReadUInt32LittleEndian(span.Slice(offset + 4, 4));
            var blockCrc = BinaryPrimitives.ReadUInt32LittleEndian(span.Slice(offset + 8, 4));
            offset += CrcHeaderSize;

            if (notSize != ~blockSize || blockSize > (uint)(end - offset)) return false;

            var block = span.Slice(offset, (int)blockSize);
            if (checkRecCrcs && blockCrc != ComputeCrc32(block)) return false;

            foreach (var b in block) stream.Add(b);
            offset += (int)blockSize;
        }

        var parsedFiles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var parsedKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        var payload = stream.ToArray().AsSpan();
        var pos = 0;

        for (var i = 0; i < numRecs; i++)
        {
            if (payload.Length - pos < RecordHeaderSize) return false;

            var typ = BinaryPrimitives.ReadUInt16LittleEndian(payload.Slice(pos, 2));
            var extraData = BinaryPrimitives.ReadInt32LittleEndian(payload.Slice(pos + 2, 4));
            var dataSize = BinaryPrimitives.ReadUInt32LittleEndian(payload.Slice(pos + 6, 4));
            pos += RecordHeaderSize;

            if (dataSize > (uint)(payload.Length - pos)) return false;

            var data = payload.Slice(pos, (int)dataSize);
            pos += (int)dataSize;

            switch (typ)
            {
                case UtDeleteFile:
                    if ((extraData & UtDeleteFileExistedBeforeInstall) != 0) break;
                    if (!TryReadFirstString(data, out var filePath)) return false;
                    AddCandidatePath(parsedFiles, filePath);
                    break;

                case UtDeleteDirOrFiles:
                    // Only directories created by Setup set IsDir without Extra or delete-pattern flags;
                    // [UninstallDelete] rules carry Extra and/or omit IsDir.
                    if ((extraData & UtDeleteDirOrFilesIsDir) == 0 ||
                        (extraData & (UtDeleteDirOrFilesExtra | UtDeleteDirOrFilesDeleteFiles | UtDeleteDirOrFilesDeleteSubdirsAlso)) != 0)
                        break;
                    if (!TryReadFirstString(data, out var dirPath)) return false;
                    AddCandidatePath(parsedFiles, dirPath);
                    break;

                case UtDeleteGroupOrItem:
                    if (!TryReadFirstString(data, out var path)) return false;
                    AddCandidatePath(parsedFiles, path);
                    break;

                case UtRegDeleteEntireKey:
                case UtRegClearValue:
                case UtRegDeleteKeyIfEmpty:
                case UtRegDeleteValue:
                    if (!TryReadFirstString(data, out var regKey)) return false;
                    var cleaned = CleanTail(regKey.TrimStart('\\'));
                    if (cleaned.Contains('\\') && !cleaned.Contains('*')) parsedKeys.Add(cleaned);
                    break;
            }
        }

        if (pos != payload.Length) return false;

        files.UnionWith(parsedFiles);
        keys.UnionWith(parsedKeys);
        return true;
    }

    private static void AddCandidatePath(HashSet<string> files, string raw)
    {
        var value = CleanTail(raw);
        if (value.Length > 3 && !value.Contains('*') && !value.Contains('?')) files.Add(value);
    }

    /// <summary>
    /// Reads the first Inno Setup length-prefixed string from a record payload.
    /// Returns false only if the payload is structurally malformed.
    /// </summary>
    private static bool TryReadFirstString(ReadOnlySpan<byte> data, out string value)
    {
        value = string.Empty;
        if (data.Length == 0) return true;

        var tag = data[0];
        if (tag == 0xFF) return true;

        var offset = 1;
        int byteLength;
        bool unicode;

        if (tag <= 0xFC)
        {
            byteLength = tag;
            unicode = false;
        }
        else if (tag == 0xFD)
        {
            if (data.Length - offset < 2) return false;
            byteLength = BinaryPrimitives.ReadUInt16LittleEndian(data.Slice(offset, 2));
            offset += 2;
            unicode = false;
        }
        else // 0xFE
        {
            if (data.Length - offset < 4) return false;
            var signedLength = BinaryPrimitives.ReadInt32LittleEndian(data.Slice(offset, 4));
            offset += 4;
            if (signedLength == int.MinValue) return false;

            if (signedLength < 0)
            {
                byteLength = -signedLength;
                if ((byteLength & 1) != 0) return false;
                unicode = true;
            }
            else
            {
                byteLength = signedLength;
                unicode = false;
            }
        }

        if (byteLength > data.Length - offset) return false;

        var slice = data.Slice(offset, byteLength);
        value = unicode ? Encoding.Unicode.GetString(slice) : Encoding.Latin1.GetString(slice);
        return true;
    }

    private static readonly uint[] Crc32Table = BuildCrc32Table();

    private static uint[] BuildCrc32Table()
    {
        var table = new uint[256];
        for (uint i = 0; i < 256; i++)
        {
            var c = i;
            for (var bit = 0; bit < 8; bit++)
                c = (c & 1) != 0 ? 0xEDB88320u ^ (c >> 1) : c >> 1;
            table[i] = c;
        }
        return table;
    }

    internal static uint ComputeCrc32(ReadOnlySpan<byte> data)
    {
        var crc = 0xFFFFFFFFu;
        foreach (var b in data)
            crc = Crc32Table[(crc ^ b) & 0xFF] ^ (crc >> 8);
        return ~crc;
    }

    private static string CleanTail(string value) => value.TrimEnd(' ', '.', '\\');
}
