using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text.Json;
using Microsoft.Win32;

namespace RuinaProfiles;

public sealed record GameInstallation(string GameDirectory, string WorkshopDirectory, string SaveDirectory)
{
    public bool AutoBackupAfterPlay { get; init; } = true;
    public bool AutoUpdateDevelopmentMods { get; init; }
    public DevelopmentMod[] DevelopmentMods { get; init; } = [];

    private const string AppId = "1256670";
    private const string Executable = "LibraryOfRuina.exe";
    private static long pendingLaunchUntil;

    public static string DefaultSaveDirectory
    {
        get
        {
            var id = new Guid("A520A1A4-1780-4FF6-BD18-167343C5AF16"); // FOLDERID_LocalAppDataLow
            int result = SHGetKnownFolderPath(in id, 0x4000, IntPtr.Zero, out var buffer); // KF_FLAG_DONT_VERIFY
            try
            {
                string? low = result >= 0 ? Marshal.PtrToStringUni(buffer) : null;
                low ??= Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "AppData", "LocalLow");
                return Path.Combine(low, "Project Moon", "LibraryOfRuina");
            }
            finally { Marshal.FreeCoTaskMem(buffer); }
        }
    }

    [DllImport("shell32.dll", ExactSpelling = true)]
    private static extern int SHGetKnownFolderPath(in Guid folder, uint flags, IntPtr token, out IntPtr path);

    public static GameInstallation Load(string managerDirectory)
    {
        string filename = Path.Combine(managerDirectory, "settings.json");
        if (!File.Exists(filename)) return Detect();
        try
        {
            var saved = JsonSerializer.Deserialize<GameInstallation>(File.ReadAllText(filename));
            return saved?.Normalized() ?? throw new InvalidDataException("設定ファイルが空です。");
        }
        catch (Exception ex) when (ex is JsonException or ArgumentException or InvalidDataException)
        {
            throw new InvalidDataException($"設定ファイルを読み取れません。内容をご確認ください。\n{filename}", ex);
        }
    }

    public void Save(string managerDirectory)
    {
        string filename = Path.Combine(managerDirectory, "settings.json");
        string tmp = filename + "." + Guid.NewGuid().ToString("N") + ".tmp";
        var config = Normalized();
        Directory.CreateDirectory(managerDirectory);
        try
        {
            File.WriteAllText(tmp, JsonSerializer.Serialize(config, new JsonSerializerOptions { WriteIndented = true }));
            File.Move(tmp, filename, overwrite: true);
        }
        finally { File.Delete(tmp); }
    }

    internal bool HasSameFolders(GameInstallation other) =>
        string.Equals(GameDirectory, other.GameDirectory, StringComparison.OrdinalIgnoreCase) &&
        string.Equals(WorkshopDirectory, other.WorkshopDirectory, StringComparison.OrdinalIgnoreCase) &&
        string.Equals(SaveDirectory, other.SaveDirectory, StringComparison.OrdinalIgnoreCase);

    private GameInstallation Normalized() => this with
    {
        GameDirectory = Normalize(GameDirectory, allowEmpty: true),
        WorkshopDirectory = Normalize(WorkshopDirectory, allowEmpty: true),
        SaveDirectory = Normalize(SaveDirectory, allowEmpty: false),
        DevelopmentMods = DevelopmentMods ?? []
    };

    private static string Normalize(string? path, bool allowEmpty)
    {
        if (allowEmpty && string.IsNullOrWhiteSpace(path)) return "";
        if (string.IsNullOrWhiteSpace(path) || !Path.IsPathFullyQualified(path.Trim()))
            throw new ArgumentException("フォルダーは絶対パスで指定してください。");
        return Path.TrimEndingDirectorySeparator(Path.GetFullPath(path.Trim()));
    }

    public static GameInstallation Detect() => Detect(SteamRoots());

    internal static GameInstallation Detect(IEnumerable<string> steamRoots)
    {
        foreach (var steam in steamRoots)
        {
            foreach (var library in Libraries(steam))
            {
                var apps = Path.Combine(library, "steamapps");
                var manifest = TryRead(Path.Combine(apps, $"appmanifest_{AppId}.acf"))?.Child("AppState");
                var folder = manifest?.Value("installdir") ?? "Library Of Ruina";
                if (folder is "." or ".." || folder.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0) continue;
                var game = Path.Combine(apps, "common", folder);
                if (IsGameDirectory(game))
                    return new(game, GuessWorkshopDirectory(game), DefaultSaveDirectory);
            }
        }
        return new("", "", DefaultSaveDirectory);
    }

    private static IEnumerable<string> SteamRoots()
    {
        string?[] candidates = [
            RegistryPath(@"HKEY_CURRENT_USER\Software\Valve\Steam", "SteamPath"),
            RegistryPath(@"HKEY_LOCAL_MACHINE\SOFTWARE\WOW6432Node\Valve\Steam", "InstallPath"),
            RegistryPath(@"HKEY_LOCAL_MACHINE\SOFTWARE\Valve\Steam", "InstallPath"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), "Steam")
        ];
        return candidates.OfType<string>().Where(Path.IsPathFullyQualified).Where(Directory.Exists)
            .Select(p => Path.TrimEndingDirectorySeparator(Path.GetFullPath(p))).Distinct(StringComparer.OrdinalIgnoreCase);
    }

    private static string? RegistryPath(string key, string name)
    {
        try { return Registry.GetValue(key, name, null) as string; }
        catch (Exception ex) when (ex is UnauthorizedAccessException or System.Security.SecurityException or IOException) { return null; }
    }

    private static IEnumerable<string> Libraries(string steam)
    {
        var result = new List<string>();
        var folders = TryRead(Path.Combine(steam, "steamapps", "libraryfolders.vdf"))?.Child("libraryfolders");
        if (folders != null)
        {
            // Prefer the library to which Steam currently assigns the app if stale installs coexist.
            foreach (var pair in folders.Children.OrderByDescending(e => e.Value.Child("apps")?.Value(AppId) != null))
            {
                if (uint.TryParse(pair.Key, out _) && pair.Value.Value("path") is { } root) result.Add(root);
            }
            foreach (var pair in folders.Values)
                if (uint.TryParse(pair.Key, out _)) result.Add(pair.Value);
        }
        result.Add(steam);
        return result.Where(Path.IsPathFullyQualified).Where(Directory.Exists)
            .Select(p => Path.TrimEndingDirectorySeparator(Path.GetFullPath(p))).Distinct(StringComparer.OrdinalIgnoreCase);
    }

    private static SteamKeyValues.Node? TryRead(string path)
    {
        try { return File.Exists(path) ? SteamKeyValues.ReadFile(path) : null; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException) { return null; }
    }

    public static string GuessWorkshopDirectory(string gameDirectory)
    {
        if (string.IsNullOrWhiteSpace(gameDirectory) || !Path.IsPathFullyQualified(gameDirectory)) return "";
        var common = new DirectoryInfo(gameDirectory).Parent;
        if (common?.Parent is not { } apps || !common.Name.Equals("common", StringComparison.OrdinalIgnoreCase)
            || !apps.Name.Equals("steamapps", StringComparison.OrdinalIgnoreCase)) return "";
        return Path.Combine(apps.FullName, "workshop", "content", AppId);
    }

    private static bool IsGameDirectory(string path) => !string.IsNullOrWhiteSpace(path)
        && File.Exists(Path.Combine(path, Executable)) && Directory.Exists(Path.Combine(path, "LibraryOfRuina_Data"));

    public void ValidateGame()
    {
        if (!Path.IsPathFullyQualified(GameDirectory) || !IsGameDirectory(GameDirectory))
            throw new DirectoryNotFoundException($"設定で {Executable} を含むゲームフォルダーを指定してください。");
    }

    public static bool IsGameProcessRunning()
    {
        var games = Process.GetProcessesByName("LibraryOfRuina");
        bool running = games.Length > 0;
        foreach (var process in games) process.Dispose();
        if (running) Interlocked.Exchange(ref pendingLaunchUntil, 0);
        return running;
    }

    public static bool IsGameObserved()
    {
        if (IsGameProcessRunning()) return true;
        try
        {
            if (Registry.GetValue(@"HKEY_CURRENT_USER\Software\Valve\Steam\Apps\" + AppId, "Running", 0) is int flag && flag != 0)
            {
                Interlocked.Exchange(ref pendingLaunchUntil, 0);
                return true;
            }
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or System.Security.SecurityException or IOException) { }
        return false;
    }

    // A launch request may briefly precede both the Unity process and Steam's Running flag.
    public static bool IsGameRunning() =>
        IsGameObserved() || Environment.TickCount64 < Interlocked.Read(ref pendingLaunchUntil);

    public void LaunchModded()
    {
        ValidateGame();
        if (IsGameRunning()) throw new InvalidOperationException("ゲームは起動中です。");
        string registered = Detect().GameDirectory;
        if (registered.Length > 0 && !string.Equals(Normalize(GameDirectory, false), registered, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException($"Steam に登録されているゲームフォルダーを設定してください。\n{registered}");

        var steamExe = SteamRoots().Select(p => Path.Combine(p, "steam.exe")).FirstOrDefault(File.Exists);
        if (steamExe == null) throw new FileNotFoundException("Steam クライアントが見つかりませんでした。Steam のライブラリから「LOR With Mods」を選んで起動できます。");
        var info = new ProcessStartInfo(steamExe) { UseShellExecute = false, WorkingDirectory = Path.GetDirectoryName(steamExe)! };
        info.ArgumentList.Add("-applaunch");
        info.ArgumentList.Add(AppId);
        info.ArgumentList.Add("-mod");
        using var steam = Process.Start(info) ?? throw new InvalidOperationException("Steam を起動できませんでした。");
        Interlocked.Exchange(ref pendingLaunchUntil, Environment.TickCount64 + 45_000);
    }
}
