using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Wordprocessing;
using Google.Apis.Auth.OAuth2;
using Google.Apis.Auth.OAuth2.Requests;
using Google.Apis.Auth.OAuth2.Responses;
using Google.Apis.Drive.v3;
using Google.Apis.Services;
using Google.Apis.Util.Store;

namespace GoogleDriveSyncSpike;

public enum SyncAction { None, Upload, Download, ConflictKeepBoth }

public static class Program
{
    public const string DriveFileScope = DriveService.ScopeConstants.DriveFile;

    public static async Task<int> Main(string[] args)
    {
        if (args.Length == 0 || args[0] == "--self-test")
        {
            return await RunSelfTestAsync(args.Length > 1 ? args[1] : null);
        }

        if (args[0] == "--live-roundtrip" && args.Length >= 3)
        {
            return await RunLiveRoundTripAsync(args[1], args[2]);
        }

        Console.WriteLine("Usage:");
        Console.WriteLine("  GoogleDriveSyncSpike --self-test [sampleDocxPath]");
        Console.WriteLine("  GoogleDriveSyncSpike --live-roundtrip <client_secret.json> <sample.docx>");
        return 1;
    }

    private static async Task<int> RunSelfTestAsync(string? sampleDocx)
    {
        // 1. Verify strict drive.file-only scope constant
        bool scopeCorrect = DriveFileScope == "https://www.googleapis.com/auth/drive.file";

        // 2. Verify Windows DPAPI token encryption round-trip (per-user, no server)
        const string fakeRefreshToken = "1//0gFakeRefreshTokenForDpapiVerification";
        byte[] plainBytes = Encoding.UTF8.GetBytes(fakeRefreshToken);
        byte[] protectedBytes = ProtectedData.Protect(plainBytes, null, DataProtectionScope.CurrentUser);
        byte[] unprotectedBytes = ProtectedData.Unprotect(protectedBytes, null, DataProtectionScope.CurrentUser);
        bool dpapiOk = Encoding.UTF8.GetString(unprotectedBytes) == fakeRefreshToken;

        // 3. Verify ephemeral loopback HTTP listener (127.0.0.1) for OAuth & Desktop Picker callback
        int port = GetFreeLoopbackPort();
        string callbackPrefix = $"http://127.0.0.1:{port}/";
        string? receivedFileId = null;
        using (var listener = new HttpListener())
        {
            listener.Prefixes.Add(callbackPrefix);
            listener.Start();

            var serverTask = Task.Run(async () =>
            {
                var ctx = await listener.GetContextAsync();
                receivedFileId = ctx.Request.QueryString["fileId"];
                byte[] resp = Encoding.UTF8.GetBytes("{\"status\":\"picked\"}");
                ctx.Response.ContentType = "application/json";
                ctx.Response.ContentLength64 = resp.Length;
                await ctx.Response.OutputStream.WriteAsync(resp);
                ctx.Response.Close();
            });

            using var http = new HttpClient();
            var res = await http.GetStringAsync($"{callbackPrefix}picker-callback?fileId=1AbCdEfGhIjKlMnOp");
            await serverTask;
            listener.Stop();
        }
        bool loopbackPickerOk = receivedFileId == "1AbCdEfGhIjKlMnOp";

        // 4. Verify all 4 Sync State Matrix transitions + conflict copy naming
        bool matrixOk =
            DecideSync(false, false) == SyncAction.None &&
            DecideSync(true, false) == SyncAction.Upload &&
            DecideSync(false, true) == SyncAction.Download &&
            DecideSync(true, true) == SyncAction.ConflictKeepBoth;

        string conflictName = BuildConflictFilename("Report.docx", new DateOnly(2026, 12, 6));
        bool conflictNamingOk = conflictName == "Report (Google copy 2026-12-06).docx";

        // 5. Verify SHA-256 + Open XML SDK text extraction on a real corpus file if provided
        bool openXmlOk = true;
        string? sha256 = null;
        int extractedChars = 0;
        if (!string.IsNullOrWhiteSpace(sampleDocx) && File.Exists(sampleDocx))
        {
            var bytes = await File.ReadAllBytesAsync(sampleDocx);
            sha256 = Convert.ToHexString(SHA256.HashData(bytes));
            var text = ExtractDocxText(sampleDocx);
            extractedChars = text.Length;
            openXmlOk = extractedChars > 0;
        }

        // 6. Verify admin-blocked error formatting
        string adminMsg = FormatAdminBlockedMessage("123456-test.apps.googleusercontent.com");
        bool adminMsgOk = adminMsg.Contains("Your organisation blocks Drive access for this app. Editing still works on this PC.")
                          && adminMsg.Contains("123456-test.apps.googleusercontent.com");

        bool allPassed = scopeCorrect && dpapiOk && loopbackPickerOk && matrixOk && conflictNamingOk && openXmlOk && adminMsgOk;

        var report = new
        {
            Passed = allPassed,
            Scope = DriveFileScope,
            ScopeVerified = scopeCorrect,
            DpapiRoundTripVerified = dpapiOk,
            LoopbackPickerCallbackVerified = loopbackPickerOk,
            SyncStateMatrixVerified = matrixOk,
            ConflictNamingVerified = conflictNamingOk,
            ConflictSample = conflictName,
            AdminBlockedMessageVerified = adminMsgOk,
            SampleDocxSha256 = sha256,
            SampleDocxExtractedChars = extractedChars,
            LiveGoogleOAuthPendingUserCloudProject = true
        };

        Console.WriteLine(JsonSerializer.Serialize(report, new JsonSerializerOptions { WriteIndented = true }));
        return allPassed ? 0 : 1;
    }

