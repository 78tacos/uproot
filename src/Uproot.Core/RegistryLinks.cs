using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32;
using Microsoft.Win32.SafeHandles;
using Uproot.Core.Elevation;

namespace Uproot.Core;

/// <summary>
/// Finds registry symbolic links, which an account can create in its own hive and which Windows
/// follows when a key is opened by path. Deleting a key tree or setting a value through one would
/// act wherever the link points rather than where the path says, so a key on the way to an item,
/// or anywhere inside a key being deleted, that is a link stops the removal or restore — except
/// for Windows' own built-in system links verified to point to their expected system targets.
/// </summary>
public static class RegistryLinks
{
    private const int RegOptionOpenLink = 0x8;
    private const int KeyRead = 0x20019;
    private const int KeyWow6464Key = 0x100;
    private const int RegLink = 6;
    private const int ErrorSuccess = 0;
    private const int ErrorFileNotFound = 2;
    private const int ErrorAccessDenied = 5;
    private const int ErrorNoMoreItems = 259;
    private const int MaxLinkTargetBytes = 32_768;

    /// <summary>A tree bigger than this is not checked to the end, and counts as containing a link.</summary>
    private const int MaxKeys = 50_000;

    internal enum ProbeKind
    {
        NotFound,
        RegularKey,
        SymbolicLink,
        AccessDenied,
        Error
    }

