using Google.Apis.Auth.OAuth2;
using Google.Apis.Drive.v3;
using Google.Apis.Services;
using Google.Apis.Util.Store;
using Google.Apis.Upload;
using System.IO;
using System.Text;
using System.Threading;
using ECommons.Logging;

namespace JustBackup;

internal static class GoogleDriveUploader
{
    static readonly string[] Scopes = [DriveService.Scope.DriveFile];
    // Desktop OAuth client metadata is not a user credential. Each user still
    // completes consent and receives an independent local refresh token.
    const string ClientConfiguration = "@@GOOGLE_OAUTH_CLIENT_CONFIGURATION@@";
    const string OAuthClosePage = "<!doctype html><html><head><meta charset='utf-8'><title>JustBackup</title></head><body>Authorization complete. This window will close automatically.<script>window.close();</script></body></html>";

    static string GetClientConfiguration()
    {
        if (!ClientConfiguration.StartsWith("@@")) return ClientConfiguration;
        var directory = Svc.PluginInterface.AssemblyLocation.DirectoryName ?? AppContext.BaseDirectory;
        for (var i = 0; i < 8 && !string.IsNullOrWhiteSpace(directory); i++, directory = Directory.GetParent(directory)?.FullName)
        {
            var local = Directory.GetFiles(directory, "client_secret_*.json").FirstOrDefault();
            if (local != null) return File.ReadAllText(local);
        }
        throw new FileNotFoundException("Google OAuth client JSON was not found. For a local build, place client_secret_*.json next to the project or configure the release OAuth secret.");
    }

    internal static async Task UploadAsync(string archive, string folderId, Action<long, long>? progress = null)
    {
        using var service = await CreateServiceAsync();
        var metadata = new Google.Apis.Drive.v3.Data.File { Name = Path.GetFileName(archive) };
        if (!string.IsNullOrWhiteSpace(folderId)) metadata.Parents = [folderId];
        using var content = new FileStream(archive, FileMode.Open, FileAccess.Read, FileShare.Read);
        var request = service.Files.Create(metadata, content, "application/octet-stream");
        request.Fields = "id,name,size";
        request.ChunkSize = 32 * 1024 * 1024;
        request.ProgressChanged += upload => progress?.Invoke(upload.BytesSent, content.Length);
        await request.UploadAsync(CancellationToken.None);
        if (request.ResponseBody == null) throw new IOException("Google Drive did not confirm the uploaded file.");
    }

    internal static async Task<string> DownloadLatestAsync(string destinationFolder, string folderId, Action<long, long>? progress = null)
    {
        using var service = await CreateServiceAsync();
        var query = "trashed = false and name contains 'Backup-FFXIV-'";
        if (!string.IsNullOrWhiteSpace(folderId)) query += $" and '{folderId}' in parents";
        var request = service.Files.List();
        request.Q = query;
        request.Fields = "files(id,name,modifiedTime,size)";
        request.OrderBy = "modifiedTime desc";
        var files = await request.ExecuteAsync();
        var latest = files.Files.FirstOrDefault(f => f.Name.StartsWith("Backup-FFXIV-", StringComparison.OrdinalIgnoreCase));
        if (latest == null) throw new FileNotFoundException("No JustBackup archive was found in the selected Google Drive folder.");
        Directory.CreateDirectory(destinationFolder);
        var destination = Path.Combine(destinationFolder, latest.Name);
        using var output = new FileStream(destination, FileMode.Create, FileAccess.Write, FileShare.None);
        var download = service.Files.Get(latest.Id);
        download.MediaDownloader.ProgressChanged += status => progress?.Invoke(status.BytesDownloaded, latest.Size ?? 0);
        await download.DownloadAsync(output);
        return destination;
    }

    internal static async Task RemoveOldBackupsAsync(string folderId, TimeSpan olderThan, int keep)
    {
        using var service = await CreateServiceAsync();
        var query = "trashed = false and name contains 'Backup-FFXIV-'";
        if (!string.IsNullOrWhiteSpace(folderId)) query += $" and '{folderId}' in parents";
        var request = service.Files.List();
        request.Q = query;
        request.Fields = "files(id,name,modifiedTime)";
        request.OrderBy = "modifiedTime desc";
        var files = (await request.ExecuteAsync()).Files
            .Where(f => f.Name.StartsWith("Backup-FFXIV-", StringComparison.OrdinalIgnoreCase))
            .ToArray();
        foreach (var file in files.Skip(Math.Max(0, keep)))
        {
            if (file.ModifiedTimeDateTimeOffset.HasValue && DateTimeOffset.Now - file.ModifiedTimeDateTimeOffset.Value > olderThan)
            {
                await service.Files.Update(new Google.Apis.Drive.v3.Data.File { Trashed = true }, file.Id).ExecuteAsync();
                PluginLog.Information($"Moved expired Google Drive backup to trash: {file.Name}");
            }
        }
    }

    static async Task<DriveService> CreateServiceAsync()
    {
        using var stream = new MemoryStream(Encoding.UTF8.GetBytes(GetClientConfiguration()));
        var credential = await GoogleWebAuthorizationBroker.AuthorizeAsync(
            GoogleClientSecrets.FromStream(stream).Secrets, Scopes, "JustBackup", CancellationToken.None,
            new FileDataStore(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "JustBackup", "google-token")),
            new LocalServerCodeReceiver(OAuthClosePage));
        return new DriveService(new BaseClientService.Initializer
        {
            HttpClientInitializer = credential,
            ApplicationName = "JustBackup"
        });
    }
}
