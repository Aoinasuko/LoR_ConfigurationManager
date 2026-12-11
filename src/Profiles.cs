using System.Text.Json;

namespace RuinaProfiles;

public sealed record ProfileInfo(string Id, string Name, string[] SelectedMods);
public sealed record SaveBackup(string Id, DateTimeOffset CreatedAt, bool BeforeRestore)
{
    public string? PlaySessionId { get; init; }
}

public sealed class ProfileStore
{
    private readonly string instances;
    private readonly string manager;
    private readonly string live;
    private string ActiveFile => Path.Combine(manager, "active.json");
    private string PendingFile => Path.Combine(manager, "switch.json");
    private string ObservedPlayFile => Path.Combine(manager, "observed-play.json");
    private string OriginalSave => Path.Combine(manager, "OriginalSave");
    private sealed record ActiveState(string? Id, string LivePath);
    private sealed record Transfer(Guid Token, string? Target, string LivePath);
    private sealed record ObservedPlay(string Instance, string SessionId);

    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true };

    public ProfileStore(string appRoot, string liveSavePath)
    {
        string app = Path.TrimEndingDirectorySeparator(Path.GetFullPath(appRoot));
        live = Path.TrimEndingDirectorySeparator(Path.GetFullPath(liveSavePath));
        instances = Path.Combine(app, "Instance");
        manager = Path.Combine(instances, ".manager");
        if (Path.GetDirectoryName(live) is null || IsAtOrBelow(app, live) ||
            IsAtOrBelow(live, instances) || IsAtOrBelow(live, Path.Combine(app, "LocalMods")))
            throw new IOException("セーブの保存先とツールの保存先には別々のフォルダーを指定してください。");
    }

    public string? ActiveId
    {
        get
        {
            if (!File.Exists(ActiveFile)) return null;
            var state = Read<ActiveState>(ActiveFile);
            if (state.Id != null)
            {
                CheckLivePath(state.LivePath);
                CheckName(state.Id);
            }
            return state.Id;
        }
    }

    public IReadOnlyList<ProfileInfo> List()
    {
        if (!Directory.Exists(instances)) return [];
        return Directory.EnumerateDirectories(instances)
            .Where(d => !Path.GetFileName(d).StartsWith('.') && File.Exists(Path.Combine(d, "profile.json")))
            .Select(d => GetProfile(Path.GetFileName(d))).OrderBy(p => p.Name, StringComparer.CurrentCultureIgnoreCase).ToList();
    }

    public ProfileInfo Create(string name, bool copyCurrent)
    {
        using var guard = BeginOperation();
        name = name.Trim();
        CheckName(name);
        var profile = new ProfileInfo(name, name, []);
        string destination = ProfileDir(name);
        if (Directory.Exists(destination) || File.Exists(destination))
            throw new IOException("同じ名前のインスタンスまたはフォルダーが既にあります。");
        string stage = Path.Combine(manager, ".create-" + Guid.NewGuid().ToString("N"));
        try
        {
            string save = Path.Combine(stage, "Save");
            Directory.CreateDirectory(save);
            if (copyCurrent)
            {
                ValidateLiveDirectory();
                if (Directory.Exists(live)) CopyContents(live, save, true);
            }
            Write(Path.Combine(stage, "profile.json"), profile);
            Directory.Move(stage, destination);
            return profile;
        }
        finally { TryClean(stage); }
    }

    public void SetMods(string id, IEnumerable<string> keys)
    {
        using var guard = BeginOperation();
        var profile = GetProfile(id);
        Write(Path.Combine(ProfileDir(id), "profile.json"), profile with
        {
            SelectedMods = keys.Distinct(StringComparer.OrdinalIgnoreCase).ToArray()
        });
    }

    public void Recover()
    {
        using var guard = BeginOperation();
    }

    public void ValidateLive() => ValidateLiveDirectory();

    // Keep the observation across GUI restarts. Only the manager's mutex holder writes this
    // file. Recording a running game must never replay a pending live-save transfer.
    internal void RememberObservedPlay(string? sessionId = null)
    {
        if (File.Exists(PendingFile) || ActiveId is not string id) return;
        if (File.Exists(ObservedPlayFile) && Same(Read<ObservedPlay>(ObservedPlayFile).Instance, id)) return;
        Write(ObservedPlayFile, new ObservedPlay(id, sessionId ?? $"gui/{Guid.NewGuid():N}"));
    }

    // Called after checking that the game is closed, before changing its live save.
    internal SaveBackup? FinishObservedPlay(bool autoBackup)
    {
        if (!File.Exists(ObservedPlayFile)) return null;
        var play = Read<ObservedPlay>(ObservedPlayFile);
        SaveBackup? backup = autoBackup && Same(play.Instance, ActiveId)
            ? BackupAfterPlay(play.Instance, play.SessionId) : null;
        File.Delete(ObservedPlayFile);
        return backup;
    }

    public void SyncActive()
    {
        using var guard = BeginOperation();
        if (ActiveId is string active)
        {
            GetProfile(active);
            CaptureLive(ProfileSave(active));
        }
    }

    public void Activate(string? id)
    {
        using var guard = BeginOperation();
        string? departing = ActiveId;
        if (id != null) id = GetProfile(id).Id;
        if (Same(id, departing)) return;
        ValidateLiveDirectory();
        string source = id == null ? OriginalSave : ProfileSave(id);
        RecoverSnapshot(source);
        RequireDirectory(source);
        if (departing != null) GetProfile(departing);
        CaptureLive(departing == null ? OriginalSave : ProfileSave(departing));
        InstallLive(source, id);
    }

    public IReadOnlyList<SaveBackup> Backups(string id)
    {
        GetProfile(id);
        return ReadBackups(id).OrderByDescending(b => b.CreatedAt).ToList();
    }

    public SaveBackup Backup(string id)
    {
        using var guard = BeginOperation();
        return MakeBackup(GetProfile(id).Id, false);
    }

    public SaveBackup BackupAfterPlay(string id, string sessionId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
        using var guard = BeginOperation();
        id = GetProfile(id).Id;
        if (!Same(id, ActiveId))
            throw new InvalidOperationException("プレイしたインスタンスが現在のセーブ保存先と一致しません。");

        const int retentionLimit = 5;
        var automatic = ReadBackups(id, playOnly: true)
            .Where(b => !b.BeforeRestore && !string.IsNullOrWhiteSpace(b.PlaySessionId) && b.CreatedAt != default)
            .OrderByDescending(b => b.CreatedAt).ThenByDescending(b => b.Id, StringComparer.Ordinal).ToList();
        var current = automatic.FirstOrDefault(b => b.PlaySessionId == sessionId) ?? MakeBackup(id, false, sessionId);
        // Retire each expired snapshot by rename before removing its files. A retry can
        // finish cleanup after interruption without exposing a partially deleted backup.
        string retired = Path.Combine(manager, ".expired-play-backup");
        CleanTree(retired);
        foreach (var expired in automatic.Where(b => b.Id != current.Id).Skip(retentionLimit - 1))
        {
            Directory.Move(BackupDir(id, expired.Id), retired);
            CleanTree(retired);
        }
        return current;
    }

    private IEnumerable<SaveBackup> ReadBackups(string id, bool playOnly = false)
    {
        string root = Path.Combine(ProfileDir(id), "Backups");
        NoLink(root);
        if (!Directory.Exists(root)) yield break;
        foreach (string dir in Directory.EnumerateDirectories(root, playOnly ? "play-*" : "*"))
        {
            string name = Path.GetFileName(dir);
            if (name.StartsWith('.') || !File.Exists(Path.Combine(dir, "backup.json"))) continue;
            SaveBackup backup;
            try { backup = GetBackup(id, name); }
            catch (Exception ex) when (playOnly && ex is JsonException or InvalidDataException)
            {
                // A record of unknown origin must never be included in retention.
                continue;
            }
            yield return backup;
        }
    }

    public void Restore(string id, string backupId)
    {
        using var guard = BeginOperation();
        id = GetProfile(id).Id;
        var backup = GetBackup(id, backupId);
        string source = Path.Combine(BackupDir(id, backup.Id), "Save");
        RequireDirectory(source);
        MakeBackup(id, true);
        ReplaceSnapshot(source, ProfileSave(id), false);
        if (Same(id, ActiveId)) InstallLive(ProfileSave(id), id);
    }

    private SaveBackup MakeBackup(string id, bool beforeRestore, string? playSessionId = null)
    {
        string source = ProfileSave(id);
        if (Same(id, ActiveId)) CaptureLive(source);
        RecoverSnapshot(source);
        RequireDirectory(source);
        var now = DateTimeOffset.Now;
        string suffix = Guid.NewGuid().ToString("N")[..8];
        string prefix = playSessionId == null ? "" : "play-";
        var backup = new SaveBackup($"{prefix}{now:yyyyMMdd-HHmmss-fff}-{suffix}", now, beforeRestore)
        {
            PlaySessionId = playSessionId
        };
        string destination = BackupDir(id, backup.Id);
        string stage = Path.Combine(manager, ".backup-" + Guid.NewGuid().ToString("N"));
        try
        {
            string files = Path.Combine(stage, "Save");
            Directory.CreateDirectory(files);
            CopyContents(source, files, false);
            Write(Path.Combine(stage, "backup.json"), backup);
            Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
            Directory.Move(stage, destination);
        }
        finally { TryClean(stage); }
        return backup;
    }

    private FileStream BeginOperation()
    {
        NoLink(instances);
        NoLink(manager);
        Directory.CreateDirectory(manager);
        string lockFile = Path.Combine(manager, "operation.lock");
        NoLink(lockFile);
        var guard = new FileStream(lockFile, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        try
        {
            if (File.Exists(PendingFile)) FinishTransfer(Read<Transfer>(PendingFile));
            return guard;
        }
        catch { guard.Dispose(); throw; }
    }

    private void CaptureLive(string dest)
    {
        ValidateLiveDirectory();
        if (!Directory.Exists(live) && ActiveId != null)
            throw new IOException($"適用中のセーブフォルダーが見つかりません。保存先を確認してください。\n{live}");
        ReplaceSnapshot(live, dest, true);
    }

    // Keep both versions until the replacement directory has its final name.
    private static void ReplaceSnapshot(string source, string dest, bool fromLive)
    {
        RecoverSnapshot(dest);
        string stage = dest + ".new-" + Guid.NewGuid().ToString("N");
        string previous = dest + ".previous";
        try
        {
            Directory.CreateDirectory(stage);
            if (Directory.Exists(source)) CopyContents(source, stage, fromLive);
            if (Directory.Exists(dest)) Directory.Move(dest, previous);
            try { Directory.Move(stage, dest); }
            catch
            {
                if (Directory.Exists(previous) && !Directory.Exists(dest)) Directory.Move(previous, dest);
                throw;
            }
            TryClean(previous);
        }
        finally { TryClean(stage); }
    }

    private static void RecoverSnapshot(string dest)
    {
        NoLink(dest);
        string previous = dest + ".previous";
        NoLink(previous);
        if (!Directory.Exists(previous)) return;
        if (Directory.Exists(dest)) CleanTree(previous);
        else Directory.Move(previous, dest);
    }

    // Stage on the live volume so each move is an atomic rename, including across Steam libraries.
    private void InstallLive(string source, string? target)
    {
        ValidateLiveDirectory();
        RequireDirectory(source);
        var transfer = new Transfer(Guid.NewGuid(), target, live);
        string work = TransferDir(transfer);
        bool published = false;
        try
        {
            string incoming = Path.Combine(work, "incoming");
            Directory.CreateDirectory(incoming);
            CopyContents(source, incoming, true);
            Directory.CreateDirectory(Path.Combine(work, "previous"));
            Write(PendingFile, transfer);
            published = true;
            FinishTransfer(transfer);
        }
        finally
        {
            if (!published) TryClean(work);
        }
    }

    private string TransferDir(Transfer transfer)
    {
        CheckLivePath(transfer.LivePath);
        if (transfer.Token == Guid.Empty) throw new InvalidDataException("切替記録が破損しています。");
        return Path.Combine(Path.GetDirectoryName(live)!, ".ruina-switch-" + transfer.Token.ToString("N"));
    }

    // A pending transfer is replayable after interruption at either rename boundary.
    private void FinishTransfer(Transfer transfer)
    {
        if (transfer.Target != null) GetProfile(transfer.Target);
        string work = TransferDir(transfer);
        string incoming = Path.Combine(work, "incoming");
        string previous = Path.Combine(work, "previous");
        RequireDirectory(incoming);
        RequireDirectory(previous);
        NoLink(live);
        Directory.CreateDirectory(live);
        string evacuated = Path.Combine(work, "evacuated");
        if (!File.Exists(evacuated))
        {
            foreach (var path in Directory.GetFileSystemEntries(live).Where(IsSaveEntry))
                MoveEntry(path, Path.Combine(previous, Path.GetFileName(path)));
            using (var marker = new FileStream(evacuated, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                marker.Flush(true);
        }
        foreach (var path in Directory.GetFileSystemEntries(incoming))
            MoveEntry(path, Path.Combine(live, Path.GetFileName(path)));
        Write(ActiveFile, new ActiveState(transfer.Target, live));
        File.Delete(PendingFile);
        TryClean(work);
    }

    private static void MoveEntry(string source, string destination)
    {
        NoLink(source);
        if (Directory.Exists(destination) || File.Exists(destination))
            throw new IOException($"切替中に同名のデータが書き込まれました。ゲームを終了して次のデータを退避し、もう一度お試しください。\n{destination}");
        if (Directory.Exists(source)) Directory.Move(source, destination);
        else File.Move(source, destination);
    }

    private static bool IsSaveEntry(string path)
    {
        string name = Path.GetFileName(path);
        return !Same(name, "ModSetting.save") && !Same(name, "steam_autocloud.vdf") &&
               !Same(name, "Unity") && !Same(name, "Player.log") && !Same(name, "Player-prev.log");
    }

    private static void CopyContents(string from, string into, bool filter)
    {
        NoLink(from);
        foreach (string path in Directory.EnumerateFileSystemEntries(from))
        {
            if (filter && !IsSaveEntry(path)) continue;
            NoLink(path);
            string destination = Path.Combine(into, Path.GetFileName(path));
            if (Directory.Exists(path))
            {
                Directory.CreateDirectory(destination);
                CopyContents(path, destination, false);
            }
            else File.Copy(path, destination);
        }
    }

    private void ValidateLiveDirectory()
    {
        NoLink(live);
        if (!Directory.Exists(live)) return;
        if (Directory.Exists(Path.Combine(live, "LibraryOfRuina_Data")) || File.Exists(Path.Combine(live, "LibraryOfRuina.exe")))
            throw new IOException("ゲーム本体ではなく、セーブデータのフォルダーを指定してください。");
        string standard = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            "AppData", "LocalLow", "Project Moon", "LibraryOfRuina");
        if (Same(live, standard) || !Directory.EnumerateFileSystemEntries(live).Any() ||
            Same(ReadActivePath(), live)) return;
        bool recognized = File.Exists(Path.Combine(live, "ModSetting.save")) ||
            Directory.EnumerateFiles(live, "save_slot_*.dat").Select(Path.GetFileNameWithoutExtension)
                .Any(name => int.TryParse(name!.AsSpan("save_slot_".Length), out var slot) && slot > 0);
        if (!recognized)
            throw new IOException($"セーブデータのフォルダーを確認できません。Library of Ruina の保存先を指定してください。\n{live}");
    }

    private string? ReadActivePath() =>
        File.Exists(ActiveFile) && Read<ActiveState>(ActiveFile) is { Id: not null } state ? state.LivePath : null;

    private void CheckLivePath(string path)
    {
        if (!Same(live, path)) throw new IOException($"切替中のセーブ保存先が異なります。設定を次の場所に戻してください。\n{path}");
    }

    private ProfileInfo GetProfile(string id)
    {
        string directory = ProfileDir(id);
        var info = Read<ProfileInfo>(Path.Combine(directory, "profile.json"));
        if (!Same(info.Id, id) || string.IsNullOrWhiteSpace(info.Name) || info.SelectedMods is null)
            throw new InvalidDataException($"インスタンスの設定に誤りがあります。\n{directory}");
        return info;
    }

    private SaveBackup GetBackup(string id, string backupId)
    {
        var backup = Read<SaveBackup>(Path.Combine(BackupDir(id, backupId), "backup.json"));
        if (!Same(backup.Id, backupId)) throw new InvalidDataException("バックアップの記録が破損しています。");
        return backup;
    }

    private string ProfileDir(string id)
    {
        CheckName(id);
        var path = Path.Combine(instances, id);
        NoLink(path);
        return path;
    }

    private string ProfileSave(string id) => Path.Combine(ProfileDir(id), "Save");
    private string BackupDir(string id, string backupId)
    {
        CheckName(backupId);
        string dir = Path.Combine(ProfileDir(id), "Backups", backupId);
        NoLink(dir);
        return dir;
    }

    private static void CheckName(string name)
    {
        if (string.IsNullOrWhiteSpace(name) || name.Length > 110 || name.StartsWith('.') || name.EndsWith('.') ||
            name != name.Trim() || name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 ||
            System.Text.RegularExpressions.Regex.IsMatch(name, @"^(CON|PRN|AUX|NUL|CONIN\$|CONOUT\$|COM[1-9¹²³]|LPT[1-9¹²³])(\.|$)", System.Text.RegularExpressions.RegexOptions.IgnoreCase))
            throw new ArgumentException("インスタンス名に使えるフォルダー名を入力してください。");
    }

    private static bool Same(string? a, string? b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);
    private static bool IsAtOrBelow(string value, string root) =>
        Same(value, root) || value.StartsWith(Path.TrimEndingDirectorySeparator(root) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);

    // A replaced junction anywhere on the path must not redirect reads, moves, or cleanup.
    private static void NoLink(string path)
    {
        for (string? p = path; p != null; p = Path.GetDirectoryName(p))
        {
            try
            {
                if ((File.GetAttributes(p) & FileAttributes.ReparsePoint) != 0)
                    throw new IOException($"リンクを経由する保存先は使用できません。\n{p}");
            }
            catch (FileNotFoundException) { }
            catch (DirectoryNotFoundException) { }
        }
    }

    private static void RequireDirectory(string path)
    {
        NoLink(path);
        if (!Directory.Exists(path)) throw new DirectoryNotFoundException($"セーブのフォルダーが見つかりません。\n{path}");
    }

    private static T Read<T>(string file)
    {
        NoLink(file);
        using var stream = File.OpenRead(file);
        return JsonSerializer.Deserialize<T>(stream, Json) ?? throw new InvalidDataException($"設定を読み込めません。\n{file}");
    }

    private static void Write<T>(string file, T value)
    {
        NoLink(file);
        string tmp = file + ".new-" + Guid.NewGuid().ToString("N");
        try
        {
            using (var stream = new FileStream(tmp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                JsonSerializer.Serialize(stream, value, Json);
                stream.Flush(true);
            }
            File.Move(tmp, file, true);
        }
        finally { if (File.Exists(tmp)) File.Delete(tmp); }
    }

    private static void CleanTree(string path)
    {
        if (!Directory.Exists(path)) return;
        NoLink(path);
        foreach (var entry in Directory.EnumerateFileSystemEntries(path))
        {
            NoLink(entry);
            if (Directory.Exists(entry)) CleanTree(entry);
            else
            {
                var attrs = File.GetAttributes(entry);
                if ((attrs & FileAttributes.ReadOnly) != 0) File.SetAttributes(entry, attrs & ~FileAttributes.ReadOnly);
                File.Delete(entry);
            }
        }
        Directory.Delete(path);
    }

    private static void TryClean(string path)
    {
        try { CleanTree(path); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }
}
