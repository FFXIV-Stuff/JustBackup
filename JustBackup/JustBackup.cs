using ECommons.Logging;
using Dalamud.Plugin;
using FFXIVClientStructs.FFXIV.Client.System.Framework;
using System.IO;
using System.Reflection;
using System.Text.Json;
using ECommons;
using ECommons.Funding;

namespace JustBackup;

public unsafe class JustBackup : IDalamudPlugin
{
    public string Name => "JustBackup";
    internal Config config;
    WindowSystem windowSystem;
    ConfigWindow configWindow;
    internal static JustBackup P;
    internal DetachedBackup detached;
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
        detached = new DetachedBackup(this);
        windowSystem = new();
        configWindow = new(this);
        windowSystem.AddWindow(configWindow);
        Svc.PluginInterface.UiBuilder.Draw += windowSystem.Draw;
        // Finish an interrupted upload before starting anything new.
        if (!detached.Reconnect() && !DoBackup()) detached.CleanUp();
        Svc.Framework.Update += OnFrameworkUpdate;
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
        // The backup service is left running on purpose.
        Svc.Framework.Update -= OnFrameworkUpdate;
        detached.Dispose();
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

    void OnFrameworkUpdate(object _) => detached.Refresh();

    /// <returns>Whether a backup was requested, rather than skipped.</returns>
    internal bool DoBackup(bool force = false)
    {
        if (!force && config.DisableAutomaticBackup) return false;
        if (!force && config.MinIntervalBetweenBackups > 0)
        {
            if(DateTimeOffset.Now.ToUnixTimeMilliseconds() - config.LastSuccessfulBackup < config.MinIntervalBetweenBackups * 60 * 1000)
            {
                Notify.Info($"Backup skipped because {config.MinIntervalBetweenBackups} minutes did not passed yet since last backup");
                return false;
            }
        }
        detached.Start();
        return true;
    }

    internal void StopBackup() => detached.Stop();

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
}
