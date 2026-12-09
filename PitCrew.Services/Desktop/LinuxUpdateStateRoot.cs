using System.Text;
using Microsoft.Win32.SafeHandles;

namespace PitCrewSharp.Services.Desktop;

/// <summary>A generated pending id may remain; no cleanup is attempted.</summary>
internal sealed class StateStagingUncertainException(string pending, Guid identity, Exception cause)
    : IOException("State staging may remain under " + pending, cause)
{
    public string Pending { get; } = pending;
    public Guid Identity { get; } = identity;
}

/// <summary>Rename may have occurred; the final state is never blindly removed.</summary>
internal sealed class StatePublicationUncertainException(string pending, Guid identity, Exception cause)
    : IOException("State publication may already be visible; inspect independently", cause)
{
    public string Pending { get; } = pending;
    public Guid Identity { get; } = identity;
}

/// <summary>
/// Unconnected Linux x64 state-root primitive, not an installer or path resolver. The caller
/// provides a previously secured base directory descriptor, an identity independently persisted
/// before first setup, and explicit independent authorization to call InitializeExclusive.
/// A missing state or marker never authorizes initialization. Same-UID adversaries, ancestor and
/// mount trust, restoration of the complete state, anti-rollback and recovery policy are outside
/// this API. A marker identifies expected state; it is not a signing or installation authority.
/// All operations are synchronous and may block; use a worker and an appropriate filesystem policy.
/// </summary>
internal sealed class LinuxUpdateStateRoot : IDisposable
{
    private readonly NativeStore.Directory _directory;
    private LinuxUpdateStateRoot(NativeStore.Directory directory) => _directory = directory;

    private static byte[] IdentityBytes(Guid identity)
    {
        if (identity == Guid.Empty) throw new ArgumentException("A nonempty externally persisted identity is required", nameof(identity));
        return Encoding.ASCII.GetBytes(identity.ToString("N"));
    }

    private static void CheckIdentity(NativeStore.Directory directory, byte[] identity)
    {
        using var file = directory.OpenStateIdentity();
        Span<byte> actual = stackalloc byte[33];
        int total = 0;
        while (total < actual.Length)
        {
            int read = file.Read(actual[total..]);
            if (read == 0) break;
            total += read;
        }
        if (total != identity.Length || !actual[..total].SequenceEqual(identity))
            throw new InvalidDataException("State identity is missing or differs from the independently supplied identity");
    }

    /// <summary>
    /// Opens existing state only. Never creates a base, directory or identity, even if missing.
    /// Other entries are not interpreted or removed; later consumers must validate their own files.
    /// </summary>
    public static LinuxUpdateStateRoot OpenExisting(SafeFileHandle trustedBase, Guid identity)
    {
        var expected = IdentityBytes(identity);
        using var root = NativeStore.Root.OpenTrustedRoot(trustedBase);
        var state = root.OpenState();
        try { CheckIdentity(state, expected); return new LinuxUpdateStateRoot(state); }
        catch { state.Dispose(); throw; }
    }

    /// <summary>
    /// First setup only, explicitly authorized by caller after independently and durably recording
    /// identity. It never overwrites the final name. Pending and final entries are not cleaned on
    /// failure; a crash/OOM may prevent reporting, so inventory and recovery remain caller policy.
    /// The internal phase hook is for deterministic fault injection in the linked fixture only.
    /// </summary>
    public static LinuxUpdateStateRoot InitializeExclusive(SafeFileHandle trustedBase, Guid identity, Action<string, string>? phaseForTest = null)
    {
        var expected = IdentityBytes(identity);
        using var root = NativeStore.Root.OpenTrustedRoot(trustedBase);
        var pending = "pending-" + Guid.NewGuid().ToString("N");
        NativeStore.Directory? stage = null;
        bool renameAttempted = false;
        try
        {
            stage = root.CreateStage(pending, name => phaseForTest?.Invoke("after-mkdir", name));
            using (var file = stage.CreateStateIdentity()) { file.Write(expected); NativeStore.Root.SyncFileChecked(file); }
            phaseForTest?.Invoke("after-marker", pending);
            if (!stage.ListNames().SetEquals(["identity"])) throw new IOException("Unexpected state staging entry");
            CheckIdentity(stage, expected);
            stage.Sync(); root.Sync();
            phaseForTest?.Invoke("before-rename", pending);
            renameAttempted = true;
            root.RenameStateNoReplace(pending, stage);
            root.CheckStateMatches(stage);
            CheckIdentity(stage, expected);
            phaseForTest?.Invoke("after-rename", pending);
            root.Sync();
            phaseForTest?.Invoke("after-parent-sync", pending);
            return new LinuxUpdateStateRoot(stage);
        }
        catch (Exception error)
        {
            stage?.Dispose();
            if (renameAttempted) throw new StatePublicationUncertainException(pending, identity, error);
            throw new StateStagingUncertainException(pending, identity, error);
        }
    }

    /// <summary>
    /// Returns an independent descriptor wrapper for future internal storage composition. This
    /// proves neither ongoing trust nor permission to install; the caller owns the returned root.
    /// </summary>
    internal NativeStore.Root DuplicateTrustedDirectory() => NativeStore.Root.OpenTrustedRoot(_directory.Handle);
    public void Dispose() => _directory.Dispose();
}
