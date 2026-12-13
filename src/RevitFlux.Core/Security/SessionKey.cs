using System;
using System.IO;
using System.Security.Cryptography;

namespace RevitFlux.Core.Security;

/// <summary>
/// Shared secret for the plugin's TCP port. The plugin makes a new key each time it starts
/// listening and writes it to the user's RevitFlux folder; the server reads it and sends it with
/// every request. A process that cannot read the user's profile cannot drive Revit.
/// </summary>
public static class SessionKey
{
    public const string FileName = "session.key";

    public static string DefaultPath => Path.Combine(CortexSettings.HomeFolder, FileName);

    /// <summary>Makes a new random key and writes it to <paramref name="path"/>.</summary>
    public static string Create(string path)
    {
        var bytes = new byte[32];
        using (var rng = RandomNumberGenerator.Create()) rng.GetBytes(bytes);
        var key = BitConverter.ToString(bytes).Replace("-", "").ToLowerInvariant();
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, key);
        return key;
    }

    /// <summary>Constant-time comparison, so the time taken does not reveal the key.</summary>
    public static bool Matches(string expected, string? given)
    {
        if (given == null || given.Length != expected.Length) return false;
        var diff = 0;
        for (var i = 0; i < expected.Length; i++) diff |= expected[i] ^ given[i];
        return diff == 0;
    }
}
