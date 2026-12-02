using Uproot.Core;
using Xunit;

namespace Uproot.Core.Tests;

/// <summary>
/// Shortcuts and Start menu folders: Desktop and Quick Launch are searched for .lnk shortcuts
/// only, never for personal folders named after the program or its publisher; Inno Setup's
/// Icon Group is validated before claiming any Start menu folder.
/// </summary>
public sealed class ShortcutFolderTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "uproot-shortcut-tests", Guid.NewGuid().ToString("N"));

    private string ProgramFiles => Path.Combine(_root, "Program Files");
    private string Profile => Path.Combine(_root, "Users", "tester");
    private string Roaming => Path.Combine(Profile, "AppData", "Roaming");
    private string StartMenu => Path.Combine(Roaming, "Microsoft", "Windows", "Start Menu", "Programs");
    private string CommonStartMenu => Path.Combine(_root, "ProgramData", "Microsoft", "Windows", "Start Menu", "Programs");
    private string Desktop => Path.Combine(Profile, "Desktop");
    private string PublicDesktop => Path.Combine(_root, "Users", "Public", "Desktop");
    private string QuickLaunch => Path.Combine(Roaming, "Microsoft", "Internet Explorer", "Quick Launch");
    private string InstallFolder => Path.Combine(ProgramFiles, "Contoso", "Widget");

    public ShortcutFolderTests()
    {
        foreach (var folder in new[] { InstallFolder, StartMenu, CommonStartMenu, Desktop, PublicDesktop, QuickLaunch })
            Directory.CreateDirectory(folder);

        File.WriteAllText(Path.Combine(InstallFolder, "Widget.exe"), "stand-in");
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    private static void Touch(params string[] parts)
    {
        var path = Path.Combine(parts);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, "personal-file");
    }

    private LeftoverScanContext Context() => new()
    {
        Machine = new ProfileScope
        {
            StartMenuFolders = [CommonStartMenu],
            ShortcutFolders = [PublicDesktop]
        },
        Profiles =
        [
            new ProfileScope
            {
                Owner = "tester",
                ProfileRoot = Profile,
                StartMenuFolders = [StartMenu],
                ShortcutFolders = [Desktop, QuickLaunch]
            }
        ]
    };

    private LeftoverSafety Safety() => new(new SafetyRules
    {
        ProtectedFolders = [ProgramFiles, Profile, Roaming, StartMenu, CommonStartMenu, Desktop, PublicDesktop, QuickLaunch]
    }, []);

    private UninstallTarget Target(string? iconGroup = null)
    {
        var values = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (iconGroup is not null) values["Inno Setup: Icon Group"] = iconGroup;

        var program = new InstalledProgram
        {
            Key = RegistryLocation.CurrentUser(@"Software\Uproot.Tests\Uninstall\ContosoWidget"),
            DisplayName = "Contoso Widget",
            Publisher = "Contoso Ltd",
            InstallLocation = InstallFolder,
            Scope = ProgramScope.User,
            Values = values
        };

        return UninstallTarget.From(new UninstallerProfile { Program = program, InstallLocation = InstallFolder });
    }

    private LeftoverScanResult Scan(ScanMode mode, string? iconGroup = null) =>
        new LeftoverScanner(Context(), Safety()).Scan(Target(iconGroup), new LeftoverScanOptions { Mode = mode });

    private static LeftoverItem? Find(LeftoverScanResult result, string path) =>
        result.Items.FirstOrDefault(i => string.Equals(i.DisplayPath, path, StringComparison.OrdinalIgnoreCase));

    [Fact]
    public void Desktop_and_quick_launch_folders_named_after_the_program_are_never_offered()
    {
        // Personal directories on Desktop / Public Desktop / Quick Launch with matching names.
        Touch(Desktop, "Contoso Widget", "project.txt");
        Touch(Desktop, "Contoso", "notes.txt");
        Touch(PublicDesktop, "Contoso Widget", "shared.txt");
        Touch(QuickLaunch, "Contoso Widget", "pinned.txt");

        // Actual Start Menu folders with the same names.
        Touch(StartMenu, "Contoso Widget", "Widget.lnk");
        Touch(CommonStartMenu, "Contoso", "readme.txt");

        foreach (var mode in new[] { ScanMode.Safe, ScanMode.Moderate, ScanMode.Expert })
        {
            var result = Scan(mode, iconGroup: "Contoso Widget");

            Assert.Null(Find(result, Path.Combine(Desktop, "Contoso Widget")));
            Assert.Null(Find(result, Path.Combine(Desktop, "Contoso")));
            Assert.Null(Find(result, Path.Combine(PublicDesktop, "Contoso Widget")));
            Assert.Null(Find(result, Path.Combine(QuickLaunch, "Contoso Widget")));
        }

        // Start Menu folders are still found as expected.
        var safe = Scan(ScanMode.Safe, iconGroup: "Contoso Widget");
        Assert.Equal(LeftoverConfidence.Certain, Find(safe, Path.Combine(StartMenu, "Contoso Widget"))?.Confidence);

        var moderate = Scan(ScanMode.Moderate);
        Assert.Equal(LeftoverConfidence.Likely, Find(moderate, Path.Combine(StartMenu, "Contoso Widget"))?.Confidence);
        Assert.True(Find(moderate, Path.Combine(CommonStartMenu, "Contoso"))?.OnlyIfEmpty);
    }

    [Fact]
    public void Dead_shortcuts_on_desktop_and_quick_launch_are_still_found()
    {
        var desktopDeadLink = Path.Combine(Desktop, "Contoso Widget.lnk");
        var publicDesktopDeadLink = Path.Combine(PublicDesktop, "Contoso Widget Launcher.lnk");
        var quickLaunchDeadLink = Path.Combine(QuickLaunch, "Contoso Widget Help.lnk");

        File.WriteAllBytes(desktopDeadLink, UninstallerAnalyzerTests.Shortcut(Path.Combine(_root, "Gone", "widget.exe")));
        File.WriteAllBytes(publicDesktopDeadLink, UninstallerAnalyzerTests.Shortcut(Path.Combine(_root, "Gone", "launcher.exe")));
        File.WriteAllBytes(quickLaunchDeadLink, UninstallerAnalyzerTests.Shortcut(Path.Combine(_root, "Gone", "help.exe")));

        var moderate = Scan(ScanMode.Moderate);
        Assert.Equal(LeftoverConfidence.Likely, Find(moderate, desktopDeadLink)?.Confidence);
        Assert.Equal(LeftoverConfidence.Likely, Find(moderate, publicDesktopDeadLink)?.Confidence);
        Assert.Equal(LeftoverConfidence.Likely, Find(moderate, quickLaunchDeadLink)?.Confidence);
    }

    [Theory]
    [InlineData(null, null)]
    [InlineData("", null)]
    [InlineData("   ", null)]
    [InlineData("Tools", null)]
    [InlineData("Utilities", null)]
    [InlineData("Games", null)]
    [InlineData("Programs", null)]
    [InlineData("Microsoft", null)]
    [InlineData("a", null)]
    [InlineData("123", null)]
    [InlineData(".", null)]
    [InlineData("..", null)]
    [InlineData(@"Contoso\Widget", null)]
    [InlineData("Contoso/Widget", null)]
    [InlineData(@"..\Desktop", null)]
    [InlineData("Contoso Widget", "Contoso Widget")]
    [InlineData("  Blender  ", "Blender")]
    public void Inno_icon_group_rejects_generic_names_and_path_separators(string? raw, string? expected)
    {
        Assert.Equal(expected, LeftoverScanner.ValidIconGroup(raw));
    }

    [Fact]
    public void Generic_inno_icon_group_does_not_claim_a_start_menu_folder()
    {
        Touch(StartMenu, "Tools", "other.lnk");

        var result = Scan(ScanMode.Safe, iconGroup: "Tools");

        Assert.Null(Find(result, Path.Combine(StartMenu, "Tools")));
    }
}
