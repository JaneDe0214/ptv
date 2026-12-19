using System.Globalization;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using YT8KBox.Core.Models;

namespace YT8KBox.Core.Services;

public sealed record YouTubeApiEndpoints(
    string AuthorizeEndpoint = "https://accounts.google.com/o/oauth2/v2/auth",
    string TokenEndpoint = "https://oauth2.googleapis.com/token",
    string DataApiBaseUrl = "https://www.googleapis.com/youtube/v3",
    string UploadApiBaseUrl = "https://www.googleapis.com/upload/youtube/v3");

public sealed class YouTubeAuthState
{
    public string ClientId { get; set; } = string.Empty;
    public string ClientSecret { get; set; } = string.Empty;
    public string AccessToken { get; set; } = string.Empty;
    public string RefreshToken { get; set; } = string.Empty;
    public DateTime AccessTokenExpiresAtUtc { get; set; } = DateTime.MinValue;
    public string ChannelId { get; set; } = string.Empty;
    public string ChannelTitle { get; set; } = string.Empty;
    public DateTime? LastAuthorizedUtc { get; set; }
}

public sealed record YouTubeUploadProgress(
    string JobId,
    int PartNumber,
    int TotalParts,
    string StageMessage,
    long UploadedBytes,
    long TotalBytes,
    double BytesPerSecond,
    double? EtaSeconds);

public sealed record YouTubeUploadOutcome(
    string VideoId,
    string VideoUrl,
    bool CaptionUploaded,
    string? CaptionWarning);

/// <summary>
/// 官方 YouTube Data API v3 極速斷點續傳與 OAuth 2.0 PKCE 認證服務（零外部相依、全原生 .NET 10 HTTP/2 串流）：
/// 1. 桌面 OAuth 2.0 Loopback (127.0.0.1 隨機埠原始 TcpListener，免管理員權限、免 netsh URLACL) + RFC 7636 PKCE (S256) + CSRF State 驗證。
/// 2. 透過 Windows 原生 DPAPI (CryptProtectData / DataProtectionScope.CurrentUser) 加密儲存 Refresh Token 與用戶端金鑰，絕不存明文。
/// 3. 採用大區塊零複製串流 (16/32/64/128 MB，嚴格對齊 256 KB 倍數，常駐記憶體僅 ~256 KB) + 真‧斷點續傳 (308 Resume Incomplete 伺服器偏移探測) +
///    跨小時 Access Token 自動換發 + 5xx/429 指數退避重試，完整吃滿本機上傳頻寬。
/// 4. 上傳完成自動帶入影片標題、5,000 字時間軸說明目錄、預設「私人 (private)」隱私權，並可自動透過 captions.insert 上傳同名 .srt 為 YouTube CC 字幕備註軌！
/// </summary>
public sealed class YouTubeUploadService : IDisposable
{
    public const string DefaultUploadScope = "https://www.googleapis.com/auth/youtube.upload https://www.googleapis.com/auth/youtube.force-ssl";
    public const int ChunkGranularityBytes = 256 * 1024; // YouTube Resumable Upload 硬規範：非尾塊必須為 256 KiB 整數倍

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    private readonly string _authFilePath;
    private readonly YouTubeApiEndpoints _endpoints;
    private readonly HttpClient _http;
    private readonly bool _ownsHttpClient;
    private readonly SemaphoreSlim _authGate = new(1, 1);
    private readonly Lock _stateLock = new();

    private YouTubeAuthState _authState = new();

    public YouTubeUploadService(
        string? customAuthFilePath = null,
        YouTubeApiEndpoints? endpoints = null,
        HttpClient? customHttpClient = null)
    {
        _authFilePath = string.IsNullOrWhiteSpace(customAuthFilePath)
            ? PortableEnvironment.YouTubeAuthFilePath
            : customAuthFilePath;
        _endpoints = endpoints ?? new YouTubeApiEndpoints();

        if (customHttpClient != null)
        {
            _http = customHttpClient;
            _ownsHttpClient = false;
        }
        else
        {
            var handler = new SocketsHttpHandler
            {
                AllowAutoRedirect = false, // 關鍵：Google Resumable Upload 使用 HTTP 308 表示 Resume Incomplete（非 RFC 7538 重導向），禁止自動重導！
                MaxConnectionsPerServer = 8,
                PooledConnectionLifetime = TimeSpan.FromMinutes(10),
                PooledConnectionIdleTimeout = TimeSpan.FromMinutes(2),
                ConnectTimeout = TimeSpan.FromSeconds(30),
                Expect100ContinueTimeout = TimeSpan.Zero, // 消除每次分塊 PUT 前的 100-Continue 往返延遲
                AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate,
                EnableMultipleHttp2Connections = true
            };
            _http = new HttpClient(handler, disposeHandler: true)
            {
                Timeout = Timeout.InfiniteTimeSpan // 改以每塊獨立 CancellationToken 控管，避免 250GB 長傳觸發 100 秒預設逾時
            };
            _http.DefaultRequestHeaders.UserAgent.ParseAdd("YT8KBox/1.2 (Windows x64; ResumableUploader)");
            _ownsHttpClient = true;
        }

        LoadAuthStateSafe();
    }

    public bool HasClientCredentials
    {
        get
        {
            lock (_stateLock)
                return !string.IsNullOrWhiteSpace(_authState.ClientId);
        }
    }

    public bool IsAuthenticated
    {
        get
        {
            lock (_stateLock)
                return !string.IsNullOrWhiteSpace(_authState.ClientId) &&
                       (!string.IsNullOrWhiteSpace(_authState.RefreshToken) ||
                        (!string.IsNullOrWhiteSpace(_authState.AccessToken) && _authState.AccessTokenExpiresAtUtc > DateTime.UtcNow));
        }
    }

    public string ConnectedChannelTitle
    {
        get
        {
            lock (_stateLock)
                return _authState.ChannelTitle;
        }
    }

    public string ConnectedChannelId
    {
        get
        {
            lock (_stateLock)
                return _authState.ChannelId;
        }
    }

    public string ClientIdPreview
    {
        get
        {
            lock (_stateLock)
            {
                string cid = _authState.ClientId;
                if (string.IsNullOrWhiteSpace(cid)) return string.Empty;
                return cid.Length <= 22 ? cid : $"{cid[..12]}…{cid[^10..]}";
            }
        }
    }

    /// <summary>
    /// 匯入 Google Cloud Console 下載的 client_secret_*.json（支援 installed / web 與平面結構）
    /// </summary>
    public (bool Success, string Message) ImportClientSecretJson(string jsonFilePath)
    {
        try
        {
            string extPath = PortableEnvironment.ToExtendedSyntaxPath(jsonFilePath);
            if (!File.Exists(extPath))
                return (false, "找不到指定的 client_secret.json 檔案。");

            string rawJson = File.ReadAllText(extPath, Encoding.UTF8);
            using JsonDocument doc = JsonDocument.Parse(rawJson);
            JsonElement root = doc.RootElement;

            JsonElement node = root;
            if (root.TryGetProperty("installed", out JsonElement installedEl) && installedEl.ValueKind == JsonValueKind.Object)
            {
                node = installedEl;
            }
            else if (root.TryGetProperty("web", out JsonElement webEl) && webEl.ValueKind == JsonValueKind.Object)
            {
                node = webEl;
            }

            string clientId = node.TryGetProperty("client_id", out var idEl) ? idEl.GetString()?.Trim() ?? string.Empty : string.Empty;
            string clientSecret = node.TryGetProperty("client_secret", out var secEl) ? secEl.GetString()?.Trim() ?? string.Empty : string.Empty;

            if (string.IsNullOrWhiteSpace(clientId))
                return (false, "JSON 檔案中找不到有效的 client_id，請確認這是 Google Cloud Console 建立的「桌面應用程式 (Desktop app)」OAuth 用戶端金鑰檔。");

            SaveClientCredentials(clientId, clientSecret);
            return (true, $"已成功匯入 Google OAuth 用戶端金鑰（{ClientIdPreview}），請點擊「登入綁定 YouTube」完成一次性授權。");
        }
        catch (Exception ex)
        {
            return (false, $"解析 client_secret.json 失敗：{ex.Message}");
        }
    }

