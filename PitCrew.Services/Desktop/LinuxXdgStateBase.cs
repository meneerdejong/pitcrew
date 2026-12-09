using System.Text;
using Microsoft.Win32.SafeHandles;

namespace PitCrewSharp.Services.Desktop;

/// <summary>
/// Opens an existing state base beneath a caller-supplied, previously trusted Linux x64 anchor.
/// The caller determines the XDG/HOME candidate, securely acquires the anchor and establishes
/// trust for every earlier ancestor and for the mount namespace. This class does not read the
/// environment, choose a fallback, create entries, change permissions or authorize initialization.
/// Each component is opened with BENEATH, NO_SYMLINKS, NO_MAGICLINKS and NO_XDEV. Consequently
/// even legitimate bind mounts or separate filesystems below the anchor are refused; callers need
/// an appropriate independently trusted mount anchor. Ordinary POSIX ACL effective group rights
/// are reflected in mode bits, but filesystem-specific ACLs, privileged actors, hostile same-UID
/// changes, entire-tree replacement and network/filesystem durability are outside this check.
/// Returned descriptors pin opened directories, not a promise that the path remains unchanged.
/// Synchronous filesystem calls may block; callers must use a worker and review filesystem policy.
/// </summary>
internal static class LinuxXdgStateBase
{
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);

    /// <summary>
    /// Components are individual relative names; empty components means the anchor itself is the
    /// base. Every ancestor must be owned by root or euid, lack group/other-write and special mode
    /// bits; the final base must be euid-owned exactly 0700. A test callback runs before opening a
    /// component and is not a production trust mechanism. Caller owns the returned close-on-exec FD.
    /// </summary>
    internal static SafeFileHandle OpenExisting(SafeFileHandle trustedAnchor, IReadOnlyList<string> components,
        Action<int, string>? beforeOpenForTest = null)
    {
        ArgumentNullException.ThrowIfNull(trustedAnchor); ArgumentNullException.ThrowIfNull(components);
        if (components.Count > 64) throw new ArgumentException("Too many XDG path components", nameof(components));
        var names = components.ToArray();
        if (names.Length > 64) throw new ArgumentException("Too many XDG path components", nameof(components));
        foreach (var name in names)
        {
            if (string.IsNullOrEmpty(name) || name is "." or ".." || name.IndexOfAny(['/', '\\', '\0']) >= 0 || name.Any(char.IsControl))
                throw new ArgumentException("Invalid XDG path component", nameof(components));
            try { if (StrictUtf8.GetByteCount(name) > 255) throw new ArgumentException("XDG path component is too long", nameof(components)); }
            catch (EncoderFallbackException error) { throw new ArgumentException("Invalid XDG UTF-8 component", nameof(components), error); }
        }
        SafeFileHandle? current = NativeStore.DuplicateXdgAnchor(trustedAnchor);
        try
        {
            for (int i = 0; i < names.Length; i++)
            {
                beforeOpenForTest?.Invoke(i, names[i]);
                var next = NativeStore.OpenXdgComponent(current, names[i]);
                current.Dispose(); current = next;
            }
            NativeStore.CheckXdgPrivateBase(current);
            var result = current; current = null;
            return result;
        }
        finally { current?.Dispose(); }
    }
}
