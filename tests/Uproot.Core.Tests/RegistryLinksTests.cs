using Microsoft.Win32;
using Uproot.Core;
using Xunit;
using KeyProbe = Uproot.Core.RegistryLinks.KeyProbe;
using ProbeKind = Uproot.Core.RegistryLinks.ProbeKind;

namespace Uproot.Core.Tests;

/// <summary>
/// Registry link detection: Windows' built-in system symlinks (CurrentControlSet, WOW6432Node\Classes,
/// and per-user Software\Classes) are allowed when verified to point to their expected system targets,
/// while tampered links, unreadable non-system keys, and user-created links remain refused.
/// </summary>
public class RegistryLinksTests
{
    private const string CurrentSid = "S-1-5-21-3623811015-3361044348-30300820-1001";
    private const string OtherSid = "S-1-5-21-3623811015-3361044348-30300820-1002";

    [Theory]
    [InlineData(@"\Registry\Machine\SYSTEM\ControlSet001", true)]
    [InlineData(@"\REGISTRY\MACHINE\SYSTEM\ControlSet002", true)]
    [InlineData(@"\Registry\Machine\SYSTEM\ControlSet999", true)]
    [InlineData(@"\Registry\Machine\SYSTEM\ControlSet01", false)]
    [InlineData(@"\Registry\Machine\SYSTEM\ControlSet0001", false)]
    [InlineData(@"\Registry\Machine\SYSTEM\ControlSetABC", false)]
    [InlineData(@"\Registry\Machine\SYSTEM\ControlSet001\Services", false)]
    [InlineData(@"\Registry\Machine\SOFTWARE\Evil", false)]
    [InlineData("", false)]
    [InlineData(null, false)]
    public void Built_in_CurrentControlSet_link_allows_only_ControlSetNNN_targets(string? target, bool allowed)
    {
        Assert.Equal(allowed, RegistryLinks.IsAllowedSystemLinkTarget(
            RegistryHive.LocalMachine, @"SYSTEM\CurrentControlSet", target, currentUserSid: null));
    }

    [Theory]
    [InlineData(@"\Registry\Machine\SOFTWARE\Classes", true)]
    [InlineData(@"\REGISTRY\MACHINE\SOFTWARE\Classes\Wow6432Node", true)]
    [InlineData(@"\Registry\Machine\SOFTWARE\Classes\CLSID", false)]
    [InlineData(@"\Registry\Machine\SOFTWARE\Evil", false)]
    [InlineData(@"\Registry\User\S-1-5-21-1-2-3-1001_Classes", false)]
    [InlineData(null, false)]
    public void Built_in_WOW6432Node_Classes_link_allows_only_machine_Classes_targets(string? target, bool allowed)
    {
        Assert.Equal(allowed, RegistryLinks.IsAllowedSystemLinkTarget(
            RegistryHive.LocalMachine, @"SOFTWARE\WOW6432Node\Classes", target, currentUserSid: null));
    }

    [Fact]
    public void Built_in_per_user_Classes_links_verify_the_matching_SID_target()
    {
        Assert.True(RegistryLinks.IsAllowedSystemLinkTarget(
            RegistryHive.CurrentUser, @"Software\Classes", $@"\Registry\User\{CurrentSid}_Classes", CurrentSid));

        Assert.False(RegistryLinks.IsAllowedSystemLinkTarget(
            RegistryHive.CurrentUser, @"Software\Classes", $@"\Registry\User\{OtherSid}_Classes", CurrentSid));

        Assert.False(RegistryLinks.IsAllowedSystemLinkTarget(
            RegistryHive.CurrentUser, @"Software\Classes", $@"\Registry\User\{CurrentSid}_Classes", currentUserSid: null));

        Assert.False(RegistryLinks.IsAllowedSystemLinkTarget(
            RegistryHive.CurrentUser, @"Software\Classes", @"\Registry\Machine\SOFTWARE\Classes", CurrentSid));

        Assert.True(RegistryLinks.IsAllowedSystemLinkTarget(
            RegistryHive.Users, $@"{CurrentSid}\Software\Classes", $@"\REGISTRY\USER\{CurrentSid}_Classes", currentUserSid: null));

        Assert.False(RegistryLinks.IsAllowedSystemLinkTarget(
            RegistryHive.Users, $@"{CurrentSid}\Software\Classes", $@"\Registry\User\{OtherSid}_Classes", currentUserSid: null));

        // Non-SID hives under HKU (mounted offline hives, .DEFAULT, _Classes hives) are not allowlisted.
        Assert.False(RegistryLinks.IsBuiltInClassesLink(RegistryHive.Users, @".DEFAULT\Software\Classes"));
        Assert.False(RegistryLinks.IsBuiltInClassesLink(RegistryHive.Users, $@"Uproot_{CurrentSid}\Software\Classes"));
        Assert.False(RegistryLinks.IsBuiltInClassesLink(RegistryHive.Users, $@"{CurrentSid}_Classes\Software\Classes"));
    }

