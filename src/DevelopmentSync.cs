using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace RuinaProfiles;

public static partial class Mods
{
    // Keep staging on the LocalMods volume. Scan skips the reserved .lor-copy- prefix.
    private const string DevelopmentState = ".lor-copy-development";
    private sealed record InstalledMod(string PackageId, string Hash);
    private sealed record UpdateEntry(string Folder, InstalledMod Version, string? ManagedHash);
    private sealed record UpdateBatch(Guid Token, List<UpdateEntry> Entries, bool Committed);

    internal static int UpdateDevelopmentMods(string localModsDirectory, IReadOnlyList<DevelopmentMod> items)
    {
        RecoverDevelopmentUpdates(localModsDirectory);
        ValidateDevelopmentList(items);
        foreach (var item in items) ValidateDevelopmentMod(item, localModsDirectory);
        if (items.Count == 0) return 0;

        string state = Path.Combine(localModsDirectory, DevelopmentState);
        string journal = Path.Combine(state, "pending.json");
        var batch = new UpdateBatch(Guid.NewGuid(), [], false);
        string work = Path.Combine(state, batch.Token.ToString("N"));
        string incoming = Path.Combine(work, "incoming");
        string previous = Path.Combine(work, "previous");
        CheckSyncPath(state);
        CheckSyncPath(Path.Combine(state, "Installed"));
        CheckSyncPath(Path.Combine(state, "Originals"));
        bool published = false;
        try
        {
            // Prepare the entire batch before modifying any visible MOD. Digest the actual
            // contents so rebuilding a DLL with the same size and timestamp is detected.
            foreach (var item in items)
            {
                string target = Path.Combine(localModsDirectory, item.TargetFolder);
                string hash = ModDigest(item.SourceDirectory, source: true);
                string? priorHash = Directory.Exists(target) ? ModDigest(target) : null;
                if (hash == priorHash) continue;
                string record = InstalledVersionPath(state, item.TargetFolder);
                CheckSyncPath(record);
                var installed = File.Exists(record) ? ReadJson<InstalledMod>(record) : null;
                string? managedHash = installed?.PackageId == item.PackageId ? installed.Hash : null;
                string staged = Path.Combine(incoming, item.TargetFolder);
                Directory.CreateDirectory(staged);
                foreach (var entry in ModTree(new DirectoryInfo(item.SourceDirectory), source: true))
                {
                    string path = Path.Combine(staged, Path.GetRelativePath(item.SourceDirectory, entry.FullName));
                    if (entry is DirectoryInfo) Directory.CreateDirectory(path);
                    else File.Copy(entry.FullName, path);
                }
                if (hash != ModDigest(staged) || ReadDevelopmentManifest(staged).Id != item.PackageId)
                    throw new IOException($"コピー中に開発元が変更されました。ビルド完了後に再実行してください。\n{item.SourceDirectory}");
                batch.Entries.Add(new(item.TargetFolder, new(item.PackageId, hash), managedHash));
            }
            if (batch.Entries.Count == 0) return 0;
            EnvironmentManager.EnsureGameClosed();
            Directory.CreateDirectory(previous);
            AtomicWrite(journal, JsonSerializer.SerializeToUtf8Bytes(batch));
            published = true;
            try
            {
                foreach (var entry in batch.Entries)
                {
                    string target = Path.Combine(localModsDirectory, entry.Folder);
                    if (Directory.Exists(target)) Directory.Move(target, Path.Combine(previous, entry.Folder));
                    Directory.Move(Path.Combine(incoming, entry.Folder), target);
                }
                AtomicWrite(journal, JsonSerializer.SerializeToUtf8Bytes(batch with { Committed = true }));
            }
            finally { RecoverDevelopmentUpdates(localModsDirectory); }
            return batch.Entries.Count;
        }
        finally
        {
            if (!published) DeleteCopy(work);
        }
    }

