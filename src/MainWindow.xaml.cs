using System.ComponentModel;
using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;

namespace RuinaProfiles;

public partial class MainWindow : Window
{
    private EnvironmentManager manager;
    private readonly DispatcherTimer monitor = new() { Interval = TimeSpan.FromSeconds(3) };
    private IReadOnlyList<ModEntry> catalog = [];
    private Dictionary<string, ProfileInfo> profiles = new(StringComparer.OrdinalIgnoreCase);
    private List<ModRow> rows = [];
    private ProfileInfo? selected;
    private bool ready, busy, refreshingList, gameObserved;
    private static readonly StringComparer KeyComparer = StringComparer.OrdinalIgnoreCase;

    private sealed class ModRow(string key, ModEntry? entry, bool enabled) : INotifyPropertyChanged
    {
        public ModEntry? Entry => entry;
        public string Key => key;
        public string Name => entry?.Name ?? key;
        public string PackageId => entry?.PackageId ?? "未検出";
        public bool IsSkin => entry?.IsSkin == true;
        public string SourceName => entry?.Source switch { ModSource.Workshop => "Workshop", ModSource.Local => "LocalMods", ModSource.Game => "ゲーム内", _ => "未検出" };
        public string Updated => Date(entry?.UpdatedAt, entry?.Source == ModSource.Workshop ? "不明" : "—");
        public string BackedUp => Date(entry?.BackupAt, "—");
        public string Details => entry == null ? key : $"{entry.Name}\n{entry.PackageId}\n{entry.DirectoryPath}";
        public bool Enabled { get; private set; } = enabled;
        public event PropertyChangedEventHandler? PropertyChanged;
        public void SetEnabled(bool value)
        {
            Enabled = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Enabled)));
        }
        private static string Date(DateTimeOffset? time, string fallback) => time?.ToLocalTime().ToString("yyyy/MM/dd HH:mm") ?? fallback;
    }
    private sealed record BackupRow(SaveBackup Backup)
    {
        public string Id => Backup.PlaySessionId != null ? "ゲーム終了時の自動バックアップ" :
            Backup.BeforeRestore ? "復元前の自動バックアップ" : "手動バックアップ";
        public string Date => Backup.CreatedAt.ToLocalTime().ToString("yyyy/MM/dd HH:mm:ss");
    }

    public MainWindow()
    {
        InitializeComponent();
        var root = Path.TrimEndingDirectorySeparator(AppContext.BaseDirectory);
        manager = new EnvironmentManager(root, GameInstallation.Load(root));
        ContentRendered += FirstLoad;
        Closing += (_, args) =>
        {
            if (busy) { args.Cancel = true; return; }
            if (!gameObserved) ObserveRunningGame();
        };
        Closed += (_, _) => monitor.Stop();
        monitor.Tick += Monitor_Tick;
    }

    private async void FirstLoad(object? sender, EventArgs e)
    {
        ContentRendered -= FirstLoad;
        ready = true;
        await Run("環境を読み込み中…", async () =>
        {
            ObserveRunningGame();
            bool wasRunning = gameObserved || GameInstallation.IsGameRunning();
            string? recoveryError = null;
            if (!wasRunning)
            {
                try { await Task.Run(SyncAfterPlay); }
                catch (Exception ex) { recoveryError = ex.Message; }
            }
            await Reload(manager.Profiles.ActiveId);
            Status.Text = wasRunning ? "ゲームを起動中です。終了後に環境を切り替えられます。" :
                !Directory.Exists(manager.Game.GameDirectory) ? "ゲーム本体を検出できませんでした。「設定」で保存先を指定してください。" : "Steam のゲームフォルダを読み込みました。";
            if (recoveryError != null) throw new IOException("ゲーム環境を読み込めませんでした。\n" + recoveryError);
        });
        monitor.Start();
    }

    private async void Monitor_Tick(object? sender, EventArgs e)
    {
        if (busy) return;
        if (!gameObserved) { ObserveRunningGame(); return; }
        if (GameInstallation.IsGameRunning() || OwnedWindows.Count > 0) return;
        gameObserved = false;
        await Run("プレイ後のセーブを保存中…", async () =>
        {
            var backup = await Task.Run(SyncAfterPlay);
            ShowBackups();
            Status.Text = backup == null ? "ゲームの終了を確認しました。セーブは最新の状態です。" :
                $"「{manager.Profiles.ActiveId}」のセーブを自動バックアップしました。";
        });
    }

    private void ObserveRunningGame()
    {
        if (!GameInstallation.IsGameProcessRunning()) return;
        gameObserved = true;
        try { manager.Profiles.RememberObservedPlay(); }
        catch (Exception ex) { Report(ex); }
    }

    private SaveBackup? SyncAfterPlay()
    {
        manager.Recover();
        var backup = manager.Profiles.FinishObservedPlay(manager.Game.AutoBackupAfterPlay);
        if (backup == null) manager.Profiles.SyncActive();
        return backup;
    }

    private async Task Run(string label, Func<Task> action)
    {
        if (busy) return;
        busy = true;
        Shell.IsEnabled = false; BusyMessage.Text = label; BusyLayer.Visibility = Visibility.Visible;
        try { await action(); }
        catch (Exception ex) { Report(ex); }
        finally
        {
            busy = false; Shell.IsEnabled = true; BusyLayer.Visibility = Visibility.Collapsed;
            try { RefreshState(); } catch (Exception ex) { Status.Text = ex.Message; }
        }
    }

    private void Report(Exception ex)
    {
        Status.Text = ex.Message.Split('\n')[0];
        MessageBox.Show(this, ex.Message, "操作を確認してください", MessageBoxButton.OK, MessageBoxImage.Warning);
    }

    private async Task Reload(string? selectId)
    {
        catalog = await Task.Run(manager.SelectableMods);
        var instances = manager.Profiles.List();
        profiles = instances.ToDictionary(p => p.Id, KeyComparer);
        refreshingList = true;
        try
        {
            ProfileList.ItemsSource = instances;
            selected = instances.FirstOrDefault(p => KeyComparer.Equals(p.Id, selectId)) ?? instances.FirstOrDefault();
            ProfileList.SelectedItem = selected;
        }
        finally { refreshingList = false; }
        ShowProfile();
        RefreshState();
    }

    private void RefreshState()
    {
        var active = manager.Profiles.ActiveId;
        LiveName.Text = manager.Pending ? "切り替え未完了" : active ?? "元の環境";
        RevertButton.IsEnabled = active != null || manager.Pending;
    }

    private void ProfileList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!ready || refreshingList) return;
        try
        {
            selected = ProfileList.SelectedItem is ProfileInfo item ? profiles[item.Id] : null;
            ShowProfile();
        }
        catch (Exception ex) { Report(ex); }
    }

    private void ShowProfile()
    {
        EmptyView.Visibility = selected == null ? Visibility.Visible : Visibility.Collapsed;
        DetailView.Visibility = selected == null ? Visibility.Collapsed : Visibility.Visible;
        if (selected == null) return;
        ProfileTitle.Text = selected.Name; ProfileTitle.ToolTip = selected.Name;
        var keys = selected.SelectedMods.ToHashSet(KeyComparer);
        rows = catalog.OrderBy(m => m.Name, StringComparer.CurrentCultureIgnoreCase).ThenBy(m => m.Source)
            .Select(m => new ModRow(m.Key, m, keys.Contains(m.Key))).ToList();
        rows.AddRange(keys.Except(catalog.Select(m => m.Key), KeyComparer).Select(key => new ModRow(key, null, true)));
        Filter();
        ShowBackups();
    }

    private void Filter_Changed(object sender, RoutedEventArgs e) { if (ready) Filter(); }
    private void Filter()
    {
        var query = Search.Text.Trim();
        string? source = SourceFilter.SelectedIndex switch { 1 => "Workshop", 2 => "LocalMods", 3 => "ゲーム内", _ => null };
        var visible = rows.Where(r => (source == null || r.SourceName == source) &&
            (r.Name.Contains(query, StringComparison.OrdinalIgnoreCase) || r.Key.Contains(query, StringComparison.OrdinalIgnoreCase) ||
             r.PackageId.Contains(query, StringComparison.OrdinalIgnoreCase))).ToList();
        ModsGrid.ItemsSource = visible;
        ShowCount();
        NoMods.Visibility = visible.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        NoMods.Text = rows.Count == 0 ? "MODが見つかりません。LocalMods にMODのフォルダを入れて再読込してください。" : "一致するMODがありません。";
    }

    private void ShowCount() => ModCount.Text = $"{rows.Count(r => r.Enabled)} 件有効   /   {ModsGrid.Items.Count} 件表示";

    private void ModCheck_Click(object sender, RoutedEventArgs e)
    {
        if (selected == null || sender is not CheckBox { DataContext: ModRow row } box) return;
        try
        {
            EnvironmentManager.EnsureGameClosed();
            var keys = selected.SelectedMods.ToList();
            keys.RemoveAll(k => KeyComparer.Equals(k, row.Key));
            if (box.IsChecked == true && row.Entry != null)
            {
                var equivalents = rows.Where(r => r.Entry?.PackageId == row.Entry.PackageId).Select(r => r.Key).ToHashSet(KeyComparer);
                keys.RemoveAll(equivalents.Contains);
                keys.Add(row.Key);
            }
            manager.Profiles.SetMods(selected.Id, keys);
            selected = selected with { SelectedMods = keys.ToArray() };
            profiles[selected.Id] = selected;
            var enabled = keys.ToHashSet(KeyComparer);
            foreach (var other in rows)
                if (other == row || other.Enabled != enabled.Contains(other.Key)) other.SetEnabled(enabled.Contains(other.Key));
            ShowCount();
            Status.Text = $"「{selected.Name}」のMOD選択を保存しました。";
        }
        catch (Exception ex) { row.SetEnabled(row.Enabled); Report(ex); }
    }

    private void ShowBackups()
    {
        if (selected == null) return;
        var backups = manager.Profiles.Backups(selected.Id).Select(b => new BackupRow(b)).ToList();
        BackupGrid.ItemsSource = backups;
        NoBackups.Visibility = backups.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        RestoreButton.IsEnabled = false;
    }

    private void Tab_Checked(object sender, RoutedEventArgs e)
    {
        if (!ready) return;
        bool mods = ModsTab.IsChecked == true;
        ModsPanel.Visibility = mods ? Visibility.Visible : Visibility.Collapsed;
        SavesPanel.Visibility = mods ? Visibility.Collapsed : Visibility.Visible;
    }

    private async void NewProfile_Click(object sender, RoutedEventArgs e)
    {
        var choice = ProfileDialogs.NewProfile(this);
        if (choice is not { } request) return;
        await Run("インスタンスを作成中…", async () =>
        {
            var id = await Task.Run(() =>
            {
                EnvironmentManager.EnsureGameClosed();
                var keys = request.CopyMods ? Mods.ReadActiveKeys(manager.Game.SaveDirectory, catalog, manager.Game.GameDirectory) : [];
                var profile = manager.Profiles.Create(request.Name, request.CopySave);
                if (keys.Count > 0) manager.Profiles.SetMods(profile.Id, keys);
                return profile.Id;
            });
            await Reload(id); Status.Text = $"「{id}」を作成しました。";
        });
    }

    private async void Apply_Click(object sender, RoutedEventArgs e) => await Apply(false);
    private async void Launch_Click(object sender, RoutedEventArgs e) => await Apply(true);
    private async Task Apply(bool launch)
    {
        if (selected is not { } profile) return;
        if (manager.Profiles.ActiveId == null && !Confirm("環境の適用", $"「{profile.Name}」のMODとセーブをゲームに適用します。現在の環境は退避し、後から戻せます。\n\nSteam Cloud が有効だと別のセーブが同期されることがあります。Steam のゲームのプロパティで Cloud を無効にしてから適用してください。", "適用する")) return;
        await Run(manager.Game.AutoUpdateDevelopmentMods ? "開発中のMODを確認して環境を適用中…" : "環境を適用中…", async () =>
        {
            int updated = await Task.Run(() => manager.PrepareForPlay(profile));
            if (updated > 0)
            {
                catalog = await Task.Run(manager.SelectableMods);
                ShowProfile();
            }
            await Task.Run(() => manager.ChangeTo(profile));
            string info = updated > 0 ? $"開発中のMODを {updated} 件更新しました。 " : "";
            Status.Text = info + $"「{profile.Name}」のMODとセーブを適用しました。";
            if (launch)
            {
                manager.Game.LaunchModded();
                Status.Text = info + $"Steam に「{profile.Name}」のMOD有効起動を依頼しました。";
            }
        });
    }

    private async void Revert_Click(object sender, RoutedEventArgs e)
    {
        if (!Confirm("元の環境に戻す", "適用中のインスタンスの進行を保存し、管理開始前のMOD設定とセーブに戻します。", "元に戻す")) return;
        await Run("元の環境に復帰中…", async () =>
        {
            await Task.Run(() => manager.ChangeTo(null));
            await Reload(selected?.Id); Status.Text = "元のMOD設定とセーブに戻しました。";
        });
    }

    private bool Confirm(string title, string message, string action) => MessageBox.Show(this,
        message + $"\n\n「{action}」を実行しますか？", title, MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) == MessageBoxResult.Yes;

    private async void Settings_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            bool CanEditFolders() => !manager.Pending &&
                !File.Exists(Path.Combine(manager.Root, "Instance", ".manager", "switch.json")) &&
                manager.Profiles.ActiveId == null && !GameInstallation.IsGameRunning();
            async Task<int> Update(DevelopmentMod[] items)
            {
                int changed = await Task.Run(() => manager.UpdateDevelopmentMods(items));
                catalog = await Task.Run(manager.SelectableMods);
                ShowProfile();
                Status.Text = changed == 0 ? "開発中のMODはすべて最新です。" : $"開発中のMODを {changed} 件更新しました。";
                return changed;
            }
            var settings = ProfileDialogs.Settings(this, manager.Game, CanEditFolders(), Update);
            if (settings == null) return;
            bool foldersChanged = !manager.Game.HasSameFolders(settings);
            bool reloadMods = foldersChanged || settings.AutoUpdateDevelopmentMods != manager.Game.AutoUpdateDevelopmentMods ||
                !settings.DevelopmentMods.SequenceEqual(manager.Game.DevelopmentMods);
            await Run("設定を保存中…", async () =>
            {
                if (foldersChanged && !CanEditFolders())
                    throw new InvalidOperationException("フォルダを変更するにはゲームを終了し、元の環境に戻してください。");
                var replacement = new EnvironmentManager(manager.Root, settings);
                var scanned = reloadMods ? await Task.Run(replacement.SelectableMods) : catalog;
                settings.Save(manager.Root);
                manager = replacement;
                if (reloadMods) { catalog = scanned; ShowProfile(); }
                Status.Text = "設定を保存しました。";
            });
        }
        catch (Exception ex) { Report(ex); }
    }

    private async void Refresh_Click(object sender, RoutedEventArgs e) => await Run("MODを読み込み中…", async () =>
    {
        await Reload(selected?.Id); Status.Text = "MOD一覧を更新しました。";
    });

    private void OpenLocal_Click(object sender, RoutedEventArgs e) => Open(manager.LocalMods);
    private void Open(string target)
    {
        try { using var process = Process.Start(new ProcessStartInfo(target) { UseShellExecute = true }); }
        catch (Exception ex) { Report(ex); }
    }
    private void Mod_RightClick(object sender, MouseButtonEventArgs e)
    {
        if (e.OriginalSource is not DependencyObject element) return;
        var container = ItemsControl.ContainerFromElement(ModsGrid, element) as DataGridRow;
        ModsGrid.SelectedItem = container?.Item;
    }
    private void Mod_MenuOpening(object sender, ContextMenuEventArgs e)
    {
        var item = (ModsGrid.SelectedItem as ModRow)?.Entry;
        if (item?.WorkshopUrl == null) { e.Handled = true; return; }
        BackupModMenu.IsEnabled = item.Source == ModSource.Workshop;
    }
    private void Workshop_Click(object sender, RoutedEventArgs e)
    {
        if ((ModsGrid.SelectedItem as ModRow)?.Entry?.WorkshopUrl is string url) Open(url);
    }
    private async void BackupMod_Click(object sender, RoutedEventArgs e)
    {
        if ((ModsGrid.SelectedItem as ModRow)?.Entry is not { Source: ModSource.Workshop } entry) return;
        await Run("LocalMods にコピー中…", async () =>
        {
            await Task.Run(() => Mods.Backup(entry, manager.LocalMods)); await Reload(selected?.Id);
            Status.Text = $"「{entry.Name}」を LocalMods にバックアップしました。";
        });
    }

    private async void BackupSave_Click(object sender, RoutedEventArgs e)
    {
        if (selected is not { } profile) return;
        await Run("セーブをバックアップ中…", async () =>
        {
            await Task.Run(() => { EnvironmentManager.EnsureGameClosed(); manager.Profiles.Backup(profile.Id); });
            ShowBackups(); Status.Text = $"「{profile.Name}」のセーブをバックアップしました。";
        });
    }
    private void BackupGrid_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (ready) RestoreButton.IsEnabled = BackupGrid.SelectedItem is BackupRow;
    }
    private async void Restore_Click(object sender, RoutedEventArgs e)
    {
        if (selected is not { } profile || BackupGrid.SelectedItem is not BackupRow row) return;
        if (!Confirm("セーブを復元", $"「{profile.Name}」のセーブを {row.Date} の状態に戻します。復元直前の状態もバックアップに保存します。", "復元する")) return;
        await Run("セーブを復元中…", async () =>
        {
            await Task.Run(() =>
            {
                EnvironmentManager.EnsureGameClosed();
                manager.Profiles.FinishObservedPlay(manager.Game.AutoBackupAfterPlay);
                manager.Profiles.Restore(profile.Id, row.Backup.Id);
            });
            ShowBackups(); Status.Text = $"「{profile.Name}」のセーブを復元しました。";
        });
    }
}
