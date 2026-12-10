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

    internal static GameInstallation? Settings(Window owner, GameInstallation current)
    {
        var (dialog, body) = Build(owner, "フォルダ設定", 650);
        TextBox Folder(string label, string path)
        {
            body.Children.Add(Label(label));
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
            row.Children.Add(browse); row.Children.Add(box); body.Children.Add(row);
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
        body.Children.Add(detect);
        GameInstallation? result = null;
        Actions(dialog, body, "保存", () =>
        {
            var candidate = new GameInstallation(game.Text.Trim(), workshop.Text.Trim(), save.Text.Trim());
            if (candidate.GameDirectory.Length > 0) candidate.ValidateGame();
            if (candidate.WorkshopDirectory.Length > 0 && !Path.IsPathFullyQualified(candidate.WorkshopDirectory))
                throw new ArgumentException("Workshop の絶対パスを入力してください。");
            if (!Path.IsPathFullyQualified(candidate.SaveDirectory)) throw new ArgumentException("セーブの絶対パスを入力してください。");
            new ProfileStore(AppContext.BaseDirectory, candidate.SaveDirectory).ValidateLive();
            result = candidate;
        });
        return dialog.ShowDialog() == true ? result : null;
    }
}
