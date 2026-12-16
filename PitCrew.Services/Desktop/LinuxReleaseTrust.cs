using System.Collections.ObjectModel;

namespace PitCrewSharp.Services.Desktop;

/// <summary>Release keys confirmed independently by the owner, shared by the app and offline verifier.</summary>
public static class LinuxReleaseTrust
{
    // Deliberately empty until the real offline ceremony and independent fingerprint confirmation.
    // Store public SPKI DER as base64 here, keyed by its lowercase SHA-256. Never obtain trust
    // from a release bundle, server, environment variable or user profile.
    private static readonly IReadOnlyDictionary<string, string> PublicKeys =
        new ReadOnlyDictionary<string, string>(new Dictionary<string, string>(StringComparer.Ordinal));

    public static IReadOnlyDictionary<string, byte[]> Snapshot() =>
        new ReadOnlyDictionary<string, byte[]>(PublicKeys.ToDictionary(p => p.Key,
            p => Convert.FromBase64String(p.Value), StringComparer.Ordinal));
}
