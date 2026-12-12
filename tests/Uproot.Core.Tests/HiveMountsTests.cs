using Uproot.Core;
using Xunit;

namespace Uproot.Core.Tests;

/// <summary>
/// HiveMounts privilege management: adopting a hive left mounted by an earlier run enables
/// SeBackupPrivilege and SeRestorePrivilege and re-asserts them in Dispose() before calling
/// RegUnLoadKeyW so unloading does not fail with ERROR_PRIVILEGE_NOT_HELD (1314).
/// </summary>
public sealed class HiveMountsTests
{
    private const int ErrorPrivilegeNotHeld = 1314;

    [Fact]
    public void Dispose_enables_SeBackup_and_SeRestore_before_unloading_an_adopted_hive()
    {
        var enabled = new HashSet<string>(StringComparer.Ordinal);
        var loadedHives = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "Uproot_S-1-5-21-1001" };
        var unloadAttempts = 0;

        var mounts = new UserProfiles.HiveMounts(
            isElevated: () => true,
            enablePrivilege: name => { enabled.Add(name); return true; },
            loadKey: (_, _) => throw new InvalidOperationException("TryLoad should not be called for adopted hives."),
            unloadKey: subKey =>
            {
                unloadAttempts++;
                if (!enabled.Contains("SeBackupPrivilege") || !enabled.Contains("SeRestorePrivilege"))
                    return ErrorPrivilegeNotHeld;

                loadedHives.Remove(subKey);
                return 0;
            },
            isLoaded: loadedHives.Contains,
            retryDelay: () => { });

        mounts.Adopt("Uproot_S-1-5-21-1001");

        Assert.Equal(["Uproot_S-1-5-21-1001"], mounts.Loaded);
        Assert.Contains("SeBackupPrivilege", enabled);
        Assert.Contains("SeRestorePrivilege", enabled);

        mounts.Dispose();

