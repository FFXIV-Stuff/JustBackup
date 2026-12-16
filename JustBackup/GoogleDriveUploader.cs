using Google.Apis.Auth.OAuth2;
using Google.Apis.Drive.v3;
using Google.Apis.Services;
using Google.Apis.Util.Store;
using System.IO;
using System.Text;
using System.Threading;

namespace JustBackup;

internal static class GoogleDriveUploader
{
    static readonly string[] Scopes = [DriveService.Scope.DriveFile];
    // Desktop OAuth client metadata is not a user credential. Each user still
    // completes consent and receives an independent local refresh token.
    const string ClientConfiguration = "@@GOOGLE_OAUTH_CLIENT_CONFIGURATION@@";

    static string GetClientConfiguration()
    {
        if (!ClientConfiguration.StartsWith("@@")) return ClientConfiguration;
        var directory = AppContext.BaseDirectory;
        for (var i = 0; i < 5 && directory != null; i++, directory = Directory.GetParent(directory)?.FullName)
        {
            var local = Directory.GetFiles(directory, "client_secret_*.json").FirstOrDefault();
            if (local != null) return File.ReadAllText(local);
        }
        throw new FileNotFoundException("Google OAuth client JSON was not found. Configure the release secret or place a client_secret_*.json file in the project directory for local development.");
    }

    internal static async Task UploadAsync(string archive, string folderId)
    {
        using var stream = new MemoryStream(Encoding.UTF8.GetBytes(GetClientConfiguration()));
        var credential = await GoogleWebAuthorizationBroker.AuthorizeAsync(
            GoogleClientSecrets.FromStream(stream).Secrets, Scopes, "JustBackup", CancellationToken.None,
            new FileDataStore(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "JustBackup", "google-token")));
        using var service = new DriveService(new BaseClientService.Initializer
        {
            HttpClientInitializer = credential,
            ApplicationName = "JustBackup"
        });
        var metadata = new Google.Apis.Drive.v3.Data.File { Name = Path.GetFileName(archive) };
        if (!string.IsNullOrWhiteSpace(folderId)) metadata.Parents = [folderId];
        using var content = new FileStream(archive, FileMode.Open, FileAccess.Read, FileShare.Read);
        var request = service.Files.Create(metadata, content, "application/octet-stream");
        request.Fields = "id,name,size";
        await request.UploadAsync(CancellationToken.None);
        if (request.ResponseBody == null) throw new IOException("Google Drive did not confirm the uploaded file.");
    }
}
