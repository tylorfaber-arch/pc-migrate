using System.Diagnostics;
using System.Text.Json;
using Microsoft.Web.WebView2.Core;
using PcMigrate.Core;
using PcMigrate.Core.Apply;
using PcMigrate.Core.Apps;
using PcMigrate.Core.Capture;
using PcMigrate.Core.Clone;
using PcMigrate.Core.Models;
using PcMigrate.Core.Report;
using PcMigrate.Core.Storage;
using PcMigrate.Core.Transfer;
using PcMigrate.Core.Update;
using PcMigrate.Core.Windows;

namespace PcMigrate.App;

/// <summary>
/// Answers the page. The page sends {id, cmd, args}; each command replies with
/// {id, result} or {id, error}. Ongoing work is reported as {event, ...} messages.
/// </summary>
internal sealed class Bridge(Form form, CoreWebView2 web) : IDisposable
{
    // This PC, which is where things get applied.
    private readonly WindowsSystemProbe _probe = new(NullLog.Instance);
    private readonly WindowsAppPlatform _apps = new(NullLog.Instance);
    private readonly Notifier _notify = new(form);
    private Inventory? _inventory;
    // Set while copying from a drive pulled out of a dead PC instead of from this PC.
    private OfflineWindows? _pulled;
    private OfflineSystemProbe? _pulledProbe;
    private OfflineAppPlatform? _pulledApps;
    private Inventory? _pulledInventory;
    private Task<List<AppEntry>>? _planning;
    private CancellationTokenSource? _work;
    private CancellationTokenSource? _discovery;
    private CancellationTokenSource? _measuring;

    public bool IsBusy => _work is { IsCancellationRequested: false };

