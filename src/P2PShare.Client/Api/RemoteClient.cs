using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using P2PShare.Core.Engine;
using P2PShare.Core.Search;
using P2PShare.Core.Settings;

namespace P2PShare.Core.Api;

/// <summary>
/// The window's side of a headless service. A background loop asks the service for its status and
/// transfers once a second and keeps the answer, so the window reads them without waiting on the
/// network; actions and searches are requests of their own.
/// </summary>
public sealed class RemoteClient : IShareClient
{
    private const int MaxActivityHistory = 300;
    private const int MaxTorrentFileBytes = 5 * 1024 * 1024;
    private static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(20);
    private static readonly TimeSpan CompactTimeout = TimeSpan.FromMinutes(20);
    private static readonly TimeSpan PollInterval = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan MaxRetryInterval = TimeSpan.FromSeconds(10);

    private readonly HttpClient _http;
    private readonly string _uiStatePath;
    private readonly CancellationTokenSource _stop = new();
    private Task? _poller;

    // True for a browser's client: the cookie it holds is the credential, and a refusal means signing in again.
    private bool _session;
    private volatile bool _sessionEnded;
    private Action<string>? _storeUi;

    private ServiceStatus _status = ServiceStatus.Empty;
    private IReadOnlyList<TransferSnapshot> _transfers = Array.Empty<TransferSnapshot>();
    private string? _problem;
    private long _activityNext;

    private readonly object _activityLock = new();
    private readonly Queue<ActivityEntry> _activityHistory = new();
    private readonly List<Action<ActivityEntry>> _activitySubscribers = new();

    private RemoteClient(HttpClient http, Uri address, AppSettings settings, UiState ui, string uiStatePath)
    {
        _http = http;
        Address = address;
        Settings = settings;
        Ui = ui;
        _uiStatePath = uiStatePath;
    }

    public Uri Address { get; }

    /// <summary>True once the service no longer knows this browser's session; the page then goes to sign in.</summary>
    public bool SessionEnded => _sessionEnded;

    public bool IsRemote => true;

    public string Description => Address.GetLeftPart(UriPartial.Authority);

    public string? Problem => Volatile.Read(ref _problem);

    public AppSettings Settings { get; }

    public UiState Ui { get; }

    public ServiceStatus Status => Volatile.Read(ref _status);

    public IReadOnlyList<TransferSnapshot> Transfers => Volatile.Read(ref _transfers);

    /// <summary>
    /// Connects, checks the token and fetches the first status and settings, so a wrong address or
    /// token is reported here instead of showing up later as an empty window.
    /// </summary>
    /// <param name="allowInsecure">Permit a plain-http address that is not on this machine (the token then crosses the network unprotected).</param>
    /// <param name="handler">For tests: where requests go instead of the network.</param>
    /// <param name="uiStatePath">Where this window's own size and view are kept; defaults to the app data folder.</param>
    /// <exception cref="ShareClientException">The service can't be used, with a message for the user.</exception>
    public static async Task<RemoteClient> ConnectAsync(
        Uri address, string token, bool allowInsecure = false, HttpMessageHandler? handler = null,
        string? uiStatePath = null, CancellationToken cancellation = default)
    {
        if (address.Scheme is not ("http" or "https"))
            throw new ShareClientException($"{address} is not an http or https address.");
        if (string.IsNullOrWhiteSpace(token))
            throw new ShareClientException("A token is needed to connect to the service.");
        if (address.Scheme == "http" && !address.IsLoopback && !allowInsecure)
        {
            throw new ShareClientException(
                $"{address.GetLeftPart(UriPartial.Authority)} is plain http on another machine, so the token would cross the network " +
                "unprotected. Use an https address, an SSH tunnel to the service, or pass --allow-insecure if you accept that.");
        }

        var http = handler is null ? new HttpClient() : new HttpClient(handler);
        http.BaseAddress = address;
        http.Timeout = Timeout.InfiniteTimeSpan; // each call carries its own limit
        http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token.Trim());

        var statePath = uiStatePath ?? Path.Combine(AppSettings.DefaultAppDataDirectory(), "client-ui.json");
        var mirror = new AppSettings { AppDataDirectory = Path.GetDirectoryName(statePath) ?? AppSettings.DefaultAppDataDirectory() };
        var client = new RemoteClient(http, address, mirror, LoadUiState(statePath), statePath);
        try
        {
            var settings = await client.GetAsync<ServiceSettings>("api/settings", RequestTimeout, cancellation).ConfigureAwait(false);
            settings.CopyTo(mirror);
            await client.PollOnceAsync(cancellation).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            await client.DisposeAsync().ConfigureAwait(false);
            if (ex is ShareClientException or OperationCanceledException) throw;
            throw new ShareClientException(Describe(ex), ex);
        }

