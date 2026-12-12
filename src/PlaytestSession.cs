using System.Diagnostics;
using System.Text.Json;

namespace RuinaProfiles;

// The caller holds the manager's process-wide mutex for Run and Recover.
internal static class PlaytestSession
{
    private static readonly TimeSpan LaunchWindow = TimeSpan.FromSeconds(70);
    private static readonly TimeSpan ExitWindow = TimeSpan.FromSeconds(3);
    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true };

    private sealed class State
    {
        public string JobId { get; set; } = "";
        public string Instance { get; set; } = "";
        public string Phase { get; set; } = "Preparing";
        public int WorkerPid { get; set; } = Environment.ProcessId;
        public DateTimeOffset UpdatedAtUtc { get; set; }
        public string? PreviousId { get; set; }
        public string[] PreviousMods { get; set; } = [];
        public GameInstallation? Installation { get; set; }
        public DateTimeOffset? LaunchRequestedAtUtc { get; set; }
        public bool GameObserved { get; set; }
        public string? AutoBackupId { get; set; }
        public bool Restored { get; set; }
        public string? Error { get; set; }
    }

    internal static int Run(string root, string name, string jobId)
    {
        string directory = PlaytestCommand.JobDirectory(root, jobId);
        string file = Path.Combine(directory, "status.json");
        var state = new State { JobId = jobId, Instance = name };
        Save(file, state, "Preparing", create: true);
        EnvironmentManager? manager = null;
        bool restoreNeeded = false;
        bool launchAccepted = false;
        try
        {
            foreach (var other in Directory.EnumerateDirectories(Path.GetDirectoryName(directory)!))
            {
                if (Same(other, directory)) continue;
                string status = Path.Combine(other, "status.json");
                if (File.Exists(status) && NeedsRecovery(Read(status).Phase))
                    throw new InvalidOperationException($"先に中断したテストを復帰してください。\n{other}");
            }
            EnvironmentManager.EnsureGameClosed();
            manager = new EnvironmentManager(root, GameInstallation.Load(root));
            if (manager.Pending || File.Exists(Path.Combine(root, "Instance", ".manager", "switch.json")))
                throw new InvalidOperationException("前の環境切替が未完了です。管理画面で切替を完了してください。");
            var profiles = manager.Profiles.List();
            var target = profiles.SingleOrDefault(p => Same(p.Id, name))
                ?? throw new InvalidOperationException($"インスタンスが見つかりません。\n{name}");
            state.Instance = target.Id;
            state.PreviousId = manager.Profiles.ActiveId;
            state.Installation = manager.Game;
            manager.PrepareForPlay(target);
            if (state.PreviousId != null)
            {
                if (!profiles.Any(p => Same(p.Id, state.PreviousId)))
                    throw new IOException($"適用中のインスタンスが見つかりません。\n{state.PreviousId}");
                // Its saved profile can contain edits that have not been applied to the game.
                state.PreviousMods = Mods.ReadActiveKeys(manager.Game.SaveDirectory, manager.Scan(),
                    manager.Game.GameDirectory).ToArray();
            }
            Save(file, state, "Applying");
            restoreNeeded = true;
            manager.ChangeTo(target);
            state.LaunchRequestedAtUtc = DateTimeOffset.UtcNow;
            Save(file, state, "Launching");
            try { manager.Game.LaunchModded(); }
            catch { state.LaunchRequestedAtUtc = null; throw; }
            launchAccepted = true;
            Observe(manager, file, state);
        }
        catch (Exception ex) { state.Error = ex.Message; }

        if (launchAccepted && !state.GameObserved)
        {
            // Steam can keep a launch prompt/download queued well after the timeout.
            // Restoring here could start that delayed game on the user's normal save.
            state.Error += "\nSteamに残った起動要求・ダイアログをキャンセルし、ゲームが終了した状態で recover を実行してください。";
            Save(file, state, "RecoveryRequired");
            return 1;
        }
        if (restoreNeeded && !TryRestore(manager!, file, state)) return 1;
        state.Restored = true;
        Save(file, state, state.Error == null ? "Completed" : "Failed");
        return state.Error == null ? 0 : 1;
    }

    private static void Observe(EnvironmentManager manager, string file, State state)
    {
        var elapsed = Stopwatch.StartNew();
        while (!GameInstallation.IsGameProcessRunning())
        {
            if (elapsed.Elapsed >= LaunchWindow)
                throw new TimeoutException("Steamへの起動要求後、70秒以内にLibraryOfRuinaプロセスの起動を確認できませんでした。");
            Thread.Sleep(500);
        }
        state.GameObserved = true;
        Save(file, state, "Running");
        manager.Profiles.RememberObservedPlay(BackupSessionId(state));
        elapsed.Restart();
        while (elapsed.Elapsed < ExitWindow)
        {
            if (GameInstallation.IsGameObserved()) elapsed.Restart();
            Thread.Sleep(500);
        }
    }

    internal static int Recover(string root, string jobId)
    {
        string file = Path.Combine(PlaytestCommand.JobDirectory(root, jobId), "status.json");
        var state = Read(file);
        if (!Same(state.JobId, jobId)) throw new InvalidDataException("テストの記録とジョブIDが一致しません。");
        if (state.Restored || state.Phase == "Completed") return 0;
        if (state.Phase == "Failed" && state.Installation == null) return 0;
        if (state.Phase == "Preparing")
        {
            state.Restored = true;
            state.Error = "環境を適用する前にテストが中断しました。";
            Save(file, state, "Failed");
            return 0;
        }
        if (!NeedsRecovery(state.Phase)) throw new InvalidDataException("テストの復帰状態を判定できません。");
        EnvironmentManager.EnsureGameClosed();
        if (!state.GameObserved && state.LaunchRequestedAtUtc is { } requested &&
            DateTimeOffset.UtcNow - requested < LaunchWindow)
            throw new InvalidOperationException("Steamが起動要求を処理中の可能性があります。起動要求から70秒経過し、ゲームが終了してから復帰してください。");
        var game = GameInstallation.Load(root);
        if (state.Installation == null || !Same(game.GameDirectory, state.Installation.GameDirectory) ||
            !Same(game.SaveDirectory, state.Installation.SaveDirectory) || !Same(game.WorkshopDirectory, state.Installation.WorkshopDirectory))
            throw new InvalidOperationException("テスト開始時とゲームのフォルダ設定が異なります。開始時のパスを確認してください。");
        state.WorkerPid = Environment.ProcessId;
        state.Error ??= "中断されたテストの環境を復帰しました。";
        if (!TryRestore(new EnvironmentManager(root, game), file, state)) return 1;
        state.Restored = true;
        Save(file, state, "Failed");
        return 0;
    }

    private static bool TryRestore(EnvironmentManager manager, string file, State state)
    {
        try
        {
            EnvironmentManager.EnsureGameClosed();
            string? current = manager.Profiles.ActiveId;
            if (!Same(current, state.Instance) && !Same(current, state.PreviousId))
                throw new InvalidOperationException("別のインスタンスが適用されています。既存の環境を確認してください。");
            if (manager.Pending)
            {
                string journal = Path.Combine(manager.Root, "Instance", ".manager", "environment-switch.json");
                using var pending = JsonDocument.Parse(File.ReadAllBytes(journal));
                string? target = pending.RootElement.GetProperty("Target").GetString();
                if (!Same(target, state.Instance) && !Same(target, state.PreviousId))
                    throw new IOException("別の環境切替が進行中です。管理画面で状態を確認してください。");
            }
            if (state.GameObserved && manager.Game.AutoBackupAfterPlay && state.AutoBackupId == null &&
                Same(current, state.Instance) && !manager.Pending)
            {
                try { state.AutoBackupId = manager.Profiles.BackupAfterPlay(state.Instance, BackupSessionId(state)).Id; }
                catch (Exception ex) { throw new IOException($"ゲーム終了時の自動バックアップを作成できませんでした。\n{ex.Message}", ex); }
            }
            Save(file, state, "Restoring");
            // Even if the live save still belongs to the previous instance, a pending
            // transaction can already have changed its mods. Supersede it with the original.
            if (manager.Pending || !Same(current, state.PreviousId) || Same(current, state.Instance))
            {
                ProfileInfo? previous = null;
                if (state.PreviousId != null)
                {
                    previous = manager.Profiles.List().SingleOrDefault(p => Same(p.Id, state.PreviousId))
                        ?? throw new IOException($"元のインスタンスが見つかりません。\n{state.PreviousId}");
                    previous = previous with { SelectedMods = state.PreviousMods };
                }
                if (Same(state.Instance, state.PreviousId) && state.AutoBackupId == null) manager.Profiles.SyncActive();
                manager.ChangeTo(previous);
            }
            return true;
        }
        catch (Exception ex)
        {
            string reason = ex.Message;
            if (!string.IsNullOrEmpty(state.Error) && !state.Error.Contains(reason, StringComparison.Ordinal))
                reason = state.Error + "\n" + reason;
            state.Error = reason;
            Save(file, state, "RecoveryRequired");
            return false;
        }
    }

    private static bool Same(string? left, string? right) => string.Equals(left, right, StringComparison.OrdinalIgnoreCase);
    private static string BackupSessionId(State state) => "playtest/" + state.JobId;
    private static bool NeedsRecovery(string phase) => phase is "Applying" or "Launching" or "Running" or "Restoring" or "RecoveryRequired";
    private static State Read(string file) => JsonSerializer.Deserialize<State>(File.ReadAllBytes(file), Json)
        ?? throw new InvalidDataException($"テストの記録を読み込めません。\n{file}");

    private static void Save(string path, State state, string phase, bool create = false)
    {
        state.Phase = phase;
        state.UpdatedAtUtc = DateTimeOffset.UtcNow;
        string staging = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var output = new FileStream(staging, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                JsonSerializer.Serialize(output, state, Json);
                output.Flush(true);
            }
            // A status reader can briefly hold a Windows file handle without delete sharing.
            for (int attempt = 0; ; attempt++)
            {
                try { File.Move(staging, path, !create); break; }
                catch (IOException ex) when (attempt < 25 && (ex.HResult & 0xffff) is 32 or 33) { Thread.Sleep(40); }
            }
        }
        finally { File.Delete(staging); }
    }
}