    [Fact]
    public void Ancestor_walk_allows_verified_system_links_for_services_PATH_event_log_and_Classes()
    {
        KeyProbe Probe(RegistryHive hive, string subKey) => (hive, subKey.ToUpperInvariant()) switch
        {
            (RegistryHive.LocalMachine, @"SYSTEM\CURRENTCONTROLSET") =>
                new KeyProbe(ProbeKind.SymbolicLink, @"\Registry\Machine\SYSTEM\ControlSet001"),
            (RegistryHive.LocalMachine, @"SYSTEM\CURRENTCONTROLSET\SERVICES\CONTOSOSVC") =>
                new KeyProbe(ProbeKind.NotFound),
            (RegistryHive.LocalMachine, @"SOFTWARE\WOW6432NODE\CLASSES") =>
                new KeyProbe(ProbeKind.SymbolicLink, @"\REGISTRY\MACHINE\SOFTWARE\Classes\Wow6432Node"),
            (RegistryHive.CurrentUser, @"SOFTWARE\CLASSES") =>
                new KeyProbe(ProbeKind.AccessDenied),
            (RegistryHive.Users, var s) when s.Equals($@"{CurrentSid}\SOFTWARE\CLASSES", StringComparison.OrdinalIgnoreCase) =>
                new KeyProbe(ProbeKind.SymbolicLink, $@"\Registry\User\{CurrentSid}_Classes"),
            (RegistryHive.Users, var s) when s.Equals($@"{OtherSid}\SOFTWARE\CLASSES", StringComparison.OrdinalIgnoreCase) =>
                new KeyProbe(ProbeKind.AccessDenied),
            _ => new KeyProbe(ProbeKind.RegularKey)
        };

        bool CanOpen(RegistryHive hive, string subKey) => true;

        // 1. Restoring a deleted Windows service under HKLM\SYSTEM\CurrentControlSet\Services\<name>.
        Assert.False(RegistryLinks.HasDisallowedAncestorLink(
            RegistryLocation.Machine(@"SYSTEM\CurrentControlSet\Services\ContosoSvc"),
            Probe, CanOpen, () => CurrentSid, out var serviceExists));
        Assert.False(serviceExists);

        // 2. Removing or restoring machine PATH under HKLM\SYSTEM\CurrentControlSet\Control\Session Manager\Environment.
        Assert.False(RegistryLinks.HasDisallowedAncestorLink(
            LeftoverSafety.MachineEnvironmentKey,
            Probe, CanOpen, () => CurrentSid, out var envExists));
        Assert.True(envExists);

        // 3. Removing or restoring an Event Log source under HKLM\SYSTEM\CurrentControlSet\Services\EventLog.
        Assert.False(RegistryLinks.HasDisallowedAncestorLink(
            RegistryLocation.Machine(@"SYSTEM\CurrentControlSet\Services\EventLog\Application\ContosoWidget"),
            Probe, CanOpen, () => CurrentSid, out var eventLogExists));
        Assert.True(eventLogExists);

        // 4. Removing or restoring per-user Classes / MuiCache under HKCU\Software\Classes (AccessDenied on OPEN_LINK).
        Assert.False(RegistryLinks.HasDisallowedAncestorLink(
            RegistryLocation.CurrentUser(@"Software\Classes\Local Settings\Software\Microsoft\Windows\Shell\MuiCache"),
            Probe, CanOpen, () => CurrentSid, out var classesExists));
        Assert.True(classesExists);

        // 5. HKU\<SID>\Software\Classes both when readable as REG_LINK and when kernel-link AccessDenied.
        Assert.False(RegistryLinks.HasDisallowedAncestorLink(
            RegistryLocation.Users($@"{CurrentSid}\Software\Classes\Contoso.Widget"),
            Probe, CanOpen, () => CurrentSid, out _));
        Assert.False(RegistryLinks.HasDisallowedAncestorLink(
            RegistryLocation.Users($@"{OtherSid}\Software\Classes\Contoso.Widget"),
            Probe, CanOpen, () => CurrentSid, out _));

        // 6. HKLM\SOFTWARE\WOW6432Node\Classes\CLSID\...
        Assert.False(RegistryLinks.HasDisallowedAncestorLink(
            RegistryLocation.Machine(@"SOFTWARE\WOW6432Node\Classes\CLSID\{11111111-1111-1111-1111-111111111111}"),
            Probe, CanOpen, () => CurrentSid, out _));
    }

