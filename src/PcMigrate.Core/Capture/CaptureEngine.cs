using PcMigrate.Core.Apps;
using PcMigrate.Core.Keys;
using PcMigrate.Core.Models;
using PcMigrate.Core.Offline;
using PcMigrate.Core.Storage;
using PcMigrate.Core.Windows;

namespace PcMigrate.Core.Capture;

public sealed class CaptureOptions
{
    /// <summary>Profile folder names to capture. Null or empty captures everyone.</summary>
    public IReadOnlyCollection<string>? Users { get; init; }
    public bool UseShadowCopy { get; init; } = true;
    public bool IncludeWifi { get; init; } = true;
    /// <summary>Read Windows, Office and program license keys and save them with the backup.</summary>
    public bool IncludeLicenseKeys { get; init; } = true;
    public bool IncludeUserSettings { get; init; } = true;
    public CaptureRules Rules { get; init; } = new();
    /// <summary>Programs to bring along, as planned by <see cref="AppPlanner"/>. Manual ones are only recorded.</summary>
    public IReadOnlyList<AppEntry> Apps { get; init; } = [];
    /// <summary>Technician mode: the client and job, saved in the manifest.</summary>
    public JobInfo? Job { get; init; }
}

/// <summary>Collects everything from the old PC and sends it to a sink (folder or network).</summary>
public sealed class CaptureEngine(ISystemProbe probe, IMigrationLog log, IAppPlatform? apps = null)
{
    private const int MaxWarningsInManifest = 2000;

