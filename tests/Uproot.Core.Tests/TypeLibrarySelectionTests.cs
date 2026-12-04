using Uproot.Core;
using Xunit;
using TypeLibLocale = Uproot.Core.LeftoverScanner.TypeLibLocale;
using TypeLibPlatform = Uproot.Core.LeftoverScanner.TypeLibPlatform;
using TypeLibVersion = Uproot.Core.LeftoverScanner.TypeLibVersion;

namespace Uproot.Core.Tests;

/// <summary>
/// TypeLib key selection: the entire TypeLib\{GUID} key is offered only when every version, locale,
/// and architecture beneath it belongs to the program; otherwise only the specific version, locale,
/// or win32/win64 subkey pointing into the program is offered.
/// </summary>
public sealed class TypeLibrarySelectionTests
{
    private const string Ours = @"C:\Program Files (x86)\Contoso\Widget\widget.tlb";
    private const string Ours64 = @"C:\Program Files (x86)\Contoso\Widget\widget64.tlb";
    private const string OtherCopy = @"C:\Program Files\Contoso\Widget\widget.tlb";
    private const string OtherProgram = @"C:\Program Files\OtherApp\shared.tlb";

    private static readonly RegistryLocation Library =
        RegistryLocation.Machine(@"SOFTWARE\Classes\TypeLib\{11111111-2222-3333-4444-555555555555}");

    private static bool PointsIntoOurs(string? path) =>
        path is not null && path.StartsWith(@"C:\Program Files (x86)\Contoso\Widget\", StringComparison.OrdinalIgnoreCase);

    [Fact]
    public void Single_version_and_platform_pointing_into_program_offers_entire_typelib_key()
    {
        var versions = new[]
        {
            new TypeLibVersion("1.0", [new TypeLibLocale("0", [new TypeLibPlatform("win32", Ours)])])
        };

        var removals = LeftoverScanner.SelectTypeLibraryRemovals(Library, versions, PointsIntoOurs);

        Assert.Equal([Library], removals);
    }

    [Fact]
    public void Both_architectures_pointing_into_program_offers_entire_typelib_key()
    {
        var versions = new[]
        {
            new TypeLibVersion("1.0",
            [
                new TypeLibLocale("0",
                [
                    new TypeLibPlatform("win32", Ours),
                    new TypeLibPlatform("win64", Ours64)
                ])
            ])
        };

        var removals = LeftoverScanner.SelectTypeLibraryRemovals(Library, versions, PointsIntoOurs);

        Assert.Equal([Library], removals);
    }

    [Fact]
    public void Shared_version_with_other_architecture_offers_only_this_programs_platform_subkey()
    {
        var versions = new[]
        {
            new TypeLibVersion("1.0",
            [
                new TypeLibLocale("0",
                [
                    new TypeLibPlatform("win32", Ours),
                    new TypeLibPlatform("win64", OtherCopy)
                ])
            ])
        };

        var removals = LeftoverScanner.SelectTypeLibraryRemovals(Library, versions, PointsIntoOurs);

        Assert.Equal([Library.Child(@"1.0\0\win32")], removals);
    }

    [Fact]
    public void Shared_typelib_with_another_version_offers_only_this_programs_version_subkey()
    {
        var versions = new[]
        {
            new TypeLibVersion("1.0", [new TypeLibLocale("0", [new TypeLibPlatform("win32", Ours)])]),
            new TypeLibVersion("2.0", [new TypeLibLocale("0", [new TypeLibPlatform("win32", OtherProgram)])])
        };

        var removals = LeftoverScanner.SelectTypeLibraryRemovals(Library, versions, PointsIntoOurs);

        Assert.Equal([Library.Child("1.0")], removals);
    }

    [Fact]
    public void Shared_version_with_multiple_locales_offers_only_this_programs_locale_subkey()
    {
        var versions = new[]
        {
            new TypeLibVersion("1.0",
            [
                new TypeLibLocale("0", [new TypeLibPlatform("win32", Ours)]),
                new TypeLibLocale("409", [new TypeLibPlatform("win32", OtherProgram)])
            ])
        };

        var removals = LeftoverScanner.SelectTypeLibraryRemovals(Library, versions, PointsIntoOurs);

        Assert.Equal([Library.Child(@"1.0\0")], removals);
    }

    [Fact]
    public void Mixed_versions_and_architectures_narrow_each_branch_independently()
    {
        var versions = new[]
        {
            new TypeLibVersion("1.0",
            [
                new TypeLibLocale("0",
                [
                    new TypeLibPlatform("win32", Ours),
                    new TypeLibPlatform("win64", OtherCopy)
                ])
            ]),
            new TypeLibVersion("2.0",
            [
                new TypeLibLocale("0",
                [
                    new TypeLibPlatform("win64", Ours64)
                ])
            ])
        };

        var removals = LeftoverScanner.SelectTypeLibraryRemovals(Library, versions, PointsIntoOurs);

        Assert.Equal([Library.Child(@"1.0\0\win32"), Library.Child("2.0")], removals);
    }

    [Fact]
    public void Empty_or_unowned_sibling_version_or_platform_prevents_deleting_parent_key()
    {
        // Sibling version with no platform paths prevents deleting TypeLib\{GUID}.
        var withEmptyVersion = new[]
        {
            new TypeLibVersion("1.0", [new TypeLibLocale("0", [new TypeLibPlatform("win32", Ours)])]),
            new TypeLibVersion("2.0", [])
        };
        Assert.Equal([Library.Child("1.0")], LeftoverScanner.SelectTypeLibraryRemovals(Library, withEmptyVersion, PointsIntoOurs));

        // Sibling unknown platform subkey under the same locale prevents deleting the locale key.
        var withUnknownPlatform = new[]
        {
            new TypeLibVersion("1.0",
            [
                new TypeLibLocale("0",
                [
                    new TypeLibPlatform("win32", Ours),
                    new TypeLibPlatform("win16", Ours)
                ])
            ])
        };
        Assert.Equal([Library.Child(@"1.0\0\win32")], LeftoverScanner.SelectTypeLibraryRemovals(Library, withUnknownPlatform, PointsIntoOurs));

        // Null/unreadable path on win64 prevents deleting locale/version/GUID.
        var withUnreadableSibling = new[]
        {
            new TypeLibVersion("1.0",
            [
                new TypeLibLocale("0",
                [
                    new TypeLibPlatform("win32", Ours),
                    new TypeLibPlatform("win64", null)
                ])
            ])
        };
        Assert.Equal([Library.Child(@"1.0\0\win32")], LeftoverScanner.SelectTypeLibraryRemovals(Library, withUnreadableSibling, PointsIntoOurs));
    }

    [Fact]
    public void TypeLib_with_no_paths_pointing_into_program_offers_nothing()
    {
        var versions = new[]
        {
            new TypeLibVersion("1.0", [new TypeLibLocale("0", [new TypeLibPlatform("win32", OtherProgram)])])
        };

        Assert.Empty(LeftoverScanner.SelectTypeLibraryRemovals(Library, versions, PointsIntoOurs));
        Assert.Empty(LeftoverScanner.SelectTypeLibraryRemovals(Library, [], PointsIntoOurs));
    }
}