    internal readonly record struct KeyProbe(ProbeKind Kind, string? LinkTarget = null);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode)]
    private static extern int RegOpenKeyExW(IntPtr key, string subKey, int options, int access, out SafeRegistryHandle result);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode)]
    private static extern int RegQueryValueExW(SafeRegistryHandle key, string name, IntPtr reserved, out int type, byte[]? data, ref int size);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode)]
    private static extern int RegEnumKeyExW(SafeRegistryHandle key, int index, StringBuilder name, ref int nameLength,
        IntPtr reserved, IntPtr className, IntPtr classLength, IntPtr lastWrite);

    private static IntPtr Root(RegistryHive hive) => hive switch
    {
        RegistryHive.LocalMachine => unchecked((IntPtr)(int)0x80000002),
        RegistryHive.CurrentUser => unchecked((IntPtr)(int)0x80000001),
        RegistryHive.Users => unchecked((IntPtr)(int)0x80000003),
        _ => throw new ArgumentOutOfRangeException(nameof(hive))
    };

    /// <summary>
    /// True when any key from the hive root down to <paramref name="key"/> is a link (other than
    /// Windows' built-in system links verified to point to their expected targets), or, with
    /// <paramref name="includeSubtree"/>, any key beneath it. A key that does not exist is no link.
    /// </summary>
    public static bool HasLink(RegistryLocation key, bool includeSubtree)
    {
        if (HasDisallowedAncestorLink(key, ProbeKey, CanOpenNormally, ElevationValidation.CurrentUserSid, out var exists))
            return true;

        if (!exists || !includeSubtree) return false;

        var count = 0;
        return SubtreeHasLink(key.Hive, key.SubKey, ref count);
    }

    internal static bool HasDisallowedAncestorLink(
        RegistryLocation key,
        Func<RegistryHive, string, KeyProbe> probe,
        Func<RegistryHive, string, bool> canOpenNormally,
        Func<string?> getCurrentUserSid,
        out bool exists)
    {
        exists = true;
        var segments = key.SubKey.Split('\\', StringSplitOptions.RemoveEmptyEntries);
        var path = new StringBuilder();

        foreach (var segment in segments)
        {
            if (path.Length > 0) path.Append('\\');
            path.Append(segment);
            var subKey = path.ToString();

            var result = probe(key.Hive, subKey);
            switch (result.Kind)
            {
                case ProbeKind.NotFound:
                    exists = false;
                    return false;   // the rest of the path does not exist

                case ProbeKind.RegularKey:
                    break;

                case ProbeKind.SymbolicLink:
                    var sid = key.Hive == RegistryHive.CurrentUser && subKey.Equals(@"Software\Classes", StringComparison.OrdinalIgnoreCase)
                        ? getCurrentUserSid()
                        : null;
                    if (!IsAllowedSystemLinkTarget(key.Hive, subKey, result.LinkTarget, sid))
                        return true;
                    break;

                case ProbeKind.AccessDenied:
                    // Windows' per-user Software\Classes is a kernel link that refuses REG_OPTION_OPEN_LINK
                    // with ERROR_ACCESS_DENIED while still opening normally for KEY_READ.
                    if (!IsBuiltInClassesLink(key.Hive, subKey) || !canOpenNormally(key.Hive, subKey))
                        return true;
                    break;

                default:
                    return true;
            }
        }

        return false;
    }

    internal static bool IsAllowedSystemLinkTarget(RegistryHive hive, string subKey, string? target, string? currentUserSid)
    {
        if (string.IsNullOrEmpty(target)) return false;

        if (hive == RegistryHive.LocalMachine)
        {
            if (subKey.Equals(@"SYSTEM\CurrentControlSet", StringComparison.OrdinalIgnoreCase))
                return IsControlSetTarget(target);

            if (subKey.Equals(@"SOFTWARE\WOW6432Node\Classes", StringComparison.OrdinalIgnoreCase))
            {
                return target.Equals(@"\Registry\Machine\SOFTWARE\Classes", StringComparison.OrdinalIgnoreCase)
                    || target.Equals(@"\Registry\Machine\SOFTWARE\Classes\WOW6432Node", StringComparison.OrdinalIgnoreCase);
            }

            return false;
        }

        if (hive == RegistryHive.CurrentUser)
        {
            return subKey.Equals(@"Software\Classes", StringComparison.OrdinalIgnoreCase)
                && !string.IsNullOrEmpty(currentUserSid)
                && target.Equals($@"\Registry\User\{currentUserSid}_Classes", StringComparison.OrdinalIgnoreCase);
        }

        if (hive == RegistryHive.Users && TryGetUsersClassesSid(subKey, out var sid))
            return target.Equals($@"\Registry\User\{sid}_Classes", StringComparison.OrdinalIgnoreCase);

        return false;
    }

    internal static bool IsBuiltInClassesLink(RegistryHive hive, string subKey) =>
        (hive == RegistryHive.CurrentUser && subKey.Equals(@"Software\Classes", StringComparison.OrdinalIgnoreCase))
        || (hive == RegistryHive.Users && TryGetUsersClassesSid(subKey, out _));

    private static bool IsControlSetTarget(string target)
    {
        const string prefix = @"\Registry\Machine\SYSTEM\ControlSet";
        return target.Length == prefix.Length + 3
            && target.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)
            && char.IsAsciiDigit(target[^3])
            && char.IsAsciiDigit(target[^2])
            && char.IsAsciiDigit(target[^1]);
    }

    private static bool TryGetUsersClassesSid(string subKey, out string sid)
    {
        sid = string.Empty;

        var firstSlash = subKey.IndexOf('\\');
        if (firstSlash <= 0) return false;

        if (!subKey.AsSpan(firstSlash + 1).Equals(@"Software\Classes", StringComparison.OrdinalIgnoreCase))
            return false;

        var candidate = subKey[..firstSlash];
        if (!IsValidSid(candidate)) return false;

        sid = candidate;
        return true;
    }

    private static bool IsValidSid(string value)
    {
        if (!value.StartsWith("S-1-", StringComparison.OrdinalIgnoreCase) || value.Length < 5)
            return false;

        var previousWasDash = true;
        for (var i = 4; i < value.Length; i++)
        {
            var c = value[i];
            if (char.IsAsciiDigit(c))
            {
                previousWasDash = false;
            }
            else if (c == '-' && !previousWasDash)
            {
                previousWasDash = true;
            }
            else
            {
                return false;
            }
        }

        return !previousWasDash;
    }

    private static KeyProbe ProbeKey(RegistryHive hive, string subKey)
    {
        var result = RegOpenKeyExW(Root(hive), subKey, RegOptionOpenLink, KeyRead | KeyWow6464Key, out var handle);
        using (handle)
        {
            if (result == ErrorFileNotFound) return new KeyProbe(ProbeKind.NotFound);
            if (result == ErrorAccessDenied) return new KeyProbe(ProbeKind.AccessDenied);
            if (result != ErrorSuccess) return new KeyProbe(ProbeKind.Error);

            var size = 0;
            var query = RegQueryValueExW(handle, "SymbolicLinkValue", IntPtr.Zero, out var type, null, ref size);
            if (query == ErrorFileNotFound) return new KeyProbe(ProbeKind.RegularKey);
            if (query != ErrorSuccess) return new KeyProbe(ProbeKind.Error);
            if (type != RegLink) return new KeyProbe(ProbeKind.RegularKey);

            return new KeyProbe(ProbeKind.SymbolicLink, ReadLinkTarget(handle, size));
        }
    }

    private static string? ReadLinkTarget(SafeRegistryHandle handle, int size)
    {
        if (size <= 0 || size > MaxLinkTargetBytes || (size & 1) != 0) return null;

        var buffer = new byte[size];
        var readSize = size;
        if (RegQueryValueExW(handle, "SymbolicLinkValue", IntPtr.Zero, out var type, buffer, ref readSize) != ErrorSuccess
            || type != RegLink
            || readSize <= 0
            || (readSize & 1) != 0)
        {
            return null;
        }

        return Encoding.Unicode.GetString(buffer, 0, readSize).TrimEnd('\0');
    }

    private static bool CanOpenNormally(RegistryHive hive, string subKey)
    {
        var result = RegOpenKeyExW(Root(hive), subKey, 0, KeyRead | KeyWow6464Key, out var handle);
        using (handle) return result == ErrorSuccess;
    }

    private static bool SubtreeHasLink(RegistryHive hive, string subKey, ref int count)
    {
        var result = RegOpenKeyExW(Root(hive), subKey, RegOptionOpenLink, KeyRead | KeyWow6464Key, out var handle);
        List<string> children = [];

        using (handle)
        {
            if (result != ErrorSuccess) return result != ErrorFileNotFound;

            var size = 0;
            var query = RegQueryValueExW(handle, "SymbolicLinkValue", IntPtr.Zero, out var type, null, ref size);
            if (query == ErrorSuccess && type == RegLink) return true;
            if (query != ErrorFileNotFound && query != ErrorSuccess) return true;

            for (var index = 0; ; index++)
            {
                var name = new StringBuilder(256);
                var length = name.Capacity;
                var enumerated = RegEnumKeyExW(handle, index, name, ref length, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero);

                if (enumerated == ErrorNoMoreItems) break;
                if (enumerated != ErrorSuccess) return true;

                children.Add(name.ToString());
                if (++count > MaxKeys) return true;
            }
        }

        foreach (var child in children)
        {
            if (SubtreeHasLink(hive, $@"{subKey}\{child}", ref count)) return true;
        }

        return false;
    }
}