    private static async Task<int> RunLiveRoundTripAsync(string clientSecretPath, string sampleDocxPath)
    {
        Console.WriteLine($"Starting live Google Drive (drive.file) round-trip with {sampleDocxPath}...");
        var origText = ExtractDocxText(sampleDocxPath);

        try
        {
            await using var stream = new FileStream(clientSecretPath, FileMode.Open, FileAccess.Read);
            var secrets = (await GoogleClientSecrets.FromStreamAsync(stream)).Secrets;

            // Opens the default system browser AND prints the clickable OAuth URL to stdout
            var receiver = new ConsoleLoopbackCodeReceiver();
            var cred = await GoogleWebAuthorizationBroker.AuthorizeAsync(
                secrets,
                new[] { DriveFileScope },
                "phase0-spike-user",
                CancellationToken.None,
                new FileDataStore(Path.Combine(Path.GetTempPath(), "OfflineDocsPhase0Auth"), true),
                receiver);

            using var drive = new DriveService(new BaseClientService.Initializer
            {
                HttpClientInitializer = cred,
                ApplicationName = "OfflineDocsEditor-Phase0Spike"
            });

            // 1. Upload .docx WITHOUT converting to native Google Doc
            var meta = new Google.Apis.Drive.v3.Data.File
            {
                Name = Path.GetFileName(sampleDocxPath),
                MimeType = "application/vnd.openxmlformats-officedocument.wordprocessingml.document"
            };
            await using var uploadFs = File.OpenRead(sampleDocxPath);
            var createReq = drive.Files.Create(meta, uploadFs, meta.MimeType);
            createReq.Fields = "id, name, headRevisionId, webViewLink";
            var progress = await createReq.UploadAsync();
            if (progress.Exception != null) throw progress.Exception;

            var uploaded = createReq.ResponseBody;
            Console.WriteLine($"Uploaded File ID: {uploaded.Id}");
            Console.WriteLine($"Initial Revision: {uploaded.HeadRevisionId}");
            Console.WriteLine($"Open in Google Docs (Office editing): https://docs.google.com/document/d/{uploaded.Id}/edit");
            Console.WriteLine("Edit the document in your browser, save, then press ENTER to pull it back and diff...");
            Console.ReadLine();

            // 2. Pull .docx back down
            var pulledPath = Path.Combine(Path.GetTempPath(), $"pulled_{Path.GetFileName(sampleDocxPath)}");
            await using (var dlFs = File.Create(pulledPath))
            {
                await drive.Files.Get(uploaded.Id).DownloadAsync(dlFs);
            }

            var pulledText = ExtractDocxText(pulledPath);
            Console.WriteLine($"Original chars: {origText.Length} | Pulled chars: {pulledText.Length}");
            Console.WriteLine($"Pulled file saved to: {pulledPath}");
            return 0;
        }
        catch (Exception ex) when (ex.Message.Contains("access_denied", StringComparison.OrdinalIgnoreCase)
                                || ex.Message.Contains("admin_policy_enforced", StringComparison.OrdinalIgnoreCase))
        {
            Console.Error.WriteLine(FormatAdminBlockedMessage("<YOUR_CLIENT_ID>"));
            return 2;
        }
    }

