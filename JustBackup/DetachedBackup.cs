using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text.Json;
using System.Threading;
using ECommons.Logging;
using ECommons.Reflection;

namespace JustBackup;

/// <summary>
/// Controls justbackup-worker.exe, which performs the whole backup and upload
/// in its own process and keeps going when the game closes. The two only talk
/// through files in the state folder; see worker/src/service.rs.
/// </summary>
internal sealed class DetachedBackup : IDisposable
{
    internal sealed record Status(string JobId, string Phase, long Completed, long Total, string Message, long Warnings, bool Incomplete, long Updated)
    {
        internal bool Finished => Phase is "complete" or "failed" or "stopped";
    }

    static readonly string LocalData = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "JustBackup");
    static readonly string State = Path.Combine(LocalData, "service");
    internal static readonly string LogFile = Path.Combine(State, "worker.log");

    readonly JustBackup plugin;
    readonly CancellationTokenSource disposed = new();
    int starting;
    long nextRefresh;
    bool wasRunning;

    /// <summary>Progress of the running backup, or null when idle.</summary>
    internal Status Current { get; private set; }

    internal DetachedBackup(JustBackup plugin) { this.plugin = plugin; }

    /// <summary>Only stops watching. The backup itself continues.</summary>
    public void Dispose() => disposed.Cancel();

    /// <summary>The worker holds its lock file open exclusively while alive.</summary>
    static bool Running()
    {
        try
        {
            using var _ = new FileStream(Path.Combine(State, "lock"), FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            return false;
        }
        catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException) { return false; }
        catch (IOException) { return true; }
    }

    static Status ReadStatus()
    {
        try
        {
            using var stream = new FileStream(Path.Combine(State, "status.json"), FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            return JsonSerializer.Deserialize<Status>(stream);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException) { return null; }
    }

    static bool HasUnfinishedJob => File.Exists(Path.Combine(State, "job.json"));
    static bool HasPendingUpload => HasUnfinishedJob && File.Exists(Path.Combine(State, "pending.json"));

    /// <summary>Called every frame; checks the worker twice a second.</summary>
    internal void Refresh()
    {
        if (Environment.TickCount64 < nextRefresh) return;
        nextRefresh = Environment.TickCount64 + 500;
        var running = Running();
        var status = ReadStatus();
        if (running)
        {
            wasRunning = true;
            Current = status is { Finished: false } ? status : new("", "starting", 0, 0, "", 0, false, 0);
            return;
        }
        Current = null;
        if (status == null) return; // Never ran, or momentarily unreadable.
        if (status is { Finished: true }) Report(status);
        else if (wasRunning) Notify.Error("The backup service stopped unexpectedly. It will recover the next time a backup starts.");
        wasRunning = false;
    }

    /// <summary>Tells the user once about each result, including results from while the game was closed.</summary>
    void Report(Status status)
    {
        var config = plugin.config;
        // An interrupted upload that is retried keeps its job id, so include the time.
        var key = $"{status.JobId}/{status.Updated}";
        if (config.LastReportedJob == key) return;
        config.LastReportedJob = key;
        if (status.Phase == "complete" && !status.Incomplete) config.LastSuccessfulBackup = Math.Max(config.LastSuccessfulBackup, status.Updated);
        Svc.PluginInterface.SavePluginConfig(config);
        PluginLog.Information($"Backup {status.JobId}: {status.Phase}, {status.Warnings} warnings: {status.Message}");
        if (status.Phase == "failed") Notify.Error("Backup failed: " + status.Message);
        else if (status.Phase == "stopped") Notify.Info(status.Message);
        else if (status.Incomplete) Notify.Warning("Backup created, but a configured folder does not exist. See the backup log.");
        else if (status.Warnings > 0) Notify.Warning($"Backup created with {status.Warnings} warning(s), such as files in use. See the backup log.");
        else Notify.Success("Backup created successfully!");
    }

    /// <summary>
    /// Continues an upload that a shutdown or outage interrupted. Returns true
    /// when a worker is already busy or was started, so no new backup is needed.
    /// </summary>
    internal bool Reconnect()
    {
        if (Running()) return true;
        if (ReadStatus() is { Finished: true } last) Report(last);
        if (!HasPendingUpload) return false;
        PluginLog.Information("Resuming interrupted backup upload");
        Launch(null);
        return true;
    }

    /// <summary>Removes temporary files of a backup that was cut short, when no new backup will do so.</summary>
    internal void CleanUp()
    {
        if (HasUnfinishedJob && !Running()) Launch(null);
    }

    internal void Start()
    {
        if (Running()) { Notify.Info("A backup is already running."); return; }
        try { Launch(CreateJob()); }
        catch (Exception e)
        {
            PluginLog.Error($"Could not prepare backup: {e}");
            Notify.Error("Could not start backup: " + e.Message);
        }
    }

    internal void Stop()
    {
        if (!Running()) { Notify.Info("No backup is currently running."); return; }
        try
        {
            File.WriteAllText(Path.Combine(State, "stop"), "");
            Notify.Info("Stopping backup...");
        }
        catch (Exception e) { Notify.Error("Could not stop backup: " + e.Message); }
    }

    /// <param name="job">The new job, or null to resume the interrupted one.</param>
    void Launch(Dictionary<string, object> job)
    {
        if (Interlocked.Exchange(ref starting, 1) != 0) return;
        wasRunning = false;
        var directory = Svc.PluginInterface.AssemblyLocation.DirectoryName!;
        var upload = plugin.config.UploadToGoogleDrive;
        Task.Run(() =>
        {
            try
            {
                Directory.CreateDirectory(State);
                // Run from a copy, so a running backup never blocks a plugin update.
                var worker = Install(directory, "justbackup-worker.exe");
                Install(directory, "7zr.exe");
                var start = new ProcessStartInfo(worker)
                {
                    // Shell execution keeps the game's handles out of the worker.
                    UseShellExecute = true,
                    WindowStyle = ProcessWindowStyle.Hidden,
                    WorkingDirectory = State
                };
                if (job == null)
                {
                    start.ArgumentList.Add("start-resume");
                    start.ArgumentList.Add(State);
                }
                else
                {
                    var file = Path.Combine(State, $"job-{job["Id"]}.json");
                    File.WriteAllText(file, JsonSerializer.Serialize(job));
                    start.ArgumentList.Add("start-run");
                    start.ArgumentList.Add(file);
                }
                using var process = Process.Start(start);
                PluginLog.Information("Backup service started");
            }
            catch (Exception e)
            {
                // Another game client may have started one at the same moment.
                if (Running()) { PluginLog.Information("A backup was already started elsewhere"); return; }
                PluginLog.Error($"Could not start backup service: {e}");
                Notify.Error("Could not start backup: " + e.Message);
                return;
            }
            finally { Interlocked.Exchange(ref starting, 0); }
            if (upload) SignIn();
        });
    }

    static string Install(string directory, string name)
    {
        var target = Path.Combine(State, name);
        for (var attempt = 0; ; attempt++)
        {
            try { File.Copy(Path.Combine(directory, name), target, true); return target; }
            // The previous worker may still be exiting.
            catch (Exception e) when (e is IOException or UnauthorizedAccessException && e is not FileNotFoundException && attempt < 10) { Thread.Sleep(200); }
        }
    }

    /// <summary>
    /// Makes sure a valid sign-in is stored while the worker is still copying.
    /// The worker waits a few minutes for it if necessary.
    /// </summary>
    void SignIn()
    {
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(disposed.Token);
            timeout.CancelAfter(TimeSpan.FromMinutes(10));
            GoogleDriveUploader.EnsureAuthorizedAsync(timeout.Token).GetAwaiter().GetResult();
        }
        catch (OperationCanceledException) { }
        catch (Exception e) { PluginLog.Warning($"Could not check the Google Drive sign-in: {e.Message}"); }
    }

    Dictionary<string, object> CreateJob()
    {
        var config = plugin.config;
        var directory = Svc.PluginInterface.AssemblyLocation.DirectoryName!;
        var now = DateTimeOffset.Now;
        var id = now.ToUnixTimeMilliseconds().ToString(CultureInfo.InvariantCulture);
        var tempRoot = config.TempPath != "" && Directory.Exists(config.TempPath) && Utils.HasWriteAccessToFolder(config.TempPath)
            ? config.TempPath : Path.GetTempPath();
        var stamp = now.ToString("yyyy-MM-dd HH-mm-ss-fffffff", CultureInfo.InvariantCulture);

        string clientId = "", clientSecret = "";
        if (config.UploadToGoogleDrive)
        {
            try { (clientId, clientSecret) = GoogleDriveUploader.GetClientCredentials(); }
            catch (Exception e) { PluginLog.Error($"Google Drive upload is unavailable: {e.Message}"); }
        }

        return new()
        {
            ["Id"] = id,
            ["StateDir"] = State,
            ["TempDir"] = Path.GetFullPath(Path.Combine(tempRoot, "JustBackup-" + id)),
            ["Archive"] = Path.GetFullPath(Path.Combine(plugin.GetBackupPath(), $"Backup-FFXIV-{stamp}{(config.UseDefaultZip ? ".zip" : ".7z")}")),
            ["SevenZip"] = Path.Combine(State, "7zr.exe"),
            ["Threads"] = Math.Max(1, Math.Min(Environment.ProcessorCount, Math.Max(config.NoThreadLimit ? 1 : 2, config.MaxThreads))),
            ["Fast"] = config.FastBackupMode,
            ["UseZip"] = config.UseDefaultZip,
            ["CopyThrottle"] = Math.Max(0, config.CopyThrottle),
            ["Ignored"] = config.Ignore.Where(x => !string.IsNullOrEmpty(x)).ToArray(),
            ["Sources"] = CollectSources(directory),
            ["DeleteOld"] = config.DeleteBackups,
            ["DaysToKeep"] = Math.Clamp(config.DaysToKeep, 0, 730),
            ["BackupsToKeep"] = Math.Max(0, config.BackupsToKeep),
            ["Recycle"] = config.DeleteToRecycleBin,
            ["Upload"] = config.UploadToGoogleDrive,
            ["DeleteLocal"] = config.DeleteLocalAfterGoogleUpload,
            ["DriveFolderId"] = config.GoogleDriveFolderId ?? "",
            ["ClientId"] = clientId,
            ["ClientSecret"] = clientSecret,
            ["TokenFile"] = GoogleDriveUploader.TokenFile
        };
    }

    List<object> CollectSources(string directory)
    {
        var config = plugin.config;
        var sources = new List<object>();
        void Add(bool enabled, string path, string target, bool configsOnly = false, bool safeJson = false, bool required = false, string[] excluded = null, string[] excludedPaths = null)
        {
            if (enabled) sources.Add(new { Path = path ?? "", Target = target, ConfigsOnly = configsOnly, SafeJson = safeJson, Required = required, ExcludedFolders = excluded ?? [], ExcludedPaths = excludedPaths ?? [] });
        }
        void AddCustom(bool enabled, string path, string target = null)
        {
            path = path?.Trim() ?? "";
            target ??= Path.GetFileName(Path.TrimEndingDirectorySeparator(path));
            Add(enabled, path, target is { Length: > 0 } ? target : "custom", required: true);
        }

        // Essentials first; large optional folders last.
        Add(config.BackupGameConfig, plugin.GetFFXIVConfigFolder(), "game", configsOnly: !config.BackupAll, required: true,
            excluded: config.ExcludeReplays ? ["replay"] : []);
        if (config.BackupPluginConfigs)
        {
            try { Add(true, JustBackup.GetPluginsConfigDir().FullName, "pluginConfigs", required: true, excludedPaths: Utils.PluginConfigExclusions.Select(Path.Combine).ToArray()); }
            catch (Exception e)
            {
                PluginLog.Error($"Can't back up plugin configurations: {e}");
                Notify.Error("Plugin configurations will not be backed up:\n" + e.Message);
            }
        }

        var launcher = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "XIVLauncher");
        var dalamudConfig = Path.Combine(launcher, "dalamudConfig.json");
        try
        {
            if (DalamudReflector.TryGetDalamudStartInfo(out var info) && !string.IsNullOrEmpty(info.ConfigurationPath)) dalamudConfig = info.ConfigurationPath;
        }
        catch (Exception e) { PluginLog.Error($"Could not obtain Dalamud start info: {e}"); }
        var dalamud = Path.GetDirectoryName(dalamudConfig)!;
        Add(config.BackupDalamudCore, dalamudConfig, Path.GetFileName(dalamudConfig));
        Add(config.BackupDalamudCore, Path.Combine(dalamud, "dalamudUI.ini"), "dalamudUI.ini");
        // SQLite recovers the snapshot from the database together with its sidecars.
        foreach (var name in new[] { "dalamudVfs.db", "dalamudVfs.db-wal", "dalamudVfs.db-shm" })
            Add(config.BackupDalamudCollections, Path.Combine(dalamud, name), name);
        Add(config.BackupXivLauncherConfig, Path.Combine(Directory.Exists(launcher) ? launcher : dalamud, "launcherConfigV3.json"), "launcherConfigV3.json", safeJson: true);
        Add(true, Path.Combine(directory, "How to restore a backup.url"), "How to restore a backup.url");
        Add(config.BackupXivLauncherBackups, Path.Combine(launcher, "backups"), "backups");
        AddCustom(config.BackupScreenshots, config.ScreenshotsPath);
        AddCustom(config.BackupIinactLogs, config.IinactLogsPath, "IINACT");
        AddCustom(config.BackupMakePlace, config.MakePlacePath);
        AddCustom(config.BackupReshade, config.ReshadePath);
        AddCustom(config.BackupMods, config.ModsPath);
        return sources;
    }
}
