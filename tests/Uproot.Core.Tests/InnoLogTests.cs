using System.Buffers.Binary;
using System.Text;
using Uproot.Core;
using Xunit;

namespace Uproot.Core.Tests;

/// <summary>
/// Inno Setup uninstall log decoding and leftover scanning:
/// - Binary (b) logs are decoded by record opcode so [Run]/[UninstallRun] commands and pre-existing
///   files are not treated as files installed by the program.
/// - SharedDLLs reference counts are honoured in InnoLog just as in MsiFootprint.
/// - Fallback regex-scraped logs (unrecognized/unverified binary framing) never auto-select paths
///   outside the install folder as Certain/Safe.
/// </summary>
public sealed class InnoLogTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "uproot-inno-tests", Guid.NewGuid().ToString("N"));

    private string InstallFolder => Path.Combine(_root, "Program Files", "Contoso", "Widget");
    private string SharedFolder => Path.Combine(_root, "Common");
    private string ExternalFolder => Path.Combine(_root, "External");

    public InnoLogTests()
    {
        foreach (var dir in new[] { InstallFolder, SharedFolder, ExternalFolder })
            Directory.CreateDirectory(dir);
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    // ---- Binary Inno Setup (b) log builder ----------------------------------

    private const ushort UtRun = 0x80;
    private const ushort UtDeleteDirOrFiles = 0x81;
    private const ushort UtDeleteFile = 0x82;
    private const ushort UtDeleteGroupOrItem = 0x83;
    private const ushort UtRegDeleteEntireKey = 0x86;
    private const ushort UtRegDeleteValue = 0x89;
    private const ushort UtDecrementSharedCount = 0x8A;

    private const int UtDeleteFileExistedBeforeInstall = 0x01;
    private const int UtDeleteFileSharedFile = 0x08;

    private static byte[] EncodeUnicodeStrings(params string[] values)
    {
        var list = new List<byte>();
        foreach (var v in values)
        {
            var utf16 = Encoding.Unicode.GetBytes(v);
            list.Add(0xFE);
            list.AddRange(BitConverter.GetBytes(-utf16.Length));
            list.AddRange(utf16);
        }
        list.Add(0xFF);
        return [.. list];
    }

    private static byte[] EncodeAnsiStrings(params string[] values)
    {
        var list = new List<byte>();
        foreach (var v in values)
        {
            var ansi = Encoding.Latin1.GetBytes(v);
            if (ansi.Length <= 0xFC)
            {
                list.Add((byte)ansi.Length);
            }
            else
            {
                list.Add(0xFD);
                list.AddRange(BitConverter.GetBytes((ushort)ansi.Length));
            }
            list.AddRange(ansi);
        }
        list.Add(0xFF);
        return [.. list];
    }

    private static byte[] BuildRecord(ushort typ, int extraData, byte[] data)
    {
        var rec = new byte[10 + data.Length];
        BinaryPrimitives.WriteUInt16LittleEndian(rec.AsSpan(0, 2), typ);
        BinaryPrimitives.WriteInt32LittleEndian(rec.AsSpan(2, 4), extraData);
        BinaryPrimitives.WriteUInt32LittleEndian(rec.AsSpan(6, 4), (uint)data.Length);
        data.CopyTo(rec, 10);
        return rec;
    }

    private static byte[] BuildBinaryLog(
        string id,
        string appId,
        string appName,
        IReadOnlyList<byte[]> records,
        int chunkSize = 4096)
    {
        var payload = records.SelectMany(r => r).ToArray();
        var body = new List<byte>();

        for (var offset = 0; offset < payload.Length; offset += chunkSize)
        {
            var len = Math.Min(chunkSize, payload.Length - offset);
            var chunk = payload.AsSpan(offset, len);
            var crcHeader = new byte[12];
            BinaryPrimitives.WriteUInt32LittleEndian(crcHeader.AsSpan(0, 4), (uint)len);
            BinaryPrimitives.WriteUInt32LittleEndian(crcHeader.AsSpan(4, 4), ~(uint)len);
            BinaryPrimitives.WriteUInt32LittleEndian(crcHeader.AsSpan(8, 4), InnoSetupLog.ComputeCrc32(chunk));
            body.AddRange(crcHeader);
            body.AddRange(chunk.ToArray());
        }

        var header = new byte[448];
        Encoding.ASCII.GetBytes(id).CopyTo(header, 0);
        Encoding.ASCII.GetBytes(appId).CopyTo(header, 64);
        Encoding.ASCII.GetBytes(appName).CopyTo(header, 192);
        BinaryPrimitives.WriteInt32LittleEndian(header.AsSpan(320, 4), 1047);
        BinaryPrimitives.WriteInt32LittleEndian(header.AsSpan(324, 4), records.Count);
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(328, 4), (uint)(448 + body.Count));
        BinaryPrimitives.WriteInt32LittleEndian(header.AsSpan(332, 4), 0);
        var headerCrc = InnoSetupLog.ComputeCrc32(header.AsSpan(0, 444));
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(444, 4), headerCrc);

        return [.. header, .. body];
    }

    // ---- Parser tests -------------------------------------------------------

    [Fact]
    public void Binary_inno_log_decodes_only_file_installation_records_and_ignores_run_and_preexisting_entries()
    {
        var records = new[]
        {
            BuildRecord(UtDeleteFile, 0, EncodeUnicodeStrings(@"C:\Program Files\Contoso\Widget\Widget.exe")),
            BuildRecord(UtDeleteFile, UtDeleteFileSharedFile, EncodeUnicodeStrings(@"C:\Common\shared.dll")),
            BuildRecord(UtDeleteFile, UtDeleteFileExistedBeforeInstall, EncodeUnicodeStrings(@"C:\Windows\System32\preexisting.dll")),
            BuildRecord(UtDeleteDirOrFiles, 0x02, EncodeAnsiStrings(@"C:\ProgramData\Contoso\Widget")),
            BuildRecord(UtDeleteDirOrFiles, 0x04, EncodeUnicodeStrings(@"C:\Program Files\Contoso\Widget\*.tmp")),
            BuildRecord(UtDeleteGroupOrItem, 0, EncodeUnicodeStrings(@"C:\ProgramData\Microsoft\Windows\Start Menu\Programs\Contoso\Widget.lnk")),
            BuildRecord(UtRun, 0, EncodeUnicodeStrings(@"C:\Program Files\ThirdParty\vc_redist.x64.exe", "/quiet")),
            BuildRecord(UtDecrementSharedCount, 0, EncodeUnicodeStrings(@"C:\Common\only-decremented.dll")),
            BuildRecord(UtRegDeleteEntireKey, 0, EncodeUnicodeStrings(@"Software\Contoso\Widget")),
            BuildRecord(UtRegDeleteValue, 0, EncodeAnsiStrings(@"Software\Contoso\Shared", "Installed"))
        };

        // Use a small chunk size so records span multiple CRC blocks.
        var bytes = BuildBinaryLog("Inno Setup Uninstall Log (b) 64-bit", "{CONTOSO-APP}", "Contoso Widget", records, chunkSize: 64);

        var log = InnoSetupLog.Parse(bytes);

        Assert.NotNull(log);
        Assert.True(log.ParsedRecords);
        Assert.True(log.Is64Bit);
        Assert.Equal("{CONTOSO-APP}", log.AppId);
        Assert.Equal("Contoso Widget", log.AppName);

        Assert.Contains(@"C:\Program Files\Contoso\Widget\Widget.exe", log.Files);
        Assert.Contains(@"C:\Common\shared.dll", log.Files);
        Assert.Contains(@"C:\ProgramData\Contoso\Widget", log.Files);
        Assert.Contains(@"C:\ProgramData\Microsoft\Windows\Start Menu\Programs\Contoso\Widget.lnk", log.Files);

        // [Run] targets, pre-existing files, wildcards, and utDecrementSharedCount are excluded.
        Assert.DoesNotContain(@"C:\Program Files\ThirdParty\vc_redist.x64.exe", log.Files);
        Assert.DoesNotContain(@"C:\Windows\System32\preexisting.dll", log.Files);
        Assert.DoesNotContain(log.Files, f => f.Contains('*'));
        Assert.DoesNotContain(@"C:\Common\only-decremented.dll", log.Files);

        Assert.Contains(@"Software\Contoso\Widget", log.RegistryKeys);
        Assert.Contains(@"Software\Contoso\Shared", log.RegistryKeys);
    }

    [Fact]
    public void Binary_inno_log_excludes_uninstall_delete_patterns_even_without_wildcards()
    {
        const int utDeleteDirOrFilesExtra = 0x01;
        const int utDeleteDirOrFilesIsDir = 0x02;
        const int utDeleteDirOrFilesDeleteFiles = 0x04;
        const int utDeleteDirOrFilesDeleteSubdirsAlso = 0x08;
        const int utDeleteDirOrFilesIs64Bit = 0x20;

        var setupDir = Path.Combine(ExternalFolder, "CreatedBySetup");
        var setupDir64 = Path.Combine(ExternalFolder, "CreatedBySetup64");
        var deleteFileTarget = Path.Combine(ExternalFolder, "user-note.txt");
        var deleteTreeTarget = Path.Combine(ExternalFolder, "UserCache");
        var deleteDirIfEmptyTarget = Path.Combine(ExternalFolder, "SharedEmpty");
        var deleteWithoutIsDir = Path.Combine(ExternalFolder, "plain-pattern.log");

        Directory.CreateDirectory(setupDir);
        Directory.CreateDirectory(setupDir64);
        File.WriteAllText(deleteFileTarget, "keep");
        Directory.CreateDirectory(deleteTreeTarget);
        Directory.CreateDirectory(deleteDirIfEmptyTarget);
        File.WriteAllText(deleteWithoutIsDir, "keep");

        var records = new[]
        {
            BuildRecord(UtDeleteDirOrFiles, utDeleteDirOrFilesIsDir, EncodeUnicodeStrings(setupDir)),
            BuildRecord(UtDeleteDirOrFiles, utDeleteDirOrFilesIsDir | utDeleteDirOrFilesIs64Bit, EncodeUnicodeStrings(setupDir64)),
            BuildRecord(UtDeleteDirOrFiles, utDeleteDirOrFilesExtra | utDeleteDirOrFilesDeleteFiles, EncodeUnicodeStrings(deleteFileTarget)),
            BuildRecord(UtDeleteDirOrFiles, utDeleteDirOrFilesExtra | utDeleteDirOrFilesDeleteFiles | utDeleteDirOrFilesDeleteSubdirsAlso, EncodeUnicodeStrings(deleteTreeTarget)),
            BuildRecord(UtDeleteDirOrFiles, utDeleteDirOrFilesExtra | utDeleteDirOrFilesIsDir, EncodeUnicodeStrings(deleteDirIfEmptyTarget)),
            BuildRecord(UtDeleteDirOrFiles, utDeleteDirOrFilesDeleteFiles, EncodeUnicodeStrings(deleteWithoutIsDir))
        };

        var bytes = BuildBinaryLog("Inno Setup Uninstall Log (b) 64-bit", "{CONTOSO-APP}", "Contoso Widget", records);
        var log = InnoSetupLog.Parse(bytes);

        Assert.NotNull(log);
        Assert.True(log.ParsedRecords);
        Assert.Contains(setupDir, log.Files);
        Assert.Contains(setupDir64, log.Files);
        Assert.DoesNotContain(deleteFileTarget, log.Files);
        Assert.DoesNotContain(deleteTreeTarget, log.Files);
        Assert.DoesNotContain(deleteDirIfEmptyTarget, log.Files);
        Assert.DoesNotContain(deleteWithoutIsDir, log.Files);

        var scan = ScanInno(log, ScanMode.Safe);
        Assert.Contains(scan.Items, i => PathRules.SamePath(i.Path, setupDir));
        Assert.Contains(scan.Items, i => PathRules.SamePath(i.Path, setupDir64));
        Assert.DoesNotContain(scan.Items, i => PathRules.SamePath(i.Path, deleteFileTarget));
        Assert.DoesNotContain(scan.Items, i => PathRules.SamePath(i.Path, deleteTreeTarget));
        Assert.DoesNotContain(scan.Items, i => PathRules.SamePath(i.Path, deleteDirIfEmptyTarget));
        Assert.DoesNotContain(scan.Items, i => PathRules.SamePath(i.Path, deleteWithoutIsDir));
    }

    [Fact]
    public void Unframed_or_corrupt_inno_log_falls_back_to_regex_with_ParsedRecords_false()
    {
        var header = new byte[448];
        Encoding.ASCII.GetBytes("Inno Setup Uninstall Log (b)").CopyTo(header, 0);
        Encoding.ASCII.GetBytes("Contoso_is1").CopyTo(header, 64);
        Encoding.ASCII.GetBytes("Contoso Widget").CopyTo(header, 192);

        var rawBody = Encoding.Unicode.GetBytes(@"C:\External\helper.exe" + "\0");
        var bytes = (byte[])[.. header, .. rawBody];

        var log = InnoSetupLog.Parse(bytes);

        Assert.NotNull(log);
        Assert.False(log.ParsedRecords);
        Assert.Contains(@"C:\External\helper.exe", log.Files);
    }

    // ---- Scanner tests (SharedDLLs & fallback confidence) -------------------

    private LeftoverScanResult ScanInno(
        InnoSetupLog inno,
        ScanMode mode,
        IReadOnlyDictionary<string, int>? sharedDlls = null,
        bool programStillInstalled = false)
    {
        var program = new InstalledProgram
        {
            Key = RegistryLocation.CurrentUser(@"Software\Uproot.Tests\Uninstall\ContosoWidget"),
            DisplayName = "Contoso Widget",
            Publisher = "Contoso Ltd",
            InstallLocation = InstallFolder,
            Scope = ProgramScope.User
        };

        var target = UninstallTarget.From(new UninstallerProfile
        {
            Program = program,
            InstallLocation = InstallFolder,
            Inno = inno
        });

        var context = new LeftoverScanContext
        {
            Machine = new ProfileScope(),
            SharedDllCounts = sharedDlls ?? new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase)
        };

        var safety = new LeftoverSafety(new SafetyRules
        {
            ProtectedFolders = [Path.Combine(_root, "Program Files"), SharedFolder, ExternalFolder]
        }, []);

        return new LeftoverScanner(context, safety).Scan(target, new LeftoverScanOptions
        {
            Mode = mode,
            ProgramStillInstalled = programStillInstalled
        });
    }

    [Fact]
    public void InnoLog_excludes_shared_dlls_still_counted_for_other_programs()
    {
        var sharedFile = Path.Combine(SharedFolder, "shared.dll");
        var exclusiveFile = Path.Combine(ExternalFolder, "widget-plugin.dll");
        File.WriteAllText(sharedFile, "shared");
        File.WriteAllText(exclusiveFile, "exclusive");

        var log = new InnoSetupLog
        {
            AppName = "Contoso Widget",
            ParsedRecords = true,
            Files = [sharedFile, exclusiveFile]
        };

        var sharedCounts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase)
        {
            [PathRules.Normalize(sharedFile)!] = 1
        };

        // After uninstall (ownUses = 0): refcount 1 means another program still needs sharedFile.
        var afterUninstall = ScanInno(log, ScanMode.Safe, sharedCounts, programStillInstalled: false);

        Assert.DoesNotContain(afterUninstall.Items, i => PathRules.SamePath(i.Path, sharedFile));
        Assert.Contains(afterUninstall.Notes, n => n.Contains("SharedDLLs", StringComparison.Ordinal));

        var exclusiveItem = Assert.Single(afterUninstall.Items, i => PathRules.SamePath(i.Path, exclusiveFile));
        Assert.Equal(LeftoverConfidence.Certain, exclusiveItem.Confidence);
        Assert.Equal(ScanMode.Safe, exclusiveItem.Mode);
        Assert.True(exclusiveItem.Recommended);

        // While still installed (ownUses = 1): refcount 1 is only this program's own reference,
        // whereas refcount 2 means another program also holds a reference and must be kept.
        var stillInstalledCount1 = ScanInno(log, ScanMode.Safe, sharedCounts, programStillInstalled: true);
        Assert.Contains(stillInstalledCount1.Items, i => PathRules.SamePath(i.Path, sharedFile));

        sharedCounts[PathRules.Normalize(sharedFile)!] = 2;
        var stillInstalledCount2 = ScanInno(log, ScanMode.Safe, sharedCounts, programStillInstalled: true);
        Assert.DoesNotContain(stillInstalledCount2.Items, i => PathRules.SamePath(i.Path, sharedFile));
        Assert.Contains(stillInstalledCount2.Notes, n => n.Contains("SharedDLLs", StringComparison.Ordinal));
    }

    [Fact]
    public void InnoLog_downgrades_regex_scraped_external_paths_so_they_are_not_auto_selected()
    {
        var scrapedFile = Path.Combine(ExternalFolder, "thirdparty-runner.exe");
        var scrapedDir = Path.Combine(ExternalFolder, "ScrapedDir");
        var sharedFile = Path.Combine(SharedFolder, "shared.dll");
        File.WriteAllText(scrapedFile, "exe");
        Directory.CreateDirectory(scrapedDir);
        File.WriteAllText(sharedFile, "shared");

        var log = new InnoSetupLog
        {
            AppName = "Contoso Widget",
            ParsedRecords = false,
            Files = [scrapedFile, scrapedDir, sharedFile]
        };

        var sharedCounts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase)
        {
            [PathRules.Normalize(sharedFile)!] = 1
        };

        // Safe mode must not offer unverified regex-scraped paths outside InstallLocation.
        var safe = ScanInno(log, ScanMode.Safe, sharedCounts);
        Assert.DoesNotContain(safe.Items, i => PathRules.SamePath(i.Path, scrapedFile));
        Assert.DoesNotContain(safe.Items, i => PathRules.SamePath(i.Path, scrapedDir));
        Assert.DoesNotContain(safe.Items, i => PathRules.SamePath(i.Path, sharedFile));

        // Moderate mode lists them as Possible (never Recommended/auto-selected) and still honors SharedDLLs.
        var moderate = ScanInno(log, ScanMode.Moderate, sharedCounts);
        Assert.DoesNotContain(moderate.Items, i => PathRules.SamePath(i.Path, sharedFile));

        var fileItem = Assert.Single(moderate.Items, i => PathRules.SamePath(i.Path, scrapedFile));
        Assert.Equal(LeftoverConfidence.Possible, fileItem.Confidence);
        Assert.Equal(ScanMode.Moderate, fileItem.Mode);
        Assert.False(fileItem.Recommended);

        var dirItem = Assert.Single(moderate.Items, i => PathRules.SamePath(i.Path, scrapedDir));
        Assert.Equal(LeftoverConfidence.Possible, dirItem.Confidence);
        Assert.True(dirItem.OnlyIfEmpty);
        Assert.False(dirItem.Recommended);
    }
}
