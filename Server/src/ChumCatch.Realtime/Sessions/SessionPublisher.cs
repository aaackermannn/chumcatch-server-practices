using System;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using ChumCatch.Net.Sessions;

namespace ChumCatch.Realtime.Sessions
{
    /// <summary>
    /// Keeps the dedicated server's session in the directory of practice 7. On start it registers the session
    /// (POST), every heartbeat renews it with the current player count (PUT) so clients see capacity and occupancy,
    /// and on a clean stop it removes the session (DELETE). If the directory was restarted or dropped the session
    /// by TTL, the heartbeat answers 404 and the publisher registers again — the room itself never stops.
    /// </summary>
    public sealed class SessionPublisher : IDisposable
    {
        static readonly JsonSerializerOptions Json = new JsonSerializerOptions
        {
            IncludeFields = true,
            PropertyNamingPolicy = null,
        };

        readonly string _baseUrl;
        readonly string _token;
        readonly SessionInfo _template;
        readonly Func<int> _players;
        readonly int _heartbeatMs;
        readonly Action<string> _log;
        readonly HttpClient _http;
        readonly bool _ownsHttp;
        CancellationTokenSource _stop;
        Task _loop;
        int _lastPlayers = -1;
        bool _lastFailed;
        bool _stopped;

        public SessionPublisher(string directoryUrl, string token, SessionInfo template, Func<int> players,
            int heartbeatMs = 2000, Action<string> log = null, HttpClient http = null)
        {
            if (string.IsNullOrWhiteSpace(directoryUrl)) throw new ArgumentException("directory url expected", nameof(directoryUrl));
            if (!Uri.TryCreate(directoryUrl.Trim().TrimEnd('/'), UriKind.Absolute, out var uri) ||
                (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
                throw new ArgumentException("directory url must be http:// or https://", nameof(directoryUrl));
            if (string.IsNullOrEmpty(token)) throw new ArgumentException("directory token expected", nameof(token));
            if (template == null) throw new ArgumentNullException(nameof(template));
            if (string.IsNullOrEmpty(template.Id)) throw new ArgumentException("session id expected", nameof(template));
            if (heartbeatMs < 10) throw new ArgumentOutOfRangeException(nameof(heartbeatMs));
            _baseUrl = uri.ToString().TrimEnd('/');
            _token = token;
            _template = template.Clone();
            _players = players ?? throw new ArgumentNullException(nameof(players));
            _heartbeatMs = heartbeatMs;
            _log = log ?? (_ => { });
            if (http != null)
            {
                _http = http;
                _ownsHttp = false;
            }
            else
            {
                _http = new HttpClient { Timeout = TimeSpan.FromSeconds(3) };
                _ownsHttp = true;
            }
        }

        public string SessionId => _template.Id;
        public string RegisterUrl => _baseUrl + "/sessions";
        public string SessionUrl => _baseUrl + "/sessions/" + Uri.EscapeDataString(_template.Id);

        public void Start()
        {
            if (_stop != null) throw new InvalidOperationException("already started");
            _stop = new CancellationTokenSource();
            _loop = Task.Run(() => RunAsync(_stop.Token));
        }

        /// <summary>Stops the heartbeat and sends DELETE; waits for the loop to finish.</summary>
        public async Task StopAsync()
        {
            if (_stop == null || _stopped) return;
            _stopped = true;
            _stop.Cancel();
            try { await _loop.ConfigureAwait(false); }
            catch (OperationCanceledException) { }
        }

        async Task RunAsync(CancellationToken ct)
        {
            bool known = false;
            while (!ct.IsCancellationRequested)
            {
                bool ok = await BeatAsync(known, ct).ConfigureAwait(false);
                if (ok) known = true;
                // A failed PUT keeps "known": the next attempt renews the same record; 404 is handled below.
                if (_missing) { known = false; _missing = false; }
                try { await Task.Delay(_heartbeatMs, ct).ConfigureAwait(false); }
                catch (OperationCanceledException) { break; }
            }
            await UnregisterAsync().ConfigureAwait(false);
            Log("session removed from directory");
        }

        bool _missing;

        async Task<bool> BeatAsync(bool known, CancellationToken ct)
        {
            var info = BuildInfo();
            try
            {
                if (!known)
                {
                    using var response = await SendAsync(HttpMethod.Post, RegisterUrl, info, ct).ConfigureAwait(false);
                    if (response.IsSuccessStatusCode)
                    {
                        _missing = false;
                        Log($"session registered: id={info.Id} name=\"{info.Name}\" {info.MapName}/{info.GameMode} " +
                            $"{info.Players}/{info.MaxPlayers} at {info.ConnectString()} build={info.BuildId}");
                        _lastPlayers = info.Players;
                        _lastFailed = false;
                        return true;
                    }
                    Log($"session register failed: HTTP {(int)response.StatusCode}");
                    _lastFailed = true;
                    return false;
                }

                using var beat = await SendAsync(HttpMethod.Put, SessionUrl, info, ct).ConfigureAwait(false);
                if (beat.IsSuccessStatusCode)
                {
                    if (_lastFailed) Log("session directory reachable again");
                    _lastFailed = false;
                    if (info.Players != _lastPlayers)
                    {
                        _lastPlayers = info.Players;
                        Log($"session occupancy: {info.Players}/{info.MaxPlayers}");
                    }
                    return true;
                }
                if (beat.StatusCode == HttpStatusCode.NotFound)
                {
                    Log("session is not in the directory (restart or ttl) — registering again");
                    _missing = true;
                    return false;
                }
                Log($"session heartbeat failed: HTTP {(int)beat.StatusCode}");
                _lastFailed = true;
                return true; // keep trying PUT; the room is still running
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception e)
            {
                if (!_lastFailed) Log($"session directory unreachable ({e.GetType().Name}: {e.Message}) — retrying");
                _lastFailed = true;
                return known; // a failed PUT stays known; a failed POST retries POST
            }
        }

        async Task UnregisterAsync()
        {
            try
            {
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                using var response = await SendAsync(HttpMethod.Delete, SessionUrl, null, timeout.Token).ConfigureAwait(false);
                if (!response.IsSuccessStatusCode && response.StatusCode != HttpStatusCode.NotFound)
                    Log($"session delete failed: HTTP {(int)response.StatusCode}");
            }
            catch (Exception e)
            {
                Log($"session delete failed: {e.GetType().Name}: {e.Message}");
            }
        }

        SessionInfo BuildInfo()
        {
            int players = _players();
            if (players < 0) players = 0;
            if (players > _template.MaxPlayers) players = _template.MaxPlayers;
            var info = _template.Clone();
            info.Players = players;
            info.Version = SessionContract.Version;
            return info;
        }

        async Task<HttpResponseMessage> SendAsync(HttpMethod method, string url, SessionInfo body, CancellationToken ct)
        {
            using var request = new HttpRequestMessage(method, url);
            request.Headers.TryAddWithoutValidation(SessionContract.TokenHeader, _token);
            if (body != null)
            {
                string json = JsonSerializer.Serialize(body, Json);
                request.Content = new StringContent(json, Encoding.UTF8, "application/json");
                request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json") { CharSet = "utf-8" };
            }
            return await _http.SendAsync(request, HttpCompletionOption.ResponseContentRead, ct).ConfigureAwait(false);
        }

        void Log(string line) => _log(line);

        public void Dispose()
        {
            if (_stop != null && !_stopped)
            {
                try { StopAsync().Wait(TimeSpan.FromMilliseconds(1500)); } catch { }
            }
            if (_ownsHttp) _http.Dispose();
            _stop?.Dispose();
        }
    }
}