    public static SyncAction DecideSync(bool localChanged, bool driveChanged) => (localChanged, driveChanged) switch
    {
        (false, false) => SyncAction.None,
        (true, false) => SyncAction.Upload,
        (false, true) => SyncAction.Download,
        (true, true) => SyncAction.ConflictKeepBoth,
    };

    public static string BuildConflictFilename(string fileName, DateOnly date)
    {
        var stem = Path.GetFileNameWithoutExtension(fileName);
        var ext = Path.GetExtension(fileName);
        return $"{stem} (Google copy {date:yyyy-MM-dd}){ext}";
    }

    public static string FormatAdminBlockedMessage(string clientId) =>
        $"Your organisation blocks Drive access for this app. Editing still works on this PC. (OAuth Client ID: {clientId})";

    private static string ExtractDocxText(string path)
    {
        using var doc = WordprocessingDocument.Open(path, false);
        var body = doc.MainDocumentPart?.Document?.Body;
        if (body == null) return string.Empty;
        return string.Concat(body.Descendants<Text>().Select(t => t.Text));
    }

    private static int GetFreeLoopbackPort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }
}

public sealed class ConsoleLoopbackCodeReceiver : ICodeReceiver
{
    private readonly int _port;

    public ConsoleLoopbackCodeReceiver()
    {
        using var l = new TcpListener(IPAddress.Loopback, 0);
        l.Start();
        _port = ((IPEndPoint)l.LocalEndpoint).Port;
    }

    public string RedirectUri => $"http://127.0.0.1:{_port}/authorize/";

    public async Task<AuthorizationCodeResponseUrl> ReceiveCodeAsync(
        AuthorizationCodeRequestUrl url, CancellationToken taskCancellationToken)
    {
        url.RedirectUri = RedirectUri;
        string authUrl = url.Build().AbsoluteUri;

        using var listener = new HttpListener();
        listener.Prefixes.Add(RedirectUri);
        listener.Start();

        Console.WriteLine($"AUTH_URL: {authUrl}");
        Console.Out.Flush();

        try
        {
            Process.Start(new ProcessStartInfo(authUrl) { UseShellExecute = true });
        }
        catch { /* user can click printed AUTH_URL directly */ }

        var ctx = await listener.GetContextAsync().WaitAsync(taskCancellationToken);
        var query = ctx.Request.Url?.Query ?? string.Empty;

        const string html = "<html><body style='font-family:Segoe UI,sans-serif;padding:32px'><h2>Sign-in complete!</h2><p>DocuLife received your authorization code. You can close this tab and return to Antigravity.</p></body></html>";
        byte[] buf = Encoding.UTF8.GetBytes(html);
        ctx.Response.ContentType = "text/html; charset=utf-8";
        ctx.Response.ContentLength64 = buf.Length;
        await ctx.Response.OutputStream.WriteAsync(buf, taskCancellationToken);
        ctx.Response.Close();
        listener.Stop();

        return new AuthorizationCodeResponseUrl(query.TrimStart('?'));
    }
}
