using ECommons.Logging;
using Dalamud.Plugin;
using FFXIVClientStructs.FFXIV.Client.System.Framework;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Reflection;
using System.Threading;
using System.Text.Json;
using ECommons.Schedulers;
using ECommons;
using ECommons.Funding;
using Dalamud.Interface.ImGuiNotification;
using Dalamud.Common;
using ECommons.Reflection;
using Dalamud.Interface.Utility;

namespace JustBackup;

public unsafe class JustBackup : IDalamudPlugin
{
    public string Name => "JustBackup";
    const string UrlFileName = "How to restore a backup.url";
    internal Config config;
    WindowSystem windowSystem;
    ConfigWindow configWindow;
    ModalWindowAskBackup askBackup;
    internal static JustBackup P;
    volatile bool stopRequested;
    Process activeArchiveProcess;
    Thread backupThread;
    static readonly Mutex BackupMutex = new(false, "Local\\JustBackup.Backup");
    internal long ProgressCopied;
    internal long ProgressTotal;
    internal string ProgressCategory = "";

    public JustBackup(IDalamudPluginInterface pluginInterface)
    {
        P = this;
        ECommonsMain.Init(pluginInterface, this);
        PatreonBanner.IsOfficialPlugin = () => true;
        config = Svc.PluginInterface.GetPluginConfig() as Config;
        var shouldMigrate = config == null ||
            (string.IsNullOrEmpty(config.BackupPath) && string.IsNullOrEmpty(config.TempPath) &&
             string.IsNullOrEmpty(config.ScreenshotsPath) && string.IsNullOrEmpty(config.ModsPath) &&
             string.IsNullOrEmpty(config.GoogleDriveFolderId));
        if (shouldMigrate)
        {
            // The fork has a different InternalName, so import the existing
            // official/dev configuration once instead of forcing reconfiguration.
            var oldConfigPath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "XIVLauncher", "pluginConfigs", "JustBackup.json");
            try
            {
                if (File.Exists(oldConfigPath))
                    config = JsonSerializer.Deserialize<Config>(File.ReadAllText(oldConfigPath));
            }
            catch (Exception e) { PluginLog.Warning($"Could not migrate JustBackup configuration: {e.Message}"); }
        }
        config ??= new Config();
        windowSystem = new();
        configWindow = new(this);
        askBackup = new();
        windowSystem.AddWindow(configWindow);
        windowSystem.AddWindow(askBackup);
        Svc.PluginInterface.UiBuilder.Draw += windowSystem.Draw;
        DoBackup();
        Svc.PluginInterface.UiBuilder.OpenConfigUi += delegate { configWindow.IsOpen = true; };
        Svc.Commands.AddHandler("/justbackup", new Dalamud.Game.Command.CommandInfo((_, args) =>
        {
            if (args.Trim().Equals("stop", StringComparison.OrdinalIgnoreCase)) StopBackup();
            else DoBackup(true);
        })
        {
            HelpMessage = "do a manual backup"
        });
        InternalLog.Debug($"Processor count: {Environment.ProcessorCount}");
    }

    public void Dispose()
    {
        StopBackup();
        try { backupThread?.Join(); }
        catch (Exception e) { PluginLog.Warning($"Could not wait for backup worker during unload: {e.Message}"); }
        // Rebuilds/reloads can dispose the plugin while its configuration window
        // is still open; persist all edited paths and switches before unloading.
        if (config != null)
        {
            try { Svc.PluginInterface.SavePluginConfig(config); }
            catch (Exception e) { PluginLog.Warning($"Could not save configuration during unload: {e.Message}"); }
        }
        ECommonsMain.Dispose();
        Svc.PluginInterface.UiBuilder.Draw -= windowSystem.Draw;
        Svc.Commands.RemoveHandler("/justbackup");
        config = null;
        P = null;
    }

    internal string GetBackupPath()
    {
        return config.BackupPath != string.Empty ? config.BackupPath : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "JustBackup");
    }

    internal void DoBackup(bool force = false)
    {
        if (!force && config.DisableAutomaticBackup) return;
        if (!force && config.MinIntervalBetweenBackups > 0)
        {
            if(DateTimeOffset.Now.ToUnixTimeMilliseconds() - config.LastSuccessfulBackup < config.MinIntervalBetweenBackups * 60 * 1000)
            {
                Notify.Info($"Backup skipped because {config.MinIntervalBetweenBackups} minutes did not passed yet since last backup");
                return;
            }
        }
        var FileName = Path.Combine(Svc.PluginInterface.AssemblyLocation.DirectoryName, "7zr.exe");
        bool isRunning = false;
        foreach(var x in Process.GetProcesses().Where(x => x.ProcessName.Contains("7zr")))
        {
            try
            {
                if (x.MainModule.FileName == FileName)
                {
                    isRunning = true;
                    break;
                }
            }
            catch(Exception e)
            {
                PluginLog.Debug($"Process {x.ProcessName}");
                e.LogWarning();
            }
        }
        if (isRunning)
        {
            askBackup.IsOpen = true;
        }
        else
        {
            DoBackupInternal();
        }
    }

    internal void DoBackupInternal()
    {
        stopRequested = false;
        ProgressCategory = "";
        ProgressCopied = 0;
        ProgressTotal = 0;
        try { if (!BackupMutex.WaitOne(TimeSpan.Zero)) { Notify.Info("Another JustBackup backup is already running."); return; } }
        catch (AbandonedMutexException) { }
        if (config.DaysToKeep < 0)
        {
            PluginLog.Warning($"config.DaysToKeep={config.DaysToKeep}, which is invalid value and is reset to 0.");
            config.DaysToKeep = 0;
        }
        if (config.DaysToKeep > 730)
        {
            PluginLog.Warning($"config.DaysToKeep={config.DaysToKeep}, which is invalid value and is reset to 730.");
            config.DaysToKeep = 730;
        }
        if (config.BackupsToKeep < 0)
        {
            PluginLog.Warning($"config.BackupsToKeep={config.BackupsToKeep}, which is invalid value and is reset to 0.");
            config.BackupsToKeep = 0;
        }
        var path = GetBackupPath();
        CleanupAbandonedTempFolders();
        var stamp = DateTimeOffset.Now.ToUnixTimeMilliseconds();
        var temp = "";
        if (config.TempPath != "" && Directory.Exists(config.TempPath) && Utils.HasWriteAccessToFolder(config.TempPath))
        {
            temp = Path.Combine(config.TempPath, $"JustBackup-{stamp}");
        }
        else
        {
            temp = Path.Combine(Path.GetTempPath(), $"JustBackup-{stamp}");
        }
        PluginLog.Debug($"Temp path is determined as {temp}");
        config.TempPathes.Add(temp);
        Svc.PluginInterface.SavePluginConfig(config);
        var ffxivcfg = GetFFXIVConfigFolder();
        DirectoryInfo pluginsConfigsDir = null;
        if (config.BackupPluginConfigs)
        {
            try
            {
                pluginsConfigsDir = GetPluginsConfigDir();
            }
            catch (Exception e)
            {
                PluginLog.Error($"Can't back up plugin configurations: {e.Message}\n{e.StackTrace ?? ""}");
                Svc.PluginInterface.UiBuilder.AddNotification("Error creating plugin configuration backup:\n" + e.Message, this.Name, NotificationType.Error);
            }
        }
        var daysToKeep = TimeSpan.FromDays(config.DaysToKeep);
        var backupAll = config.BackupAll;
        var toKeep = config.BackupsToKeep;
        var enableDelete = config.DeleteBackups;
        var selectedRecycleOption = config.DeleteToRecycleBin
            ? Microsoft.VisualBasic.FileIO.RecycleOption.SendToRecycleBin
            : Microsoft.VisualBasic.FileIO.RecycleOption.DeletePermanently;
        var unlimited = config.NoThreadLimit;
        PluginLog.Information($"Backup path: {path}\nTemp folder: {temp}\nFfxiv config folder: {ffxivcfg}\nPlugin config folder: {pluginsConfigsDir?.FullName}");
        var exclusionsGame = new List<string>();
        if (config.ExcludeReplays)
        {
            exclusionsGame.Add("replay");
        }
        var cleanup = config.TempPathes.ToArray();

        var thread = new Thread(() =>
        {
            var loweredPrio = false;
            try
            {
                var threadHandle = Interop.GetCurrentThread();
                if(Interop.SetThreadPriority(threadHandle, Interop.ThreadPriorityClass.THREAD_MODE_BACKGROUND_BEGIN))
                {
                    PluginLog.Information($"Lowered worker thread priority");
                    loweredPrio = true;
                }
                else
                {
                    PluginLog.Warning($"Failed to lower worker thread priority: {Interop.GetLastError()}");
                }
            }
            catch(Exception e) { e.Log(); }
            try
            {
                PluginLog.Debug($"Cleaning up old temporary files");
                foreach(var x in cleanup)
                {
                    if (!x.Contains("JustBackup-"))
                    {
                        PluginLog.Error($"Cleanup path {x} contains invalid data. Skipping.");
                    }
                    else
                    {
                        if (Directory.Exists(x))
                        {
                            PluginLog.Warning($"Deleting old temporary directory {x}");
                            try
                            {
                                Directory.Delete(x, true);
                            }
                            catch (Exception e)
                            {
                                e.Log();
                            }
                        }
                    }
                }
                PluginLog.Debug($"Cleanup finished");
                new TickScheduler(delegate
                {
                    config.TempPathes.RemoveWhere(x => !Directory.Exists(x));
                    Svc.PluginInterface.SavePluginConfig(config);
                });

                if (config.BackupGameConfig)
                {
                    ProgressCategory = "game settings";
                    ProgressCopied = 0;
                    ProgressTotal = CountFiles(ffxivcfg);
                }
                var gameSuccess = !config.BackupGameConfig || CloneDirectory(ffxivcfg, Path.Combine(temp, "game"), backupAll, exclusionsGame.ToArray());
                var customSuccess = true;
                var pluginSuccess = true;
                if (pluginsConfigsDir != null)
                {
                    ProgressCategory = "plugin configurations";
                    ProgressCopied = 0;
                    ProgressTotal = CountFiles(pluginsConfigsDir.FullName);
                    pluginSuccess = CloneDirectory(pluginsConfigsDir.FullName, Path.Combine(temp, "pluginConfigs"), true);
                }

                if (!Directory.Exists(path))
                {
                    PluginLog.Verbose($"Creating {path}");
                    var di = Directory.CreateDirectory(path);
                }
                try
                {
                    var appDataDir = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
                    var xivlauncherDir = Path.Combine(appDataDir, "XIVLauncher");
                    var ConfigurationPath = Path.Combine(xivlauncherDir, "dalamudConfig.json");
                    var UIConfigurationPath = Path.Combine(xivlauncherDir, "dalamudUI.ini");

                    try
                    {
                        if(DalamudReflector.TryGetDalamudStartInfo(out var dalamudStartInfo))
                        {
                            ConfigurationPath = dalamudStartInfo.ConfigurationPath;
                            UIConfigurationPath = Path.Combine(Path.GetDirectoryName(ConfigurationPath), "dalamudUI.ini");
                        }
                    }
                    catch(Exception e)
                    {
                        PluginLog.Error($"Could not obtain Dalamud start info:\n{e}");
                    }
                    var configDir = Path.GetDirectoryName(ConfigurationPath)!;
                    var launcherRoot = Directory.Exists(xivlauncherDir) ? xivlauncherDir : configDir;
                    if (config.BackupDalamudCore) CopyFile(ConfigurationPath, temp);
                    if (config.BackupDalamudCore) CopyFile(UIConfigurationPath, temp);
                    if (config.BackupDalamudCollections) SnapshotDatabase(Path.Combine(configDir, "dalamudVfs.db"), temp);
                    if (config.BackupXivLauncherConfig)
                    {
                        var launcher = Path.Combine(launcherRoot, "launcherConfigV3.json");
                        ExportSafeLauncherConfig(launcher, Path.Combine(temp, "launcherConfigV3.json"));
                    }
                }
                catch(Exception ex)
                {
                    PluginLog.Error($"Error copying Dalamud configuration: {ex.Message}\n{ex.StackTrace ?? ""}");
                }
                // Large optional folders are deliberately copied last so the
                // essential game/Dalamud/plugin settings are captured first.
                if (config.BackupXivLauncherBackups)
                {
                    var launcherBackups = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "XIVLauncher", "backups");
                    if (Directory.Exists(launcherBackups))
                        customSuccess &= BackupCustomFolder(true, launcherBackups, "backups", temp);
                }
                customSuccess &= BackupCustomFolder(config.BackupScreenshots, config.ScreenshotsPath, GetFolderName(config.ScreenshotsPath), temp);
                customSuccess &= BackupCustomFolder(config.BackupIinactLogs, config.IinactLogsPath, "IINACT", temp);
                customSuccess &= BackupCustomFolder(config.BackupMakePlace, config.MakePlacePath, GetFolderName(config.MakePlacePath), temp);
                customSuccess &= BackupCustomFolder(config.BackupReshade, config.ReshadePath, GetFolderName(config.ReshadePath), temp);
                customSuccess &= BackupCustomFolder(config.BackupMods, config.ModsPath, GetFolderName(config.ModsPath), temp);
                CopyFile(Path.Combine(Svc.PluginInterface.AssemblyLocation.DirectoryName, UrlFileName), temp);
                var outfile = Path.Combine(path, $"Backup-FFXIV-{DateTimeOffset.Now:yyyy-MM-dd HH-mm-ss-fffffff}");
                var archiveExtension = config.UseDefaultZip ? ".zip" : ".7z";
                ProgressCategory = "creating archive";
                ProgressCopied = 0;
                ProgressTotal = 100;
                if (config.UseDefaultZip)
                {
                    ZipFile.CreateFromDirectory(temp, outfile + ".zip", CompressionLevel.Optimal, false);
                }
                else
                {
                    var szinfo = new ProcessStartInfo()
                    {
                        FileName = Path.Combine(Svc.PluginInterface.AssemblyLocation.DirectoryName, "7zr.exe"),
                        UseShellExecute = false,
                        CreateNoWindow = true,
                        RedirectStandardOutput = true
                    };
                    //a -m0=LZMA2 -mmt1 -mx9 -t7z "H:\te mp\test1.7z" "c:\vs\NotificationMaster"
                    szinfo.ArgumentList.Add("a");
                    if (config.FastBackupMode)
                    {
                        szinfo.ArgumentList.Add("-m0=LZMA2");
                        szinfo.ArgumentList.Add("-mx1");
                        szinfo.ArgumentList.Add("-t7z");
                    }
                    else
                    {
                        szinfo.ArgumentList.Add("-m0=LZMA2");
                        szinfo.ArgumentList.Add("-mx9");
                        szinfo.ArgumentList.Add("-t7z");
                    }
                    var threads = unlimited
                        ? Math.Max(1, Math.Min(Environment.ProcessorCount, config.MaxThreads > 0 ? config.MaxThreads : Environment.ProcessorCount))
                        : Math.Max(1, Math.Min(Environment.ProcessorCount, Math.Max(2, config.MaxThreads > 0 ? config.MaxThreads : Environment.ProcessorCount)));
                    PluginLog.Debug($"Threads to use: {threads}");
                    szinfo.ArgumentList.Add($"-mmt{threads}");
                    szinfo.ArgumentList.Add("-bsp1");
                    szinfo.ArgumentList.Add(outfile + archiveExtension);
                    szinfo.ArgumentList.Add(Path.Combine(temp, "*"));
                    var szproc = new Process()
                    {
                        StartInfo = szinfo
                    };
                    activeArchiveProcess = szproc;
                    szproc.OutputDataReceived += (sender, args) =>
                    {
                        if (args.Data == null) return;
                        var match = System.Text.RegularExpressions.Regex.Match(args.Data, @"(?<!\d)(\d{1,3})%(?!\d)");
                        if (match.Success && int.TryParse(match.Groups[1].Value, out var percent))
                            Interlocked.Exchange(ref ProgressCopied, Math.Clamp(percent, 0, 100));
                    };
                    szproc.Start();
                    szproc.PriorityClass = ProcessPriorityClass.BelowNormal;
                    szproc.BeginOutputReadLine();
                    szproc.WaitForExit();
                    activeArchiveProcess = null;
                    if (stopRequested) throw new OperationCanceledException();
                    if (szproc.ExitCode != 0)
                    {
                        throw new Exception("7-zip exited with error code=" + szproc.ExitCode);
                    }
                }
                ProgressCopied = 1;
                if (config.UploadToGoogleDrive)
                {
                    ProgressCategory = "uploading archive to Google Drive";
                    ProgressCopied = 0;
                    var archivePath = outfile + archiveExtension;
                    ProgressTotal = new FileInfo(archivePath).Length;
                    GoogleDriveUploader.UploadAsync(archivePath, config.GoogleDriveFolderId,
                        (sent, total) =>
                        {
                            Interlocked.Exchange(ref ProgressCopied, sent);
                            Interlocked.Exchange(ref ProgressTotal, total);
                        }).GetAwaiter().GetResult();
                    ProgressCopied = 1;
                    PluginLog.Information("Backup uploaded to Google Drive.");
                    if (config.DeleteLocalAfterGoogleUpload)
                    {
                        try
                        {
                            if (File.Exists(archivePath))
                            {
                                File.Delete(archivePath);
                                if (File.Exists(archivePath))
                                    PluginLog.Warning($"Google Drive upload succeeded, but local archive could not be deleted: {archivePath}");
                                else
                                    PluginLog.Information($"Deleted local archive after Google Drive upload: {archivePath}");
                            }
                            else
                            {
                                PluginLog.Warning($"Local archive was not found after Google Drive upload: {archivePath}");
                            }
                        }
                        catch (Exception e)
                        {
                            PluginLog.Error($"Google Drive upload succeeded, but deleting the local archive failed: {e.Message}");
                        }
                    }
                    if (enableDelete)
                        GoogleDriveUploader.RemoveOldBackupsAsync(config.GoogleDriveFolderId, daysToKeep, toKeep).GetAwaiter().GetResult();
                }
                PluginLog.Information("Backup complete.");
                if (enableDelete)
                {
                    PluginLog.Debug($"Beginning auto-deletion of old backups");
                    var fileList = new List<(string path, DateTimeOffset time)>();
                    foreach (var file in Directory.GetFiles(path))
                    {
                        if (DateTimeOffset.TryParseExact(Path.GetFileName(file).Replace("Backup-FFXIV-", "").Replace(".zip", "").Replace(".7z", ""), "yyyy-MM-dd HH-mm-ss-fffffff", CultureInfo.InvariantCulture.DateTimeFormat, DateTimeStyles.AssumeLocal, out var time))
                        {
                            fileList.Add((file, time));
                        }
                    }
                    if (fileList.Count <= toKeep)
                    {
                        PluginLog.Debug($"{fileList.Count} backups found, {toKeep} ordered to be kept, not deleting anything");
                    }
                    else
                    {
                        foreach (var file in fileList.OrderByDescending(x => x.time).ToArray()[toKeep..])
                        {
                            if (DateTimeOffset.Now.ToUnixTimeSeconds() > file.time.ToUnixTimeSeconds() + (long)daysToKeep.TotalSeconds)
                            {
                                PluginLog.Information($"Deleting outdated backup {file.path}.");
                                try
                                {
                                    Microsoft.VisualBasic.FileIO.FileSystem.DeleteFile(file.path,
                                        Microsoft.VisualBasic.FileIO.UIOption.OnlyErrorDialogs,
                                        selectedRecycleOption);
                                }
                                catch(Exception e)
                                {
                                    e.Log();
                                }
                            }
                        }
                    }
                    PluginLog.Debug($"Finishing auto-deletion of old backups");
                }
                else
                {
                    PluginLog.Debug("User disabled backup auto-deletion, skipping...");
                }
                if (pluginSuccess && gameSuccess && customSuccess)
                {
                    Notify.Success("Backup created successfully!");
                    new TickScheduler(() =>
                    {
                        config.LastSuccessfulBackup = DateTimeOffset.Now.ToUnixTimeMilliseconds();
                        Svc.PluginInterface.SavePluginConfig(config);
                    });
                }
                else
                {
                    Notify.Warning("There were errors while creating backup, please check log");
                }
            }
            catch (OperationCanceledException)
            {
                PluginLog.Information("Backup cancelled by user.");
                Notify.Info("Backup cancelled.");
            }
            catch(Exception ex)
            {
                PluginLog.Error($"Error creating backup: {ex.Message}\n{ex.StackTrace ?? ""}");
                Notify.Error("Could not create backup:\n" + ex.Message);
            }
            try
            {
                Directory.Delete(temp, true);
            }
            catch (Exception ex)
            {
                PluginLog.Error($"Error deleting temp files: {ex.Message}\n{ex.StackTrace ?? ""}");
                Notify.Error("Error deleting temp files:\n" + ex.Message);
            }
            backupThread = null;
            ProgressCategory = "";
            ProgressCopied = 0;
            ProgressTotal = 0;
            try { BackupMutex.ReleaseMutex(); } catch (ApplicationException) { }
            if(loweredPrio)
            {
                try
                {
                    var threadHandle = Interop.GetCurrentThread();
                    if(Interop.SetThreadPriority(threadHandle, Interop.ThreadPriorityClass.THREAD_MODE_BACKGROUND_END))
                    {
                        PluginLog.Information($"Restored worker thread priority");
                    }
                    else
                    {
                        PluginLog.Warning($"Failed to restore worker thread priority: {Interop.GetLastError()}");
                    }
                }
                catch(Exception e) { e.Log(); }
            }
        });
        backupThread = thread;
        thread.Start();
    }

    internal void StopBackup()
    {
        if (backupThread == null && activeArchiveProcess == null)
        {
            Notify.Info("No backup is currently running.");
            return;
        }
        stopRequested = true;
        ProgressCategory = "";
        ProgressCopied = 0;
        ProgressTotal = 0;
        try
        {
            if (activeArchiveProcess is { HasExited: false }) activeArchiveProcess.Kill(true);
        }
        catch (Exception e) { PluginLog.Warning($"Could not stop 7-Zip cleanly: {e.Message}"); }
        Notify.Info("Stopping backup...");
    }

    internal static DirectoryInfo GetPluginsConfigDir()
    {
        var c = Svc.PluginInterface.GetType().GetField("configs", BindingFlags.NonPublic | BindingFlags.Instance).GetValue(Svc.PluginInterface);
        return (DirectoryInfo)c.GetType().GetField("configDirectory", BindingFlags.NonPublic | BindingFlags.Instance).GetValue(c);
    }

    unsafe internal string GetFFXIVConfigFolder()
    {
        if (config.OverrideGamePath.Trim() != "") return config.OverrideGamePath;
        var path = Framework.Instance()->UserPath;
        return new string(path).Split("\0")[0];
    }

    bool CloneDirectory(string root, string dest, bool all) => CloneDirectory(root, dest, all, Array.Empty<string>());

    bool CloneDirectory(string root, string dest, bool all, string[] Exclusions)
    {
        if (stopRequested) throw new OperationCanceledException();
        var success = true;
        foreach (var directory in Directory.GetDirectories(root))
        {
            string dirName = Path.GetFileName(directory);
            if (dirName.EqualsIgnoreCaseAny(Exclusions)) continue;
            if(Utils.IsPathForceExcluded(directory))
            {
                PluginLog.Verbose($"Path {dirName} is forcibly excluded");
                continue;
            }
            var path = Path.Combine(dest, dirName);
            if (config.Ignore.Any(f => path.Contains(f, StringComparison.InvariantCultureIgnoreCase))) continue;
            if (!Directory.Exists(path))
            {
                PluginLog.Debug($"Creating {path}");
                Directory.CreateDirectory(path);
            }
            CloneDirectory(directory, path, all, Exclusions);
        }

        foreach (var file in Directory.GetFiles(root))
        {
            if (config.Ignore.Any(f => file.Contains(f, StringComparison.InvariantCultureIgnoreCase))) continue;

            if(Utils.IsPathForceExcluded(file))
            {
                PluginLog.Verbose($"Path {file} is forcibly excluded");
                continue;
            }
            if(all || file.EndsWith(".dat", StringComparison.OrdinalIgnoreCase) || file.EndsWith(".cfg", StringComparison.OrdinalIgnoreCase))
            {
                // Per-file verbose logging is intentionally avoided: large mod and
                // screenshot folders can contain hundreds of thousands of files.
                if (!CopyFile(file, dest)) success = false;
            }
        }

        return success;
    }

    bool BackupCustomFolder(bool enabled, string source, string archiveName, string temp)
    {
        if (!enabled) return true;
        if (string.IsNullOrWhiteSpace(source) || !Directory.Exists(source))
        {
            PluginLog.Warning($"Configured {archiveName} folder does not exist: {source}");
            return false;
        }
        var destination = Path.Combine(temp, archiveName);
        Directory.CreateDirectory(destination);
        ProgressCategory = archiveName;
        ProgressCopied = 0;
        ProgressTotal = CountFiles(source);
        return CloneDirectory(source, destination, true);
    }

    static string GetFolderName(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) return "custom";
        return Path.GetFileName(Path.TrimEndingDirectorySeparator(path));
    }

    static long CountFiles(string root)
    {
        long count = 0;
        try
        {
            foreach (var file in Directory.EnumerateFiles(root)) count++;
            foreach (var directory in Directory.EnumerateDirectories(root)) count += CountFiles(directory);
        }
        catch (Exception e) { PluginLog.Debug($"Could not count files in {root}: {e.Message}"); }
        return count;
    }

    void CleanupAbandonedTempFolders()
    {
        var root = config.TempPath;
        if (string.IsNullOrWhiteSpace(root) || !Directory.Exists(root)) return;
        try
        {
            foreach (var directory in Directory.EnumerateDirectories(root, "JustBackup-*"))
            {
                try
                {
                if (Directory.GetLastWriteTimeUtc(directory) < DateTime.UtcNow.AddHours(-24))
                    {
                        Directory.Delete(directory, true);
                        PluginLog.Information($"Removed abandoned backup temp folder: {directory}");
                    }
                }
                catch (Exception e) { PluginLog.Warning($"Could not remove abandoned temp folder {directory}: {e.Message}"); }
            }
        }
        catch (Exception e) { PluginLog.Warning($"Could not scan backup temp folder: {e.Message}"); }
    }

    static bool CopyFile(string file, string dest)
    {
        try
        {
            using var inputFile = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            using var outputFile = new FileStream(Path.Combine(dest, Path.GetFileName(file)), FileMode.Create);
            inputFile.CopyTo(outputFile, 1024 * 1024);
            if (P != null) Interlocked.Increment(ref P.ProgressCopied);
            if (P.config.CopyThrottle > 0) Thread.Sleep(P.config.CopyThrottle);
            return true;
        }
        catch(Exception e)
        {
            PluginLog.Error($"Error copying file {file} to {dest}: {e.Message}\n{e.StackTrace}");
            return false;
        }
    }

    static void SnapshotDatabase(string file, string dest)
    {
        if (!File.Exists(file)) return;
        // Dalamud keeps this SQLite database in WAL mode. Copy the sidecars as a
        // unit, retrying if a writer is active; SQLite will recover the snapshot.
        for (var attempt = 0; attempt < 3; attempt++)
        {
            try
            {
                CopyFile(file, dest);
                if (File.Exists(file + "-wal")) CopyFile(file + "-wal", dest);
                if (File.Exists(file + "-shm")) CopyFile(file + "-shm", dest);
                return;
            }
            catch (IOException) { Thread.Sleep(50); }
        }
    }

    static void ExportSafeLauncherConfig(string source, string destination)
    {
        if (!File.Exists(source)) return;
        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(source));
            using var stream = File.Create(destination);
            using var writer = new Utf8JsonWriter(stream, new JsonWriterOptions { Indented = true });
            WriteSafeJson(doc.RootElement, writer);
        }
        catch (Exception e) { PluginLog.Warning($"Could not export safe XIVLauncher settings: {e.Message}"); }
    }

    static void WriteSafeJson(JsonElement value, Utf8JsonWriter writer)
    {
        if (value.ValueKind == JsonValueKind.Object)
        {
            writer.WriteStartObject();
            foreach (var p in value.EnumerateObject())
            {
                var n = p.Name.ToLowerInvariant();
                if (n.Contains("password") || n.Contains("token") || n.Contains("secret") || n.Contains("otp") || n.Contains("credential")) continue;
                writer.WritePropertyName(p.Name); WriteSafeJson(p.Value, writer);
            }
            writer.WriteEndObject();
        }
        else if (value.ValueKind == JsonValueKind.Array) { writer.WriteStartArray(); foreach (var x in value.EnumerateArray()) WriteSafeJson(x, writer); writer.WriteEndArray(); }
        else value.WriteTo(writer);
    }
}