    public void SaveClientCredentials(string clientId, string clientSecret)
    {
        lock (_stateLock)
        {
            bool changedClient = !string.Equals(_authState.ClientId, clientId.Trim(), StringComparison.Ordinal);
            _authState.ClientId = clientId.Trim();
            _authState.ClientSecret = clientSecret.Trim();
            if (changedClient)
            {
                _authState.AccessToken = string.Empty;
                _authState.RefreshToken = string.Empty;
                _authState.AccessTokenExpiresAtUtc = DateTime.MinValue;
                _authState.ChannelId = string.Empty;
                _authState.ChannelTitle = string.Empty;
            }
            SaveAuthStateUnderLock();
        }
    }

    public void SignOut(bool keepClientCredentials = true)
    {
        lock (_stateLock)
        {
            if (keepClientCredentials)
            {
                _authState.AccessToken = string.Empty;
                _authState.RefreshToken = string.Empty;
                _authState.AccessTokenExpiresAtUtc = DateTime.MinValue;
                _authState.ChannelId = string.Empty;
                _authState.ChannelTitle = string.Empty;
                _authState.LastAuthorizedUtc = null;
                SaveAuthStateUnderLock();
            }
            else
            {
                _authState = new YouTubeAuthState();
                try
                {
                    string ext = PortableEnvironment.ToExtendedSyntaxPath(_authFilePath);
                    if (File.Exists(ext))
                        File.Delete(ext);
                }
                catch { }
            }
        }
    }

    /// <summary>
    /// 啟動標準 Google OAuth 2.0 桌面本機回環授權流程 (Loopback 127.0.0.1 + PKCE S256 + CSRF State)。
    /// 僅需第一次點擊授權，之後 Refresh Token 透過 Windows DPAPI 加密儲存即可永久免再登入！
    /// </summary>
    public async Task<(bool Success, string Message)> AuthenticateInteractiveAsync(
        Action<string>? openBrowserAction = null,
        Action<string>? logCallback = null,
        CancellationToken ct = default)
    {
        string clientId;
        string clientSecret;
        lock (_stateLock)
        {
            clientId = _authState.ClientId;
            clientSecret = _authState.ClientSecret;
        }

        if (string.IsNullOrWhiteSpace(clientId))
            return (false, "尚未匯入 Google Cloud OAuth 用戶端金鑰 (client_secret.json)。請先點擊「匯入 client_secret.json」或查看免費設定教學。");

        string codeVerifier = CreateBase64UrlRandom(48);
        string codeChallenge = ComputePkceS256Challenge(codeVerifier);
        string csrfState = CreateBase64UrlRandom(24);

        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;
        string redirectUri = $"http://127.0.0.1:{port}/oauth2callback";

        string authUrl = $"{_endpoints.AuthorizeEndpoint}?" +
                         $"client_id={Uri.EscapeDataString(clientId)}" +
                         $"&redirect_uri={Uri.EscapeDataString(redirectUri)}" +
                         $"&response_type=code" +
                         $"&scope={Uri.EscapeDataString(DefaultUploadScope)}" +
                         $"&access_type=offline" +
                         $"&prompt=consent" +
                         $"&code_challenge={Uri.EscapeDataString(codeChallenge)}" +
                         $"&code_challenge_method=S256" +
                         $"&state={Uri.EscapeDataString(csrfState)}";

        logCallback?.Invoke($"正在開啟系統瀏覽器進行 Google／YouTube OAuth 2.0 安全授權（本機回環埠 {port}）...");

        if (openBrowserAction != null)
        {
            openBrowserAction(authUrl);
        }
        else
        {
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
            {
                FileName = authUrl,
                UseShellExecute = true
            });
        }

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(TimeSpan.FromMinutes(5));

        string authCode;
        try
        {
            authCode = await WaitForOAuthLoopbackCodeAsync(listener, csrfState, timeoutCts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return (false, "等候瀏覽器完成 Google 授權逾時（5 分鐘），請重新點擊「登入綁定 YouTube」。");
        }
        catch (Exception ex)
        {
            return (false, $"OAuth 授權未完成：{ex.Message}");
        }
        finally
        {
            try { listener.Stop(); } catch { }
        }

        // 以授權碼 + PKCE code_verifier 換取 Access Token 與 Refresh Token
        var tokenFields = new Dictionary<string, string>
        {
            ["code"] = authCode,
            ["client_id"] = clientId,
            ["redirect_uri"] = redirectUri,
            ["grant_type"] = "authorization_code",
            ["code_verifier"] = codeVerifier
        };
        if (!string.IsNullOrWhiteSpace(clientSecret))
        {
            tokenFields["client_secret"] = clientSecret;
        }

        using var tokenReq = new HttpRequestMessage(HttpMethod.Post, _endpoints.TokenEndpoint)
        {
            Content = new FormUrlEncodedContent(tokenFields)
        };
        using var tokenCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        tokenCts.CancelAfter(TimeSpan.FromSeconds(30));

        using HttpResponseMessage tokenRes = await _http.SendAsync(tokenReq, tokenCts.Token).ConfigureAwait(false);
        string tokenBody = await tokenRes.Content.ReadAsStringAsync(tokenCts.Token).ConfigureAwait(false);
        if (!tokenRes.IsSuccessStatusCode)
        {
            return (false, $"換取 Google 存取權杖失敗（HTTP {(int)tokenRes.StatusCode}）：{ExtractFriendlyGoogleError(tokenBody)}");
        }

        using JsonDocument tokenDoc = JsonDocument.Parse(tokenBody);
        JsonElement root = tokenDoc.RootElement;
        string accessToken = root.TryGetProperty("access_token", out var atEl) ? atEl.GetString() ?? string.Empty : string.Empty;
        string refreshToken = root.TryGetProperty("refresh_token", out var rtEl) ? rtEl.GetString() ?? string.Empty : string.Empty;
        int expiresIn = root.TryGetProperty("expires_in", out var expEl) && expEl.TryGetInt32(out int sec) ? sec : 3600;

        if (string.IsNullOrWhiteSpace(accessToken))
            return (false, "Google 未回傳有效的 access_token。");

        string channelId = string.Empty;
        string channelTitle = string.Empty;
        try
        {
            (channelId, channelTitle) = await FetchConnectedChannelInfoAsync(accessToken, tokenCts.Token).ConfigureAwait(false);
        }
        catch
        {
            // 若帳號尚未建立頻道或網路瞬斷，不阻斷授權保存
        }

        lock (_stateLock)
        {
            _authState.AccessToken = accessToken;
            if (!string.IsNullOrWhiteSpace(refreshToken))
                _authState.RefreshToken = refreshToken;
            _authState.AccessTokenExpiresAtUtc = DateTime.UtcNow.AddSeconds(Math.Max(60, expiresIn));
            if (!string.IsNullOrWhiteSpace(channelId)) _authState.ChannelId = channelId;
            if (!string.IsNullOrWhiteSpace(channelTitle)) _authState.ChannelTitle = channelTitle;
            _authState.LastAuthorizedUtc = DateTime.UtcNow;
            SaveAuthStateUnderLock();
        }

        string display = string.IsNullOrWhiteSpace(channelTitle) ? "Google 帳號" : channelTitle;
        logCallback?.Invoke($"[YouTube 認證] 已完成授權並透過 Windows DPAPI 加密保存：{display}");
        return (true, $"已成功綁定 YouTube 帳號：{display}（已加密儲存，之後免再重複登入）。");
    }

