using System.Xml;

namespace RuinaProfiles;

public sealed record DevelopmentMod(string SourceDirectory, string TargetFolder, string PackageId);
internal sealed record DevelopmentCandidate(string SourceDirectory, string Name, string PackageId, string[] TargetFolders);

public static partial class Mods
{
    internal static IReadOnlyList<DevelopmentCandidate> FindDevelopmentMods(string directory, string localModsDirectory)
    {
        var root = new DirectoryInfo(directory);
        if (!root.Exists) throw new DirectoryNotFoundException($"更新元フォルダが見つかりません。\n{directory}");
        var local = Scan("", "", localModsDirectory)
            .Where(m => !m.IsSkin && !File.Exists(Path.Combine(m.DirectoryPath, BackupInfo)))
            .ToLookup(m => m.PackageId, StringComparer.Ordinal);
        var candidates = new List<DevelopmentCandidate>();
        foreach (var source in FindPackages(root))
        {
            if (OverlapsLocalMods(source.FullName, localModsDirectory) ||
                File.Exists(Path.Combine(source.FullName, BackupInfo))) continue;
            (string name, string id, bool fallback) manifest;
            try { manifest = ReadDevelopmentManifest(source.FullName); }
            catch (InvalidDataException) when (source.FullName != root.FullName)
            {
                // An unrelated broken project under the chosen parent should not hide valid projects.
                continue;
            }
            var (name, id, fallback) = manifest;
            var targets = local[id].Select(m => Path.GetFileName(m.DirectoryPath))
                .Where(folder => !fallback || folder == source.Name)
                .OrderBy(folder => folder, StringComparer.OrdinalIgnoreCase).ToList();
            if (targets.Count == 0)
            {
                // Many projects use the same output name, e.g. ProjectName\Mod.
                var folder = source.Name;
                if (!fallback && (folder.Equals("Mod", StringComparison.OrdinalIgnoreCase) ||
                                 folder.Equals("Package", StringComparison.OrdinalIgnoreCase) ||
                                 Path.Exists(Path.Combine(localModsDirectory, folder))))
                {
                    string safeId = string.Concat(id.Select(c => Path.GetInvalidFileNameChars().Contains(c) ? '_' : c));
                    folder = "Dev-" + safeId.TrimEnd(' ', '.');
                }
                targets.Add(folder);
            }
            candidates.Add(new(source.FullName, name, id, targets.ToArray()));
        }
        if (candidates.Count == 0)
            throw new InvalidOperationException("開発中のMODが見つかりません。LocalMods の外にある StageModInfo.xml を含むフォルダ、またはその親を指定してください。");
        return candidates.OrderBy(c => c.Name, StringComparer.CurrentCultureIgnoreCase).ToList();
    }

    private static IEnumerable<DirectoryInfo> FindPackages(DirectoryInfo root)
    {
        if (File.Exists(Path.Combine(root.FullName, Manifest)))
        {
            yield return root;
            yield break;
        }
        foreach (var child in root.EnumerateDirectories())
        {
            if (child.Name.StartsWith('.') || child.Attributes.HasFlag(FileAttributes.ReparsePoint)) continue;
            if (File.Exists(Path.Combine(child.FullName, Manifest))) yield return child;
            else if (File.Exists(Path.Combine(child.FullName, "Mod", Manifest)))
                yield return new DirectoryInfo(Path.Combine(child.FullName, "Mod"));
        }
    }