    internal static void RecoverDevelopmentUpdates(string localModsDirectory)
    {
        string state = Path.Combine(localModsDirectory, DevelopmentState);
        string journal = Path.Combine(state, "pending.json");
        if (!File.Exists(journal)) return;
        CheckSyncPath(journal);
        var batch = ReadJson<UpdateBatch>(journal);
        if (batch.Token == Guid.Empty || batch.Entries == null || batch.Entries.Any(entry =>
                !IsFolderName(entry.Folder) || entry.Folder.StartsWith('.') || entry.Folder.EndsWith('.') ||
                entry.Folder != entry.Folder.Trim() || entry.Version == null))
            throw new InvalidDataException($"開発用MODの更新記録が破損しています。\n{journal}");
        string work = Path.Combine(state, batch.Token.ToString("N"));
        string installed = Path.Combine(state, "Installed");
        string originals = Path.Combine(state, "Originals");
        CheckSyncPath(installed);
        CheckSyncPath(originals);
        foreach (var entry in batch.Entries)
        {
            string target = Path.Combine(localModsDirectory, entry.Folder);
            string staged = Path.Combine(work, "incoming", entry.Folder);
            string old = Path.Combine(work, "previous", entry.Folder);
            CheckSyncPath(target);
            CheckSyncPath(staged);
            CheckSyncPath(old);
            if (!batch.Committed)
            {
                // A missing staged folder means this entry was already installed.
                if (!Directory.Exists(staged))
                {
                    if (ModDigest(target) != entry.Version.Hash)
                        throw new IOException($"更新中のMODが外部で変更されました。内容を確認してください。\n{target}");
                    Directory.Move(target, staged);
                }
                if (Directory.Exists(old)) Directory.Move(old, target);
                continue;
            }
            // Check after parking the old directory. A user may have edited a file while
            // we were staging a different (potentially large) MOD in the same batch.
            if (Directory.Exists(old) && (entry.ManagedHash == null || ModDigest(old) != entry.ManagedHash))
            {
                string archive = Path.Combine(originals, entry.Folder);
                if (Directory.Exists(archive) || File.Exists(archive))
                    archive = Path.Combine(originals, batch.Token.ToString("N"), entry.Folder);
                CheckSyncPath(archive);
                Directory.CreateDirectory(Path.GetDirectoryName(archive)!);
                Directory.Move(old, archive);
            }
            Directory.CreateDirectory(installed);
            AtomicWrite(InstalledVersionPath(state, entry.Folder), JsonSerializer.SerializeToUtf8Bytes(entry.Version));
        }
        File.Delete(journal);
        DeleteCopy(work);
    }

    private static string InstalledVersionPath(string state, string folder)
    {
        var id = SHA256.HashData(Encoding.UTF8.GetBytes(folder.ToUpperInvariant()));
        return Path.Combine(state, "Installed", Convert.ToHexString(id) + ".json");
    }

    private static void CheckSyncPath(string path)
    {
        for (string? part = Path.GetFullPath(path); part != null; part = Path.GetDirectoryName(part))
        {
            try
            {
                if (File.GetAttributes(part).HasFlag(FileAttributes.ReparsePoint))
                    throw new IOException($"リンクを経由する開発用MODの更新はできません。\n{part}");
            }
            catch (FileNotFoundException) { }
            catch (DirectoryNotFoundException) { }
        }
    }

    private static IEnumerable<FileSystemInfo> ModTree(DirectoryInfo folder, bool source)
    {
        foreach (var item in folder.EnumerateFileSystemInfos().OrderBy(i => i.Name, StringComparer.Ordinal))
        {
            if (source && item.Name.ToLowerInvariant() is ".git" or ".hg" or ".svn" or ".vs" or ".gitignore" or
                ".gitattributes" or ".gitmodules" or BackupInfo or OverlayMarker or DevelopmentState) continue;
            if (item.Attributes.HasFlag(FileAttributes.ReparsePoint))
                throw new IOException($"リンクを含むMODは更新できません。\n{item.FullName}");
            yield return item;
            if (item is DirectoryInfo directory)
                foreach (var nested in ModTree(directory, source)) yield return nested;
        }
    }

    private static string ModDigest(string root, bool source = false)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        foreach (var item in ModTree(new DirectoryInfo(root), source))
        {
            string kind = item is DirectoryInfo ? "D" : "F";
            hash.AppendData(Encoding.UTF8.GetBytes(kind + Path.GetRelativePath(root, item.FullName) + "\0"));
            if (item is FileInfo file)
            {
                using var stream = file.OpenRead();
                hash.AppendData(SHA256.HashData(stream));
            }
        }
        return Convert.ToHexString(hash.GetHashAndReset());
    }
}
