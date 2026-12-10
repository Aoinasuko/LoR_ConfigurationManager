using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Xml.Linq;

namespace RuinaProfiles;

public static partial class Mods
{
    private sealed record Owner(string Manager, string Saves);
    private sealed record Plan(string Id, string[] Overlay, string[] Hidden, string[]? SelectedKeys = null);
    private sealed record Pending(string? Before, string? After, bool HadSetting);
    private const string OverlayMarker = ".lor-profile-overlay";

    private static string GameMods(string game) => Path.Combine(game, "LibraryOfRuina_Data", "Mods");
    private static string StatePath(string game) => Path.Combine(game, "LibraryOfRuina_Data", ".LoR-ConfigurationManager");
    private static string? Current(string state) => File.Exists(Path.Combine(state, "current")) ?
        File.ReadAllText(Path.Combine(state, "current")).Trim() : null;

    public static void Apply(string gameDirectory, string saveDirectory, IReadOnlyList<ModEntry> catalog,
        IEnumerable<string> selectedKeys)
    {
        var keys = selectedKeys.Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        var byKey = catalog.ToDictionary(m => m.Key, StringComparer.OrdinalIgnoreCase);
        var chosen = keys.Select(key => byKey.TryGetValue(key, out var item) ? item :
            throw new InvalidOperationException("選択した MOD が見つかりません。MOD 一覧を確認してください。\n" + key)).ToList();
        if (chosen.Any(m => m.IsSkin))
            throw new InvalidOperationException("外見専用のアイテムはゲームが Workshop から直接読み込みます。");
        var duplicate = chosen.GroupBy(m => m.PackageId).FirstOrDefault(g => g.Count() > 1);
        if (duplicate != null)
            throw new InvalidOperationException("同じパッケージ ID の MOD は 1 つだけ選択してください。\n" + duplicate.Key);

        using var gate = Enter(gameDirectory);
        string state = StatePath(gameDirectory);
        string mods = GameMods(gameDirectory);
        Directory.CreateDirectory(mods);
        Directory.CreateDirectory(saveDirectory);
        string setting = Path.Combine(saveDirectory, "ModSetting.save");
        EnsureState(state, saveDirectory, setting);
        Recover(state, mods, setting);
        string id = Guid.NewGuid().ToString("N");
        string folder = Path.Combine(state, id);
        var overlay = new List<string>();
        var hidden = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        Directory.CreateDirectory(Path.Combine(folder, "copies"));
        Directory.CreateDirectory(Path.Combine(folder, "held"));
        try
        {
            string steamContent = GameInstallation.GuessWorkshopDirectory(gameDirectory);
            foreach (var item in chosen)
            {
                // The native loader resolves a package ID to its first local entry, then to
                // the first Workshop entry. Temporarily park only competing game-local folders.
                foreach (var gameMod in catalog.Where(m => m.Source == ModSource.Game && m.PackageId == item.PackageId && m.Key != item.Key))
                    hidden.Add(Path.GetFileName(gameMod.DirectoryPath));
                bool duplicateWorkshop = item.Source == ModSource.Workshop &&
                    catalog.Any(m => !m.IsSkin && m.Source == ModSource.Workshop && m.PackageId == item.PackageId && m.Key != item.Key);
                bool externalWorkshop = item.Source == ModSource.Workshop &&
                    (steamContent.Length == 0 || !string.Equals(Path.Combine(steamContent, item.WorkshopId!),
                        Path.GetFullPath(item.DirectoryPath), StringComparison.OrdinalIgnoreCase));
                if (item.Source != ModSource.Local && !duplicateWorkshop && !externalWorkshop) continue;
                string name = $"LoRP_{id}_{overlay.Count}";
                string copy = Path.Combine(folder, "copies", name);
                CopyMod(item.DirectoryPath, copy);
                // Folder-based fallback IDs must stay identical after a backup or projection.
                var xml = LoadManifest(Path.Combine(copy, Manifest));
                var workshop = xml.Root?.Element("Workshop");
                if (workshop == null && xml.Root != null)
                {
                    workshop = new XElement("Workshop");
                    xml.Root.Add(workshop);
                }
                var declared = (string?)workshop?.Element("ID");
                if (string.IsNullOrEmpty(declared) || declared == "-1")
                {
                    workshop!.SetElementValue("ID", item.PackageId);
                    string manifest = Path.Combine(copy, Manifest);
                    File.SetAttributes(manifest, File.GetAttributes(manifest) & ~FileAttributes.ReadOnly);
                    xml.Save(manifest, SaveOptions.DisableFormatting);
                }
                using (var marker = new StreamWriter(new FileStream(Path.Combine(copy, OverlayMarker), FileMode.CreateNew)))
                    marker.Write(id);
                overlay.Add(name);
            }
            var prior = ModSelectionFile.Read(setting);
            var allIds = catalog.Where(m => !m.IsSkin).Select(m => m.PackageId).Distinct().ToArray();
            var order = prior.Order.Intersect(allIds).Concat(allIds).Distinct().ToArray();
            var activeIds = chosen.Select(m => m.PackageId).ToHashSet();
            File.WriteAllBytes(Path.Combine(folder, "selection.save"), ModSelectionFile.Encode(order, order.Where(activeIds.Contains)));
            var plan = new Plan(id, overlay.ToArray(), hidden.ToArray(), keys);
            File.WriteAllText(Path.Combine(folder, "plan.json"), JsonSerializer.Serialize(plan));
            Transition(state, mods, setting, Current(state), id);
        }
        finally
        {
            if (Current(state) != id && !File.Exists(Path.Combine(state, "pending.json"))) DiscardPlan(state, id);
        }
    }

