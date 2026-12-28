using Dalamud.Interface.Components;
using ECommons.Funding;
using ECommons.GameHelpers;
using ECommons.Logging;
using System.IO;
using System.Threading;

namespace JustBackup;

internal class ConfigWindow : Window
{
    private JustBackup p;
    private string newIgnoredFile = string.Empty;

    public ConfigWindow(JustBackup p) : base("JustBackup configuration")
    {
        this.p = p;
    }

    void Settings()
    {
        var total = Volatile.Read(ref p.ProgressTotal);
        var copied = Volatile.Read(ref p.ProgressCopied);
        if (p.ProgressCategory != "")
        {
            ImGuiEx.Text($"Now {p.ProgressCategory}");
            if (total > 0) ImGuiEx.Text($"{copied / 1048576.0:N1} / {total / 1048576.0:N1} MB ({Math.Min(100.0, copied * 100.0 / total):0.0}%)");
        }
        if (p.detached.Current is { } backup) BackupProgress(backup);
        if (ImGui.Button("Run backup now")) p.DoBackup(true);
        ImGui.SameLine();
        if (ImGui.Button("Stop current backup")) p.StopBackup();
        ImGuiEx.Tooltip("Stops copying, archiving or uploading. An archive that is already finished is kept.");
        if (ImGui.Button("Download latest Google Drive backup"))
        {
            p.ProgressCategory = "downloading archive from Google Drive";
            p.ProgressCopied = 0;
            p.ProgressTotal = 0;
            _ = Task.Run(async () =>
            {
                try
                {
                    var file = await GoogleDriveUploader.DownloadLatestAsync(p.GetBackupPath(), p.config.GoogleDriveFolderId,
                        (downloaded, total) =>
                        {
                            Interlocked.Exchange(ref p.ProgressCopied, downloaded);
                            Interlocked.Exchange(ref p.ProgressTotal, total);
                        });
                    Notify.Success($"Downloaded latest backup: {Path.GetFileName(file)}");
                }
                catch (Exception e) { Notify.Error("Could not download Google Drive backup: " + e.Message); }
                finally
                {
                    p.ProgressCategory = "";
                    p.ProgressCopied = 0;
                    p.ProgressTotal = 0;
                }
            });
        }
        ImGuiEx.LineCentered("restore", () =>
        {
            ImGuiEx.WithTextColor(ImGuiColors.DalamudOrange, delegate
            {
                if (ImGui.Button("Read how to restore a backup"))
                {
                    ShellStart("https://github.com/NightmareXIV/JustBackup/blob/master/README.md#restoring-a-backup");
                }
            });
        });
        ImGuiEx.Text(@"Custom backup path (by default: %localappdata%\JustBackup):");
        ImGui.SetNextItemWidth(400f);
        ImGui.InputText("##PathToBkp", ref p.config.BackupPath, 100);
        ImGuiEx.Text(@"Custom temporary files path (by default: %temp%):");
        ImGui.SetNextItemWidth(400f);
        ImGui.InputText("##PathToTmp", ref p.config.TempPath, 100);
        ImGui.Checkbox("Automatically remove old backups", ref p.config.DeleteBackups);
        if (p.config.DeleteBackups)
        {
            ImGui.SetNextItemWidth(50f);
            ImGui.DragInt("Delete backups older than, days", ref p.config.DaysToKeep, 0.1f, 3, 730);
            if (p.config.DaysToKeep < 3) p.config.DaysToKeep = 3;
            if (p.config.DaysToKeep > 730) p.config.DaysToKeep = 730;
            ImGui.Checkbox("Delete to recycle bin, if available.", ref p.config.DeleteToRecycleBin);
            ImGui.SetNextItemWidth(50f);
            ImGui.DragInt("Always keep at least this number of backup regardless of their date", ref p.config.BackupsToKeep, 0.1f, 10, 100000);
            if (p.config.BackupsToKeep < 0) p.config.BackupsToKeep = 0;
            ImGui.Separator();
        }
        ImGui.Checkbox("Include plugin configurations", ref p.config.BackupPluginConfigs);
        ImGui.Checkbox("Include FFXIV game and character settings", ref p.config.BackupGameConfig);
        ImGui.Checkbox("Include Dalamud core settings", ref p.config.BackupDalamudCore);
        ImGui.Checkbox("Include Dalamud collections and profiles", ref p.config.BackupDalamudCollections);
        ImGui.Checkbox("Include XIVLauncher non-sensitive settings", ref p.config.BackupXivLauncherConfig);
        ImGui.Checkbox("Include XIVLauncher backup data", ref p.config.BackupXivLauncherBackups);
        ImGui.Checkbox("Disable automatic backups for this instance", ref p.config.DisableAutomaticBackup);
        ImGui.Checkbox("Use faster backups (multithreaded, lower compression)", ref p.config.FastBackupMode);
        ImGuiComponents.HelpMarker("Uses all available compression threads and -mx3 instead of maximum compression. Archives are larger but backups finish faster.");
        ImGui.Checkbox("Upload completed backups to Google Drive", ref p.config.UploadToGoogleDrive);
        if (p.config.UploadToGoogleDrive)
        {
            ImGui.SetNextItemWidth(600f);
            ImGui.InputText("Google Drive folder ID (blank for My Drive root)", ref p.config.GoogleDriveFolderId, 256);
            ImGui.Checkbox("Delete local archive after successful upload", ref p.config.DeleteLocalAfterGoogleUpload);
        }
        CustomFolder("Backup screenshots", ref p.config.BackupScreenshots, ref p.config.ScreenshotsPath);
        CustomFolder("Backup IINACT logs", ref p.config.BackupIinactLogs, ref p.config.IinactLogsPath);
        CustomFolder("Backup mods", ref p.config.BackupMods, ref p.config.ModsPath);
        CustomFolder("Backup MakePlace files", ref p.config.BackupMakePlace, ref p.config.MakePlacePath);
        CustomFolder("Backup ReShade presets and shaders", ref p.config.BackupReshade, ref p.config.ReshadePath);
        ImGui.Checkbox("Include ALL files inside FFXIV's data folder into backup", ref p.config.BackupAll);
        ImGuiEx.Text("  (otherwise only config files will be saved, screenshots, logs, etc will be skipped)");
        ImGui.Checkbox($"Exclude replays from backup", ref p.config.ExcludeReplays);
        ImGui.Checkbox("Use built-in zip method instead of 7-zip", ref p.config.UseDefaultZip);
        if (p.config.UseDefaultZip) ImGuiEx.Text(ImGuiColors.DalamudRed, "7-zip archives are taking up to 15 times less space!");
        ImGui.Checkbox("Do not restrict amount of resources 7-zip can use", ref p.config.NoThreadLimit);
        ImGui.SetNextItemWidth(100f);
        ImGui.SliderInt($"Minimal interval between backups, minutes", ref p.config.MinIntervalBetweenBackups, 0, 60);
        ImGuiComponents.HelpMarker("Backup will not be created if previous backup was created less than this amount of minutes. Note that only successfully completed backups will update interval.");
    }