    public async Task<Manifest> RunAsync(IMigrationSink sink, CaptureOptions options, CancellationToken ct = default)
    {
        var offline = probe.Offline;
        log.Info(offline is null ? "Scanning this PC..." : $"Reading the drive at {offline.Root}...");
        var inventory = probe.GetInventory();
        var users = SelectUsers(inventory, options);
        var manifest = new Manifest { Inventory = inventory, Job = options.Job };
        void Warn(string message)
        {
            log.Warn(message);
            if (manifest.Warnings.Count < MaxWarningsInManifest) manifest.Warnings.Add(message);
        }

        log.Info($"Found {inventory.Users.Count} user(s) and {inventory.Apps.Count} program(s). Saving files for: {string.Join(", ", users.Select(u => u.UserName))}");
        if (offline is not null && OperatingSystem.IsWindows()) CheckDriveHealth(offline.Root, Warn);

        var snapshots = new Dictionary<string, IDisposable>(StringComparer.OrdinalIgnoreCase);
        try
        {
            Func<string, string> mapPath = p => p;
            // A pulled drive has no running Windows holding files open, so it needs no snapshot.
            if (offline is not null) mapPath = offline.ToReadable;
            else if (options.UseShadowCopy && OperatingSystem.IsWindows())
            {
                var volumes = users.Select(u => u.ProfilePath)
                    .Concat(options.Apps.Where(a => a.Method == AppMethod.Copy && a.InstallLocation is not null).Select(a => a.InstallLocation!))
                    .Select(p => Path.GetPathRoot(p)!)
                    .Where(v => v.Length > 0)
                    .Distinct(StringComparer.OrdinalIgnoreCase);
                mapPath = CreateSnapshots(volumes, snapshots, Warn);
                manifest.UsedShadowCopy = snapshots.Count > 0;
            }

            long files = 0, bytes = 0, unchanged = 0;
            // Problems reading one file are warnings; a SinkWriteException (drive full,
            // network dropped) is not caught here and stops the capture.
            var added = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            async Task<bool> AddFile(string fullPath, string storePath, DateTime lastWriteUtc)
            {
                ct.ThrowIfCancellationRequested();
                // The same file reached twice (a moved folder inside another one): keep the first.
                if (!added.Add(storePath)) return false;
                if (!StorePath.IsSafe(storePath))
                {
                    Warn($"Skipped file with an unusual name: {fullPath}");
                    return false;
                }
                try
                {
                    FileWriteResult written;
                    if (sink.TryReuse(storePath, new FileInfo(fullPath).Length, lastWriteUtc, out var kept))
                    {
                        // Unchanged since the last backup: already in the store.
                        manifest.Files.Add(new ManifestFile { StorePath = storePath, Length = kept.Length, LastWriteUtc = lastWriteUtc, Sha256 = kept.Sha256 });
                        files++;
                        bytes += kept.Length;
                        unchanged++;
                        log.FileProgress(files, bytes, storePath);
                        return true;
                    }
                    await using (var input = HashingCopy.OpenForRead(fullPath))
                        written = await sink.AddFileAsync(storePath, input, lastWriteUtc, ct);
                    manifest.Files.Add(new ManifestFile { StorePath = storePath, Length = written.Length, LastWriteUtc = lastWriteUtc, Sha256 = written.Sha256 });
                    files++;
                    bytes += written.Length;
                    log.FileProgress(files, bytes, storePath);
                    return true;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    Warn($"Could not copy {fullPath}: {ex.Message}");
                    return false;
                }
            }

            // Program settings folders ride along with each person's files.
            var appFolders = options.Apps.Where(a => a.Method != AppMethod.Manual).SelectMany(a => a.SettingsFolders);
            foreach (var user in users)
            {
                log.Info($"Copying files for {user.UserName}...");
                var folders = options.Rules.FoldersFor(mapPath(user.ProfilePath)).Concat(appFolders).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
                var cloudOnly = 0;
                foreach (var folder in folders)
                {
                    var source = mapPath(Path.Combine(user.ProfilePath, folder.Replace('/', Path.DirectorySeparatorChar)));
                    // A few programs keep their settings in a single file (e.g. .gitconfig).
                    if (File.Exists(source))
                    {
                        await AddFile(source, StorePath.Combine(StorePath.UsersRoot, user.UserName, folder), File.GetLastWriteTimeUtc(source));
                        continue;
                    }
                    foreach (var file in FileCollector.Enumerate(source, folder, options.Rules, Warn, _ => cloudOnly++))
                        await AddFile(file.FullPath, StorePath.Combine(StorePath.UsersRoot, user.UserName, file.RelativePath), file.LastWriteUtc);
                }

                // Desktop, Documents and the rest may have been moved off the profile (another drive, OneDrive).
                foreach (var (folder, path) in MovedFolders(user, offline))
                {
                    if (path.StartsWith(@"\\", StringComparison.Ordinal))
                    {
                        Warn($"{user.UserName}'s {folder} folder is on a network share ({path}), so it wasn't copied. It's still on the server.");
                        continue;
                    }
                    // On a pulled drive only the old C: is here; another letter would be some other drive on this PC.
                    if (offline is not null && !path.StartsWith(offline.SystemDrive + "\\", StringComparison.OrdinalIgnoreCase))
                    {
                        Warn($"{user.UserName}'s {folder} folder was on another drive of the old PC ({path}), so it isn't on this one. Copy it from that drive by hand.");
                        continue;
                    }
                    log.Info($"{user.UserName}'s {folder} folder was moved to {path}; copying it from there...");
                    foreach (var file in FileCollector.Enumerate(mapPath(path), folder, options.Rules, Warn, _ => cloudOnly++))
                        await AddFile(file.FullPath, StorePath.Combine(StorePath.UsersRoot, user.UserName, file.RelativePath), file.LastWriteUtc);
                }

                if (cloudOnly > 0)
                    Warn($"{cloudOnly:N0} of {user.UserName}'s files were online-only (OneDrive kept them in the cloud, not on this drive). " +
                         "They're still in their OneDrive and come back when they sign in to OneDrive on the new PC.");
            }

            ReportFoldersLeftBehind(inventory.Users, mapPath, Warn);

            if (options.Apps.Count > 0)
                await new AppCapture(apps, log, Warn).RunAsync(options.Apps, users, manifest, mapPath, AddFile, sink, ct);

            if (options.IncludeUserSettings && OperatingSystem.IsWindows())
                await CaptureUserSettingsAsync(users, sink, manifest, Warn, ct);
            if (options.IncludeWifi && offline is not null)
                await CaptureOfflineWifiAsync(offline, AddFile, manifest, Warn);
            else if (options.IncludeWifi && OperatingSystem.IsWindows())
                await CaptureWifiAsync(sink, manifest, Warn, ct);

            if (options.IncludeLicenseKeys) await CaptureLicenseKeysAsync(sink, manifest, AddFile, Warn);

            foreach (var app in manifest.Apps.Where(a => a.Method == AppMethod.Manual))
                log.Info($"To install by hand: {app.Name} ({app.Reason})");
            if (unchanged > 0) log.Info($"{unchanged:N0} of the files hadn't changed since the last backup, so they were kept as they were.");
            log.Info($"Captured {files:N0} files ({FormatBytes(bytes)}). Finishing up...");
            await sink.CompleteAsync(manifest, ct);
            var manual = manifest.Apps.Count(a => a.Method == AppMethod.Manual);
            log.Info($"Done: {files:N0} files ({FormatBytes(bytes)}), {manifest.Apps.Count - manual} program(s) saved, " +
                     $"{manual} to install by hand, {manifest.Warnings.Count} warning(s).");
            return manifest;
        }
        finally
        {
            foreach (var snapshot in snapshots.Values) snapshot.Dispose();
        }
    }

