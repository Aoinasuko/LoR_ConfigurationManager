using System.Globalization;
using System.IO;
using System.Text.Json;
using System.Xml;
using System.Xml.Linq;

namespace RuinaProfiles;

public enum ModSource { Workshop, Local, Game }

public sealed record ModEntry(string Key, string Name, string PackageId, ModSource Source,
    string DirectoryPath, DateTimeOffset? UpdatedAt, DateTimeOffset? BackupAt, string? WorkshopId)
{
    public bool IsSkin { get; init; }
    public string? WorkshopUrl => WorkshopId is null ? null : "https://steamcommunity.com/sharedfiles/filedetails/?id=" + WorkshopId;
}

public static partial class Mods
{
    private const string Manifest = "StageModInfo.xml";
    private const string BackupInfo = ".lor-workshop-backup.json";
    private sealed record BackupMetadata(string WorkshopId, DateTimeOffset BackedUp, DateTimeOffset? WorkshopUpdated);

    public static IReadOnlyList<ModEntry> Scan(string gameDirectory, string workshopDirectory, string localModsDirectory)
    {
        var catalog = new List<ModEntry>();
        var times = ReadWorkshopTimes(workshopDirectory);
        var latestBackups = new Dictionary<string, DateTimeOffset?>();
        foreach (var directory in Subdirectories(localModsDirectory))
        {
            if (Path.GetFileName(directory).StartsWith(".lor-copy-", StringComparison.OrdinalIgnoreCase)) continue;
            Add(directory, ModSource.Local);
        }
        latestBackups = catalog.Where(m => m.WorkshopId != null && m.BackupAt.HasValue)
            .GroupBy(m => m.WorkshopId!).ToDictionary(g => g.Key, g => g.Max(m => m.BackupAt));
        foreach (var directory in Subdirectories(workshopDirectory))
        {
            if (IsSteamId(Path.GetFileName(directory))) Add(directory, ModSource.Workshop);
        }
        if (!string.IsNullOrWhiteSpace(gameDirectory))
        {
            string state = StatePath(gameDirectory);
            var current = ReadPlan(state, Current(state));
            var overlay = current?.Overlay.ToHashSet(StringComparer.OrdinalIgnoreCase) ?? [];
            foreach (var directory in Subdirectories(GameMods(gameDirectory)))
                if (!overlay.Contains(Path.GetFileName(directory))) Add(directory, ModSource.Game);
            if (current != null)
                foreach (var directory in Subdirectories(Path.Combine(state, current.Id, "held"))) Add(directory, ModSource.Game);
        }
        return catalog;

        void Add(string directory, ModSource source)
        {
            string name = Path.GetFileName(directory);
            var file = Path.Combine(directory, Manifest);
            bool skin = !File.Exists(file);
            if (skin)
            {
                file = Path.Combine(directory, "ModInfo.xml");
                if (source == ModSource.Game || !File.Exists(file)) return;
            }
            try
            {
                var xml = LoadManifest(file);
                string? package = null;
                string? title;
                if (skin)
                {
                    if (xml.Root?.Name != "ModInfo" ||
                        (xml.Root.Element("FaceInfo") == null && xml.Root.Element("ClothInfo") == null)) return;
                    title = (string?)xml.Root.Element("ClothInfo")?.Element("Name");
                    string info = Path.Combine(directory, "ItemInfo.xml");
                    if (File.Exists(info))
                    {
                        try { title = (string?)LoadManifest(info).Root?.Element("Title") ?? title; }
                        catch (XmlException) { }
                    }
                }
                else
                {
                    if (xml.Root?.Name != "NormalInvitation") return;
                    var workshop = xml.Root.Element("Workshop");
                    package = (string?)workshop?.Element("ID");
                    title = (string?)workshop?.Element("Title");
                }
                BackupMetadata? backup = null;
                if (source == ModSource.Local && File.Exists(Path.Combine(directory, BackupInfo)))
                {
                    try
                    {
                        var metadata = ReadJson<BackupMetadata>(Path.Combine(directory, BackupInfo));
                        if (IsSteamId(metadata.WorkshopId)) backup = metadata;
                    }
                    catch (JsonException) { }
                }
                string? id = source == ModSource.Workshop ? name : backup?.WorkshopId;
                DateTimeOffset? updated = backup?.WorkshopUpdated;
                DateTimeOffset? backedUp = backup?.BackedUp;
                if (source == ModSource.Workshop)
                {
                    if (times.TryGetValue(name, out var time)) updated = time;
                    backedUp = latestBackups.GetValueOrDefault(name);
                }
                catalog.Add(new ModEntry(source + ":" + name, string.IsNullOrWhiteSpace(title) ? name : title.Trim(),
                    string.IsNullOrEmpty(package) || package == "-1" ? backup?.WorkshopId ?? name : package,
                    source, directory, updated, backedUp, id) { IsSkin = skin });
            }
            catch (XmlException) { } // The game's loader also ignores malformed manifests.
        }
    }