    private static (string Name, string Id, bool Fallback) ReadDevelopmentManifest(string directory)
    {
        var path = Path.Combine(directory, Manifest);
        if (!File.Exists(path)) throw new FileNotFoundException($"開発MODの StageModInfo.xml が見つかりません。\n{path}");
        try
        {
            var xml = LoadManifest(path);
            if (xml.Root?.Name != "NormalInvitation") throw new InvalidDataException($"MOD情報の形式が異なります。\n{path}");
            var workshop = xml.Root.Element("Workshop");
            string? title = (string?)workshop?.Element("Title");
            string? id = (string?)workshop?.Element("ID");
            var folder = Path.GetFileName(Path.TrimEndingDirectorySeparator(directory));
            bool fallback = string.IsNullOrEmpty(id) || id == "-1";
            return (string.IsNullOrWhiteSpace(title) ? folder : title.Trim(), fallback ? folder : id!, fallback);
        }
        catch (XmlException ex) { throw new InvalidDataException($"MOD情報を読み取れません。\n{path}\n{ex.Message}", ex); }
    }

    internal static void ValidateDevelopmentList(IReadOnlyList<DevelopmentMod> items)
    {
        var targets = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var sources = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in items)
        {
            if (item == null || string.IsNullOrWhiteSpace(item.PackageId) || string.IsNullOrWhiteSpace(item.SourceDirectory) ||
                !Path.IsPathFullyQualified(item.SourceDirectory))
                throw new ArgumentException("開発MODの更新元とパッケージIDを確認してください。");
            string name = item.TargetFolder;
            if (string.IsNullOrWhiteSpace(name) || name != name.Trim() || name.StartsWith('.') || name.EndsWith('.') ||
                name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 || name.Length > 255 ||
                System.Text.RegularExpressions.Regex.IsMatch(name, @"^(CON|PRN|AUX|NUL|CONIN\$|CONOUT\$|COM[1-9¹²³]|LPT[1-9¹²³])(\.|$)", System.Text.RegularExpressions.RegexOptions.IgnoreCase))
                throw new ArgumentException($"更新先のフォルダ名を確認してください。\n{name}");
            if (!targets.Add(name)) throw new ArgumentException($"同じ更新先が複数登録されています。\nLocalMods\\{name}");
            if (!sources.Add(Path.TrimEndingDirectorySeparator(Path.GetFullPath(item.SourceDirectory))))
                throw new ArgumentException($"同じ更新元が複数登録されています。\n{item.SourceDirectory}");
        }
    }

    private static void ValidateDevelopmentMod(DevelopmentMod item, string localModsDirectory)
    {
        string source = Path.TrimEndingDirectorySeparator(Path.GetFullPath(item.SourceDirectory));
        string destination = Path.Combine(localModsDirectory, item.TargetFolder);
        if (OverlapsLocalMods(source, localModsDirectory))
            throw new IOException($"更新元と LocalMods は別の場所を指定してください。\n{source}");
        foreach (string path in new[] { source, destination })
        {
            CheckSyncPath(path);
            CheckSyncPath(Path.Combine(path, Manifest));
            if (Path.Exists(Path.Combine(path, BackupInfo)) || Path.Exists(Path.Combine(path, OverlayMarker)))
                throw new IOException($"Workshopバックアップやゲームへの配置用コピーは更新できません。\n{path}");
        }
        var manifest = ReadDevelopmentManifest(source);
        if (manifest.Id != item.PackageId || (manifest.Fallback && manifest.Id != item.TargetFolder))
            throw new InvalidDataException($"更新元のパッケージIDが登録内容と異なります。\n{source}\n登録時 {item.PackageId} / 現在 {manifest.Id}");
        if (Path.Exists(destination) && ReadDevelopmentManifest(destination).Id != item.PackageId)
            throw new InvalidDataException($"更新先に別のMODがあります。\n{destination}");
    }

    private static bool OverlapsLocalMods(string path, string localModsDirectory)
    {
        string local = Path.TrimEndingDirectorySeparator(Path.GetFullPath(localModsDirectory)) + Path.DirectorySeparatorChar;
        string source = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path)) + Path.DirectorySeparatorChar;
        return local.StartsWith(source, StringComparison.OrdinalIgnoreCase) || source.StartsWith(local, StringComparison.OrdinalIgnoreCase);
    }
}
