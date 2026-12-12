using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace RuinaProfiles;

internal static class PlaytestCommand
{
    private static readonly JsonSerializerOptions Json = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    internal static int Execute(string root, string[] args, bool hasManagerLock)
    {
        string verb = args.FirstOrDefault()?.ToLowerInvariant() ?? "";
        try
        {
            if (!hasManagerLock)
                throw new InvalidOperationException("別の管理画面またはテスト処理が実行中です。終了後に再実行してください。");
            switch (verb)
            {
                case "run" when args.Length == 3:
                    JobDirectory(root, args[2]);
                    return PlaytestSession.Run(root, args[1], args[2]);
                case "recover" when args.Length == 2:
                    JobDirectory(root, args[1]);
                    return PlaytestSession.Recover(root, args[1]);
                case "mods" when args.Length == 2:
                case "select" when args.Length >= 2:
                    return ModSelection(root, args[1], verb == "select" ? args[2..] : null);
                default:
                    throw new ArgumentException("--playtest run <instance> <jobId> | recover <jobId> | mods <instance> | select <instance> [modKey ...]");
            }
        }
        catch (Exception ex)
        {
            var failure = new { Error = ex.Message };
            Write(Console.OpenStandardError(), failure);
            if (verb == "run" && args.Length == 3)
            {
                try
                {
                    var file = Path.Combine(JobDirectory(root, args[2]), "status.json");
                    // A reused job ID must not replace an existing session's recovery record.
                    if (!File.Exists(file))
                    {
                        string tmp = file + "." + Guid.NewGuid().ToString("N") + ".tmp";
                        try
                        {
                            File.WriteAllBytes(tmp, JsonSerializer.SerializeToUtf8Bytes(new
                            {
                                JobId = args[2], Instance = args[1], Phase = "Failed", WorkerPid = Environment.ProcessId,
                                UpdatedAtUtc = DateTimeOffset.UtcNow, GameObserved = false, Restored = false, Error = ex.Message
                            }, Json));
                            File.Move(tmp, file);
                        }
                        finally { File.Delete(tmp); }
                    }
                }
                catch (Exception statusError) { Write(Console.OpenStandardError(), new { Error = statusError.Message }); }
            }
            return 1;
        }
    }

    internal static string JobDirectory(string root, string jobId)
    {
        if (!Regex.IsMatch(jobId, @"\A[A-Za-z0-9][A-Za-z0-9_-]{0,79}\z") ||
            Regex.IsMatch(jobId, @"\A(CON|PRN|AUX|NUL|COM[1-9]|LPT[1-9])\z", RegexOptions.IgnoreCase))
            throw new ArgumentException("ジョブIDが不正です。");
        var runs = new DirectoryInfo(Path.Combine(root, "PlaytestRuns"));
        var job = new DirectoryInfo(Path.Combine(runs.FullName, jobId));
        foreach (var dir in new[] { runs, job })
            if (!dir.Exists || dir.Attributes.HasFlag(FileAttributes.ReparsePoint))
                throw new DirectoryNotFoundException($"ジョブフォルダを確認してください。 {dir.FullName}");
        return job.FullName;
    }

    private static int ModSelection(string root, string instance, string[]? requested)
    {
        var manager = new EnvironmentManager(root, GameInstallation.Load(root));
        var profile = manager.Profiles.List().FirstOrDefault(p => p.Id.Equals(instance, StringComparison.OrdinalIgnoreCase))
            ?? throw new ArgumentException($"インスタンスが見つかりません。 {instance}");
        var catalog = manager.SelectableMods();
        if (requested == null)
        {
            var enabled = profile.SelectedMods.ToHashSet(StringComparer.OrdinalIgnoreCase);
            var items = catalog.Select(m => new
            {
                m.Key, m.Name, m.PackageId, m.IsSkin, Selected = enabled.Contains(m.Key),
                Source = m.Source.ToString(), m.UpdatedAt, m.BackupAt
            });
            Write(Console.OpenStandardOutput(), new { Instance = profile.Id, profile.SelectedMods, Mods = items });
        }
        else
        {
            EnvironmentManager.EnsureGameClosed();
            if (manager.Pending || File.Exists(Path.Combine(root, "Instance", ".manager", "switch.json")))
                throw new InvalidOperationException("前回の環境切り替えを完了してからMODを選択してください。");
            var items = catalog.ToDictionary(m => m.Key, StringComparer.OrdinalIgnoreCase);
            var chosen = requested.Distinct(StringComparer.OrdinalIgnoreCase).Select(k =>
                items.TryGetValue(k, out var item) ? item : throw new ArgumentException($"未検出のMODです。 {k}")).ToArray();
            if (chosen.Any(m => m.IsSkin)) throw new ArgumentException("外見専用アイテムはゲームが自動で読み込みます。");
            var conflict = chosen.GroupBy(m => m.PackageId).FirstOrDefault(g => g.Count() > 1);
            if (conflict != null) throw new ArgumentException($"同じパッケージIDのMODは1つだけ選んでください。 {conflict.Key}");
            var keys = chosen.Select(m => m.Key).ToArray();
            manager.Profiles.SetMods(profile.Id, keys);
            Write(Console.OpenStandardOutput(), new { Instance = profile.Id, SelectedMods = keys });
        }
        return 0;
    }

    private static void Write(Stream stream, object value)
    {
        using var writer = new StreamWriter(stream, new UTF8Encoding(false), leaveOpen: true);
        writer.WriteLine(JsonSerializer.Serialize(value, Json));
    }
}
