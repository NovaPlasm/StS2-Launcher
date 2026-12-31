using System;
using System.IO;

namespace STS2Mobile.Steam;

// Tracks which Steam branch the files on disk belong to, and whether a download was
// interrupted after it began replacing them. Mixed files from two builds must not be run.
public class InstallState
{
    private readonly string _installedPath;
    private readonly string _pendingPath;

    public InstallState(string dataDir)
    {
        var stateDir = Path.Combine(dataDir, "download_state");
        _installedPath = Path.Combine(stateDir, "installed_branch");
        _pendingPath = Path.Combine(stateDir, "pending_branch");
    }

    // Installs made before branch support have no file and are always public.
    public string InstalledBranch => Read(_installedPath) ?? GameBranch.Public;

    // The branch being installed when a download was interrupted, or null.
    public string PendingBranch => Read(_pendingPath);

    public bool IsIncomplete => File.Exists(_pendingPath);

    public void Begin(string branch)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(_pendingPath));
        File.WriteAllText(_pendingPath, branch);
    }

    public void Commit(string branch)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(_installedPath));
        File.WriteAllText(_installedPath, branch);
        File.Delete(_pendingPath);
    }

    private static string Read(string path)
    {
        try
        {
            if (!File.Exists(path))
                return null;
            var value = File.ReadAllText(path).Trim();
            return value.Length > 0 ? value : null;
        }
        catch (Exception ex)
        {
            PatchHelper.Log($"[Depot] Could not read {Path.GetFileName(path)}: {ex.Message}");
            return null;
        }
    }
}
