using System.Windows;
using System.Windows.Controls;
using Microsoft.Win32;

namespace RuinaProfiles;

internal static class ProfileDialogs
{
    private static (Window Dialog, StackPanel Body) Build(Window owner, string title, double width)
    {
        var body = new StackPanel { Margin = new Thickness(24) };
        var dialog = new Window
        {
            Owner = owner, Title = title, Width = width, SizeToContent = SizeToContent.Height,
            ResizeMode = ResizeMode.NoResize, WindowStartupLocation = WindowStartupLocation.CenterOwner,
            ShowInTaskbar = false, Content = body, Icon = owner.Icon
        };
        return (dialog, body);
    }

    private static TextBlock Label(string text, double size = 14) => new()
    {
        Text = text, FontSize = size, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 8, 0, 5)
    };

    private static void Actions(Window dialog, Panel parent, string action, Action accept)
    {
        var bar = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 20, 0, 0) };
        var cancel = new Button { Content = "キャンセル", IsCancel = true, Margin = new Thickness(0, 0, 7, 0) };
        var ok = new Button { Content = action, IsDefault = true, Style = (Style)dialog.FindResource("Primary") };
        ok.Click += (_, _) =>
        {
            try { accept(); dialog.DialogResult = true; }
            catch (Exception ex) { MessageBox.Show(dialog, ex.Message, "入力内容の確認", MessageBoxButton.OK, MessageBoxImage.Information); }
        };
        bar.Children.Add(cancel); bar.Children.Add(ok);
        parent.Children.Add(bar);
    }

    internal static (string Name, bool CopySave, bool CopyMods)? NewProfile(Window owner)
    {
        var (dialog, body) = Build(owner, "インスタンスの作成", 450);
        body.Children.Add(Label("インスタンス名"));
        var name = new TextBox { MaxLength = 110 };
        body.Children.Add(name);
        var copySave = new CheckBox { Content = "現在のゲームのセーブをコピー", IsChecked = true, Margin = new Thickness(0, 18, 0, 7) };
        var copyMods = new CheckBox { Content = "現在のゲームのMOD選択をコピー", IsChecked = true };
        body.Children.Add(copySave); body.Children.Add(copyMods);
        body.Children.Add(Label("空のセーブから始めるには、セーブのコピーを外してください。", 12));
        Actions(dialog, body, "作成", () =>
        {
            if (string.IsNullOrWhiteSpace(name.Text)) throw new ArgumentException("インスタンス名を入力してください。");
        });
        dialog.Loaded += (_, _) => name.Focus();
        return dialog.ShowDialog() == true ? (name.Text.Trim(), copySave.IsChecked == true, copyMods.IsChecked == true) : null;
    }

    internal static GameInstallation? Settings(Window owner, GameInstallation current, bool canEditFolders,
        Func<DevelopmentMod[], Task<int>> update)
    {
        var (dialog, body) = Build(owner, "設定", 760);
        var tabs = new TabControl { Height = 425 };
        body.Children.Add(tabs);
        StackPanel AddTab(string title)
        {
            var panel = new StackPanel { Margin = new Thickness(14) };
            tabs.Items.Add(new TabItem
            {
                Header = title, Padding = new Thickness(16, 6, 16, 6),
                Content = new ScrollViewer { Content = panel, VerticalScrollBarVisibility = ScrollBarVisibility.Auto }
            });
            return panel;
        }
        var general = AddTab("一般");
        var development = AddTab("開発用");
        var autoBackup = new CheckBox
        {
            Content = "ゲームプレイ終了後に自動でバックアップを取る",
            IsChecked = current.AutoBackupAfterPlay
        };
        general.Children.Add(autoBackup);
        general.Children.Add(Label("ゲーム終了時のバックアップはインスタンスごとに最新5件を保持します。", 12));
        general.Children.Add(new Separator { Margin = new Thickness(0, 8, 0, 4) });
        if (!canEditFolders)
            general.Children.Add(Label("フォルダを変更するにはゲームを終了し、元の環境に戻してください。", 12));
        var folders = new StackPanel { IsEnabled = canEditFolders };
        general.Children.Add(folders);
        TextBox Folder(string label, string path)
        {
            folders.Children.Add(Label(label));
            var row = new DockPanel();
            var browse = new Button { Content = "参照…", Padding = new Thickness(10, 5, 10, 5), Margin = new Thickness(6, 0, 0, 0) };
            DockPanel.SetDock(browse, Dock.Right);
            var box = new TextBox { Text = path };
            browse.Click += (_, _) =>
            {
                var picker = new OpenFolderDialog { Title = label };
                if (Directory.Exists(box.Text)) picker.InitialDirectory = box.Text;
                if (picker.ShowDialog(dialog) == true) box.Text = picker.FolderName;
            };
            row.Children.Add(browse); row.Children.Add(box); folders.Children.Add(row);
            return box;
        }
        var game = Folder("ゲーム本体（LibraryOfRuina.exe のあるフォルダ）", current.GameDirectory);
        var workshop = Folder("Workshop（steamapps / workshop / content / 1256670）", current.WorkshopDirectory);
        var save = Folder("ゲームが使用するセーブフォルダ", current.SaveDirectory);
        string previousGuess = GameInstallation.GuessWorkshopDirectory(current.GameDirectory);
        game.TextChanged += (_, _) =>
        {
            var guess = GameInstallation.GuessWorkshopDirectory(game.Text.Trim());
            if (workshop.Text.Length == 0 || string.Equals(workshop.Text, previousGuess, StringComparison.OrdinalIgnoreCase))
                workshop.Text = guess;
            previousGuess = guess;
        };
        var detect = new Button { Content = "Steam から再検出", HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(0, 14, 0, 0) };
        detect.Click += (_, _) =>
        {
            var found = GameInstallation.Detect();
            if (found.GameDirectory.Length == 0) { MessageBox.Show(dialog, "ゲーム本体を検出できませんでした。参照から指定してください。"); return; }
            game.Text = found.GameDirectory; workshop.Text = found.WorkshopDirectory; save.Text = found.SaveDirectory;
        };
        folders.Children.Add(detect);
        var autoUpdate = new CheckBox
        {
            Content = "ゲーム起動前に開発中のMODを自動更新する",
            IsChecked = current.AutoUpdateDevelopmentMods
        };
        development.Children.Add(autoUpdate);
        var registrations = current.DevelopmentMods.ToList();
        AddDevelopmentControls(dialog, body, development, registrations, update);
        GameInstallation? result = null;
        Actions(dialog, body, "保存", () =>
        {
            if (autoUpdate.IsChecked == true && registrations.Count == 0)
            {
                tabs.SelectedIndex = 1;
                throw new ArgumentException("自動更新するMODを追加してください。");
            }
            Mods.ValidateDevelopmentList(registrations);
            var candidate = current with
            {
                AutoBackupAfterPlay = autoBackup.IsChecked == true,
                AutoUpdateDevelopmentMods = autoUpdate.IsChecked == true,
                DevelopmentMods = registrations.ToArray()
            };
            if (canEditFolders)
                candidate = candidate with { GameDirectory = game.Text.Trim(), WorkshopDirectory = workshop.Text.Trim(), SaveDirectory = save.Text.Trim() };
            if (!current.HasSameFolders(candidate))
            {
                if (candidate.GameDirectory.Length > 0) candidate.ValidateGame();
                if (candidate.WorkshopDirectory.Length > 0 && !Path.IsPathFullyQualified(candidate.WorkshopDirectory))
                    throw new ArgumentException("Workshop の絶対パスを入力してください。");
                if (!Path.IsPathFullyQualified(candidate.SaveDirectory)) throw new ArgumentException("セーブの絶対パスを入力してください。");
                new ProfileStore(AppContext.BaseDirectory, candidate.SaveDirectory).ValidateLive();
            }
            result = candidate;
        });
        return dialog.ShowDialog() == true ? result : null;
    }

    private static void AddDevelopmentControls(Window dialog, Panel body, Panel panel,
        List<DevelopmentMod> registrations, Func<DevelopmentMod[], Task<int>> update)
    {
        panel.Children.Add(Label("環境を適用するときに、インスタンスで有効にした登録MODを更新します。", 12));
        var toolbar = new DockPanel { Margin = new Thickness(0, 7, 0, 6) };
        var add = new Button { Content = "＋ フォルダを追加…" };
        var remove = new Button { Content = "登録を解除", IsEnabled = false, Margin = new Thickness(6, 0, 0, 0) };
        DockPanel.SetDock(remove, Dock.Right);
        DockPanel.SetDock(add, Dock.Right);
        toolbar.Children.Add(remove);
        toolbar.Children.Add(add);
        toolbar.Children.Add(new TextBlock { Text = "開発中のMOD", FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center });
        panel.Children.Add(toolbar);

        var list = new ListBox
        {
            Height = 153, HorizontalContentAlignment = HorizontalAlignment.Stretch,
            BorderBrush = (System.Windows.Media.Brush)dialog.FindResource("Line")
        };
        ScrollViewer.SetHorizontalScrollBarVisibility(list, ScrollBarVisibility.Disabled);
        list.SelectionChanged += (_, _) => remove.IsEnabled = list.SelectedIndex >= 0;
        var empty = new TextBlock
        {
            Text = "StageModInfo.xml があるフォルダ、またはその親フォルダを追加してください。",
            IsHitTestVisible = false, TextWrapping = TextWrapping.Wrap, FontSize = 13,
            HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center,
            Foreground = (System.Windows.Media.Brush)dialog.FindResource("Quiet")
        };
        var table = new Grid();
        table.Children.Add(list);
        table.Children.Add(empty);
        panel.Children.Add(table);
        panel.Children.Add(Label("登録した各MODの更新先を開発元の内容に置き換えます。既存のMODは初回更新時に退避します。", 12));

        var footer = new DockPanel { Margin = new Thickness(0, 6, 0, 0) };
        var manual = new Button { Content = "今すぐ更新", ToolTip = "登録したすべてのMODを LocalMods にコピーします。" };
        var status = new TextBlock
        {
            TextWrapping = TextWrapping.Wrap, FontSize = 12, VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(12, 0, 0, 0)
        };
        footer.Children.Add(manual);
        footer.Children.Add(status);
        panel.Children.Add(footer);

        void RefreshList()
        {
            list.Items.Clear();
            foreach (var mod in registrations)
            {
                var row = new StackPanel { Margin = new Thickness(5, 3, 5, 3) };
                row.Children.Add(new TextBlock { Text = mod.PackageId, FontWeight = FontWeights.SemiBold, TextTrimming = TextTrimming.CharacterEllipsis });
                row.Children.Add(PathLine($"更新元　{mod.SourceDirectory}"));
                row.Children.Add(PathLine($@"更新先　LocalMods\{mod.TargetFolder}"));
                list.Items.Add(row);
            }
            empty.Visibility = registrations.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
            manual.IsEnabled = registrations.Count > 0;
            status.Text = "「今すぐ更新」は登録した全件が対象です。MOD一覧で LocalMods 版を有効にしてください。";
        }

        bool busy = false;
        dialog.Closing += (_, e) => { if (busy) e.Cancel = true; };
        async Task RunAsync(string message, Func<Task> action)
        {
            if (busy) return;
            busy = true;
            body.IsEnabled = false;
            status.Text = message;
            try { await action(); }
            catch (Exception ex)
            {
                status.Text = "処理を完了できませんでした。";
                MessageBox.Show(dialog, ex.Message, "開発用MODの確認", MessageBoxButton.OK, MessageBoxImage.Warning);
            }
            finally { body.IsEnabled = true; busy = false; }
        }

        add.Click += async (_, _) =>
        {
            var picker = new OpenFolderDialog { Title = "配布用MODフォルダまたはその親フォルダを選択" };
            if (picker.ShowDialog(dialog) != true) return;
            string path = picker.FolderName;
            await RunAsync("MODを検索中…", async () =>
            {
                string local = Path.Combine(AppContext.BaseDirectory, "LocalMods");
                var candidates = await Task.Run(() => Mods.FindDevelopmentMods(path, local));
                var additions = PickDevelopmentMods(dialog, candidates);
                if (additions.Count == 0) { status.Text = "追加をキャンセルしました。"; return; }
                Mods.ValidateDevelopmentList([.. registrations, .. additions]);
                registrations.AddRange(additions);
                RefreshList();
                list.SelectedIndex = registrations.Count - 1;
                list.ScrollIntoView(list.SelectedItem);
            });
        };
        remove.Click += (_, _) =>
        {
            if (list.SelectedIndex < 0) return;
            registrations.RemoveAt(list.SelectedIndex);
            RefreshList();
        };
        manual.Click += async (_, _) => await RunAsync("登録したMODを更新中…", async () =>
        {
            int count = await update(registrations.ToArray());
            status.Text = count == 0 ? "登録したMODはすべて最新です。" : $"{count} 件を更新しました。次の環境適用時にゲームへ反映されます。";
        });
        RefreshList();
    }

    private static TextBlock PathLine(string path) => new()
    {
        Text = path, ToolTip = path, TextTrimming = TextTrimming.CharacterEllipsis, FontSize = 12
    };

    private static List<DevelopmentMod> PickDevelopmentMods(Window owner, IReadOnlyList<DevelopmentCandidate> candidates)
    {
        if (candidates.Count == 1 && candidates[0].TargetFolders.Length == 1)
        {
            var item = candidates[0];
            return [new DevelopmentMod(item.SourceDirectory, item.TargetFolders[0], item.PackageId)];
        }
        var (dialog, body) = Build(owner, "追加する開発用MODを選択", 700);
        body.Children.Add(Label("登録するMODにチェックを入れ、LocalMods 内の更新先を確認してください。"));
        var rows = new StackPanel();
        body.Children.Add(new ScrollViewer { Content = rows, MaxHeight = 350, VerticalScrollBarVisibility = ScrollBarVisibility.Auto });
        var choices = new List<(DevelopmentCandidate Item, CheckBox Check, ComboBox Target)>();
        foreach (var item in candidates)
        {
            var check = new CheckBox
            {
                Content = $"{item.Name}（{item.PackageId}）", IsChecked = candidates.Count == 1,
                Margin = new Thickness(0, 8, 0, 2)
            };
            rows.Children.Add(check);
            rows.Children.Add(PathLine(item.SourceDirectory));
            var target = new ComboBox { ItemsSource = item.TargetFolders, SelectedIndex = 0, Margin = new Thickness(8, 0, 0, 0) };
            var row = new DockPanel { Margin = new Thickness(0, 5, 0, 8) };
            row.Children.Add(new TextBlock { Text = "更新先　LocalMods \\", VerticalAlignment = VerticalAlignment.Center });
            row.Children.Add(target);
            rows.Children.Add(row);
            choices.Add((item, check, target));
        }
        var selected = new List<DevelopmentMod>();
        Actions(dialog, body, "追加", () =>
        {
            selected = choices.Where(c => c.Check.IsChecked == true)
                .Select(c => new DevelopmentMod(c.Item.SourceDirectory, (string)c.Target.SelectedItem, c.Item.PackageId)).ToList();
            if (selected.Count == 0) throw new ArgumentException("登録するMODを選んでください。");
            Mods.ValidateDevelopmentList(selected);
        });
        return dialog.ShowDialog() == true ? selected : [];
    }
}