    static void BackupProgress(DetachedBackup.Status backup)
    {
        ImGuiEx.Text(backup.Phase switch
        {
            "scanning" => "Looking for files to back up",
            "copying" => $"Backing up {backup.Message}",
            "" or "starting" => "Starting backup",
            _ => backup.Message
        });
        if (backup.Total > 0)
        {
            var progress = Math.Clamp((float)backup.Completed / backup.Total, 0, 1);
            var detail = backup.Phase switch
            {
                "copying" => $"{backup.Completed:N0} / {backup.Total:N0} files",
                "uploading" or "verifying" => $"{backup.Completed / 1048576.0:N1} / {backup.Total / 1048576.0:N1} MB",
                _ => ""
            };
            ImGui.ProgressBar(progress, new System.Numerics.Vector2(400f, 0), $"{progress * 100:0.0}% {detail}");
        }
        ImGuiEx.Text(ImGuiColors.DalamudGrey, "You can close the game; the backup will continue in the background.");
    }

    static void CustomFolder(string label, ref bool enabled, ref string path)
    {
        ImGui.Checkbox(label, ref enabled);
        if (enabled)
        {
            ImGui.SetNextItemWidth(500f);
            ImGui.InputText($"##{label}", ref path, 2000);
            ImGuiEx.Text("  Folder to include in the archive");
        }
    }