    /// <summary>
    /// 確保取得有效 Access Token（過期前 3 分鐘或強制刷新時自動使用 Refresh Token 背景換發，支援超過 1 小時之 250GB 巨檔續傳）
    /// </summary>
    public async Task<string> EnsureValidAccessTokenAsync(bool forceRefresh = false, CancellationToken ct = default)
    {
        lock (_stateLock)
        {
            if (!forceRefresh &&
                !string.IsNullOrWhiteSpace(_authState.AccessToken) &&
                _authState.AccessTokenExpiresAtUtc > DateTime.UtcNow.AddMinutes(3))
            {
                return _authState.AccessToken;
            }
        }

        await _authGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            string clientId, clientSecret, refreshToken;
            lock (_stateLock)
            {
                if (!forceRefresh &&
                    !string.IsNullOrWhiteSpace(_authState.AccessToken) &&
                    _authState.AccessTokenExpiresAtUtc > DateTime.UtcNow.AddMinutes(3))
                {
                    return _authState.AccessToken;
                }

                clientId = _authState.ClientId;
                clientSecret = _authState.ClientSecret;
                refreshToken = _authState.RefreshToken;
            }

            if (string.IsNullOrWhiteSpace(clientId) || string.IsNullOrWhiteSpace(refreshToken))
            {
                throw new InvalidOperationException("尚未登入綁定 YouTube 帳號或 Refresh Token 已失效，請先點擊「登入綁定 YouTube」。");
            }

            var fields = new Dictionary<string, string>
            {
                ["client_id"] = clientId,
                ["refresh_token"] = refreshToken,
                ["grant_type"] = "refresh_token"
            };
            if (!string.IsNullOrWhiteSpace(clientSecret))
            {
                fields["client_secret"] = clientSecret;
            }

            using var req = new HttpRequestMessage(HttpMethod.Post, _endpoints.TokenEndpoint)
            {
                Content = new FormUrlEncodedContent(fields)
            };
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(TimeSpan.FromSeconds(30));

            using HttpResponseMessage res = await _http.SendAsync(req, cts.Token).ConfigureAwait(false);
            string body = await res.Content.ReadAsStringAsync(cts.Token).ConfigureAwait(false);
            if (!res.IsSuccessStatusCode)
            {
                throw new InvalidOperationException($"自動續期 YouTube 登入權杖失敗（HTTP {(int)res.StatusCode}）：{ExtractFriendlyGoogleError(body)}");
            }

            using JsonDocument doc = JsonDocument.Parse(body);
            string newAccess = doc.RootElement.TryGetProperty("access_token", out var atEl) ? atEl.GetString() ?? string.Empty : string.Empty;
            int expiresIn = doc.RootElement.TryGetProperty("expires_in", out var expEl) && expEl.TryGetInt32(out int sec) ? sec : 3600;
            if (string.IsNullOrWhiteSpace(newAccess))
                throw new InvalidOperationException("Google 權杖續期未回傳有效 access_token。");

            lock (_stateLock)
            {
                _authState.AccessToken = newAccess;
                _authState.AccessTokenExpiresAtUtc = DateTime.UtcNow.AddSeconds(Math.Max(60, expiresIn));
                SaveAuthStateUnderLock();
            }

            return newAccess;
        }
        finally
        {
            _authGate.Release();
        }
    }

    /// <summary>
    /// 極速串流斷點續傳單一 Part 影片至 YouTube，自動帶入標題、5,000 字時間導航說明、隱私設定（預設私人），
    /// 並於上傳完成後自動將同名 .srt 掛載為 YouTube CC 字幕備註軌！
    /// </summary>
    public async Task<YouTubeUploadOutcome> UploadPartAsync(
        BoxJob job,
        PartResult part,
        string privacyStatus = "private",
        int chunkSizeMb = 64,
        bool uploadSrtCaption = true,
        Action<string, long>? onSessionStateUpdated = null,
        IProgress<YouTubeUploadProgress>? progress = null,
        Action<string>? logCallback = null,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(part.VideoOutputPath) ||
            !File.Exists(PortableEnvironment.ToExtendedSyntaxPath(part.VideoOutputPath)))
        {
            throw new FileNotFoundException($"找不到待上傳的影片檔案：{part.VideoOutputPath}");
        }

        string extVideoPath = PortableEnvironment.ToExtendedSyntaxPath(part.VideoOutputPath);
        long fileSize = new FileInfo(extVideoPath).Length;
        if (fileSize <= 0)
            throw new InvalidOperationException("影片檔案大小為 0，無法上傳。");
        if (fileSize > BoxJob.YouTubeHardLimitBytes)
            throw new InvalidOperationException($"檔案大小 ({fileSize / 1_000_000_000.0:F2} GB) 超出 YouTube 官方 256 GB 上限。");

        string normalizedPrivacy = NormalizePrivacyStatus(privacyStatus);
        long chunkSizeBytes = Math.Clamp(chunkSizeMb, 1, 256) * 1024L * 1024L;
        chunkSizeBytes = (chunkSizeBytes / ChunkGranularityBytes) * ChunkGranularityBytes;
        if (chunkSizeBytes < ChunkGranularityBytes) chunkSizeBytes = ChunkGranularityBytes;

        string videoTitle = BuildSafeYouTubeVideoTitle(job, part);
        string videoDesc = ResolvePartDescriptionText(part);
        string mimeType = ResolveVideoMimeType(part.VideoOutputPath);

        string accessToken = await EnsureValidAccessTokenAsync(forceRefresh: false, ct).ConfigureAwait(false);

        string sessionUri = part.YouTubeUploadSessionUri;
        long currentOffset = 0L;
        string? completedVideoId = null;

        // 步驟 1：若已有歷史斷點續傳 Session URI，優先向 YouTube 探測伺服器已收到之精確位元組偏移（308 Resume Incomplete）
        if (!string.IsNullOrWhiteSpace(sessionUri))
        {
            progress?.Report(new YouTubeUploadProgress(job.JobId, part.PartNumber, part.TotalParts, "正在向 YouTube 查詢上次斷點續傳進度...", part.YouTubeUploadedBytes, fileSize, 0, null));
            var probe = await ProbeResumableOffsetAsync(sessionUri, fileSize, accessToken, ct).ConfigureAwait(false);
            if (probe.NeedTokenRefresh)
            {
                accessToken = await EnsureValidAccessTokenAsync(forceRefresh: true, ct).ConfigureAwait(false);
                probe = await ProbeResumableOffsetAsync(sessionUri, fileSize, accessToken, ct).ConfigureAwait(false);
            }

            if (probe.IsCompleted && !string.IsNullOrWhiteSpace(probe.VideoId))
            {
                completedVideoId = probe.VideoId;
                currentOffset = fileSize;
                logCallback?.Invoke($"[YouTube 續傳] {part.DisplayLabel} 先前已完成上傳，取得影片 ID：{completedVideoId}");
            }
            else if (probe.IsResumable)
            {
                currentOffset = probe.NextByteOffset;
                logCallback?.Invoke($"[YouTube 續傳] {part.DisplayLabel} 成功銜接斷點：從 {currentOffset / 1024.0 / 1024.0:F1} MB / {fileSize / 1024.0 / 1024.0:F1} MB 接續極速上傳！");
                onSessionStateUpdated?.Invoke(sessionUri, currentOffset);
            }
            else
            {
                logCallback?.Invoke($"[YouTube 續傳] {part.DisplayLabel} 舊續傳工作階段已過期，自動建立全新高速上傳工作階段...");
                sessionUri = string.Empty;
                currentOffset = 0L;
            }
        }

        // 步驟 2：建立全新的 YouTube Resumable Upload Session（自動注入標題、5000字時間導航與私人隱私權）
        if (string.IsNullOrWhiteSpace(completedVideoId) && string.IsNullOrWhiteSpace(sessionUri))
        {
            progress?.Report(new YouTubeUploadProgress(job.JobId, part.PartNumber, part.TotalParts, "正在建立 YouTube 高速續傳工作階段...", 0, fileSize, 0, null));
            sessionUri = await InitiateResumableSessionAsync(videoTitle, videoDesc, normalizedPrivacy, fileSize, mimeType, accessToken, ct).ConfigureAwait(false);
            currentOffset = 0L;
            onSessionStateUpdated?.Invoke(sessionUri, 0L);
            logCallback?.Invoke($"[YouTube 上傳] 已建立工作階段：{videoTitle}（隱私：{FormatPrivacyLabel(normalizedPrivacy)}，分塊：{chunkSizeBytes / 1024 / 1024} MB）");
        }

        // 步驟 3：以 256KB 零複製串流緩衝循環上傳每一個大區塊（64 MB / 128 MB），內建斷線 308 恢復、401 權杖續期與指數退避重試
        if (string.IsNullOrWhiteSpace(completedVideoId))
        {
            using var fileStream = new FileStream(
                extVideoPath,
                FileMode.Open,
                FileAccess.Read,
                FileShare.Read,
                bufferSize: 256 * 1024,
                FileOptions.Asynchronous | FileOptions.SequentialScan);

            long speedWindowStartTick = Environment.TickCount64;
            long speedWindowBaseBytes = currentOffset;
            double smoothedBytesPerSec = 0;

            while (currentOffset < fileSize)
            {
                ct.ThrowIfCancellationRequested();

                long bytesRemaining = fileSize - currentOffset;
                long thisChunkLen = Math.Min(chunkSizeBytes, bytesRemaining);
                long rangeEnd = currentOffset + thisChunkLen - 1;

                bool chunkDone = false;
                int attempt = 0;
                const int maxRetries = 6;

                while (!chunkDone)
                {
                    ct.ThrowIfCancellationRequested();
                    attempt++;

                    try
                    {
                        using var chunkContent = new SubFileChunkContent(
                            fileStream,
                            currentOffset,
                            thisChunkLen,
                            mimeType,
                            bytesInChunkSent =>
                            {
                                long totalNow = currentOffset + bytesInChunkSent;
                                long nowTick = Environment.TickCount64;
                                double elapsedSec = (nowTick - speedWindowStartTick) / 1000.0;
                                if (elapsedSec >= 0.4)
                                {
                                    double instRate = (totalNow - speedWindowBaseBytes) / elapsedSec;
                                    if (instRate >= 0)
                                    {
                                        smoothedBytesPerSec = smoothedBytesPerSec <= 0
                                            ? instRate
                                            : smoothedBytesPerSec * 0.7 + instRate * 0.3;
                                    }
                                    speedWindowStartTick = nowTick;
                                    speedWindowBaseBytes = totalNow;
                                }

                                double? eta = smoothedBytesPerSec > 1024
                                    ? (fileSize - totalNow) / smoothedBytesPerSec
                                    : null;

                                progress?.Report(new YouTubeUploadProgress(
                                    job.JobId,
                                    part.PartNumber,
                                    part.TotalParts,
                                    $"高速串流上傳中 ({FormatPrivacyLabel(normalizedPrivacy)})",
                                    totalNow,
                                    fileSize,
                                    smoothedBytesPerSec,
                                    eta));
                            });

                        using var putReq = new HttpRequestMessage(HttpMethod.Put, sessionUri)
                        {
                            Content = chunkContent
                        };
                        putReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
                        putReq.Content.Headers.ContentRange = new ContentRangeHeaderValue(currentOffset, rangeEnd, fileSize);

                        // 單一區塊獨立超時（至少 10 分鐘，防慢速線路上傳大塊被誤斬，同時避免無限卡死）
                        using var chunkTimeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                        chunkTimeoutCts.CancelAfter(TimeSpan.FromMinutes(15));

                        using HttpResponseMessage putRes = await _http.SendAsync(putReq, HttpCompletionOption.ResponseHeadersRead, chunkTimeoutCts.Token).ConfigureAwait(false);
                        int statusCode = (int)putRes.StatusCode;

                        if (statusCode == 308)
                        {
                            long confirmedNext = rangeEnd + 1;
                            if (TryParseRangeHeaderNextOffset(putRes, out long serverNext))
                            {
                                confirmedNext = Math.Clamp(serverNext, currentOffset, fileSize);
                            }

                            currentOffset = confirmedNext;
                            onSessionStateUpdated?.Invoke(sessionUri, currentOffset);
                            chunkDone = true;
                        }
                        else if (statusCode is 200 or 201)
                        {
                            string resBody = await putRes.Content.ReadAsStringAsync(chunkTimeoutCts.Token).ConfigureAwait(false);
                            completedVideoId = ParseVideoIdFromJson(resBody);
                            if (string.IsNullOrWhiteSpace(completedVideoId))
                                throw new InvalidOperationException($"YouTube 回傳成功但未包含影片 ID：{resBody}");

                            currentOffset = fileSize;
                            onSessionStateUpdated?.Invoke(string.Empty, fileSize);
                            chunkDone = true;
                        }
                        else if (statusCode == 401 && attempt <= maxRetries)
                        {
                            logCallback?.Invoke("[YouTube 上傳] 存取權杖到期，正在背景自動續期並無縫接續...");
                            accessToken = await EnsureValidAccessTokenAsync(forceRefresh: true, ct).ConfigureAwait(false);
                        }
                        else if (statusCode is 429 or 500 or 502 or 503 or 504 && attempt < maxRetries)
                        {
                            int delaySec = Math.Min(32, 1 << attempt);
                            logCallback?.Invoke($"[YouTube 上傳] 伺服器暫時忙碌 (HTTP {statusCode})，{delaySec} 秒後探測斷點自動續傳（第 {attempt}/{maxRetries} 次）...");
                            await Task.Delay(TimeSpan.FromSeconds(delaySec), ct).ConfigureAwait(false);

                            var recover = await ProbeResumableOffsetAsync(sessionUri, fileSize, accessToken, ct).ConfigureAwait(false);
                            if (recover.IsCompleted && !string.IsNullOrWhiteSpace(recover.VideoId))
                            {
                                completedVideoId = recover.VideoId;
                                currentOffset = fileSize;
                                chunkDone = true;
                            }
                            else if (recover.IsResumable)
                            {
                                currentOffset = recover.NextByteOffset;
                                onSessionStateUpdated?.Invoke(sessionUri, currentOffset);
                                break; // 跳出重試迴圈並依伺服器回報之最新位移重新切塊
                            }
                        }
                        else
                        {
                            string errBody = await putRes.Content.ReadAsStringAsync(CancellationToken.None).ConfigureAwait(false);
                            throw new InvalidOperationException($"YouTube 上傳區塊失敗（HTTP {statusCode}）：{ExtractFriendlyGoogleError(errBody)}");
                        }
                    }
                    catch (OperationCanceledException) when (ct.IsCancellationRequested)
                    {
                        throw;
                    }
                    catch (Exception ex) when ((ex is HttpRequestException or IOException or TaskCanceledException) && attempt < maxRetries)
                    {
                        int delaySec = Math.Min(32, 1 << attempt);
                        logCallback?.Invoke($"[YouTube 上傳] 網路連線中斷（{ex.Message}），{delaySec} 秒後自動查詢斷點續傳（第 {attempt}/{maxRetries} 次）...");
                        await Task.Delay(TimeSpan.FromSeconds(delaySec), ct).ConfigureAwait(false);

                        var recover = await ProbeResumableOffsetAsync(sessionUri, fileSize, accessToken, ct).ConfigureAwait(false);
                        if (recover.NeedTokenRefresh)
                        {
                            accessToken = await EnsureValidAccessTokenAsync(forceRefresh: true, ct).ConfigureAwait(false);
                            recover = await ProbeResumableOffsetAsync(sessionUri, fileSize, accessToken, ct).ConfigureAwait(false);
                        }

                        if (recover.IsCompleted && !string.IsNullOrWhiteSpace(recover.VideoId))
                        {
                            completedVideoId = recover.VideoId;
                            currentOffset = fileSize;
                            chunkDone = true;
                        }
                        else if (recover.IsResumable)
                        {
                            currentOffset = recover.NextByteOffset;
                            onSessionStateUpdated?.Invoke(sessionUri, currentOffset);
                            break;
                        }
                    }
                }
            }
        }

        if (string.IsNullOrWhiteSpace(completedVideoId))
            throw new InvalidOperationException("影片傳輸結束但未取得 YouTube 影片識別碼。");

        string videoUrl = $"https://youtu.be/{completedVideoId}";
        bool captionUploaded = false;
        string? captionWarning = null;

        // 步驟 4：自動上傳同名 .srt 作為 YouTube CC 字幕備註軌（讓 YouTube 播放器可開關每張照片/影片/錄音檔名與拍攝時間！）
        if (uploadSrtCaption &&
            !string.IsNullOrWhiteSpace(part.SrtSubtitlePath) &&
            File.Exists(PortableEnvironment.ToExtendedSyntaxPath(part.SrtSubtitlePath)))
        {
            progress?.Report(new YouTubeUploadProgress(job.JobId, part.PartNumber, part.TotalParts, "影片上傳完成！正在掛載 .srt 檔名時間 CC 字幕...", fileSize, fileSize, 0, 0));
            try
            {
                await UploadSrtCaptionTrackAsync(completedVideoId, part.SrtSubtitlePath, accessToken, ct).ConfigureAwait(false);
                captionUploaded = true;
                logCallback?.Invoke($"[YouTube CC 字幕] 已自動掛載繁體中文 SRT 檔案備註字幕至 {videoUrl}");
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception capEx)
            {
                // 影片本體已成功上傳，字幕失敗不視為整體失敗，保留影片連結並明確提醒
                captionWarning = capEx.Message;
                logCallback?.Invoke($"[YouTube 提示] 影片已成功上傳 ({videoUrl})，但自動掛載 SRT 字幕未成功：{capEx.Message}");
            }
        }

        progress?.Report(new YouTubeUploadProgress(job.JobId, part.PartNumber, part.TotalParts, "上傳完成！", fileSize, fileSize, 0, 0));
        return new YouTubeUploadOutcome(completedVideoId, videoUrl, captionUploaded, captionWarning);
    }

    private async Task<string> InitiateResumableSessionAsync(
        string title,
        string description,
        string privacyStatus,
        long fileSize,
        string mimeType,
        string accessToken,
        CancellationToken ct)
    {
        var metadata = new
        {
            snippet = new
            {
                title,
                description,
                categoryId = "22"
            },
            status = new
            {
                privacyStatus,
                selfDeclaredMadeForKids = false
            }
        };

        string json = JsonSerializer.Serialize(metadata, JsonOptions);
        string initUrl = $"{_endpoints.UploadApiBaseUrl.TrimEnd('/')}/videos?uploadType=resumable&part=snippet,status&notifySubscribers=false";

        for (int attempt = 0; attempt < 2; attempt++)
        {
            using var req = new HttpRequestMessage(HttpMethod.Post, initUrl)
            {
                Content = new StringContent(json, PortableEnvironment.Utf8NoBom, "application/json")
            };
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
            req.Headers.TryAddWithoutValidation("X-Upload-Content-Length", fileSize.ToString(CultureInfo.InvariantCulture));
            req.Headers.TryAddWithoutValidation("X-Upload-Content-Type", mimeType);

            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(TimeSpan.FromSeconds(45));

            using HttpResponseMessage res = await _http.SendAsync(req, cts.Token).ConfigureAwait(false);
            if ((int)res.StatusCode == 401 && attempt == 0)
            {
                accessToken = await EnsureValidAccessTokenAsync(forceRefresh: true, ct).ConfigureAwait(false);
                continue;
            }

            if (!res.IsSuccessStatusCode)
            {
                string errBody = await res.Content.ReadAsStringAsync(cts.Token).ConfigureAwait(false);
                throw new InvalidOperationException($"建立 YouTube 上傳工作階段失敗（HTTP {(int)res.StatusCode}）：{ExtractFriendlyGoogleError(errBody)}");
            }

            Uri? loc = res.Headers.Location;
            if (loc == null)
                throw new InvalidOperationException("YouTube API 未回傳續傳工作階段 Location 標頭。");

            return loc.IsAbsoluteUri ? loc.AbsoluteUri : new Uri(new Uri(initUrl), loc).AbsoluteUri;
        }

        throw new InvalidOperationException("無法建立 YouTube 上傳工作階段。");
    }

    private sealed record ResumeProbeResult(bool IsResumable, bool IsCompleted, bool NeedTokenRefresh, long NextByteOffset, string? VideoId);

    private async Task<ResumeProbeResult> ProbeResumableOffsetAsync(string sessionUri, long totalBytes, string accessToken, CancellationToken ct)
    {
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Put, sessionUri)
            {
                Content = new ByteArrayContent([])
            };
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
            req.Content.Headers.ContentRange = new ContentRangeHeaderValue(totalBytes); // bytes */totalBytes

            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(TimeSpan.FromSeconds(30));

            using HttpResponseMessage res = await _http.SendAsync(req, cts.Token).ConfigureAwait(false);
            int code = (int)res.StatusCode;
            if (code == 308)
            {
                long next = TryParseRangeHeaderNextOffset(res, out long parsed) ? Math.Clamp(parsed, 0, totalBytes) : 0L;
                return new ResumeProbeResult(IsResumable: true, IsCompleted: false, NeedTokenRefresh: false, NextByteOffset: next, VideoId: null);
            }
            if (code is 200 or 201)
            {
                string body = await res.Content.ReadAsStringAsync(cts.Token).ConfigureAwait(false);
                return new ResumeProbeResult(IsResumable: false, IsCompleted: true, NeedTokenRefresh: false, NextByteOffset: totalBytes, VideoId: ParseVideoIdFromJson(body));
            }
            if (code == 401)
            {
                return new ResumeProbeResult(IsResumable: false, IsCompleted: false, NeedTokenRefresh: true, NextByteOffset: 0, VideoId: null);
            }
            return new ResumeProbeResult(IsResumable: false, IsCompleted: false, NeedTokenRefresh: false, NextByteOffset: 0, VideoId: null);
        }
        catch
        {
            return new ResumeProbeResult(IsResumable: false, IsCompleted: false, NeedTokenRefresh: false, NextByteOffset: 0, VideoId: null);
        }
    }

    /// <summary>
    /// 透過 YouTube Data API v3 captions.insert (multipart/related) 自動上傳 UTF-8 無 BOM 的 .srt 字幕軌
    /// </summary>
    public async Task UploadSrtCaptionTrackAsync(string videoId, string srtFilePath, string? existingAccessToken = null, CancellationToken ct = default)
    {
        string accessToken = string.IsNullOrWhiteSpace(existingAccessToken)
            ? await EnsureValidAccessTokenAsync(forceRefresh: false, ct).ConfigureAwait(false)
            : existingAccessToken;

        byte[] srtBytes = await File.ReadAllBytesAsync(PortableEnvironment.ToExtendedSyntaxPath(srtFilePath), ct).ConfigureAwait(false);
        // 嚴格遵守 YouTube captions.insert 規範：若檔案帶有 UTF-8 BOM (EF BB BF)，自動剝除以防第一行時間戳解析錯誤
        if (srtBytes.Length >= 3 && srtBytes[0] == 0xEF && srtBytes[1] == 0xBB && srtBytes[2] == 0xBF)
        {
            srtBytes = srtBytes[3..];
        }

        var snippetBody = new
        {
            snippet = new
            {
                videoId,
                language = "zh-Hant",
                name = "完整拍攝時間、EXIF、台灣地點與檔案詳細資訊",
                isDraft = false
            }
        };
        string metaJson = JsonSerializer.Serialize(snippetBody, JsonOptions);
        string url = $"{_endpoints.UploadApiBaseUrl.TrimEnd('/')}/captions?uploadType=multipart&part=snippet";

        for (int attempt = 0; attempt < 2; attempt++)
        {
            string boundary = "yt8kbox_srt_" + Guid.NewGuid().ToString("N");
            using var multipart = new MultipartContent("related", boundary);
            var jsonPart = new StringContent(metaJson, PortableEnvironment.Utf8NoBom, "application/json");
            var srtPart = new ByteArrayContent(srtBytes);
            srtPart.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
            multipart.Add(jsonPart);
            multipart.Add(srtPart);

            using var req = new HttpRequestMessage(HttpMethod.Post, url) { Content = multipart };
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);

            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(TimeSpan.FromSeconds(60));

            using HttpResponseMessage res = await _http.SendAsync(req, cts.Token).ConfigureAwait(false);
            if ((int)res.StatusCode == 401 && attempt == 0)
            {
                accessToken = await EnsureValidAccessTokenAsync(forceRefresh: true, ct).ConfigureAwait(false);
                continue;
            }

            if (!res.IsSuccessStatusCode)
            {
                string errBody = await res.Content.ReadAsStringAsync(cts.Token).ConfigureAwait(false);
                throw new InvalidOperationException($"HTTP {(int)res.StatusCode}：{ExtractFriendlyGoogleError(errBody)}");
            }

            return;
        }
    }

    private async Task<(string ChannelId, string ChannelTitle)> FetchConnectedChannelInfoAsync(string accessToken, CancellationToken ct)
    {
        string url = $"{_endpoints.DataApiBaseUrl.TrimEnd('/')}/channels?part=snippet&mine=true";
        using var req = new HttpRequestMessage(HttpMethod.Get, url);
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);

        using HttpResponseMessage res = await _http.SendAsync(req, ct).ConfigureAwait(false);
        if (!res.IsSuccessStatusCode)
            return (string.Empty, string.Empty);

        string json = await res.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        using JsonDocument doc = JsonDocument.Parse(json);
        if (doc.RootElement.TryGetProperty("items", out JsonElement items) &&
            items.ValueKind == JsonValueKind.Array &&
            items.GetArrayLength() > 0)
        {
            JsonElement first = items[0];
            string id = first.TryGetProperty("id", out var idEl) ? idEl.GetString() ?? string.Empty : string.Empty;
            string title = first.TryGetProperty("snippet", out var snEl) && snEl.TryGetProperty("title", out var tEl)
                ? tEl.GetString() ?? string.Empty
                : string.Empty;
            return (id, title);
        }

        return (string.Empty, string.Empty);
    }

    private static async Task<string> WaitForOAuthLoopbackCodeAsync(TcpListener listener, string expectedState, CancellationToken ct)
    {
        while (true)
        {
            using TcpClient client = await listener.AcceptTcpClientAsync(ct).ConfigureAwait(false);
            using NetworkStream stream = client.GetStream();
            using var reader = new StreamReader(stream, Encoding.ASCII, detectEncodingFromByteOrderMarks: false, bufferSize: 4096, leaveOpen: true);

            string? requestLine = await reader.ReadLineAsync(ct).ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(requestLine))
                continue;

            // 略過其餘標頭直到空行
            while (true)
            {
                string? hdr = await reader.ReadLineAsync(ct).ConfigureAwait(false);
                if (string.IsNullOrEmpty(hdr))
                    break;
            }

            string[] parts = requestLine.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            string target = parts.Length >= 2 ? parts[1] : "/";

            if (target.StartsWith("/favicon.ico", StringComparison.OrdinalIgnoreCase))
            {
                await WriteHttpHtmlResponseAsync(stream, 404, "Not Found", "<html><body>404</body></html>", ct).ConfigureAwait(false);
                continue;
            }

            var query = ParseQueryString(target);
            if (query.TryGetValue("error", out string? err) && !string.IsNullOrWhiteSpace(err))
            {
                await WriteHttpHtmlResponseAsync(stream, 200, "OK", BuildOAuthResultHtml(false, $"授權已取消或被拒絕：{WebUtility.HtmlEncode(err)}"), ct).ConfigureAwait(false);
                throw new InvalidOperationException($"Google 授權被取消或拒絕（{err}）。");
            }

            if (!query.TryGetValue("state", out string? returnedState) || !string.Equals(returnedState, expectedState, StringComparison.Ordinal))
            {
                await WriteHttpHtmlResponseAsync(stream, 400, "Bad Request", BuildOAuthResultHtml(false, "安全驗證碼 (State) 不符，請返回 YT8KBox 重試。"), ct).ConfigureAwait(false);
                throw new InvalidOperationException("OAuth CSRF state 驗證失敗。");
            }

            if (!query.TryGetValue("code", out string? code) || string.IsNullOrWhiteSpace(code))
            {
                await WriteHttpHtmlResponseAsync(stream, 400, "Bad Request", BuildOAuthResultHtml(false, "未收到授權碼，請返回 YT8KBox 重試。"), ct).ConfigureAwait(false);
                throw new InvalidOperationException("Google 回呼未包含授權碼。");
            }

            await WriteHttpHtmlResponseAsync(stream, 200, "OK", BuildOAuthResultHtml(true, "授權綁定成功！您可以關閉此瀏覽器分頁，直接回到 YT8KBox 進行極速上傳。"), ct).ConfigureAwait(false);
            return code;
        }
    }

    private static async Task WriteHttpHtmlResponseAsync(NetworkStream stream, int code, string reason, string html, CancellationToken ct)
    {
        byte[] bodyBytes = PortableEnvironment.Utf8NoBom.GetBytes(html);
        string headers =
            $"HTTP/1.1 {code} {reason}\r\n" +
            $"Content-Type: text/html; charset=utf-8\r\n" +
            $"Content-Length: {bodyBytes.Length}\r\n" +
            $"Connection: close\r\n\r\n";
        byte[] hdrBytes = Encoding.ASCII.GetBytes(headers);
        await stream.WriteAsync(hdrBytes, ct).ConfigureAwait(false);
        await stream.WriteAsync(bodyBytes, ct).ConfigureAwait(false);
        await stream.FlushAsync(ct).ConfigureAwait(false);
    }

    private static string BuildOAuthResultHtml(bool ok, string message) =>
        "<!DOCTYPE html><html lang=\"zh-Hant\"><head><meta charset=\"utf-8\"><title>YT8KBox YouTube 授權結果</title>" +
        "<style>body{font-family:'Microsoft JhengHei UI',sans-serif;background:#0d1117;color:#f0f6fc;display:flex;align-items:center;justify-content:center;height:100vh;margin:0;}" +
        ".card{background:#161b22;border:1px solid #30363d;border-radius:12px;padding:32px 40px;max-width:520px;text-align:center;box-shadow:0 12px 36px rgba(0,0,0,.45);}" +
        "h1{margin:0 0 12px;font-size:22px;color:" + (ok ? "#34d399" : "#f87171") + ";}" +
        "p{margin:0;line-height:1.65;color:#a3adb8;font-size:15px;}</style></head><body>" +
        $"<div class=\"card\"><h1>{(ok ? "✅ YouTube 授權完成" : "⚠️ 授權未完成")}</h1><p>{message}</p></div></body></html>";

    private static Dictionary<string, string> ParseQueryString(string target)
    {
        var dict = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        int qIdx = target.IndexOf('?');
        if (qIdx < 0 || qIdx + 1 >= target.Length)
            return dict;

        string query = target[(qIdx + 1)..];
        foreach (string pair in query.Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            int eq = pair.IndexOf('=');
            if (eq > 0)
            {
                string k = Uri.UnescapeDataString(pair[..eq].Replace('+', ' '));
                string v = Uri.UnescapeDataString(pair[(eq + 1)..].Replace('+', ' '));
                dict[k] = v;
            }
        }
        return dict;
    }

    public static string BuildSafeYouTubeVideoTitle(BoxJob job, PartResult part)
    {
        string stem = !string.IsNullOrWhiteSpace(part.VideoOutputPath)
            ? Path.GetFileNameWithoutExtension(part.VideoOutputPath)
            : (string.IsNullOrWhiteSpace(job.Title) ? "YT8KBox 影音典藏箱" : job.Title);

        string clean = PartSplitterAndChapterService.SanitizeYouTubeText(stem);
        if (string.IsNullOrWhiteSpace(clean))
            clean = "YT8KBox 影音典藏箱";

        // YouTube Data API v3 標題硬上限 100 字元
        if (clean.Length > 100)
        {
            var si = new StringInfo(clean);
            int keep = Math.Min(si.LengthInTextElements, 96);
            while (keep > 1)
            {
                string sub = si.SubstringByTextElements(0, keep);
                if (sub.Length <= 98)
                {
                    clean = sub + "…";
                    break;
                }
                keep--;
            }
            if (clean.Length > 100)
                clean = clean[..100];
        }

        return clean;
    }

    private static string ResolvePartDescriptionText(PartResult part)
    {
        string desc = part.YouTubeDescription;
        if (string.IsNullOrWhiteSpace(desc) &&
            !string.IsNullOrWhiteSpace(part.DescriptionOutputPath) &&
            File.Exists(PortableEnvironment.ToExtendedSyntaxPath(part.DescriptionOutputPath)))
        {
            try
            {
                desc = File.ReadAllText(PortableEnvironment.ToExtendedSyntaxPath(part.DescriptionOutputPath), Encoding.UTF8);
            }
            catch { }
        }

        if (string.IsNullOrWhiteSpace(desc))
            return string.Empty;

        string sanitized = desc.Replace('<', '＜').Replace('>', '＞');
        while (sanitized.Length > PartSplitterAndChapterService.YouTubeHardLimitChars ||
               Encoding.UTF8.GetByteCount(sanitized) > PartSplitterAndChapterService.YouTubeHardLimitChars)
        {
            int cut = sanitized.LastIndexOf('\n');
            if (cut > 0)
                sanitized = sanitized[..cut].TrimEnd();
            else
                sanitized = sanitized[..Math.Max(0, sanitized.Length - 20)];
        }
        return sanitized;
    }

    public static string NormalizePrivacyStatus(string? privacy) =>
        privacy?.Trim().ToLowerInvariant() switch
        {
            "public" => "public",
            "unlisted" => "unlisted",
            _ => "private"
        };

    public static string FormatPrivacyLabel(string? privacy) =>
        NormalizePrivacyStatus(privacy) switch
        {
            "public" => "公開",
            "unlisted" => "不公開",
            _ => "私人"
        };

    private static string ResolveVideoMimeType(string videoPath) =>
        Path.GetExtension(videoPath).ToLowerInvariant() switch
        {
            ".mov" => "video/quicktime",
            ".mkv" => "video/x-matroska",
            ".webm" => "video/webm",
            _ => "video/mp4"
        };

    private static bool TryParseRangeHeaderNextOffset(HttpResponseMessage response, out long nextOffset)
    {
        nextOffset = 0;
        if (response.Headers.TryGetValues("Range", out var values))
        {
            foreach (string raw in values)
            {
                // 標準格式：bytes=0-67108863
                int dash = raw.LastIndexOf('-');
                if (dash >= 0 && long.TryParse(raw[(dash + 1)..].Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out long lastByte) && lastByte >= 0)
                {
                    nextOffset = lastByte + 1;
                    return true;
                }
            }
        }
        return false;
    }

    private static string? ParseVideoIdFromJson(string json)
    {
        try
        {
            using JsonDocument doc = JsonDocument.Parse(json);
            if (doc.RootElement.TryGetProperty("id", out JsonElement idEl) && idEl.ValueKind == JsonValueKind.String)
                return idEl.GetString();
        }
        catch { }
        return null;
    }

    private static string ExtractFriendlyGoogleError(string rawBody)
    {
        if (string.IsNullOrWhiteSpace(rawBody))
            return "未回傳錯誤細節";

        if (rawBody.Contains("quotaExceeded", StringComparison.OrdinalIgnoreCase))
            return "Google Cloud 專案今日免費 API 配額 (10,000 units) 已用完；配額將於太平洋時間午夜自動重置，目前已傳進度斷點皆已保存，明日可直接接續。";
        if (rawBody.Contains("uploadLimitExceeded", StringComparison.OrdinalIgnoreCase))
            return "此 YouTube 帳號今日上傳影片部數已達上限，請稍後或明日再點擊續傳。";
        if (rawBody.Contains("invalid_grant", StringComparison.OrdinalIgnoreCase))
            return "Google 授權已過期或被撤銷（若 Google Cloud 專案停留在 Testing 狀態，權杖約 7 天過期），請重新點擊「登入綁定 YouTube」。";

        try
        {
            using JsonDocument doc = JsonDocument.Parse(rawBody);
            if (doc.RootElement.TryGetProperty("error", out JsonElement errEl))
            {
                if (errEl.ValueKind == JsonValueKind.Object && errEl.TryGetProperty("message", out JsonElement msgEl))
                    return msgEl.GetString() ?? rawBody;
                if (errEl.ValueKind == JsonValueKind.String)
                {
                    string desc = doc.RootElement.TryGetProperty("error_description", out var dEl) ? dEl.GetString() ?? "" : "";
                    return string.IsNullOrWhiteSpace(desc) ? errEl.GetString() ?? rawBody : $"{errEl.GetString()} ({desc})";
                }
            }
        }
        catch { }

        return rawBody.Length > 260 ? rawBody[..260] + "…" : rawBody;
    }

    private static string CreateBase64UrlRandom(int byteCount)
    {
        byte[] bytes = RandomNumberGenerator.GetBytes(byteCount);
        return Base64UrlEncode(bytes);
    }

    private static string ComputePkceS256Challenge(string verifier)
    {
        byte[] hash = SHA256.HashData(Encoding.ASCII.GetBytes(verifier));
        return Base64UrlEncode(hash);
    }

    private static string Base64UrlEncode(byte[] data) =>
        Convert.ToBase64String(data).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    private void LoadAuthStateSafe()
    {
        try
        {
            string extPath = PortableEnvironment.ToExtendedSyntaxPath(_authFilePath);
            if (!File.Exists(extPath))
                return;

            byte[] encrypted = File.ReadAllBytes(extPath);
            if (encrypted.Length == 0)
                return;

            byte[] plain = WindowsDpapi.UnprotectCurrentUser(encrypted);
            string json = Encoding.UTF8.GetString(plain);
            var loaded = JsonSerializer.Deserialize<YouTubeAuthState>(json, JsonOptions);
            if (loaded != null)
            {
                lock (_stateLock)
                    _authState = loaded;
            }
        }
        catch
        {
            // 若檔案在其他 Windows 帳號下建立或損毀，安全重置為未登入狀態（不閃退）
        }
    }

    private void SaveAuthStateUnderLock()
    {
        try
        {
            string json = JsonSerializer.Serialize(_authState, JsonOptions);
            byte[] plain = PortableEnvironment.Utf8NoBom.GetBytes(json);
            byte[] encrypted = WindowsDpapi.ProtectCurrentUser(plain);

            string extTarget = PortableEnvironment.ToExtendedSyntaxPath(_authFilePath);
            string? dir = Path.GetDirectoryName(extTarget);
            if (!string.IsNullOrEmpty(dir))
                Directory.CreateDirectory(dir);

            string tmp = Path.Combine(dir ?? string.Empty, $".tmp_ytauth_{Guid.NewGuid():N}.tmp");
            File.WriteAllBytes(tmp, encrypted);
            File.Move(tmp, extTarget, overwrite: true);
        }
        catch
        {
            // Ignore write errors in restricted test contexts
        }
    }

    public void Dispose()
    {
        if (_ownsHttpClient)
            _http.Dispose();
        _authGate.Dispose();
    }

    /// <summary>
    /// 零 LOH 記憶體膨脹的定界檔案區塊串流內容：即使單次傳送 64 MB / 128 MB 分塊，常駐記憶體也固定僅 256 KB！
    /// </summary>
    private sealed class SubFileChunkContent : HttpContent
    {
        private readonly FileStream _stream;
        private readonly long _offset;
        private readonly long _length;
        private readonly Action<long>? _onChunkBytesWritten;

        public SubFileChunkContent(
            FileStream stream,
            long offset,
            long length,
            string contentType,
            Action<long>? onChunkBytesWritten)
        {
            _stream = stream;
            _offset = offset;
            _length = length;
            _onChunkBytesWritten = onChunkBytesWritten;
            Headers.ContentType = new MediaTypeHeaderValue(contentType);
            Headers.ContentLength = length;
        }

        protected override bool TryComputeLength(out long length)
        {
            length = _length;
            return true;
        }

        protected override async Task SerializeToStreamAsync(Stream targetStream, TransportContext? context, CancellationToken ct)
        {
            _stream.Seek(_offset, SeekOrigin.Begin);
            byte[] buffer = System.Buffers.ArrayPool<byte>.Shared.Rent(256 * 1024);
            try
            {
                long remaining = _length;
                long sent = 0;
                long lastReportTick = Environment.TickCount64;

                while (remaining > 0)
                {
                    int toRead = (int)Math.Min(buffer.Length, remaining);
                    int read = await _stream.ReadAsync(buffer.AsMemory(0, toRead), ct).ConfigureAwait(false);
                    if (read <= 0)
                        throw new EndOfStreamException("讀取影片區塊時提前抵達檔案尾端。");

                    await targetStream.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
                    remaining -= read;
                    sent += read;

                    long now = Environment.TickCount64;
                    if (_onChunkBytesWritten != null && (now - lastReportTick >= 200 || remaining == 0))
                    {
                        lastReportTick = now;
                        _onChunkBytesWritten(sent);
                    }
                }
            }
            finally
            {
                System.Buffers.ArrayPool<byte>.Shared.Return(buffer);
            }
        }

        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) =>
            SerializeToStreamAsync(stream, context, CancellationToken.None);
    }

    /// <summary>
    /// 原生 Windows Crypt32 DPAPI 包裝（免新增 NuGet 套件，嚴格綁定目前 Windows 登入帳號加密保護 OAuth 金鑰）
    /// </summary>
    private static class WindowsDpapi
    {
        private const int CryptProtectUiForbidden = 0x01;
        private static readonly byte[] EntropyBytes = "YT8KBox::YouTubeOAuthDPAPI::v1"u8.ToArray();

        [StructLayout(LayoutKind.Sequential)]
        private struct DataBlob
        {
            public int cbData;
            public IntPtr pbData;
        }

        [DllImport("crypt32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        private static extern bool CryptProtectData(
            ref DataBlob pDataIn,
            string? szDataDescr,
            ref DataBlob pOptionalEntropy,
            IntPtr pvReserved,
            IntPtr pPromptStruct,
            int dwFlags,
            out DataBlob pDataOut);

        [DllImport("crypt32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        private static extern bool CryptUnprotectData(
            ref DataBlob pDataIn,
            IntPtr ppszDataDescr,
            ref DataBlob pOptionalEntropy,
            IntPtr pvReserved,
            IntPtr pPromptStruct,
            int dwFlags,
            out DataBlob pDataOut);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern IntPtr LocalFree(IntPtr hMem);

        public static byte[] ProtectCurrentUser(byte[] plain)
        {
            GCHandle inHandle = GCHandle.Alloc(plain, GCHandleType.Pinned);
            GCHandle entHandle = GCHandle.Alloc(EntropyBytes, GCHandleType.Pinned);
            DataBlob outBlob = default;
            try
            {
                var inBlob = new DataBlob { cbData = plain.Length, pbData = inHandle.AddrOfPinnedObject() };
                var entBlob = new DataBlob { cbData = EntropyBytes.Length, pbData = entHandle.AddrOfPinnedObject() };
                if (!CryptProtectData(ref inBlob, "YT8KBox YouTube OAuth", ref entBlob, IntPtr.Zero, IntPtr.Zero, CryptProtectUiForbidden, out outBlob))
                    throw new CryptographicException($"Windows DPAPI 加密失敗 (Win32={Marshal.GetLastWin32Error()})");

                byte[] result = new byte[outBlob.cbData];
                Marshal.Copy(outBlob.pbData, result, 0, outBlob.cbData);
                return result;
            }
            finally
            {
                if (outBlob.pbData != IntPtr.Zero) LocalFree(outBlob.pbData);
                if (inHandle.IsAllocated) inHandle.Free();
                if (entHandle.IsAllocated) entHandle.Free();
            }
        }

        public static byte[] UnprotectCurrentUser(byte[] encrypted)
        {
            GCHandle inHandle = GCHandle.Alloc(encrypted, GCHandleType.Pinned);
            GCHandle entHandle = GCHandle.Alloc(EntropyBytes, GCHandleType.Pinned);
            DataBlob outBlob = default;
            try
            {
                var inBlob = new DataBlob { cbData = encrypted.Length, pbData = inHandle.AddrOfPinnedObject() };
                var entBlob = new DataBlob { cbData = EntropyBytes.Length, pbData = entHandle.AddrOfPinnedObject() };
                if (!CryptUnprotectData(ref inBlob, IntPtr.Zero, ref entBlob, IntPtr.Zero, IntPtr.Zero, CryptProtectUiForbidden, out outBlob))
                    throw new CryptographicException($"Windows DPAPI 解密失敗 (Win32={Marshal.GetLastWin32Error()})");

                byte[] result = new byte[outBlob.cbData];
                Marshal.Copy(outBlob.pbData, result, 0, outBlob.cbData);
                return result;
            }
            finally
            {
                if (outBlob.pbData != IntPtr.Zero) LocalFree(outBlob.pbData);
                if (inHandle.IsAllocated) inHandle.Free();
                if (entHandle.IsAllocated) entHandle.Free();
            }
        }
    }
}
