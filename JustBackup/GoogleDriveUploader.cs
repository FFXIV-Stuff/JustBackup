using Google.Apis.Auth.OAuth2;
using Google.Apis.Auth.OAuth2.Responses;
using Google.Apis.Drive.v3;
using Google.Apis.Services;
using Google.Apis.Util.Store;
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

    static async Task<DriveService> CreateServiceAsync() => new(new BaseClientService.Initializer
    {
        HttpClientInitializer = await AuthorizeAsync(CancellationToken.None),
        ApplicationName = "JustBackup"
    });

    static readonly string TokenFolder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "JustBackup", "google-token");
    const string TokenUser = "JustBackup";

    /// <summary>Where FileDataStore keeps the token; the backup service reads it.</summary>
    internal static string TokenFile => Path.Combine(TokenFolder, FileDataStore.GenerateStoredKey(TokenUser, typeof(TokenResponse)));

    static ClientSecrets GetClientSecrets()
    {
        using var stream = new MemoryStream(Encoding.UTF8.GetBytes(GetClientConfiguration()));
        return GoogleClientSecrets.FromStream(stream).Secrets;
    }

    internal static (string Id, string Secret) GetClientCredentials()
    {
        var secrets = GetClientSecrets();
        return (secrets.ClientId, secrets.ClientSecret);
    }

    static Task<UserCredential> AuthorizeAsync(CancellationToken cancellation) => GoogleWebAuthorizationBroker.AuthorizeAsync(
        GetClientSecrets(), Scopes, TokenUser, cancellation, new FileDataStore(TokenFolder, true), new LocalServerCodeReceiver(OAuthClosePage));

    /// <summary>
    /// Makes sure a working refresh token is stored, opening the browser when
    /// there is none or Google no longer accepts it.
    /// </summary>
    internal static async Task EnsureAuthorizedAsync(CancellationToken cancellation)
    {
        var credential = await AuthorizeAsync(cancellation);
        try { await credential.RefreshTokenAsync(cancellation); }
        catch (TokenResponseException e) when (e.Error?.Error == "invalid_grant")
        {
            PluginLog.Information("The Google Drive sign-in has expired, asking the user to sign in again");
            await new FileDataStore(TokenFolder, true).DeleteAsync<TokenResponse>(TokenUser);
            await AuthorizeAsync(cancellation);
        }
    }
}