    public async void Handle(string json)
    {
        int id = 0;
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            id = root.GetProperty("id").GetInt32();
            var cmd = root.GetProperty("cmd").GetString();
            var args = root.TryGetProperty("args", out var a) ? a.Clone() : default;
            if (JobCommands.Contains(cmd!)) await RefuseIfUpdateRequired();
            var result = await RunAsync(cmd!, args);
            Reply(new { id, result });
        }
        catch (OperationCanceledException)
        {
            Reply(new { id, error = "Cancelled." });
        }
        catch (Exception ex)
        {
            Reply(new { id, error = Friendly(ex) });
        }
    }

    private async Task<object?> RunAsync(string cmd, JsonElement args) => cmd switch
    {
        "init" => await Init(),
        "measureUsers" => MeasureUsers(),
        "planApps" => await PlanApps(),
        "checkUpdate" => await CheckUpdate(),
        "listDisks" => await Task.Run(ListDisks),
        "planClone" => await Task.Run(() => PlanClone(Int(args, "from", -1), Int(args, "to", -1)).View),
        "shrinkSource" => await Task.Run(() => ShrinkSource(Int(args, "from", -1), Int(args, "to", -1))),
        "clone" => await Clone(Int(args, "from", -1), Int(args, "to", -1)),
        "listVolumes" => await Task.Run(ListVolumes),
        "scanDeleted" => await ScanDeleted(Str(args, "letter")),
        "deletedList" => DeletedList(Str(args, "query"), args.TryGetProperty("goodOnly", out var go) && go.ValueKind == JsonValueKind.True),
        "recoverDeleted" => await RecoverDeleted(args),
        "dupFolders" => DupFolders(),
        "listPartitions" => await Task.Run(ListPartitions),
        "resizeOptions" => await Task.Run(() => ResizeOptions(Int(args, "disk", -1), Int(args, "part", -1))),
        "resizePartition" => await ResizePartition(args),
        "wipeCheck" => await Task.Run(() => WipeCheck(Int(args, "disk", -1))),
        "wipeDisk" => await WipeDisk(args),
        "wipeFiles" => await WipeFiles(args),
        "wipeFree" => await WipeFree(Str(args, "letter")),
        "pickFiles" => PickFiles(),
        "scanDuplicates" => await ScanDuplicates(args),
        "removeDuplicates" => await RemoveDuplicates(args),
        "techSettings" => TechView(TechnicianStore.Load()),
        "techSave" => TechSave(args),
        "scheduleStatus" => await Task.Run(ScheduleStatus),
        "scheduleSave" => await ScheduleSave(args),
        "scheduleOff" => await Task.Run(() => { BackupScheduler.Disable(); return ScheduleStatus(); }),
        "scheduleRunNow" => await Task.Run(() => { BackupScheduler.RunNow(); return ScheduleStatus(); }),
        "listSticks" => await Task.Run(ListSticks),
        "makeRescueUsb" => await MakeRescueUsb(Int(args, "disk", -1)),
        "pickImageFolder" => PickImageFolder(Str(args, "title")),
        "pickImageFile" => PickImageFile(),
        "planImage" => await Task.Run(() => PlanImage(Int(args, "from", -1), Str(args, "folder"))),
        "makeImage" => await MakeImage(Int(args, "from", -1), Str(args, "folder")),
        "planRestore" => await PlanRestore(Str(args, "file"), Int(args, "to", -1)),
        "restoreImage" => await RestoreImage(Str(args, "file"), Int(args, "to", -1)),
        "installUpdate" => await InstallUpdate(),
        "listDrives" => await Task.Run(ListDrives),
        "unlockDrive" => await Task.Run(() => UnlockDrive(Str(args, "root"), Str(args, "key"))),
        "useDrive" => await UseDrive(Str(args, "root")),
        "useThisPc" => UseThisPc(),
        "captureHere" => await Capture(args, LocalStore("from-drive"), toNetwork: false),
        "startDiscovery" => StartDiscovery(),
        "stopDiscovery" => StopDiscovery(),
        "pickFolder" => PickFolder(Str(args, "purpose")),
        "capture" => await Capture(args, Str(args, "folder"), toNetwork: false),
        "send" => await Capture(args, Str(args, "address"), toNetwork: true),
        "startReceive" => StartReceive(),
        "readStore" => await Task.Run(() => ReadStore(Str(args, "folder"), Str(args, "password"))),
        "apply" => await Apply(args),
        "cancel" => Cancel(),
        "openPath" => OpenPath(Str(args, "path")),
        "licenseKeys" => await Task.Run(() => SourceProbe.LicenseKeys().Select(k => (object)new { product = k.Product, key = k.Key, note = k.Note }).ToList()),
        "saveKeys" => await Task.Run(SaveKeys),
        "driveHealth" => await Task.Run(() => HealthReader.All().Select(HealthView).ToList()),
        "close" => CloseWindow(),
        _ => throw new NotSupportedException($"Unknown bridge command {cmd}"),
    };

    private async Task<object> Init()
    {
        _inventory = await Task.Run(_probe.GetInventory);
        return new
        {
            computerName = _inventory.Machine.ComputerName,
            version = ToolInfo.Version,
            appCount = _inventory.Apps.Count,
            users = _inventory.Users.Select(u => new { name = u.UserName, path = u.ProfilePath }),
        };
    }

    private static List<object> ListDisks() =>
        Disks.List().Select(d => (object)new
        {
            number = d.Number, model = d.Model, serial = d.Serial, size = d.Size, bus = d.Bus, isSystem = d.IsSystem,
            used = d.Partitions.Sum(p => p.UsedBytes ?? 0),
            letters = d.Partitions.Where(p => p.DriveLetter is not null).Select(p => p.DriveLetter + ":"),
            hasWindows = d.Partitions.Any(p => p.DriveLetter is { } l && Directory.Exists(l + @":\Windows\System32")),
        }).ToList();

    private static (ClonePlan Plan, object View) PlanClone(int from, int to)
    {
        var disks = Disks.List();
        var source = disks.FirstOrDefault(d => d.Number == from) ?? throw new InvalidOperationException("Pick the drive to copy from.");
        var target = disks.FirstOrDefault(d => d.Number == to) ?? throw new InvalidOperationException("Pick the drive to copy to.");
        var plan = ClonePlanner.Plan(source, target);
        static string Label(PartitionInfo p) =>
            p.IsEfi ? "Boot (EFI)" : p.IsMsr ? "Reserved" : p.IsRecovery ? "Recovery" : p.DriveLetter is { } d ? $"{d}: {p.FileSystem}" : p.FileSystem ?? "Data";
        return (plan, new
        {
            canRun = plan.CanRun,
            problem = plan.Problem,
            shrinkBy = plan.ShrinkSourceBy,
            shrinkLetter = plan.ShrinkSourceBy > 0 ? plan.Main?.DriveLetter : null,
            bytesToCopy = plan.CanRun ? plan.BytesToCopy : 0,
            source = new { number = source.Number, model = source.Model, size = source.Size },
            target = new { number = target.Number, model = target.Model, size = target.Size, serial = target.Serial },
            partitions = plan.Partitions.Select(p => new { label = Label(p.Source), from = p.Source.Length, to = p.Length, grows = p.Grows }),
            sourceHealth = HealthReader.All().FirstOrDefault(h => h.DiskNumber == source.Number) is { } h ? HealthView(h) : null,
        });
    }

    private static object ShrinkSource(int from, int to)
    {
        var (plan, _) = PlanClone(from, to);
        if (plan.ShrinkSourceBy <= 0 || plan.Main?.DriveLetter is not { } letter) throw new InvalidOperationException("Nothing to shrink.");
        DiskCloner.ShrinkVolume(letter, plan.ShrinkSourceBy);
        return PlanClone(from, to).View;
    }

    private async Task<object> Clone(int from, int to)
    {
        var (plan, _) = await Task.Run(() => PlanClone(from, to));
        if (!plan.CanRun) throw new InvalidOperationException(plan.Problem);
        var ct = BeginWork();
        var logPath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "pc-migrate", $"clone-{DateTime.Now:yyyyMMdd-HHmmss}.log");
        using var log = new GuiLog(Post, logPath) { OnProgress = (_, bytes) => _notify.Progress(bytes, plan.BytesToCopy) };
        try
        {
            var result = await Task.Run(() => new DiskCloner(log).RunAsync(plan, ct), ct);
            foreach (var note in result.Notes) log.Warn(note);
            _notify.Finished("Clone finished", $"{CaptureEngine.FormatBytes(result.BytesCopied)} copied to {plan.Target.Model} in {(int)result.Elapsed.TotalMinutes} min.", logPath);
            return new { bytes = result.BytesCopied, seconds = result.Elapsed.TotalSeconds, notes = result.Notes, logPath };
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _notify.Failed("Clone stopped", Friendly(ex), logPath);
            throw;
        }
        finally
        {
            EndWork();
        }
    }

    // ----- deleted file recovery -----

    private VolumeReader? _undeleteVolume;
    private PcMigrate.Core.Recovery.NtfsUndelete? _undelete;
    private List<PcMigrate.Core.Recovery.DeletedFile> _deleted = [];
    private string? _undeleteLetter;

    private static List<object> ListVolumes() =>
        DriveInfo.GetDrives()
            .Where(d => d.DriveType is DriveType.Fixed or DriveType.Removable && d.IsReady && d.DriveFormat == "NTFS")
            .Select(d => (object)new
            {
                letter = d.Name[..1], label = d.VolumeLabel, size = d.TotalSize, free = d.TotalFreeSpace,
                isSystem = string.Equals(d.Name, Path.GetPathRoot(Environment.SystemDirectory), StringComparison.OrdinalIgnoreCase),
            })
            .ToList();

    private async Task<object> ScanDeleted(string letter)
    {
        if (letter.Length == 0) throw new InvalidOperationException("Pick a drive to search.");
        var ct = BeginWork();
        using var log = new GuiLog(Post);
        try
        {
            _undeleteVolume?.Dispose();
            _undeleteVolume = null; _undelete = null; _deleted = [];
            var volume = new VolumeReader(letter);
            var undelete = new PcMigrate.Core.Recovery.NtfsUndelete(volume);
            log.Info($"Reading {letter}:'s file table ({undelete.RecordCount:N0} entries)...");
            var found = await Task.Run(() => undelete.Scan(new Progress<double>(f => log.FileProgress(0, (long)(f * 1000), "")), ct), ct);
            (_undeleteVolume, _undelete, _deleted, _undeleteLetter) = (volume, undelete, found, letter);
            return new
            {
                count = found.Count,
                good = found.Count(f => f.Chance == PcMigrate.Core.Recovery.RecoveryChance.Good),
                poor = found.Count(f => f.Chance == PcMigrate.Core.Recovery.RecoveryChance.Poor),
            };
        }
        finally
        {
            EndWork();
        }
    }

    private IEnumerable<PcMigrate.Core.Recovery.DeletedFile> MatchDeleted(string query, bool goodOnly) =>
        _deleted.Where(f => (!goodOnly || f.Chance == PcMigrate.Core.Recovery.RecoveryChance.Good)
                         && (query.Length == 0 || f.Path.Contains(query, StringComparison.OrdinalIgnoreCase)));

    private object DeletedList(string query, bool goodOnly)
    {
        var matches = MatchDeleted(query.Trim(), goodOnly).ToList();
        return new
        {
            total = matches.Count,
            bytes = matches.Sum(f => f.Size),
            files = matches.OrderByDescending(f => f.Modified).Take(500).Select(f => new
            {
                id = f.Record, name = f.Name, folder = f.Folder, size = f.Size, modified = f.Modified.ToString("o"),
                chance = f.Chance.ToString(), why = f.Why,
            }),
        };
    }

    private async Task<object> RecoverDeleted(JsonElement args)
    {
        if (_undelete is null) throw new InvalidOperationException("Search a drive first.");
        var folder = Str(args, "folder");
        if (folder.Length == 0) throw new InvalidOperationException("Pick where to put the recovered files.");
        if (string.Equals(Path.GetPathRoot(Path.GetFullPath(folder))?[..1], _undeleteLetter, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException($"Put the recovered files on a different drive than {_undeleteLetter}:. Writing to {_undeleteLetter}: could overwrite the very files being recovered.");
        IEnumerable<PcMigrate.Core.Recovery.DeletedFile> chosen;
        if (args.TryGetProperty("ids", out var ids) && ids.ValueKind == JsonValueKind.Array)
        {
            var wanted = ids.EnumerateArray().Select(i => i.GetInt64()).ToHashSet();
            chosen = _deleted.Where(f => wanted.Contains(f.Record)).ToList();
        }
        else chosen = MatchDeleted(Str(args, "query").Trim(), args.TryGetProperty("goodOnly", out var g) && g.ValueKind == JsonValueKind.True).ToList();
        var list = chosen.ToList();
        var total = list.Sum(f => f.Size);
        var ct = BeginWork();
        using var log = new GuiLog(Post) { OnProgress = (_, bytes) => _notify.Progress(bytes, total) };
        try
        {
            var target = Path.Combine(folder, $"Recovered from {_undeleteLetter} {DateTime.Now:yyyy-MM-dd HHmm}");
            var outcome = await Task.Run(() => PcMigrate.Core.Recovery.UndeleteCopier.RecoverTo(_undelete, list, target, log, ct), ct);
            _notify.Finished("Files recovered", $"{outcome.Recovered:N0} file(s) recovered to {target}.", target);
            return new { recovered = outcome.Recovered, failed = outcome.Failed, bytes = outcome.Bytes, problems = outcome.Problems.Take(200), folder = target };
        }
        finally
        {
            EndWork();
        }
    }

    // ----- duplicate files -----

    private List<PcMigrate.Core.Cleanup.DuplicateGroup> _dups = [];

    /// <summary>Everyone's own folders on this PC: where duplicates usually pile up.</summary>
    private static List<string> DupFolders()
    {
        var users = Path.Combine(Path.GetPathRoot(Environment.SystemDirectory)!, "Users");
        if (!Directory.Exists(users)) return [];
        return Directory.GetDirectories(users)
            .Where(d => Path.GetFileName(d) is var n && !n.Equals("Public", StringComparison.OrdinalIgnoreCase) && !n.Equals("All Users", StringComparison.OrdinalIgnoreCase)
                        && !n.StartsWith("Default", StringComparison.OrdinalIgnoreCase) && (File.GetAttributes(d) & FileAttributes.ReparsePoint) == 0)
            .ToList();
    }

    private async Task<object> ScanDuplicates(JsonElement args)
    {
        var folders = args.TryGetProperty("folders", out var f) && f.ValueKind == JsonValueKind.Array
            ? f.EnumerateArray().Select(x => x.GetString() ?? "").Where(x => x.Length > 0).ToList() : [];
        if (folders.Count == 0) throw new InvalidOperationException("Pick at least one folder to search.");
        var minMb = args.TryGetProperty("minMb", out var m) && m.ValueKind == JsonValueKind.Number ? m.GetDouble() : 1;
        var ct = BeginWork();
        using var log = new GuiLog(Post);
        try
        {
            _dups = [];
            log.Info("Listing files...");
            var options = new PcMigrate.Core.Cleanup.DuplicateFinder.Options { MinSize = (long)(minMb * 1024 * 1024) };
            var found = await Task.Run(() => PcMigrate.Core.Cleanup.DuplicateFinder.Find(folders, options,
                new Progress<(int Files, string Path)>(p => log.FileProgress(p.Files, 0, p.Path)), ct), ct);
            _dups = found;
            return new
            {
                groups = found.Count,
                wasted = found.Sum(g => g.Wasted),
                list = found.Take(400).Select((g, i) => new
                {
                    i, size = g.Size, wasted = g.Wasted,
                    copies = g.Copies.Select(c => new { path = c.Path, modified = c.Modified.ToString("o") }),
                }),
            };
        }
        finally
        {
            EndWork();
        }
    }

    private async Task<object> RemoveDuplicates(JsonElement args)
    {
        if (_dups.Count == 0) throw new InvalidOperationException("Search for duplicates first.");
        var paths = args.TryGetProperty("paths", out var p) && p.ValueKind == JsonValueKind.Array
            ? p.EnumerateArray().Select(x => x.GetString() ?? "").ToHashSet(StringComparer.OrdinalIgnoreCase) : [];
        if (paths.Count == 0) throw new InvalidOperationException("Tick the copies to remove.");
        var ct = BeginWork();
        try
        {
            var result = await Task.Run(() => PcMigrate.Core.Cleanup.DuplicateFinder.Remove(_dups, paths, RecycleBin.Send, ct), ct);
            // The removed copies are gone from the list; the search can be shown again as it now is.
            foreach (var g in _dups) g.Copies.RemoveAll(c => paths.Contains(c.Path) && !File.Exists(c.Path));
            _dups.RemoveAll(g => g.Copies.Count < 2);
            return new { removed = result.Removed, freed = result.Freed, problems = result.Problems.Take(200) };
        }
        finally
        {
            EndWork();
        }
    }

    // ----- partition resizing -----

    private static List<object> ListPartitions() =>
        Disks.List().Select(d => (object)new
        {
            number = d.Number, model = d.Model, size = d.Size, bus = d.Bus, isSystem = d.IsSystem,
            partitions = d.Partitions.OrderBy(p => p.Offset).Select(p => new
            {
                number = p.Number, offset = p.Offset, length = p.Length, used = p.UsedBytes, letter = p.DriveLetter,
                label = ResizePlanner.Label(p), resizable = ResizePlanner.Resizable(p),
            }),
        }).ToList();

    private static object ResizeOptions(int diskNumber, int partNumber)
    {
        var disk = Disks.List().FirstOrDefault(d => d.Number == diskNumber) ?? throw new InvalidOperationException("That drive isn't there any more.");
        var part = disk.Partitions.FirstOrDefault(p => p.Number == partNumber) ?? throw new InvalidOperationException("That partition isn't there any more.");
        var o = PartitionResizer.Options(disk, part);
        return new
        {
            size = part.Length, min = o.Min, max = o.Max, blocked = o.Blocked,
            canMoveRecovery = o.CanMoveRecovery, maxAfterMove = o.MaxAfterMovingRecovery,
            moveProblem = o.CanMoveRecovery ? PartitionResizer.CheckMoveRecovery(disk, part) : null,
        };
    }

    private async Task<object> ResizePartition(JsonElement args)
    {
        var disk = Int(args, "disk", -1);
        var part = Int(args, "part", -1);
        var size = args.TryGetProperty("size", out var s) && s.ValueKind == JsonValueKind.Number ? s.GetInt64() : 0;
        var move = args.TryGetProperty("moveRecovery", out var m) && m.ValueKind == JsonValueKind.True;
        var ct = BeginWork();
        var logPath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "pc-migrate", $"resize-{DateTime.Now:yyyyMMdd-HHmmss}.log");
        using var log = new GuiLog(Post, logPath);
        try
        {
            var done = await new PartitionResizer(log).ResizeAsync(disk, part, size, move, ct);
            return new { size = done, logPath };
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _notify.Failed("Resize stopped", Friendly(ex), logPath);
            throw;
        }
        finally
        {
            EndWork();
        }
    }

    // ----- secure wipe -----

    private static PcMigrate.Core.Cleanup.WipePasses Passes(JsonElement args) =>
        Int(args, "passes", 1) == 3 ? PcMigrate.Core.Cleanup.WipePasses.Three : PcMigrate.Core.Cleanup.WipePasses.One;

    private static object WipeCheck(int number)
    {
        var disk = Disks.List().FirstOrDefault(d => d.Number == number) ?? throw new InvalidOperationException("Pick the drive to wipe.");
        return new { problem = PcMigrate.Core.Cleanup.Wipe.CheckDisk(disk), note = PcMigrate.Core.Cleanup.Wipe.Note(disk) };
    }

    private async Task<object> WipeDisk(JsonElement args)
    {
        var number = Int(args, "disk", -1);
        var passes = Passes(args);
        var disk = await Task.Run(() => Disks.List().FirstOrDefault(d => d.Number == number)) ?? throw new InvalidOperationException("Pick the drive to wipe.");
        if (PcMigrate.Core.Cleanup.Wipe.CheckDisk(disk) is { } problem) throw new InvalidOperationException(problem);
        var total = disk.Size * (int)passes;
        var ct = BeginWork();
        var logPath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "pc-migrate", $"wipe-{DateTime.Now:yyyyMMdd-HHmmss}.log");
        using var log = new GuiLog(Post, logPath) { OnProgress = (_, bytes) => _notify.Progress(bytes, total) };
        try
        {
            var blank = args.TryGetProperty("blank", out var b) && b.ValueKind == JsonValueKind.True;
            var result = await new DiskWiper(log).WipeDiskAsync(number, passes, !blank, "Wiped", ct);
            _notify.Finished("Drive wiped", $"{disk.Model} has been overwritten and checked.", logPath);
            return new { letter = result.NewLetter, bytes = result.Bytes, seconds = (int)result.Elapsed.TotalSeconds, notes = result.Notes, logPath };
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _notify.Failed("Wipe stopped", Friendly(ex), logPath);
            throw;
        }
        finally
        {
            EndWork();
        }
    }

    private async Task<object> WipeFiles(JsonElement args)
    {
        var paths = args.TryGetProperty("paths", out var p) && p.ValueKind == JsonValueKind.Array
            ? p.EnumerateArray().Select(x => x.GetString() ?? "").Where(x => x.Length > 0).ToList() : [];
        if (paths.Count == 0) throw new InvalidOperationException("Add the files or folders to wipe.");
        var ct = BeginWork();
        using var log = new GuiLog(Post);
        try
        {
            var result = await Task.Run(() => PcMigrate.Core.Cleanup.Wipe.Files(paths, Passes(args),
                new Progress<(int Files, long Bytes, string Path)>(x => log.FileProgress(x.Files, x.Bytes, x.Path)), ct), ct);
            return new { files = result.Files, bytes = result.Bytes, problems = result.Problems.Take(200) };
        }
        finally
        {
            EndWork();
        }
    }

    private async Task<object> WipeFree(string letter)
    {
        if (letter.Length == 0) throw new InvalidOperationException("Pick a drive.");
        var ct = BeginWork();
        using var log = new GuiLog(Post);
        try
        {
            await new DiskWiper(log).WipeFreeSpaceAsync(letter, ct);
            _notify.Finished("Free space wiped", $"Deleted files on {letter}: can't be recovered now.", null);
            return new { letter };
        }
        finally
        {
            EndWork();
        }
    }

    private object? PickFiles()
    {
        using var dialog = new OpenFileDialog { Title = "Choose files to wipe", Multiselect = true, CheckFileExists = true };
        return dialog.ShowDialog(form) == DialogResult.OK ? dialog.FileNames : null;
    }

    // ----- technician mode -----

    private static JobInfo? JobFrom(JsonElement args) =>
        Str(args, "client").Trim() is { Length: > 0 } client
            ? new JobInfo { Client = client, JobNumber = Str(args, "jobNumber").Trim() is { Length: > 0 } j ? j : null, Notes = Str(args, "notes").Trim() is { Length: > 0 } n ? n : null }
            : null;

    private static object TechView(TechnicianSettings t) =>
        new { enabled = t.Enabled, company = t.Company, technician = t.Technician, contact = t.Contact, showKeys = t.ShowKeys };

    private static object TechSave(JsonElement args)
    {
        string? Opt(string name) => Str(args, name).Trim() is { Length: > 0 } v ? v : null;
        var t = new TechnicianSettings
        {
            Enabled = args.TryGetProperty("enabled", out var e) && e.ValueKind == JsonValueKind.True,
            Company = Opt("company"), Technician = Opt("technician"), Contact = Opt("contact"),
            ShowKeys = args.TryGetProperty("showKeys", out var k) && k.ValueKind == JsonValueKind.True,
        };
        TechnicianStore.Save(t);
        return TechView(t);
    }

    // ----- scheduled backups -----

    private static object ScheduleStatus()
    {
        var s = BackupScheduler.Load();
        if (s is null) return new { on = false };
        return new
        {
            on = true, folder = s.Folder, describe = s.Describe(), frequency = s.Frequency, time = s.Time, day = s.Day.ToString(),
            isProtected = s.ProtectedPassword is not null,
            lastRun = s.LastRun?.ToString("o"), lastOk = s.LastOk, lastResult = s.LastResult,
            running = BackupScheduler.IsRunning(), logPath = BackupScheduler.LogPath,
        };
    }

    private async Task<object> ScheduleSave(JsonElement args)
    {
        var settings = new PcMigrate.Core.Schedule.ScheduleSettings
        {
            Folder = Str(args, "folder"), Frequency = Str(args, "frequency"), Time = Str(args, "time"),
            Day = Enum.TryParse<DayOfWeek>(Str(args, "day"), true, out var d) ? d : DayOfWeek.Monday,
        };
        if (settings.Problem() is { } problem) throw new InvalidOperationException(problem);
        var password = Str(args, "password") is { Length: > 0 } p ? p : null;
        // Ticked with the boxes left empty: keep the password it already has.
        if (password is null && args.TryGetProperty("protect", out var keep) && keep.ValueKind == JsonValueKind.True && BackupScheduler.Load() is { } existing)
            password = BackupScheduler.Password(existing);
        if (password is { Length: < 8 }) throw new InvalidOperationException("Use a password of at least 8 characters.");
        var download = Path.Combine(BackupScheduler.Home, "download");
        var cli = await CliTool.FindOrDownloadAsync(ExePath, download, NullLog.Instance, CancellationToken.None);
        await Task.Run(() => BackupScheduler.Enable(settings, password, cli));
        return ScheduleStatus();
    }

    // ----- rescue USB -----

    private static List<object> ListSticks() =>
        Disks.List().Where(d => d.Bus is "USB" or "SD card" && !d.IsSystem).Select(d => (object)new
        {
            number = d.Number, model = d.Model, size = d.Size, bus = d.Bus, isSystem = false, used = d.Partitions.Sum(p => p.UsedBytes ?? 0),
            letters = d.Partitions.Where(p => p.DriveLetter is not null).Select(p => p.DriveLetter + ":"), hasWindows = false,
            problem = RescueUsbMaker.Check(d),
        }).ToList();

    private async Task<object> MakeRescueUsb(int number)
    {
        var disk = await Task.Run(() => Disks.List().FirstOrDefault(d => d.Number == number)) ?? throw new InvalidOperationException("Pick the USB stick.");
        if (RescueUsbMaker.Check(disk) is { } problem) throw new InvalidOperationException(problem);
        var ct = BeginWork();
        var logPath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "pc-migrate", $"rescue-usb-{DateTime.Now:yyyyMMdd-HHmmss}.log");
        using var log = new GuiLog(Post, logPath);
        try
        {
            var download = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "pc-migrate", "rescue-tools");
            var tools = await RescueUsbMaker.ToolFilesAsync(ExePath, download, log, ct);
            var result = await Task.Run(() => new RescueUsbMaker(log).MakeAsync(disk, tools, ct), ct);
            _notify.Finished("Rescue USB ready", $"{disk.Model} now starts PCs into pc-migrate.", logPath);
            return new { boot = result.BootDrive, data = result.DataDrive, notes = result.Notes, logPath };
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _notify.Failed("Rescue USB stopped", Friendly(ex), logPath);
            throw;
        }
        finally
        {
            EndWork();
        }
    }

    // ----- disk images -----

    private object? PickImageFolder(string title)
    {
        using var dialog = new FolderBrowserDialog { Description = title.Length > 0 ? title : "Choose where to save the image (on a different drive)", UseDescriptionForTitle = true, ShowNewFolderButton = true };
        if (dialog.ShowDialog(form) != DialogResult.OK) return null;
        long? free = null;
        try { free = new DriveInfo(Path.GetPathRoot(dialog.SelectedPath)!).AvailableFreeSpace; } catch (Exception ex) when (ex is IOException or ArgumentException) { }
        return new { path = dialog.SelectedPath, freeBytes = free };
    }

    private object? PickImageFile()
    {
        using var dialog = new OpenFileDialog { Title = "Choose a drive image", Filter = "Drive images (*.vhdx;*.vhd)|*.vhdx;*.vhd", CheckFileExists = true };
        if (dialog.ShowDialog(form) != DialogResult.OK) return null;
        return new { path = dialog.FileName, size = new FileInfo(dialog.FileName).Length };
    }

    private static (DiskInfo Source, string File, string? Problem) ImageTarget(int from, string folder)
    {
        var source = Disks.List().FirstOrDefault(d => d.Number == from) ?? throw new InvalidOperationException("Pick the drive to image.");
        if (string.IsNullOrWhiteSpace(folder)) throw new InvalidOperationException("Pick where to save the image.");
        var file = Path.Combine(folder, DiskImage.SuggestName(source));
        return (source, file, DiskImage.CheckCreate(source, file));
    }

    private static object PlanImage(int from, string folder)
    {
        var (source, file, problem) = ImageTarget(from, folder);
        return new
        {
            canRun = problem is null, problem, file, bytesToCopy = DiskImage.NeededBytes(source),
            source = new { number = source.Number, model = source.Model, size = source.Size },
            sourceHealth = HealthReader.All().FirstOrDefault(h => h.DiskNumber == source.Number) is { } h ? HealthView(h) : null,
        };
    }

    private async Task<object> MakeImage(int from, string folder)
    {
        var (source, file, problem) = await Task.Run(() => ImageTarget(from, folder));
        if (problem is not null) throw new InvalidOperationException(problem);
        var ct = BeginWork();
        var logPath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "pc-migrate", $"image-{DateTime.Now:yyyyMMdd-HHmmss}.log");
        using var log = new GuiLog(Post, logPath) { OnProgress = (_, bytes) => _notify.Progress(bytes, DiskImage.NeededBytes(source)) };
        try
        {
            var result = await Task.Run(() => new DiskImage(log).CreateAsync(source, file, ct), ct);
            _notify.Finished("Image saved", $"{source.Model} saved to {Path.GetFileName(result.ImagePath)}.", logPath);
            return new { file = result.ImagePath, bytes = result.BytesCopied, fileSize = result.FileSize, seconds = result.Elapsed.TotalSeconds, notes = result.Notes, logPath };
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _notify.Failed("Image stopped", Friendly(ex), logPath);
            throw;
        }
        finally
        {
            EndWork();
        }
    }

    private async Task<object> PlanRestore(string file, int to)
    {
        var plan = await new DiskImage(NullLog.Instance).PlanRestoreAsync(file, to, CancellationToken.None);
        return new
        {
            canRun = plan.CanRun, problem = plan.Problem, shrinkBy = 0, shrinkLetter = (string?)null,
            bytesToCopy = plan.CanRun ? plan.BytesToCopy : 0,
            source = new { number = -1, model = Path.GetFileName(file), size = plan.Source.Size },
            target = new { number = plan.Target.Number, model = plan.Target.Model, size = plan.Target.Size, serial = plan.Target.Serial },
            partitions = plan.Partitions.Select(p => new
            {
                label = p.Source.IsEfi ? "Boot (EFI)" : p.Source.IsMsr ? "Reserved" : p.Source.IsRecovery ? "Recovery" : p.Source.FileSystem ?? "Data",
                from = p.Source.Length, to = p.Length, grows = p.Grows,
            }),
            sourceHealth = (object?)null,
        };
    }

    private async Task<object> RestoreImage(string file, int to)
    {
        var ct = BeginWork();
        var logPath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "pc-migrate", $"restore-image-{DateTime.Now:yyyyMMdd-HHmmss}.log");
        long total = 0;
        using var log = new GuiLog(Post, logPath) { OnProgress = (_, bytes) => _notify.Progress(bytes, Math.Max(total, bytes)) };
        try
        {
            var image = new DiskImage(log);
            total = (await image.PlanRestoreAsync(file, to, ct)).BytesToCopy;
            var result = await Task.Run(() => image.RestoreAsync(file, to, ct), ct);
            _notify.Finished("Image restored", $"{CaptureEngine.FormatBytes(result.BytesCopied)} restored in {(int)result.Elapsed.TotalMinutes} min.", logPath);
            return new { bytes = result.BytesCopied, seconds = result.Elapsed.TotalSeconds, notes = result.Notes, logPath };
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _notify.Failed("Restore stopped", Friendly(ex), logPath);
            throw;
        }
        finally
        {
            EndWork();
        }
    }

    private UpdateInfo? _update;
    private static string ExePath => Environment.ProcessPath ?? Application.ExecutablePath;

    private DateTime _updateCheckedAt;

    // Commands that start a job; a required update stops them before they begin.
    private static readonly HashSet<string> JobCommands =
    [
        "makeRescueUsb", "makeImage", "restoreImage", "captureHere", "capture", "send", "startReceive", "apply",
        "clone", "shrinkSource", "recoverDeleted", "resizePartition", "wipeDisk", "wipeFiles", "wipeFree",
        "removeDuplicates", "scheduleSave", "scheduleRunNow",
    ];

    private async Task<object?> CheckUpdate()
    {
        // Now that the app has started properly, the version an update replaced can go.
        Updater.CleanUp(ExePath);
        _update = await Updater.CheckAsync("pc-migrate.exe", ToolInfo.FullVersion);
        _updateCheckedAt = DateTime.UtcNow;
        if (_update is null) return null;
        return new { version = _update.Tag.TrimStart('v'), notes = _update.Notes, page = _update.PageUrl, sizeBytes = _update.Size, required = _update.RequiredBecause };
    }

    /// <summary>
    /// Looks again (at most every half hour, briefly, and never blocking when offline) in case a
    /// required update came out while the app was open, then refuses if one is waiting.
    /// </summary>
    private async Task RefuseIfUpdateRequired()
    {
        if (DateTime.UtcNow - _updateCheckedAt > TimeSpan.FromMinutes(30))
        {
            using var quick = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            try
            {
                _update = await Updater.CheckAsync("pc-migrate.exe", ToolInfo.FullVersion, quick.Token);
                _updateCheckedAt = DateTime.UtcNow;
                if (_update is { Required: true }) Post("updateRequired", new { version = _update.Tag.TrimStart('v'), page = _update.PageUrl, sizeBytes = _update.Size, required = _update.RequiredBecause });
            }
            catch (Exception ex) when (ex is OperationCanceledException or HttpRequestException or IOException or JsonException) { }
        }
        if (_update is { Required: true })
            throw new InvalidOperationException($"This version of pc-migrate has to be updated first: {_update.RequiredBecause}");
    }

    /// <summary>Downloads the new version, swaps it in, and restarts into it.</summary>
    private async Task<object?> InstallUpdate()
    {
        if (_update is null) throw new InvalidOperationException("There's no update to install.");
        var ct = BeginWork();
        try
        {
            var progress = new Progress<double>(f => Post("updateProgress", new { fraction = f }));
            var downloaded = await Updater.DownloadAsync(_update, ExePath, progress, ct);
            try
            {
                Updater.Swap(ExePath, downloaded);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                throw new InvalidOperationException($"Couldn't replace pc-migrate.exe ({ex.Message}). Download the new version from GitHub instead.");
            }
        }
        finally
        {
            EndWork();
        }
        Process.Start(new ProcessStartInfo(ExePath) { UseShellExecute = true });
        form.BeginInvoke(form.Close);
        return null;
    }

    private ISystemProbe SourceProbe => (ISystemProbe?)_pulledProbe ?? _probe;
    private IAppPlatform SourceApps => (IAppPlatform?)_pulledApps ?? _apps;
    private Inventory? SourceInventory => _pulled is null ? _inventory : _pulledInventory;

    private static List<object> ListDrives() =>
        OfflineWindows.Find().Select(d => (object)new
        {
            root = d.Root, label = d.Label, locked = d.Locked, computerName = d.ComputerName,
            usedBytes = d.TotalBytes - d.FreeBytes, totalBytes = d.TotalBytes, users = d.Users,
        }).ToList();

    private static object UnlockDrive(string root, string key)
    {
        if (BitLocker.Unlock(root, key) is { } problem) throw new InvalidOperationException(problem);
        return new { ok = true };
    }

    /// <summary>Switches the source to a pulled drive. Everything on the old-PC side then reads from it.</summary>
    private async Task<object> UseDrive(string root)
    {
        UseThisPc();
        var drive = await Task.Run(() => OfflineWindows.Open(root));
        _pulled = drive;
        _pulledProbe = new OfflineSystemProbe(drive, NullLog.Instance);
        _pulledApps = new OfflineAppPlatform(drive, NullLog.Instance);
        _pulledInventory = await Task.Run(_pulledProbe.GetInventory);
        return new
        {
            root,
            computerName = drive.ComputerName,
            os = drive.OsDescription,
            appCount = _pulledInventory.Apps.Count,
            health = await Task.Run(() => HealthReader.ForLetter(root) is { } h ? HealthView(h) : null),
            users = _pulledInventory.Users.Select(u => new { name = u.UserName, path = drive.Paths.ToReadable(u.ProfilePath) }),
        };
    }

    private object? UseThisPc()
    {
        _measuring?.Cancel();
        _planning = null;
        _pulledInventory = null;
        _pulledProbe = null;
        _pulledApps = null;
        _pulled?.Dispose();
        _pulled = null;
        return null;
    }

    private static string LocalStore(string kind) =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "pc-migrate", $"{kind}-{DateTime.Now:yyyyMMdd-HHmmss}");

    private object? MeasureUsers()
    {
        _measuring?.Cancel();
        _measuring = new CancellationTokenSource();
        var ct = _measuring.Token;
        var users = SourceInventory?.Users ?? [];
        var offline = SourceProbe.Offline;
        // One user at a time in the background; each result shows up on the page as it comes in.
        _ = Task.Run(() =>
        {
            foreach (var user in users)
            {
                if (ct.IsCancellationRequested) return;
                var (files, bytes) = CaptureEngine.Estimate(user, new CaptureRules(), ct, offline);
                Post("userMeasured", new { name = user.UserName, files, bytes });
            }
        }, ct);
        return null;
    }

    /// <summary>Works out once, in the background, how each program would move (winget takes a few seconds).</summary>
    private async Task<object> PlanApps()
    {
        var inventory = SourceInventory ?? await Task.Run(SourceProbe.GetInventory);
        var platform = SourceApps;
        _planning ??= Task.Run(() => AppPlanner.Plan(inventory, platform, inventory.Users, new CaptureRules()));
        var plans = await _planning;
        return plans.Select(p => new { key = p.Key, name = p.Name, version = p.Version, publisher = p.Publisher, method = p.Method.ToString(), reason = p.Reason });
    }

    private object? StartDiscovery()
    {
        StopDiscovery();
        _discovery = new CancellationTokenSource();
        var ct = _discovery.Token;
        _ = Task.Run(() => Discovery.ScanAsync(r => Post("receiverFound", new { name = r.Name, address = r.Address, port = r.Port }), ct), ct);
        return null;
    }

    private object? StopDiscovery()
    {
        _discovery?.Cancel();
        _discovery = null;
        return null;
    }

    private object? PickFolder(string purpose)
    {
        using var dialog = new FolderBrowserDialog
        {
            Description = purpose == "save" ? "Choose where to save (an empty folder on your external drive)" : "Choose the folder the old PC saved to",
            UseDescriptionForTitle = true,
            ShowNewFolderButton = purpose == "save",
        };
        if (dialog.ShowDialog(form) != DialogResult.OK) return null;
        var path = dialog.SelectedPath;
        var hasStore = FolderSink.HasStore(path);
        var locked = FolderSink.IsProtected(path);

        if (purpose == "save")
        {
            long? free = null;
            try { free = new DriveInfo(Path.GetPathRoot(path)!).AvailableFreeSpace; } catch (Exception ex) when (ex is IOException or ArgumentException) { }
            return new { path, freeBytes = free, hasStore };
        }

        string? fromComputer = null;
        if (hasStore && locked) return new { path, hasStore, locked, fromComputer };
        if (hasStore)
        {
            try { fromComputer = FolderSink.ReadManifest(path).Inventory.Machine.ComputerName; }
            catch (Exception ex) when (ex is IOException or InvalidDataException or JsonException) { hasStore = false; }
        }
        return new { path, hasStore, locked, fromComputer };
    }

    private async Task<object> Capture(JsonElement args, string destination, bool toNetwork)
    {
        StopDiscovery();
        var appKeys = args.TryGetProperty("apps", out var a) && a.ValueKind == JsonValueKind.Array
            ? a.EnumerateArray().Select(k => k.GetString()!).ToHashSet()
            : [];
        var plans = _planning is { IsCompletedSuccessfully: true } ? _planning.Result : [];
        var options = new CaptureOptions
        {
            // Programs the person can't move are still recorded, so the new PC can list them.
            Apps = plans.Where(p => appKeys.Contains(p.Key) || p.Method == AppMethod.Manual).ToList(),
            Users = args.GetProperty("users").EnumerateArray().Select(u => u.GetString()!).ToList(),
            IncludeWifi = args.GetProperty("wifi").GetBoolean(),
            IncludeUserSettings = args.GetProperty("settings").GetBoolean(),
            UseShadowCopy = args.GetProperty("shadow").GetBoolean() && _pulled is null,
            Job = JobFrom(args),
        };
        var estimate = args.TryGetProperty("estimatedBytes", out var e) && e.ValueKind == JsonValueKind.Number ? (long)e.GetDouble() : 0;
        var logPath = toNetwork ? null : Path.Combine(destination, $"pc-migrate-{DateTime.Now:yyyyMMdd-HHmmss}.log");

        var ct = BeginWork();
        using var log = new GuiLog(Post, logPath) { OnProgress = (_, bytes) => _notify.Progress(bytes, estimate) };
        var timer = Stopwatch.StartNew();
        var (probe, apps) = (SourceProbe, SourceApps);
        try
        {
            Manifest manifest;
            if (toNetwork)
            {
                log.Info($"Connecting to {destination}...");
                await using var sink = await NetworkSender.ConnectAsync(destination, Int(args, "port", NetworkReceiver.DefaultPort), Str(args, "code"), ct, estimate);
                manifest = await Task.Run(() => new CaptureEngine(probe, log, apps).RunAsync(sink, options, ct), ct);
            }
            else
            {
                var password = Str(args, "password");
                await using var sink = new FolderSink(destination, password.Length > 0 ? password : null);
                manifest = await Task.Run(() => new CaptureEngine(probe, log, apps).RunAsync(sink, options, ct), ct);
            }
            var bytes = manifest.Files.Sum(f => f.Length);
            var tech = TechnicianStore.Load();
            var clientReport = tech.Enabled && !toNetwork
                ? TechnicianStore.Write(new PcMigrate.Core.Report.ClientReport.Input { Manifest = manifest, Technician = tech, SavedTo = destination }, destination, log)
                : null;
            _notify.Finished(toNetwork ? "Sent to the new PC" : "Backup finished",
                Summary(manifest.Files.Count, bytes, timer.Elapsed, log.Warnings.Count), logPath);
            return new
            {
                files = manifest.Files.Count,
                bytes,
                seconds = timer.Elapsed.TotalSeconds,
                warnings = log.Warnings,
                logPath,
                folder = toNetwork ? null : destination,
                clientReport,
            };
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _notify.Failed(toNetwork ? "Sending stopped" : "Backup stopped", Friendly(ex), logPath);
            throw;
        }
        finally
        {
            EndWork();
        }
    }

    private object StartReceive()
    {
        var ct = BeginWork();
        var folder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "pc-migrate", $"received-{DateTime.Now:yyyyMMdd-HHmmss}");
        var code = NetworkReceiver.NewPairingCode();
        var log = new GuiLog(Post);
        var receiver = new NetworkReceiver(folder, code, log);
        int port;
        try
        {
            port = receiver.Start();
        }
        catch (System.Net.Sockets.SocketException)
        {
            receiver.Dispose();
            EndWork();
            throw new InvalidOperationException("pc-migrate is already waiting in another window. Close it and try again.");
        }
        receiver.Connected += (name, estimate) => Post("senderConnected", new { name, estimatedBytes = estimate });

        _ = Task.Run(async () =>
        {
            using var firewall = FirewallRule.Open(port, log);
            using var stopDiscovery = CancellationTokenSource.CreateLinkedTokenSource(ct);
            var discovery = Discovery.RespondAsync(port, stopDiscovery.Token);
            try
            {
                await receiver.ReceiveAsync(ct);
                stopDiscovery.Cancel();
                _notify.Finished("Everything arrived", "The old PC has finished sending. Check what to put where, then start.");
                Post("received", new { folder });
            }
            catch (Exception ex)
            {
                if (ex is not OperationCanceledException) _notify.Failed("Receiving stopped", Friendly(ex));
                Post("failed", new { message = ex is OperationCanceledException ? "Cancelled." : Friendly(ex) });
            }
            finally
            {
                stopDiscovery.Cancel();
                await discovery;
                receiver.Dispose();
                log.Dispose();
                EndWork();
            }
        });

        return new { code, addresses = NetworkReceiver.LocalAddresses() };
    }

    private object ReadStore(string folder, string password)
    {
        var manifest = FolderSink.ReadManifest(folder, password.Length > 0 ? password : null);
        var users = manifest.Files
            .Select(f => StorePath.TryParseUserFile(f.StorePath, out var user, out _) ? (user, f.Length) : (user: (string?)null, f.Length))
            .Where(x => x.user is not null)
            .GroupBy(x => x.user!, StringComparer.OrdinalIgnoreCase)
            .Select(g => new { name = g.Key, files = g.Count(), bytes = g.Sum(x => x.Length) })
            .ToList();
        var here = (_inventory ?? _probe.GetInventory());
        var installed = here.Apps.Select(x => AppNames.Normalize(x.Name)).ToHashSet();
        return new
        {
            apps = manifest.Apps.Select(p => new
            {
                key = p.Key, name = p.Name, publisher = p.Publisher, method = p.Method.ToString(), reason = p.Reason,
                alreadyInstalled = installed.Contains(AppNames.Normalize(p.Name)),
            }),
            fromComputer = manifest.Inventory.Machine.ComputerName,
            captured = manifest.Inventory.Machine.CapturedUtc,
            files = manifest.Files.Count,
            bytes = manifest.Files.Sum(f => f.Length),
            users,
            targetUsers = here.Users.Select(u => u.UserName),
        };
    }

    private async Task<object> Apply(JsonElement args)
    {
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var skip = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var pair in args.GetProperty("map").EnumerateObject())
        {
            var target = pair.Value.GetString();
            if (string.IsNullOrEmpty(target)) skip.Add(pair.Name);
            else map[pair.Name] = target;
        }
        var options = new ApplyOptions
        {
            AppKeys = args.TryGetProperty("apps", out var a) && a.ValueKind == JsonValueKind.Array
                ? a.EnumerateArray().Select(k => k.GetString()!).ToHashSet()
                : null,
            UserMap = map,
            SkipUsers = skip,
            Conflicts = Str(args, "conflicts") switch { "overwrite" => ConflictMode.Overwrite, "skip" => ConflictMode.Skip, _ => ConflictMode.NewerWins },
            MoveFromStore = args.TryGetProperty("move", out var mv) && mv.ValueKind == JsonValueKind.True,
            Password = Str(args, "password") is { Length: > 0 } pw ? pw : null,
            Technician = TechnicianStore.Load(),
            Job = JobFrom(args),
        };

        var folder = Str(args, "folder");
        long total = 0;
        try { total = FolderSink.ReadManifest(folder, options.Password).Files.Sum(f => f.Length); } catch (Exception ex) when (ex is IOException or InvalidDataException or JsonException or StoreLockedException) { }
        var ct = BeginWork();
        using var log = new GuiLog(Post) { OnProgress = (_, bytes) => _notify.Progress(bytes, total) };
        var timer = Stopwatch.StartNew();
        try
        {
            var result = await Task.Run(() => new ApplyEngine(_probe, log, _apps).RunAsync(folder, options, ct), ct);
            _notify.Finished("All moved over", Summary(result.FilesCopied, result.BytesCopied, timer.Elapsed, result.Warnings.Count), result.ReportPath);
            return new
            {
                copied = result.FilesCopied,
                skipped = result.FilesSkipped,
                failed = result.FilesFailed,
                bytes = result.BytesCopied,
                warnings = result.Warnings,
                reportPath = result.ReportPath,
                clientReport = result.ClientReportPath,
                programs = result.Apps
                    .Where(x => x.Outcome is not (AppOutcome.Manual or AppOutcome.NotSelected))
                    .Select(x => new { name = x.Name, outcome = x.Outcome.ToString(), message = x.Message }),
                apps = result.AppsToReinstall.Select(x => new
                {
                    name = x.Name, publisher = x.Publisher, version = x.Version,
                    reason = result.Apps.FirstOrDefault(r => r.Name == x.Name)?.Message,
                }),
            };
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _notify.Failed("Moving stopped", Friendly(ex));
            throw;
        }
        finally
        {
            EndWork();
        }
    }

    private object? Cancel()
    {
        _work?.Cancel();
        return null;
    }

    private static object HealthView(PcMigrate.Core.Health.DriveHealthReport h) =>
        new { disk = h.DiskNumber, model = h.Model, level = h.Level.ToString(), summary = h.Summary, details = h.Details };

    /// <summary>Writes the keys to a text file on the desktop and opens it.</summary>
    private object SaveKeys()
    {
        var name = SourceInventory?.Machine.ComputerName ?? Environment.MachineName;
        var path = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory), $"license-keys-{name}.txt");
        File.WriteAllText(path, PcMigrate.Core.Keys.LicenseKeyReport.Format(name, SourceProbe.LicenseKeys()));
        OpenPath(path);
        return new { path };
    }

    private static object? OpenPath(string path)
    {
        // Release notes; only the project's own GitHub pages are opened in the browser.
        if (path.StartsWith($"https://github.com/{Updater.Repo}/", StringComparison.OrdinalIgnoreCase))
        {
            Process.Start(new ProcessStartInfo(path) { UseShellExecute = true });
            return null;
        }
        if (File.Exists(path)) Process.Start(new ProcessStartInfo(path) { UseShellExecute = true });
        else if (Directory.Exists(path)) Process.Start(new ProcessStartInfo("explorer.exe", $"\"{path}\""));
        return null;
    }

    private object? CloseWindow()
    {
        form.BeginInvoke(form.Close);
        return null;
    }

    private CancellationToken BeginWork()
    {
        if (IsBusy) throw new InvalidOperationException("Something is already running.");
        _work = new CancellationTokenSource();
        return _work.Token;
    }

    private void EndWork() => _work = null;

    private void Post(string name, object data)
    {
        var payload = JsonSerializer.SerializeToElement(data, Json.Options);
        var message = new Dictionary<string, object?> { ["event"] = name };
        foreach (var p in payload.EnumerateObject()) message[p.Name] = p.Value;
        Send(message);
    }

    private void Reply(object message) => Send(message);

    private void Send(object message)
    {
        var json = JsonSerializer.Serialize(message, Json.Options);
        if (form.IsDisposed) return;
        if (form.InvokeRequired) form.BeginInvoke(() => web.PostWebMessageAsJson(json));
        else web.PostWebMessageAsJson(json);
    }

    private static string Str(JsonElement args, string name) =>
        args.ValueKind == JsonValueKind.Object && args.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString()! : "";

    private static int Int(JsonElement args, string name, int fallback) =>
        args.ValueKind == JsonValueKind.Object && args.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number ? v.GetInt32() : fallback;

    /// <summary>Error text a person can act on, rather than an exception dump.</summary>
    private static string Friendly(Exception ex) => ex switch
    {
        System.Net.Sockets.SocketException { SocketErrorCode: System.Net.Sockets.SocketError.ConnectionRefused or System.Net.Sockets.SocketError.TimedOut } =>
            "Couldn't reach the new PC. Check it's still showing the pairing code and that both PCs are on the same network.",
        System.Net.Sockets.SocketException s => $"Network problem: {s.Message}",
        // pc-migrate's own messages are written for people. Anything else is a bug or a .NET
        // message full of internal names, so it goes to a log file and the person gets a plain line.
        InvalidOperationException or IOException or InvalidDataException or UnauthorizedAccessException
            or System.Security.Cryptography.CryptographicException or StoreLockedException
            or HttpRequestException or TimeoutException => ex.Message,
        ArgumentException { ParamName: null } => ex.Message,
        _ => Unexpected(ex),
    };

    private static readonly string ErrorLog = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "pc-migrate", "errors.log");

    private static string Unexpected(Exception ex)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(ErrorLog)!);
            File.AppendAllText(ErrorLog, $"{DateTime.Now:yyyy-MM-dd HH:mm:ss} {ex}{Environment.NewLine}{Environment.NewLine}");
            return $"pc-migrate hit a problem it didn't expect, and stopped. The details are saved in {ErrorLog}.";
        }
        catch (Exception logEx) when (logEx is IOException or UnauthorizedAccessException)
        {
            return "pc-migrate hit a problem it didn't expect, and stopped.";
        }
    }

    private static string Summary(long files, long bytes, TimeSpan time, int warnings)
    {
        var took = time.TotalMinutes < 1 ? $"{time.Seconds} s" : time.TotalHours < 1 ? $"{(int)time.TotalMinutes} min" : $"{(int)time.TotalHours} h {time.Minutes} min";
        var text = $"{files:N0} files, {CaptureEngine.FormatBytes(bytes)} in {took}.";
        return warnings == 0 ? text : $"{text} {warnings:N0} item(s) couldn't be copied; click to see which.";
    }

    public void Dispose()
    {
        _work?.Cancel();
        _discovery?.Cancel();
        _measuring?.Cancel();
        _pulled?.Dispose();
        _notify.Dispose();
    }
}
