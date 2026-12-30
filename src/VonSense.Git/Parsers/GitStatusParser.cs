using VonSense.Core.Models;

namespace VonSense.Git.Parsers;

public static class GitStatusParser
{
    public static WorkingTreeStatus Parse(
        string porcelainV2NullSeparated,
        IReadOnlyDictionary<(string Path, bool IsStaged), (int Adds, int Dels)>? numstat = null)
    {
        var currentBranch = "HEAD";
        string? upstream = null;
        var ahead = 0;
        var behind = 0;

        var staged = new List<FileChangeItem>();
        var unstaged = new List<FileChangeItem>();
        var untracked = new List<FileChangeItem>();

        var tokens = porcelainV2NullSeparated.Split('\0');
        for (var i = 0; i < tokens.Length; i++)
        {
            var token = tokens[i];
            if (string.IsNullOrEmpty(token))
            {
                continue;
            }

            if (token.StartsWith("# branch.head ", StringComparison.Ordinal))
            {
                currentBranch = token["# branch.head ".Length..].Trim();
                continue;
            }

            if (token.StartsWith("# branch.upstream ", StringComparison.Ordinal))
            {
                upstream = token["# branch.upstream ".Length..].Trim();
                continue;
            }

            if (token.StartsWith("# branch.ab ", StringComparison.Ordinal))
            {
                var parts = token["# branch.ab ".Length..].Split(' ', StringSplitOptions.RemoveEmptyEntries);
                foreach (var part in parts)
                {
                    if (part.StartsWith('+') && int.TryParse(part[1..], out var a))
                    {
                        ahead = a;
                    }
                    else if (part.StartsWith('-') && int.TryParse(part[1..], out var b))
                    {
                        behind = b;
                    }
                }

                continue;
            }

            if (token.StartsWith("# ", StringComparison.Ordinal))
            {
                continue;
            }

            if (token.StartsWith("? ", StringComparison.Ordinal))
            {
                var path = token[2..];
                untracked.Add(new FileChangeItem(path, null, FileChangeStatus.Untracked, IsStaged: false));
                continue;
            }

            if (token.StartsWith("1 ", StringComparison.Ordinal))
            {
                // 1 <XY> <sub> <mH> <mI> <mW> <hH> <hI> <path>
                var parts = token.Split(' ', 9);
                if (parts.Length < 9)
                {
                    continue;
                }

                var xy = parts[1];
                var sub = parts[2];
                var path = parts[8];
                var isSubmodule = sub.StartsWith('S');

                EmitDualStateEntries(xy, path, null, isSubmodule, staged, unstaged, numstat);
                continue;
            }

            if (token.StartsWith("2 ", StringComparison.Ordinal))
            {
                // 2 <XY> <sub> <mH> <mI> <mW> <hH> <hI> <X><score> <path>\0<origPath>
                var parts = token.Split(' ', 10);
                if (parts.Length < 10)
                {
                    continue;
                }

                var xy = parts[1];
                var sub = parts[2];
                var path = parts[9];
                var origPath = i + 1 < tokens.Length ? tokens[++i] : null;
                var isSubmodule = sub.StartsWith('S');

                EmitDualStateEntries(xy, path, origPath, isSubmodule, staged, unstaged, numstat);
                continue;
            }

            if (token.StartsWith("u ", StringComparison.Ordinal))
            {
                // u <XY> <sub> <m1> <m2> <m3> <mW> <h1> <h2> <h3> <path>
                var parts = token.Split(' ', 11);
                if (parts.Length >= 11)
                {
                    unstaged.Add(new FileChangeItem(parts[10], null, FileChangeStatus.Conflicted, IsStaged: false));
                }
            }
        }

        return new WorkingTreeStatus(currentBranch, upstream, ahead, behind, staged, unstaged, untracked);
    }

    public static Dictionary<(string Path, bool IsStaged), (int Adds, int Dels)> ParseNumstatNullSeparated(
        string output,
        bool isStaged,
        Dictionary<(string Path, bool IsStaged), (int Adds, int Dels)>? target = null)
    {
        target ??= new Dictionary<(string Path, bool IsStaged), (int Adds, int Dels)>();
        var tokens = output.Split('\0');

        for (var i = 0; i < tokens.Length; i++)
        {
            var token = tokens[i];
            if (string.IsNullOrEmpty(token))
            {
                continue;
            }

            // -z 格式下，普通条目为 "<adds>\t<dels>\t<path>"；重命名条目为 "<adds>\t<dels>\t\0<oldPath>\0<newPath>"
            var tabParts = token.Split('\t', 3);
            if (tabParts.Length < 3)
            {
                continue;
            }

            var adds = int.TryParse(tabParts[0], out var a) ? a : 0;
            var dels = int.TryParse(tabParts[1], out var d) ? d : 0;
            var path = tabParts[2];

            if (string.IsNullOrEmpty(path) && i + 2 < tokens.Length)
            {
                // 重命名/复制：跳过 oldPath，取 newPath
                i++;
                path = tokens[++i];
            }

            if (!string.IsNullOrEmpty(path))
            {
                target[(path, isStaged)] = (adds, dels);
            }
        }

        return target;
    }

    private static void EmitDualStateEntries(
        string xy,
        string path,
        string? oldPath,
        bool isSubmodule,
        List<FileChangeItem> staged,
        List<FileChangeItem> unstaged,
        IReadOnlyDictionary<(string Path, bool IsStaged), (int Adds, int Dels)>? numstat)
    {
        if (xy.Length < 2)
        {
            return;
        }

        var x = xy[0];
        var y = xy[1];

        if (x != '.')
        {
            var status = isSubmodule ? FileChangeStatus.Submodule : MapCode(x);
            var (adds, dels) = LookupCounts(numstat, path, isStaged: true);
            staged.Add(new FileChangeItem(path, oldPath, status, IsStaged: true, adds, dels));
        }

        if (y != '.')
        {
            var status = isSubmodule ? FileChangeStatus.Submodule : MapCode(y);
            var (adds, dels) = LookupCounts(numstat, path, isStaged: false);
            unstaged.Add(new FileChangeItem(path, oldPath, status, IsStaged: false, adds, dels));
        }
    }

    private static (int Adds, int Dels) LookupCounts(
        IReadOnlyDictionary<(string Path, bool IsStaged), (int Adds, int Dels)>? numstat,
        string path,
        bool isStaged)
    {
        if (numstat is not null && numstat.TryGetValue((path, isStaged), out var counts))
        {
            return counts;
        }

        return (0, 0);
    }

    private static FileChangeStatus MapCode(char code) => code switch
    {
        'A' => FileChangeStatus.Added,
        'D' => FileChangeStatus.Deleted,
        'R' => FileChangeStatus.Renamed,
        'C' => FileChangeStatus.Copied,
        _ => FileChangeStatus.Modified
    };
}
