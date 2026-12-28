using ECommons.Logging;
using System.IO;
using System.Runtime.InteropServices;
using TerraFX.Interop.Windows;

namespace JustBackup;

internal static class Utils
{
    internal static string[][] ForcedExclusions = [
        ["pluginConfigs","vnavmesh","meshcache"],
        ["pluginConfigs","MareSynchronos","eventlog"],
        ["pluginConfigs","MareSynchronos","tracelog"],
        ["pluginConfigs","Browsingway","cef-cache"],
        ["pluginConfigs","Browsingway","dependencies"],
        ["pluginConfigs","embedded-browser"],
        ["pluginConfigs","cef-cache"],
        ["pluginConfigs","cache"],
        ["pluginConfigs","node_modules"],
        ["pluginConfigs","onnxruntime"],
        ["pluginConfigs","models"],
        ["pluginConfigs","deno"],
        ["pluginConfigs","downloads"],
        ["pluginConfigs","thumbnails"],
        ["embedded-browser"],
        ["cef-cache"],
        ["node_modules"],
        ["onnxruntime"],
        ["models"],
        ["deno"],
        ["pluginConfigs","Splatoon","ScriptCache"],
        ["pluginConfigs","Splatoon","Logs"],
        ["pluginConfigs","ResLogger2.Plugin"],
        ["pluginConfigs","AutoRetainer", "session.lock"],
        ];

    internal static bool HasWriteAccessToFolder(string folderPath)
    {
        try
        {
            var tempFile = Path.Combine(folderPath, "JustBackupCheckFile");
            File.WriteAllText(tempFile, "");
            File.Delete(tempFile);
            return true;
        }
        catch(Exception e)
        {
            e.Log();
            return false;
        }
    }
}