    [Fact]
    public void Ancestor_walk_refuses_tampered_system_links_unreadable_Classes_and_user_links()
    {
        // Tampered CurrentControlSet target is refused.
        Assert.True(RegistryLinks.HasDisallowedAncestorLink(
            LeftoverSafety.MachineEnvironmentKey,
            (_, subKey) => subKey.Equals(@"SYSTEM\CurrentControlSet", StringComparison.OrdinalIgnoreCase)
                ? new KeyProbe(ProbeKind.SymbolicLink, @"\Registry\Machine\SOFTWARE\Evil")
                : new KeyProbe(ProbeKind.RegularKey),
            (_, _) => true, () => CurrentSid, out _));

        // AccessDenied on CurrentControlSet (not a Classes kernel link) is refused.
        Assert.True(RegistryLinks.HasDisallowedAncestorLink(
            LeftoverSafety.MachineEnvironmentKey,
            (_, subKey) => subKey.Equals(@"SYSTEM\CurrentControlSet", StringComparison.OrdinalIgnoreCase)
                ? new KeyProbe(ProbeKind.AccessDenied)
                : new KeyProbe(ProbeKind.RegularKey),
            (_, _) => true, () => CurrentSid, out _));

        // AccessDenied on HKCU\Software\Classes when it cannot even be opened normally is refused.
        Assert.True(RegistryLinks.HasDisallowedAncestorLink(
            RegistryLocation.CurrentUser(@"Software\Classes\Contoso.Widget"),
            (_, subKey) => subKey.Equals(@"Software\Classes", StringComparison.OrdinalIgnoreCase)
                ? new KeyProbe(ProbeKind.AccessDenied)
                : new KeyProbe(ProbeKind.RegularKey),
            (_, _) => false, () => CurrentSid, out _));

        // A user-created symlink below HKCU\Software\Classes is still refused.
        Assert.True(RegistryLinks.HasDisallowedAncestorLink(
            RegistryLocation.CurrentUser(@"Software\Classes\Contoso\EvilLink\Sub"),
            (_, subKey) => subKey.ToUpperInvariant() switch
            {
                @"SOFTWARE\CLASSES" => new KeyProbe(ProbeKind.AccessDenied),
                @"SOFTWARE\CLASSES\CONTOSO\EVILLINK" => new KeyProbe(ProbeKind.SymbolicLink, @"\Registry\Machine\SOFTWARE\Target"),
                _ => new KeyProbe(ProbeKind.RegularKey)
            },
            (_, _) => true, () => CurrentSid, out _));

        // A symlink placed at a service key below CurrentControlSet is still refused.
        Assert.True(RegistryLinks.HasDisallowedAncestorLink(
            RegistryLocation.Machine(@"SYSTEM\CurrentControlSet\Services\EvilSvc"),
            (_, subKey) => subKey.ToUpperInvariant() switch
            {
                @"SYSTEM\CURRENTCONTROLSET" => new KeyProbe(ProbeKind.SymbolicLink, @"\Registry\Machine\SYSTEM\ControlSet001"),
                @"SYSTEM\CURRENTCONTROLSET\SERVICES\EVILSVC" => new KeyProbe(ProbeKind.SymbolicLink, @"\Registry\Machine\SYSTEM\ControlSet001\Services\WinDefend"),
                _ => new KeyProbe(ProbeKind.RegularKey)
            },
            (_, _) => true, () => CurrentSid, out _));

        // AccessDenied on an arbitrary key is refused.
        Assert.True(RegistryLinks.HasDisallowedAncestorLink(
            RegistryLocation.CurrentUser(@"Software\Locked\Child"),
            (_, subKey) => subKey.Equals(@"Software\Locked", StringComparison.OrdinalIgnoreCase)
                ? new KeyProbe(ProbeKind.AccessDenied)
                : new KeyProbe(ProbeKind.RegularKey),
            (_, _) => true, () => CurrentSid, out _));
    }
}
