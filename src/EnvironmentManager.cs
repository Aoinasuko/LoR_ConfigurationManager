using System.Text.Json;

namespace RuinaProfiles;

internal sealed class EnvironmentManager
{
    public string Root { get; }
    public string LocalMods => Path.Combine(Root, "LocalMods");
    private string Journal => Path.Combine(Root, "Instance", ".manager", "environment-switch.json");
    public bool Pending => File.Exists(Journal);
    public ProfileStore Profiles { get; }
    public GameInstallation Game { get; }
    private sealed record Change(string? Target, string[] Keys);

    public EnvironmentManager(string root, GameInstallation game)
    {
        Root = root;
        Game = game;
        Profiles = new ProfileStore(root, game.SaveDirectory);
        Directory.CreateDirectory(LocalMods);
        Directory.CreateDirectory(Path.Combine(Root, "Instance"));
    }

    public IReadOnlyList<ModEntry> Scan() => Mods.Scan(Game.GameDirectory, Game.WorkshopDirectory, LocalMods);

    // A newly registered project can be selected before its first automatic copy.
    // Deployment always scans the files actually present after the update.
    public IReadOnlyList<ModEntry> SelectableMods()
    {
        var installed = Scan();
        if (!Game.AutoUpdateDevelopmentMods) return installed;
        var catalog = installed.ToList();
        foreach (var item in Game.DevelopmentMods)
        {
            var target = Path.Combine(LocalMods, item.TargetFolder);
            if (Path.Exists(target)) continue;
            catalog.Add(new ModEntry($"Local:{item.TargetFolder}", $"{item.TargetFolder}（初回適用時に更新）",
                item.PackageId, ModSource.Local, target, null, null, null));
        }
        return catalog;
    }

    public static void EnsureGameClosed()
    {
        if (GameInstallation.IsGameRunning())
            throw new InvalidOperationException("ゲームを終了し、Steamの同期が完了してから操作してください。");
    }

    public void Recover()
    {
        EnsureGameClosed();
        Mods.RecoverDevelopmentUpdates(LocalMods);
        Profiles.Recover();
        if (!Pending) return;
        var change = JsonSerializer.Deserialize<Change>(File.ReadAllBytes(Journal))
            ?? throw new InvalidDataException("環境の切替記録を読み込めません。");
        Mods.RecoverDeployment(Game.GameDirectory, Game.SaveDirectory);
        Finish(change, change.Target == null ? [] : Scan());
    }

    public int UpdateDevelopmentMods(IReadOnlyList<DevelopmentMod> items)
    {
        EnsureGameClosed();
        if (Pending || File.Exists(Path.Combine(Root, "Instance", ".manager", "switch.json")))
            throw new InvalidOperationException("前回の環境切り替えを完了してから、開発中のMODを更新してください。");
        return Mods.UpdateDevelopmentMods(LocalMods, items);
    }

    // Only explicit applications and launches refresh development files. Recovery and
    // playtest teardown must be able to restore a profile while its source is offline.
    public int PrepareForPlay(ProfileInfo profile)
    {
        EnsureGameClosed();
        Game.ValidateGame();
        Mods.RecoverDevelopmentUpdates(LocalMods);
        if (!Game.AutoUpdateDevelopmentMods) return 0;
        var selected = profile.SelectedMods.ToHashSet(StringComparer.OrdinalIgnoreCase);
        var updates = Game.DevelopmentMods.Where(m => selected.Contains($"Local:{m.TargetFolder}")).ToArray();
        return updates.Length == 0 ? 0 : UpdateDevelopmentMods(updates);
    }

    public void ChangeTo(ProfileInfo? profile)
    {
        EnsureGameClosed();
        Game.ValidateGame();
        Profiles.Recover();
        Profiles.ValidateLive();
        Profiles.FinishObservedPlay(Game.AutoBackupAfterPlay);
        Mods.RecoverDeployment(Game.GameDirectory, Game.SaveDirectory);
        IReadOnlyList<ModEntry> catalog = profile == null ? [] : Scan();
        var change = new Change(profile?.Id, profile?.SelectedMods ?? []);
        if (profile != null) ValidateSelection(change.Keys, catalog);
        // Record the exact paths as well as the selection, even when using Steam auto-detection.
        Game.Save(Root);
        Directory.CreateDirectory(Path.GetDirectoryName(Journal)!);
        string staging = Journal + ".new";
        using (var file = new FileStream(staging, FileMode.Create, FileAccess.Write, FileShare.None))
        {
            JsonSerializer.Serialize(file, change);
            file.Flush(true);
        }
        File.Move(staging, Journal, true);
        Finish(change, catalog);
    }

    private void Finish(Change change, IReadOnlyList<ModEntry> catalog)
    {
        EnsureGameClosed();
        Game.ValidateGame();
        Profiles.ValidateLive();
        if (change.Target == null) Mods.Restore(Game.GameDirectory, Game.SaveDirectory);
        else
        {
            if (!Profiles.List().Any(p => p.Id == change.Target))
                throw new InvalidDataException($"インスタンスが見つかりません。\n{change.Target}");
            ValidateSelection(change.Keys, catalog);
            Mods.Apply(Game.GameDirectory, Game.SaveDirectory, catalog, change.Keys);
        }
        Profiles.Activate(change.Target);
        File.Delete(Journal);
    }

    private static void ValidateSelection(string[] keys, IReadOnlyList<ModEntry> catalog)
    {
        var lookup = catalog.ToDictionary(m => m.Key, StringComparer.OrdinalIgnoreCase);
        var missing = keys.Where(k => !lookup.ContainsKey(k)).ToArray();
        if (missing.Length > 0)
            throw new InvalidOperationException("選択中のMODが見つかりません。元の場所に戻すか、一覧の「未検出」行のチェックを外してください。\n" + string.Join("\n", missing));
        var conflict = keys.Select(k => lookup[k]).GroupBy(m => m.PackageId).FirstOrDefault(g => g.Count() > 1);
        if (conflict != null) throw new InvalidOperationException($"同じパッケージIDのMODを複数選択しています。\n{conflict.Key}");
    }
}