        Assert.Equal(1, unloadAttempts);
        Assert.Empty(loadedHives);
        Assert.Empty(mounts.Loaded);
    }

    [Fact]
    public void Dispose_re_enables_privileges_before_unloading_if_disabled_after_adopt()
    {
        var enabled = new HashSet<string>(StringComparer.Ordinal);
        var loadedHives = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "Uproot_S-1-5-21-1002" };
        var privilegeCalls = new List<string>();

        var mounts = new UserProfiles.HiveMounts(
            isElevated: () => true,
            enablePrivilege: name => { privilegeCalls.Add(name); enabled.Add(name); return true; },
            loadKey: (_, _) => 0,
            unloadKey: subKey =>
            {
                if (!enabled.Contains("SeBackupPrivilege") || !enabled.Contains("SeRestorePrivilege"))
                    return ErrorPrivilegeNotHeld;

                loadedHives.Remove(subKey);
                return 0;
            },
            isLoaded: loadedHives.Contains,
            retryDelay: () => { });

        mounts.Adopt("Uproot_S-1-5-21-1002");

        // Simulate privileges being cleared before Dispose runs.
        enabled.Clear();
        privilegeCalls.Clear();

        mounts.Dispose();

        Assert.Equal(["SeBackupPrivilege", "SeRestorePrivilege"], privilegeCalls);
        Assert.Empty(loadedHives);
    }

    [Fact]
    public void Adopt_ignores_hives_when_not_elevated_or_when_privileges_are_unavailable()
    {
        var unloadCalled = false;

        var notElevated = new UserProfiles.HiveMounts(
            isElevated: () => false,
            enablePrivilege: _ => true,
            loadKey: (_, _) => 0,
            unloadKey: _ => { unloadCalled = true; return 0; },
            isLoaded: _ => true,
            retryDelay: () => { });

        notElevated.Adopt("Uproot_S-1-5-21-1001");
        Assert.Empty(notElevated.Loaded);
        notElevated.Dispose();
        Assert.False(unloadCalled);

        var missingRestore = new UserProfiles.HiveMounts(
            isElevated: () => true,
            enablePrivilege: name => name == "SeBackupPrivilege",
            loadKey: (_, _) => 0,
            unloadKey: _ => { unloadCalled = true; return 0; },
            isLoaded: _ => true,
            retryDelay: () => { });

        missingRestore.Adopt("Uproot_S-1-5-21-1001");
        Assert.Empty(missingRestore.Loaded);
        missingRestore.Dispose();
        Assert.False(unloadCalled);
    }

    [Fact]
    public void Adopt_deduplicates_names_and_dispose_retries_until_hive_unloads()
    {
        var loadedHives = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "Uproot_S-1-5-21-1003" };
        var unloadAttempts = 0;
        var delays = 0;

        var mounts = new UserProfiles.HiveMounts(
            isElevated: () => true,
            enablePrivilege: _ => true,
            loadKey: (_, _) => 0,
            unloadKey: subKey =>
            {
                unloadAttempts++;
                if (unloadAttempts < 3) return 5; // ERROR_ACCESS_DENIED (open handle)
                loadedHives.Remove(subKey);
                return 0;
            },
            isLoaded: loadedHives.Contains,
            retryDelay: () => delays++);

        mounts.Adopt("Uproot_S-1-5-21-1003");
        mounts.Adopt("uproot_s-1-5-21-1003");
        Assert.Single(mounts.Loaded);

        mounts.Dispose();

        Assert.Equal(3, unloadAttempts);
        Assert.Equal(2, delays);
        Assert.Empty(loadedHives);
        Assert.Empty(mounts.Loaded);
    }

    [Fact]
    public void Dispose_with_no_loaded_hives_does_not_enable_privileges()
    {
        var privilegeCalled = false;
        var mounts = new UserProfiles.HiveMounts(
            isElevated: () => true,
            enablePrivilege: _ => { privilegeCalled = true; return true; },
            loadKey: (_, _) => 0,
            unloadKey: _ => 0,
            isLoaded: _ => false,
            retryDelay: () => { });

        mounts.Dispose();

        Assert.False(privilegeCalled);
    }

    [Fact]
    public void Dispose_retains_hives_when_privilege_reenable_fails_and_retries_on_next_dispose()
    {
        var canEnablePrivileges = true;
        var tokenHasPrivileges = true;
        var loadedHives = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "Uproot_S-1-5-21-1004" };
        var unloadAttempts = 0;
        var delays = 0;

        var mounts = new UserProfiles.HiveMounts(
            isElevated: () => true,
            enablePrivilege: _ =>
            {
                if (!canEnablePrivileges) return false;
                tokenHasPrivileges = true;
                return true;
            },
            loadKey: (_, _) => 0,
            unloadKey: subKey =>
            {
                unloadAttempts++;
                if (!tokenHasPrivileges) return ErrorPrivilegeNotHeld;
                loadedHives.Remove(subKey);
                return 0;
            },
            isLoaded: loadedHives.Contains,
            retryDelay: () => delays++);

        mounts.Adopt("Uproot_S-1-5-21-1004");
        Assert.Equal(["Uproot_S-1-5-21-1004"], mounts.Loaded);

        // Simulate privileges being lost and re-enable failing during the first Dispose().
        canEnablePrivileges = false;
        tokenHasPrivileges = false;
        mounts.Dispose();

        Assert.Equal(1, unloadAttempts);
        Assert.Equal(0, delays);
        Assert.Contains("Uproot_S-1-5-21-1004", loadedHives);
        Assert.Equal(["Uproot_S-1-5-21-1004"], mounts.Loaded);

        // Once privileges can be enabled again, a subsequent Dispose() unloads the retained hive.
        canEnablePrivileges = true;
        mounts.Dispose();

        Assert.Equal(2, unloadAttempts);
        Assert.Empty(loadedHives);
        Assert.Empty(mounts.Loaded);
    }

    [Fact]
    public void Dispose_still_unloads_when_reenable_fails_if_token_already_holds_privileges()
    {
        var canEnablePrivileges = true;
        var loadedHives = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "Uproot_S-1-5-21-1005" };
        var unloadAttempts = 0;

        var mounts = new UserProfiles.HiveMounts(
            isElevated: () => true,
            enablePrivilege: _ => canEnablePrivileges,
            loadKey: (_, _) => 0,
            unloadKey: subKey =>
            {
                unloadAttempts++;
                loadedHives.Remove(subKey);
                return 0;
            },
            isLoaded: loadedHives.Contains,
            retryDelay: () => { });

        mounts.Adopt("Uproot_S-1-5-21-1005");
        canEnablePrivileges = false;

        mounts.Dispose();

        Assert.Equal(1, unloadAttempts);
        Assert.Empty(loadedHives);
        Assert.Empty(mounts.Loaded);
    }

    [Fact]
    public void Dispose_retains_hive_if_all_unload_retries_fail_and_unloads_on_later_dispose()
    {
        var loadedHives = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "Uproot_S-1-5-21-1006" };
        var handleOpen = true;
        var unloadAttempts = 0;
        var delays = 0;

        var mounts = new UserProfiles.HiveMounts(
            isElevated: () => true,
            enablePrivilege: _ => true,
            loadKey: (_, _) => 0,
            unloadKey: subKey =>
            {
                unloadAttempts++;
                if (handleOpen) return 5; // ERROR_ACCESS_DENIED
                loadedHives.Remove(subKey);
                return 0;
            },
            isLoaded: loadedHives.Contains,
            retryDelay: () => delays++);

        mounts.Adopt("Uproot_S-1-5-21-1006");

        mounts.Dispose();

        Assert.Equal(5, unloadAttempts);
        Assert.Equal(4, delays);
        Assert.Equal(["Uproot_S-1-5-21-1006"], mounts.Loaded);

        handleOpen = false;
        mounts.Dispose();

        Assert.Equal(6, unloadAttempts);
        Assert.Empty(loadedHives);
        Assert.Empty(mounts.Loaded);
    }
}