    public static void Restore(string gameDirectory, string saveDirectory)
    {
        using var gate = Enter(gameDirectory);
        string state = StatePath(gameDirectory);
        if (!Directory.Exists(state)) return;
        string setting = Path.Combine(saveDirectory, "ModSetting.save");
        VerifyOwner(state, saveDirectory);
        Recover(state, GameMods(gameDirectory), setting);
        string? previous = Current(state);
        if (previous != null) Transition(state, GameMods(gameDirectory), setting, previous, null);
        // Retire by atomic rename, so interruption cannot leave a half-owned state behind.
        string retired = state + ".retired-" + Guid.NewGuid().ToString("N");
        Directory.Move(state, retired);
        try
        {
            File.Delete(Path.Combine(retired, "original.save"));
            File.Delete(Path.Combine(retired, "rollback.save"));
            File.Delete(Path.Combine(retired, "owner.json"));
            Directory.Delete(retired, false);
        }
        catch (IOException) { } // Preserve unrecognised or externally locked files.
        catch (UnauthorizedAccessException) { }
    }

    public static void RecoverDeployment(string gameDirectory, string saveDirectory)
    {
        if (string.IsNullOrWhiteSpace(gameDirectory)) return;
        string state = StatePath(gameDirectory);
        if (!Directory.Exists(state)) return;
        using var gate = Enter(gameDirectory);
        VerifyOwner(state, saveDirectory);
        Recover(state, GameMods(gameDirectory), Path.Combine(saveDirectory, "ModSetting.save"));
    }

    private static void EnsureState(string state, string saves, string setting)
    {
        if (Directory.Exists(state)) { VerifyOwner(state, saves); return; }
        string staging = state + ".new-" + Guid.NewGuid().ToString("N");
        Directory.CreateDirectory(staging);
        try
        {
            File.WriteAllText(Path.Combine(staging, "owner.json"), JsonSerializer.Serialize(new Owner(AppContext.BaseDirectory, Path.GetFullPath(saves))));
            if (File.Exists(setting)) File.Copy(setting, Path.Combine(staging, "original.save"));
            Directory.Move(staging, state);
        }
        finally { DeleteCopy(staging); }
    }