    void Tools()
    {
        if (ImGui.Button("Open backup folder"))
        {
            ShellStart(p.GetBackupPath());
        }
        if (File.Exists(DetachedBackup.LogFile) && ImGui.Button("Open log of the last backup"))
        {
            ShellStart(DetachedBackup.LogFile);
        }
        ImGuiEx.WithTextColor(ImGuiColors.DalamudOrange, delegate
        {
            if (ImGui.Button("Read how to restore a backup"))
            {
                ShellStart("https://github.com/NightmareXIV/JustBackup/blob/master/README.md#restoring-a-backup");
            }
        });
        if (ImGui.Button("Open FFXIV configuration folder"))
        {
            ShellStart(p.GetFFXIVConfigFolder());
        }
        if (ImGui.Button("Open plugins configuration folder"))
        {
            ShellStart(JustBackup.GetPluginsConfigDir().FullName);
        }
        if (Svc.ClientState.LocalPlayer != null)
        {
            if (ImGui.Button("Open current character's config directory"))
            {
                ShellStart(Path.Combine(p.GetFFXIVConfigFolder(), $"FFXIV_CHR{Svc.ClientState.LocalContentId:X16}"));
            }
            if (ImGui.Button("Add identification info"))
            {
                Safe(() =>
                {
                    var fname = Path.Combine(p.GetFFXIVConfigFolder(), $"FFXIV_CHR{Svc.ClientState.LocalContentId:X16}",
                        $"_{Player.NameWithWorld}.dat");
                    File.Create(fname).Dispose();
                    Notify.Success("Added identification info for current character");
                }, (e) =>
                {
                    Notify.Error("Error while adding identification info for current character:\n" + e);
                });
            }
            ImGuiEx.Tooltip("Adds an empty file into character's config directory\n" +
                "containing character's name and home world");
        }
    }


    void Ignored()
    {
        var id = 0;
        foreach (var file in p.config.Ignore.ToArray())
        {
            if (ImGui.SmallButton($"x##{id++}"))
            {
                p.config.Ignore.Remove(file);
            }
            ImGui.SameLine();
            ImGui.Text(file);
        }

        if (ImGui.SmallButton("+"))
        {
            if (!p.config.Ignore.Contains(newIgnoredFile, StringComparer.InvariantCultureIgnoreCase))
            {
                p.config.Ignore.Add(newIgnoredFile);
                newIgnoredFile = string.Empty;
            }
        }
        ImGui.SameLine();

        ImGui.InputText("Ignored (partial) Path", ref newIgnoredFile, 512);
    }

    void Expert()
    {
        ImGuiEx.Text($"Override game configuration folder path:");
        ImGuiEx.SetNextItemFullWidth();
        ImGui.InputText($"##pathGame", ref p.config.OverrideGamePath, 2000);
        ImGui.SetNextItemWidth(150f);
        ImGui.InputInt("Maximum threads", ref p.config.MaxThreads.ValidateRange(1, 99), 1, 99);
        ImGui.SetNextItemWidth(100f);
        ImGui.SliderInt($"Throttle copying, ms", ref p.config.CopyThrottle.ValidateRange(0, 50), 0, 5);
        ImGuiComponents.HelpMarker("The higher this value, the longer backup creation will take but the less loaded your SSD/HDD will be. Increase this value if you're experiencing lag during backup process.");
    }

    public override void Draw()
    {
        PatreonBanner.DrawRight();
        ImGuiEx.EzTabBar("default", PatreonBanner.Text,
            ("Settings", Settings, null, true),
            ("Tools", Tools, null, true),
            ("Ignored pathes (beta)", Ignored, null, true),
            ("Expert options", Expert, null, true),
            InternalLog.ImGuiTab()
            );
                   
    }

    public override void OnClose()
    {
        Svc.PluginInterface.SavePluginConfig(p.config);
        Notify.Success("Configuration saved");
        base.OnClose();
    }
}
