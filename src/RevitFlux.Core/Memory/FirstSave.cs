using System;
using System.Collections.Generic;
using RevitFlux.Core.Facades;
using RevitFlux.Core.Monitors;
using RevitFlux.Core.Packages;

namespace RevitFlux.Core.Memory;

/// <summary>
/// What tools keep per model in files (fin studies, drawing packages, monitor issues) follows an
/// unsaved model to the key it gets when it is saved; otherwise the next apply would not know
/// what it built and would build it again.
/// </summary>
public static class FirstSave
{
    private static readonly HashSet<string> Done = new HashSet<string>(StringComparer.Ordinal);

    /// <summary>Looks once per open document, as soon as it has a key of its own.</summary>
    public static void Follow(string documentToken, string key, string? homeFolder = null)
    {
        if (ProjectMemory.IsSessionKey(key)) return;
        lock (Done) if (!Done.Add((homeFolder ?? "") + "|" + documentToken)) return;
        string? In(string name) => homeFolder == null ? null : System.IO.Path.Combine(homeFolder, name);
        var from = ProjectIdentityRegistry.SessionKey(documentToken);
        new FacadeStore(In("facades")).MoveModel(from, key);
        new PackageStore(In("packages")).MoveModel(from, key);
        new UnitStore(In("packages")).MoveModel(from, key);
        new IssueStore(In("monitors")).MoveModel(from, key);
    }
}