    private static void VerifyOwner(string state, string saves)
    {
        string file = Path.Combine(state, "owner.json");
        if (!File.Exists(file)) throw new IOException("管理用フォルダ名が既存フォルダと重なっています。\n" + state);
        var owner = ReadJson<Owner>(file);
        if (!string.Equals(owner.Manager, AppContext.BaseDirectory, StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(Path.GetFullPath(saves), owner.Saves, StringComparison.OrdinalIgnoreCase))
            throw new IOException("以前に適用した管理ツールで「元の環境に戻す」を実行してください。\n" + owner.Manager);
    }

    private static void Transition(string state, string mods, string setting, string? before, string? after)
    {
        var pending = new Pending(before, after, File.Exists(setting));
        if (pending.HadSetting) AtomicWrite(Path.Combine(state, "rollback.save"), File.ReadAllBytes(setting));
        AtomicWrite(Path.Combine(state, "pending.json"), JsonSerializer.SerializeToUtf8Bytes(pending));
        try
        {
            TakeDown(state, mods, ReadPlan(state, before));
            PutUp(state, mods, ReadPlan(state, after));
            string config = after == null ? Path.Combine(state, "original.save") : Path.Combine(state, after, "selection.save");
            SetSetting(setting, File.Exists(config) ? config : null);
            if (after == null) File.Delete(Path.Combine(state, "current"));
            else AtomicWrite(Path.Combine(state, "current"), Encoding.UTF8.GetBytes(after));
        }
        catch
        {
            Recover(state, mods, setting);
            throw;
        }
        Recover(state, mods, setting);
    }

    private static void Recover(string state, string mods, string setting)
    {
        string journal = Path.Combine(state, "pending.json");
        if (!File.Exists(journal)) return;
        var move = ReadJson<Pending>(journal);
        bool committed = Current(state) == move.After;
        if (!committed)
        {
            TakeDown(state, mods, ReadPlan(state, move.After));
            PutUp(state, mods, ReadPlan(state, move.Before));
            SetSetting(setting, move.HadSetting ? Path.Combine(state, "rollback.save") : null);
        }
        string? discard = committed ? move.Before : move.After;
        File.Delete(journal);
        if (discard != null) DiscardPlan(state, discard);
    }

    private static void PutUp(string state, string mods, Plan? plan)
    {
        if (plan == null) return;
        var folder = Path.Combine(state, plan.Id);
        foreach (string name in plan.Hidden)
        {
            string held = Path.Combine(folder, "held", name);
            if (!Directory.Exists(held)) Directory.Move(Path.Combine(mods, name), held);
        }
        foreach (string name in plan.Overlay)
        {
            string staged = Path.Combine(folder, "copies", name);
            string dest = Path.Combine(mods, name);
            if (Directory.Exists(staged)) Directory.Move(staged, dest);
            else EnsureProjection(dest, plan.Id);
        }
    }

    private static void TakeDown(string state, string mods, Plan? plan)
    {
        if (plan == null) return;
        var folder = Path.Combine(state, plan.Id);
        foreach (string name in plan.Overlay)
        {
            string staged = Path.Combine(folder, "copies", name);
            string source = Path.Combine(mods, name);
            if (Directory.Exists(staged)) continue;
            EnsureProjection(source, plan.Id);
            Directory.Move(source, staged);
        }
        foreach (string name in plan.Hidden)
        {
            string held = Path.Combine(folder, "held", name);
            if (Directory.Exists(held)) Directory.Move(held, Path.Combine(mods, name));
        }
    }

    private static void EnsureProjection(string path, string id)
    {
        string marker = Path.Combine(path, OverlayMarker);
        if (!File.Exists(marker) || File.ReadAllText(marker) != id)
            throw new IOException("管理中の MOD フォルダが外部で変更されています。\n" + path);
    }

    private static void SetSetting(string destination, string? source)
    {
        if (source == null) File.Delete(destination);
        else AtomicWrite(destination, File.ReadAllBytes(source));
    }

    private static void AtomicWrite(string path, byte[] data)
    {
        string temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                stream.Write(data);
                stream.Flush(true);
            }
            File.Move(temporary, path, overwrite: true);
        }
        finally { File.Delete(temporary); }
    }

    private static Plan? ReadPlan(string state, string? id)
    {
        if (id == null) return null;
        if (!Guid.TryParseExact(id, "N", out _)) throw new InvalidDataException("MOD 管理記録が破損しています。");
        var plan = ReadJson<Plan>(Path.Combine(state, id, "plan.json"));
        if (plan.Id != id || !plan.Overlay.Concat(plan.Hidden).All(IsFolderName) ||
            plan.Overlay.Any(name => !name.StartsWith("LoRP_" + id + "_", StringComparison.Ordinal)))
            throw new InvalidDataException("MOD 管理記録のフォルダ名が不正です。");
        return plan;
    }

    private static bool IsFolderName(string name) => !string.IsNullOrWhiteSpace(name) && name != "." && name != ".." &&
        name == Path.GetFileName(name) && name.IndexOfAny(Path.GetInvalidFileNameChars()) < 0;

    private static void DiscardPlan(string state, string id)
    {
        if (!Guid.TryParseExact(id, "N", out _)) throw new InvalidDataException();
        string folder = Path.Combine(state, id);
        if (!Directory.Exists(folder)) return;
        try
        {
            // 'held' can contain original user folders. It must already be empty before
            // removing any private plan files. Never recursively remove it or its parent.
            string held = Path.Combine(folder, "held");
            if (Directory.Exists(held)) Directory.Delete(held, false);
            DeleteCopy(Path.Combine(folder, "copies"));
            File.Delete(Path.Combine(folder, "plan.json"));
            File.Delete(Path.Combine(folder, "selection.save"));
            Directory.Delete(folder, false);
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    private static FileStream Enter(string game)
    {
        if (!Directory.Exists(Path.Combine(game, "LibraryOfRuina_Data")))
            throw new DirectoryNotFoundException("LibraryOfRuina_Data が見つかりません。ゲームフォルダを確認してください。");
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(Path.GetFullPath(game).TrimEnd('\\').ToUpperInvariant()));
        string lockFile = Path.Combine(Path.GetTempPath(), "LoRProfiles-" + Convert.ToHexString(hash) + ".lock");
        try { return new FileStream(lockFile, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None, 1, FileOptions.DeleteOnClose); }
        catch (IOException ex) { throw new IOException("別の操作が MOD を切り替えています。", ex); }
    }
}