        client._poller = Task.Run(() => client.PollLoopAsync(client._stop.Token));
        return client;
    }

    /// <summary>
    /// Connects a window running in a browser, on the service's own page. The credential is the
    /// session cookie the browser already holds (set by signing in), and every change carries the
    /// session's CSRF secret; no token is involved.
    /// </summary>
    /// <param name="origin">The page's own address.</param>
    /// <param name="loadUi">The window state kept by the page, or null.</param>
    /// <param name="storeUi">Keeps the window state (a browser has no files).</param>
    /// <param name="handler">For tests: where requests go instead of the network.</param>
    /// <exception cref="SignedOutException">There is no session: sign in first.</exception>
    public static async Task<RemoteClient> ConnectSessionAsync(
        Uri origin, string? loadUi = null, Action<string>? storeUi = null, HttpMessageHandler? handler = null,
        CancellationToken cancellation = default)
    {
        var http = handler is null ? new HttpClient() : new HttpClient(handler);
        http.BaseAddress = origin;
        http.Timeout = Timeout.InfiniteTimeSpan;

        var ui = new UiState();
        if (!string.IsNullOrEmpty(loadUi))
        {
            try { ui = JsonSerializer.Deserialize<UiState>(loadUi, ApiJson.Options) ?? ui; }
            catch (JsonException) { /* start from the defaults */ }
        }
        var mirror = new AppSettings();
        var client = new RemoteClient(http, origin, mirror, ui, "") { _session = true, _storeUi = storeUi ?? (_ => { }) };
        try
        {
            var session = await client.GetAsync<SessionInfo>("auth/session", RequestTimeout, cancellation).ConfigureAwait(false);
            http.DefaultRequestHeaders.Add(WebHeaders.Csrf, session.Csrf);
            var settings = await client.GetAsync<ServiceSettings>("api/settings", RequestTimeout, cancellation).ConfigureAwait(false);
            settings.CopyTo(mirror);
            await client.PollOnceAsync(cancellation).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            await client.DisposeAsync().ConfigureAwait(false);
            if (ex is ShareClientException or OperationCanceledException) throw;
            throw new ShareClientException(Describe(ex), ex);
        }

        client._poller = Task.Run(() => client.PollLoopAsync(client._stop.Token));
        return client;
    }

    /// <summary>Ends the browser's session on the service.</summary>
    public Task SignOutAsync() => SendAsync(HttpMethod.Post, "auth/logout");

    /// <summary>
    /// Changes the signed-in user's password. The service checks the current one (a wrong one counts
    /// towards the lock-out, like a failed sign-in) and signs the user's other browsers out; this one
    /// stays signed in.
    /// </summary>
    /// <exception cref="ShareClientException">Refused (wrong current password, a new one that can't be used, locked out), with a message for the user.</exception>
    public async Task ChangePasswordAsync(string current, string replacement)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "auth/password")
        {
            Content = JsonContent.Create(new PasswordChangeRequest(current, replacement), options: ApiJson.Options),
        };
        using var response = await SendRawAsync(request, RequestTimeout, CancellationToken.None).ConfigureAwait(false);
    }

    // ---- polling --------------------------------------------------------------------------

    private async Task PollOnceAsync(CancellationToken token)
    {
        var overview = await GetAsync<Overview>("api/overview", RequestTimeout, token).ConfigureAwait(false);
        Volatile.Write(ref _status, overview.Status);
        Volatile.Write(ref _transfers, overview.Transfers);

        var page = await GetAsync<ActivityPage>($"api/activity?after={Interlocked.Read(ref _activityNext)}", RequestTimeout, token)
            .ConfigureAwait(false);
        Interlocked.Exchange(ref _activityNext, page.Next);
        foreach (var entry in page.Entries) Publish(entry);
        Volatile.Write(ref _problem, null);
    }

    private async Task PollLoopAsync(CancellationToken token)
    {
        var retry = PollInterval;
        while (!token.IsCancellationRequested)
        {
            try
            {
                await PollOnceAsync(token).ConfigureAwait(false);
                retry = PollInterval;
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                // Keep showing the last known state, say what is wrong, and keep trying: a service
                // that is restarting should be picked up again without the window being reopened.
                Volatile.Write(ref _problem, Describe(ex));
                retry = TimeSpan.FromSeconds(Math.Min(MaxRetryInterval.TotalSeconds, retry.TotalSeconds * 2));
            }

            try { await Task.Delay(retry, token).ConfigureAwait(false); }
            catch (OperationCanceledException) { return; }
        }
    }

    private static string Describe(Exception ex) => ex switch
    {
        ShareClientException e => e.Message,
        HttpRequestException { InnerException: { } inner } => $"Can't reach the service ({inner.Message}).",
        HttpRequestException e => $"Can't reach the service ({e.Message}).",
        TaskCanceledException or TimeoutException => "The service did not answer in time.",
        _ => ex.Message,
    };

    // ---- activity -------------------------------------------------------------------------

    private void Publish(ActivityEntry entry)
    {
        lock (_activityLock)
        {
            _activityHistory.Enqueue(entry);
            while (_activityHistory.Count > MaxActivityHistory) _activityHistory.Dequeue();
            foreach (var subscriber in _activitySubscribers)
            {
                try { subscriber(entry); }
                catch { /* a faulty subscriber must not stop the others */ }
            }
        }
    }

    public void SubscribeToActivity(Action<ActivityEntry> handler)
    {
        lock (_activityLock)
        {
            foreach (var entry in _activityHistory)
            {
                try { handler(entry); }
                catch { /* as above */ }
            }
            _activitySubscribers.Add(handler);
        }
    }

    // ---- settings and this window's own state ---------------------------------------------

    public async Task SaveSettingsAsync()
    {
        var sent = ServiceSettings.From(Settings);
        var saved = await SendAsync<ServiceSettings>(HttpMethod.Put, "api/settings", sent, RequestTimeout).ConfigureAwait(false);
        saved.CopyTo(Settings); // what the service actually stored, e.g. a tidied tracker list
    }

    public void SaveUi()
    {
        if (_storeUi is { } store)
        {
            string kept;
            lock (Settings.SyncRoot) kept = JsonSerializer.Serialize(Ui, ApiJson.Options);
            store(kept);
            return;
        }

        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_uiStatePath)!);
            string json;
            lock (Settings.SyncRoot) json = JsonSerializer.Serialize(Ui, ApiJson.Options);
            var temp = _uiStatePath + ".tmp";
            File.WriteAllText(temp, json);
            File.Move(temp, _uiStatePath, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Losing the window position must not get in the way.
        }
    }

    private static UiState LoadUiState(string path)
    {
        try
        {
            if (File.Exists(path))
                return JsonSerializer.Deserialize<UiState>(File.ReadAllText(path), ApiJson.Options) ?? new UiState();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            // Start from the defaults.
        }
        return new UiState();
    }

    public Task<MeshSnapshot> GetMeshAsync(CancellationToken token = default) =>
        GetAsync<MeshSnapshot>("api/mesh", RequestTimeout, token);

    // ---- searching and transfers ----------------------------------------------------------

    public async Task<IReadOnlyList<SearchResult>> SearchAsync(
        string query, int limit, ContentCategory? category, bool excludeAdult, SearchSort sort, bool descending,
        bool openOnly = false, CancellationToken token = default)
    {
        var url = $"api/search?q={Uri.EscapeDataString(query)}&limit={limit}&hideAdult={(excludeAdult ? "true" : "false")}" +
                  $"&sort={sort}&desc={(descending ? "true" : "false")}" +
                  (openOnly ? "&openOnly=true" : "") +
                  (category is { } c ? $"&category={c}" : "");
        return await GetAsync<List<SearchResult>>(url, RequestTimeout, token).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<IndexedFile>> GetFilesAsync(string infoHashHex, CancellationToken token = default) =>
        await GetAsync<List<IndexedFile>>($"api/index/{Uri.EscapeDataString(infoHashHex)}/files", RequestTimeout, token).ConfigureAwait(false);

    public Task<TransferSnapshot> AddDownloadAsync(string input) =>
        SendAsync<TransferSnapshot>(HttpMethod.Post, "api/downloads", new DownloadRequest(input), RequestTimeout);

    public async Task<TransferSnapshot> AddTorrentFileAsync(string path)
    {
        var info = new FileInfo(path);
        if (!info.Exists) throw new ShareClientException($"There is no file at {path}.");
        if (info.Length > MaxTorrentFileBytes) throw new ShareClientException("That file is too large to be a .torrent file.");

        return await AddTorrentAsync(await File.ReadAllBytesAsync(path).ConfigureAwait(false)).ConfigureAwait(false);
    }

    public async Task<TransferSnapshot> AddTorrentAsync(byte[] torrent)
    {
        if (torrent.Length > MaxTorrentFileBytes) throw new ShareClientException("That file is too large to be a .torrent file.");

        using var request = new HttpRequestMessage(HttpMethod.Post, "api/downloads/torrent")
        {
            Content = new ByteArrayContent(torrent),
        };
        request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/x-bittorrent");
        return await SendAsync<TransferSnapshot>(request, RequestTimeout).ConfigureAwait(false);
    }

    public async Task<bool> ShareAsync(string path) =>
        (await SendAsync<ShareReply>(HttpMethod.Post, "api/shares", new ShareRequest(path), TimeSpan.FromMinutes(5)).ConfigureAwait(false)).Ok;

    public Task PauseAsync(string infoHashHex) => SendAsync(HttpMethod.Post, $"api/transfers/{Uri.EscapeDataString(infoHashHex)}/pause");

    public Task ResumeAsync(string infoHashHex) => SendAsync(HttpMethod.Post, $"api/transfers/{Uri.EscapeDataString(infoHashHex)}/resume");

    public Task RemoveTransferAsync(string infoHashHex) => SendAsync(HttpMethod.Delete, $"api/transfers/{Uri.EscapeDataString(infoHashHex)}");

    public async Task<string?> GetMagnetLinkAsync(string infoHashHex) =>
        (await GetAsync<MagnetReply>($"api/transfers/{Uri.EscapeDataString(infoHashHex)}/magnet", RequestTimeout, CancellationToken.None).ConfigureAwait(false)).Magnet;

    public Task<PruneSummary> PruneIndexAsync() =>
        SendAsync<PruneSummary>(HttpMethod.Post, "api/index/prune", null, TimeSpan.FromMinutes(5));

    public async Task<(long Before, long After)> CompactIndexAsync()
    {
        var reply = await SendAsync<CompactReply>(HttpMethod.Post, "api/index/compact", null, CompactTimeout).ConfigureAwait(false);
        return (reply.Before, reply.After);
    }

    // ---- requests -------------------------------------------------------------------------

    private async Task<T> GetAsync<T>(string url, TimeSpan timeout, CancellationToken token)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        return await SendAsync<T>(request, timeout, token).ConfigureAwait(false);
    }

    private async Task SendAsync(HttpMethod method, string url)
    {
        using var request = new HttpRequestMessage(method, url);
        using var response = await SendRawAsync(request, RequestTimeout, CancellationToken.None).ConfigureAwait(false);
    }

    private async Task<T> SendAsync<T>(HttpMethod method, string url, object? body, TimeSpan timeout)
    {
        using var request = new HttpRequestMessage(method, url);
        if (body is not null) request.Content = JsonContent.Create(body, body.GetType(), options: ApiJson.Options);
        return await SendAsync<T>(request, timeout).ConfigureAwait(false);
    }

    private async Task<T> SendAsync<T>(HttpRequestMessage request, TimeSpan timeout, CancellationToken token = default)
    {
        using var response = await SendRawAsync(request, timeout, token).ConfigureAwait(false);
        try
        {
            return await response.Content.ReadFromJsonAsync<T>(ApiJson.Options, token).ConfigureAwait(false)
                   ?? throw new ShareClientException("The service sent an empty answer.");
        }
        catch (JsonException ex)
        {
            throw new ShareClientException("The service sent an answer this version can't read. Is it the same version of P2PShare?", ex);
        }
    }

    /// <summary>Sends the request and turns a refusal into an exception whose message says why.</summary>
    private async Task<HttpResponseMessage> SendRawAsync(HttpRequestMessage request, TimeSpan timeout, CancellationToken token)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(token, _stop.Token);
        limit.CancelAfter(timeout);

        HttpResponseMessage response;
        try
        {
            response = await _http.SendAsync(request, limit.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested && !_stop.IsCancellationRequested)
        {
            throw new ShareClientException("The service did not answer in time.");
        }

        if (response.IsSuccessStatusCode) return response;

        using (response)
        {
            if (_session && response.StatusCode == HttpStatusCode.Unauthorized)
            {
                _sessionEnded = true;
                throw new SignedOutException();
            }
            if (!_session && response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
                throw new ShareClientException("The service did not accept the token.");

            string? message = null;
            try { message = (await response.Content.ReadFromJsonAsync<ApiError>(ApiJson.Options, limit.Token).ConfigureAwait(false))?.Error; }
            catch (Exception ex) when (ex is JsonException or NotSupportedException or HttpRequestException) { }
            throw new ShareClientException(message ?? $"The service answered {(int)response.StatusCode} {response.ReasonPhrase}.");
        }
    }

    public async ValueTask DisposeAsync()
    {
        try { _stop.Cancel(); } catch (ObjectDisposedException) { }
        if (_poller is not null)
        {
            try { await _poller.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false); }
            catch (Exception ex) when (ex is TimeoutException or OperationCanceledException) { }
        }
        _http.Dispose();
    }
}