    private static List<UserProfileInfo> SelectUsers(Inventory inventory, CaptureOptions options)
    {
        if (options.Users is not { Count: > 0 }) return inventory.Users;

        var selected = new List<UserProfileInfo>();
        foreach (var name in options.Users)
        {
            var match = inventory.Users.FirstOrDefault(u => string.Equals(u.UserName, name, StringComparison.OrdinalIgnoreCase))
                ?? throw new ArgumentException(
                    $"No user called '{name}' on this PC. Users found: {string.Join(", ", inventory.Users.Select(u => u.UserName))}");
            selected.Add(match);
        }
        return selected;
    }

    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    private Func<string, string> CreateSnapshots(IEnumerable<string> volumes, Dictionary<string, IDisposable> snapshots, Action<string> warn)
    {
        foreach (var volume in volumes)
        {
            try
            {
                log.Info($"Taking a snapshot of {volume} so open files can be copied...");
                snapshots[volume] = ShadowCopy.Create(volume);
            }
            catch (Exception ex)
            {
                warn($"Snapshot of {volume} failed, copying live files instead (files that are open may be skipped): {ex.Message}");
            }
        }

        return livePath =>
        {
            var root = Path.GetPathRoot(livePath)!;
            if (!snapshots.TryGetValue(root, out var s)) return livePath;
            var mapped = ((ShadowCopy)s).MapPath(livePath);
            return Directory.Exists(mapped) || !Directory.Exists(livePath) ? mapped : livePath;
        };
    }

    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    private async Task CaptureUserSettingsAsync(List<UserProfileInfo> users, IMigrationSink sink, Manifest manifest, Action<string> warn, CancellationToken ct)
    {
        foreach (var user in users)
        {
            var captured = UserSettingsIO.Read(user, log, probe.Offline);
            if (captured is null) continue;

            if (captured.WallpaperSourcePath is { } wallpaper)
            {
                var storePath = StorePath.Combine(StorePath.SettingsRoot, "users", user.UserName, "wallpaper", Path.GetFileName(wallpaper));
                try
                {
                    await using var input = HashingCopy.OpenForRead(wallpaper);
                    var written = await sink.AddFileAsync(storePath, input, File.GetLastWriteTimeUtc(wallpaper), ct);
                    manifest.Files.Add(new ManifestFile { StorePath = storePath, Length = written.Length, LastWriteUtc = File.GetLastWriteTimeUtc(wallpaper), Sha256 = written.Sha256 });
                    captured.Settings.WallpaperStorePath = storePath;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    warn($"Could not copy wallpaper for {user.UserName}: {ex.Message}");
                }
            }
            manifest.UserSettings.Add(captured.Settings);
        }
    }

    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    private async Task CaptureWifiAsync(IMigrationSink sink, Manifest manifest, Action<string> warn, CancellationToken ct)
    {
        log.Info("Exporting saved Wi-Fi networks...");
        var temp = Path.Combine(Path.GetTempPath(), "pcmigrate-wifi-" + Guid.NewGuid().ToString("N"));
        try
        {
            foreach (var xml in WifiProfiles.Export(temp, log))
            {
                var storePath = StorePath.Combine(StorePath.SettingsRoot, "wifi", Path.GetFileName(xml));
                await using var input = File.OpenRead(xml);
                var written = await sink.AddFileAsync(storePath, input, DateTime.UtcNow, ct);
                manifest.Files.Add(new ManifestFile { StorePath = storePath, Length = written.Length, LastWriteUtc = DateTime.UtcNow, Sha256 = written.Sha256 });
                manifest.WifiProfiles.Add(storePath);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            warn($"Wi-Fi export failed: {ex.Message}");
        }
        finally
        {
            // These files hold Wi-Fi passwords in plain text.
            try { if (Directory.Exists(temp)) Directory.Delete(temp, recursive: true); } catch (IOException) { }
        }
    }

    /// <summary>
    /// Saved networks from a pulled drive, without their passwords (only the old PC
    /// could decrypt those). The new PC adds them and asks for each password once.
    /// </summary>
    private async Task CaptureOfflineWifiAsync(OfflinePaths offline, Func<string, string, DateTime, Task<bool>> addFile, Manifest manifest, Action<string> warn)
    {
        var folder = OfflineWifi.ProfilesFolder(offline);
        if (!Directory.Exists(folder)) return;
        log.Info("Reading saved Wi-Fi networks...");
        var temp = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "pcmigrate-wifi-" + Guid.NewGuid().ToString("N"))).FullName;
        var names = new List<string>();
        try
        {
            var n = 0;
            foreach (var xml in Directory.EnumerateFiles(folder, "*.xml", SearchOption.AllDirectories))
            {
                try
                {
                    var (content, name) = OfflineWifi.RemovePassword(await File.ReadAllTextAsync(xml));
                    var file = Path.Combine(temp, $"{++n}.xml");
                    await File.WriteAllTextAsync(file, content);
                    var storePath = StorePath.Combine(StorePath.SettingsRoot, "wifi", $"{n}.xml");
                    if (!await addFile(file, storePath, DateTime.UtcNow)) continue;
                    manifest.WifiProfiles.Add(storePath);
                    if (name is not null) names.Add(name);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Xml.XmlException)
                {
                    warn($"Couldn't read Wi-Fi network {Path.GetFileName(xml)}: {ex.Message}");
                }
            }
            if (names.Count > 0)
                warn($"Wi-Fi passwords can't be read from a pulled drive. These networks will ask for their password once on the new PC: {string.Join(", ", names.Distinct())}");
        }
        finally
        {
            try { Directory.Delete(temp, recursive: true); } catch (IOException) { }
        }
    }

    /// <summary>A pulled drive is often pulled because it's dying: say so up front, in the log and the warnings.</summary>
    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    private void CheckDriveHealth(string root, Action<string> warn)
    {
        Health.DriveHealthReport? health = null;
        try { health = HealthReader.ForLetter(root); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Management.ManagementException) { }
        if (health is null) return;
        var line = $"Drive health ({health.Model}): {health.Summary}" + (health.Details.Count > 0 ? " " + string.Join(" ", health.Details.Select(d => d.TrimEnd('.') + ".")) : "");
        if (health.Level is Health.HealthLevel.Failing or Health.HealthLevel.Warning) warn(line);
        else log.Info(line);
    }

    private async Task CaptureLicenseKeysAsync(IMigrationSink sink, Manifest manifest, Func<string, string, DateTime, Task<bool>> addFile, Action<string> warn)
    {
        log.Info("Looking for license keys...");
        try
        {
            manifest.LicenseKeys.AddRange(probe.LicenseKeys());
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // Keys are a bonus: whatever goes wrong reading them, the backup itself must still finish.
            warn($"Couldn't read license keys: {ex.Message}");
            return;
        }
        if (manifest.LicenseKeys.Count == 0) return;
        log.Info($"Found {manifest.LicenseKeys.Count} license key(s).");

        // Also a plain text file at the top of the backup, so the keys can be read without pc-migrate.
        var temp = Path.Combine(Path.GetTempPath(), $"pcmigrate-keys-{Guid.NewGuid():N}.txt");
        try
        {
            await File.WriteAllTextAsync(temp, LicenseKeyReport.Format(manifest.Inventory.Machine.ComputerName, manifest.LicenseKeys));
            await addFile(temp, LicenseKeyReport.StorePath, DateTime.UtcNow);
        }
        finally
        {
            try { File.Delete(temp); } catch (IOException) { }
        }
    }

    /// <summary>Personal folders that point outside the profile, as the old PC saw them. Ones inside the profile (OneDrive\Documents) are already copied.</summary>
    private IEnumerable<(string Folder, string Path)> MovedFolders(UserProfileInfo user, OfflinePaths? offline)
    {
        if (!OperatingSystem.IsWindows()) return [];
        var profile = user.ProfilePath.TrimEnd('\\') + "\\";
        // Quietly: a person whose registry can't be opened is already reported by the settings step.
        return UserSettingsIO.ShellFolders(user, NullLog.Instance, offline)
            .Where(kv => !(kv.Value + "\\").StartsWith(profile, StringComparison.OrdinalIgnoreCase))
            .Select(kv => (kv.Key, kv.Value));
    }

    /// <summary>Windows' own folders at the top of the system drive. Anything else there was made by a person or a program.</summary>
    private static readonly HashSet<string> SystemRootFolders = new(StringComparer.OrdinalIgnoreCase)
    {
        "Windows", "Program Files", "Program Files (x86)", "ProgramData", "Users", "$Recycle.Bin", "System Volume Information",
        "Recovery", "PerfLogs", "Documents and Settings", "Config.Msi", "MSOCache", "OneDriveTemp", "Windows.old", "inetpub",
        "Intel", "AMD", "NVIDIA", "Dell", "HP", "Lenovo", "drivers", "SWSetup", "ESD", "XboxGames", "Boot", "EFI", "temp", "tmp",
    };

    /// <summary>Warns about sizeable folders outside anyone's profile, which aren't copied, so nothing is left behind silently.</summary>
    private static void ReportFoldersLeftBehind(List<UserProfileInfo> users, Func<string, string> mapPath, Action<string> warn)
    {
        // The drive the profiles are on, as the old PC saw it: C:\Users\sam → C:\.
        var usersDir = users.Select(u => Path.GetDirectoryName(u.ProfilePath.TrimEnd('\\', '/')))
            .FirstOrDefault(d => d is not null && Path.GetFileName(d).Equals("Users", StringComparison.OrdinalIgnoreCase));
        var root = usersDir is null ? null : Path.GetDirectoryName(usersDir);
        if (string.IsNullOrEmpty(root)) return;
        var candidates = new List<string>();
        try
        {
            candidates.AddRange(Directory.EnumerateDirectories(mapPath(root))
                .Where(d => !SystemRootFolders.Contains(Path.GetFileName(d)) && !Path.GetFileName(d).StartsWith('$'))
                .Select(d => Path.Combine(root, Path.GetFileName(d))));
            var publicDir = Path.Combine(root, "Users", "Public");
            if (Directory.Exists(mapPath(publicDir)))
                candidates.AddRange(Directory.EnumerateDirectories(mapPath(publicDir))
                    .Where(d => Path.GetFileName(d) is not ("Desktop" or "Libraries" or "AccountPictures"))
                    .Select(d => Path.Combine(publicDir, Path.GetFileName(d))));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return; }

        var left = new List<string>();
        foreach (var dir in candidates)
        {
            long size = 0;
            try
            {
                size = new DirectoryInfo(mapPath(dir)).EnumerateFiles("*", new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true, AttributesToSkip = FileAttributes.ReparsePoint })
                    .Sum(f => f.Length);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            if (size >= 1024 * 1024) left.Add($"{dir} ({FormatBytes(size)})");
        }
        if (left.Count > 0)
            warn($"Not copied because they're outside everyone's user folder: {string.Join(", ", left)}. Copy them by hand if they're needed.");
    }

    /// <summary>How many files and bytes a capture of this user would copy.</summary>
    public static (long Files, long Bytes) Estimate(UserProfileInfo user, CaptureRules rules, CancellationToken ct = default, OfflinePaths? offline = null)
    {
        long files = 0, bytes = 0;
        foreach (var folder in rules.FoldersFor(offline?.ToReadable(user.ProfilePath) ?? user.ProfilePath))
        {
            var path = Path.Combine(user.ProfilePath, folder.Replace('/', Path.DirectorySeparatorChar));
            if (offline is not null) path = offline.ToReadable(path);
            foreach (var f in FileCollector.Enumerate(path, folder, rules, _ => { }))
            {
                ct.ThrowIfCancellationRequested();
                files++;
                bytes += f.Length;
            }
        }
        return (files, bytes);
    }

    public static string FormatBytes(long bytes)
    {
        string[] units = ["B", "KB", "MB", "GB", "TB"];
        double value = bytes;
        var unit = 0;
        while (value >= 1024 && unit < units.Length - 1) { value /= 1024; unit++; }
        return $"{value:0.#} {units[unit]}";
    }
}