    public static string Backup(ModEntry item, string localModsDirectory)
    {
        if (item.Source != ModSource.Workshop || !IsSteamId(item.WorkshopId))
            throw new InvalidOperationException("Workshop の MOD を選んでください。");
        Directory.CreateDirectory(localModsDirectory);
        var now = DateTimeOffset.UtcNow;
        string suffix = Guid.NewGuid().ToString("N");
        string name = $"{item.WorkshopId}_{now.ToLocalTime():yyyyMMdd_HHmmss}_{suffix[..8]}";
        string temp = Path.Combine(localModsDirectory, ".lor-copy-" + suffix);
        string destination = Path.Combine(localModsDirectory, name);
        try
        {
            CopyMod(item.DirectoryPath, temp);
            using (var output = new FileStream(Path.Combine(temp, BackupInfo), FileMode.CreateNew))
                JsonSerializer.Serialize(output, new BackupMetadata(item.WorkshopId!, now, item.UpdatedAt));
            Directory.Move(temp, destination);
            return destination;
        }
        finally { DeleteCopy(temp); }
    }

    public static IReadOnlyList<string> ReadActiveKeys(string saveDirectory, IReadOnlyList<ModEntry> catalog, string? gameDirectory = null)
    {
        var chosen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (!string.IsNullOrWhiteSpace(gameDirectory))
        {
            string state = StatePath(gameDirectory);
            var plan = ReadPlan(state, Current(state));
            if (plan?.SelectedKeys != null) chosen.UnionWith(plan.SelectedKeys);
        }
        var installed = catalog.Where(m => !m.IsSkin && (m.Source != ModSource.Local || chosen.Contains(m.Key)))
            .OrderBy(m => chosen.Contains(m.Key) ? 0 : m.Source == ModSource.Game ? 1 : 2)
            .GroupBy(m => m.PackageId).ToDictionary(g => g.Key, g => g.First().Key);
        return ModSelectionFile.Read(Path.Combine(saveDirectory, "ModSetting.save")).Enabled
            .Where(installed.ContainsKey).Select(id => installed[id]).Distinct().ToArray();
    }

    private static Dictionary<string, DateTimeOffset> ReadWorkshopTimes(string path)
    {
        var result = new Dictionary<string, DateTimeOffset>();
        if (string.IsNullOrWhiteSpace(path)) return result;
        var root = Directory.GetParent(Path.TrimEndingDirectorySeparator(path))?.Parent;
        if (root == null) return result;
        var acf = Path.Combine(root.FullName, "appworkshop_1256670.acf");
        if (!File.Exists(acf)) return result;
        try
        {
            var installed = SteamKeyValues.ReadFile(acf).Child("AppWorkshop")?.Child("WorkshopItemsInstalled");
            if (installed != null)
                foreach (var (id, data) in installed.Children)
                    if (long.TryParse(data.Value("timeupdated"), CultureInfo.InvariantCulture, out var time) && time > 0 && time <= 253402300799L)
                        result[id] = DateTimeOffset.FromUnixTimeSeconds(time);
        }
        catch (IOException) { }
        catch (InvalidDataException) { }
        return result;
    }

    private static XDocument LoadManifest(string path)
    {
        using var reader = XmlReader.Create(path, new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, MaxCharactersInDocument = 16 * 1024 * 1024 });
        return XDocument.Load(reader, LoadOptions.PreserveWhitespace);
    }

    private static bool IsSteamId(string? id) => ulong.TryParse(id, NumberStyles.None, CultureInfo.InvariantCulture, out var value) && value > 0;

    private static IEnumerable<string> Subdirectories(string path) =>
        !string.IsNullOrWhiteSpace(path) && Directory.Exists(path) ? Directory.GetDirectories(path) : [];

    private static T ReadJson<T>(string path) where T : class =>
        JsonSerializer.Deserialize<T>(File.ReadAllBytes(path)) ?? throw new InvalidDataException("管理ファイルの形式を確認してください。");

    private static void CopyMod(string source, string destination)
    {
        string from = Path.TrimEndingDirectorySeparator(Path.GetFullPath(source)) + Path.DirectorySeparatorChar;
        string to = Path.TrimEndingDirectorySeparator(Path.GetFullPath(destination)) + Path.DirectorySeparatorChar;
        if (to.StartsWith(from, StringComparison.OrdinalIgnoreCase)) throw new IOException("コピー先が MOD の内部です。");
        Copy(new DirectoryInfo(source), destination);

        static void Copy(DirectoryInfo directory, string target)
        {
            if ((directory.Attributes & FileAttributes.ReparsePoint) != 0)
                throw new IOException($"リンクを含む MOD はコピーできません。\n{directory.FullName}");
            Directory.CreateDirectory(target);
            foreach (var entry in directory.EnumerateFileSystemInfos())
            {
                if ((entry.Attributes & FileAttributes.ReparsePoint) != 0)
                    throw new IOException($"リンクを含む MOD はコピーできません。\n{entry.FullName}");
                var dest = Path.Combine(target, entry.Name);
                if (entry is DirectoryInfo dir) Copy(dir, dest);
                else File.Copy(entry.FullName, dest);
            }
        }
    }

    private static void DeleteCopy(string directory)
    {
        if (!Directory.Exists(directory)) return;
        // Remove read-only bits on our private copies. Never descend through a junction.
        var info = new DirectoryInfo(directory);
        if ((info.Attributes & FileAttributes.ReparsePoint) == 0)
        {
            foreach (var entry in info.EnumerateFileSystemInfos())
            {
                if (entry is DirectoryInfo child) DeleteCopy(child.FullName);
                else
                {
                    if ((entry.Attributes & FileAttributes.ReparsePoint) == 0) entry.Attributes &= ~FileAttributes.ReadOnly;
                    entry.Delete();
                }
            }
            info.Attributes &= ~FileAttributes.ReadOnly;
        }
        info.Delete();
    }
}
