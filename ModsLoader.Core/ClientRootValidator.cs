namespace ModsLoader.Core;

public sealed class ClientRootReport
{
    public bool LooksLikeMinecraft { get; init; }
    public bool BlocksClean { get; init; }
    public List<string> Issues { get; init; } = new();
    public List<string> Warnings { get; init; } = new();
}

public static class ClientRootValidator
{
    private static readonly string[] MinecraftMarkers =
    {
        "options.txt", "optionsof.txt", "servers.dat", "realms_persistence.json",
        "launcher_profiles.json", "launcher_accounts.json", "tlauncher_profiles.json",
        "usercache.json", "version_manifest.json", "versions", "saves", "config",
        "logs", "crash-reports", "screenshots", "shaderpacks", ".minecraft",
        "libraries", "assets", "instance.cfg", "mmc-pack.json", "hmclversion.cfg"
    };

    private static readonly string[] TargetFolderNames = { "mods", "resourcepacks", "shaders", "shaderpacks" };

    private static readonly string[] ProjectMarkers = { ".git", ".hg", ".svn", "package.json", "pyproject.toml" };
    private static readonly string[] ProjectPatterns = { "*.sln", "*.slnx", "*.csproj", "*.fsproj", "*.vbproj" };

    public static List<string> GetCleanTargets(DownloadOptions options)
    {
        var targets = new List<string>();
        if (options.DownloadMods && options.CleanMods) targets.Add(options.ModsDir);
        if (options.DownloadResourcepacks && options.CleanResourcepacks) targets.Add(options.ResourcepacksDir);
        if (options.DownloadShaders && options.CleanShaders) targets.Add(options.ShadersDir);
        return targets;
    }

    public static ClientRootReport Check(DownloadOptions options)
    {
        var issues = new List<string>();
        var warnings = new List<string>();
        var rootText = (options.ClientRoot ?? "").Trim();
        if (rootText.Length == 0)
        {
            issues.Add("Client root is empty.");
            return new ClientRootReport { BlocksClean = true, Issues = { issues[0] } };
        }

        string root;
        try
        {
            root = Path.GetFullPath(rootText);
        }
        catch (Exception ex)
        {
            issues.Add($"Client root is not a valid path: {ex.Message}");
            return new ClientRootReport { BlocksClean = true, Issues = { issues[0] } };
        }

        if (File.Exists(root))
        {
            issues.Add($"Client root is a file, not a folder: {root}");
            return new ClientRootReport { BlocksClean = true, Issues = { issues[0] } };
        }

        var rootExists = Directory.Exists(root);
        var trimmedRoot = Path.TrimEndingDirectorySeparator(root);
        var driveRoot = Path.GetPathRoot(root);
        bool IsProtected(string path)
        {
            var candidate = Path.TrimEndingDirectorySeparator(path);
            return candidate.Equals(trimmedRoot, StringComparison.OrdinalIgnoreCase);
        }

        if (driveRoot != null && IsProtected(driveRoot))
            issues.Add($"Client root is a drive root: {root}");

        var protectedDirs = new[]
        {
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory),
            Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments),
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            Environment.GetFolderPath(Environment.SpecialFolder.Windows),
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86),
            Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData)
        };
        var downloads = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads");
        foreach (var dir in protectedDirs.Append(downloads))
        {
            if (string.IsNullOrWhiteSpace(dir)) continue;
            if (IsProtected(dir))
                issues.Add($"Client root is a system/user folder, not a Minecraft folder: {root}");
        }

        var leaf = Path.GetFileName(trimmedRoot);
        if (TargetFolderNames.Any(n => n.Equals(leaf, StringComparison.OrdinalIgnoreCase)))
            issues.Add($"Client root points at the '{leaf}' target folder itself; choose its parent Minecraft folder instead: {root}");

        var looksLikeMinecraft = rootExists && HasMinecraftMarkers(root);
        if (rootExists && !looksLikeMinecraft)
        {
            if (HasProjectMarkers(root))
                issues.Add($"Client root looks like a source/project folder, not a Minecraft client folder: {root}");
            else
                warnings.Add($"Client root does not look like a Minecraft client folder (no options.txt/config/versions/etc.): {root}");
        }
        if (!rootExists)
            warnings.Add($"Client root does not exist yet: {root}");

        var cleanTargets = GetCleanTargets(options);
        foreach (var target in cleanTargets)
        {
            var targetFull = Path.GetFullPath(target);
            if (!Directory.Exists(targetFull)) continue;
            if (IsReparsePoint(targetFull))
            {
                issues.Add($"Clean target is a link/junction and will not be cleaned: {targetFull}");
                continue;
            }
            if (!Directory.EnumerateFileSystemEntries(targetFull).Any()) continue;
            if (!looksLikeMinecraft)
                issues.Add($"Clean would delete contents of '{targetFull}' but the client root does not look like a Minecraft folder.");
        }

        var blocksClean = issues.Count > 0;
        return new ClientRootReport
        {
            LooksLikeMinecraft = looksLikeMinecraft,
            BlocksClean = blocksClean,
            Issues = issues,
            Warnings = warnings
        };
    }

    private static bool HasMinecraftMarkers(string root)
    {
        foreach (var marker in MinecraftMarkers)
        {
            var path = Path.Combine(root, marker);
            if (File.Exists(path) || Directory.Exists(path)) return true;
        }
        return false;
    }

    private static bool HasProjectMarkers(string root)
    {
        foreach (var marker in ProjectMarkers)
        {
            var path = Path.Combine(root, marker);
            if (File.Exists(path) || Directory.Exists(path)) return true;
        }
        foreach (var pattern in ProjectPatterns)
        {
            try
            {
                if (Directory.EnumerateFiles(root, pattern, SearchOption.TopDirectoryOnly).Any()) return true;
            }
            catch { }
        }
        return false;
    }

    private static bool IsReparsePoint(string dir)
    {
        try
        {
            return (File.GetAttributes(dir) & FileAttributes.ReparsePoint) != 0;
        }
        catch
        {
            return false;
        }
    }
}
