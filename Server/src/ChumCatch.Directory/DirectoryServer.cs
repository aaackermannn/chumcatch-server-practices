using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using ChumCatch.Net.Sessions;

namespace ChumCatch.Directory
{
    /// <summary>
    /// The session directory of practice 7: a small HTTP/JSON service over TCP (its own minimal HTTP/1.1
    /// handling on a TcpListener, so it needs no extra framework and works on a tiny VPS). Dedicated servers
    /// publish one session (POST), renew its occupancy (PUT heartbeat) and remove it when they stop (DELETE);
    /// clients search (GET /sessions) and resolve the connect string of the chosen one (GET /sessions/{id}).
    /// Writes need the shared token in X-Session-Token; reads are open because they carry only room metadata
    /// (no secret, no player data). The game traffic itself stays on the encrypted UDP room.
    /// </summary>
    public sealed class DirectoryServer : IDisposable
    {
        const int MaxHeaderBytes = 16384;
        const int MaxBodyBytes = 8192;
        const int ClientTimeoutMs = 5000;
        static readonly JsonSerializerOptions Json = new JsonSerializerOptions
        {
            IncludeFields = true,
            PropertyNameCaseInsensitive = true,
            WriteIndented = false,
        };

        readonly IPAddress _bind;
        readonly TcpListener _listener;
        readonly SessionStore _store;
        readonly byte[] _token;
        readonly Action<string> _log;
        readonly CancellationTokenSource _stop = new CancellationTokenSource();
        Task _acceptTask, _cleanupTask;
        volatile bool _started;
        bool _disposed;

        public SessionStore Store => _store;
        public int Port { get; private set; }
        public string Prefix { get; }

        /// <summary>host: "+" or "0.0.0.0" binds every IPv4 interface; an address binds just that one.</summary>
        public DirectoryServer(string host, int port, string token, long ttlMs, Func<long> nowMs, Action<string> log = null)
        {
            if (string.IsNullOrEmpty(host)) throw new ArgumentException("host expected", nameof(host));
            if (port < 0 || port > 65535) throw new ArgumentOutOfRangeException(nameof(port));
            if (string.IsNullOrEmpty(token)) throw new ArgumentException("a write token is required", nameof(token));
            if (host == "+" || host == "*" || host == "0.0.0.0") _bind = IPAddress.Any;
            else if (IPAddress.TryParse(host, out var ip)) _bind = ip;
            else throw new ArgumentException("bind host must be an IPv4 address, + or *", nameof(host));
            Port = port;
            _token = Encoding.UTF8.GetBytes(token);
            _log = log ?? (_ => { });
            _store = new SessionStore(nowMs ?? throw new ArgumentNullException(nameof(nowMs)), ttlMs);
            Prefix = $"http://{host}:{port}/";
            _listener = new TcpListener(_bind, port);
        }

        public void Start()
        {
            if (_started) throw new InvalidOperationException("already started");
            _listener.Start();
            Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
            _started = true;
            _acceptTask = Task.Run(AcceptLoop);
            _cleanupTask = Task.Run(CleanupLoop);
            _log($"directory listening on {Prefix.Replace(":0/", ":" + Port + "/")} bound {_bind}, session ttl {_store.TtlMs / 1000.0:0.#} s");
        }

        async Task AcceptLoop()
        {
            while (!_stop.IsCancellationRequested)
            {
                TcpClient client;
                try
                {
                    client = await _listener.AcceptTcpClientAsync(_stop.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) { break; }
                catch (ObjectDisposedException) { break; }
                catch (SocketException) when (_stop.IsCancellationRequested) { break; }
                catch (Exception e)
                {
                    if (_stop.IsCancellationRequested) break;
                    _log($"accept error: {e.Message}");
                    continue;
                }
                _ = Task.Run(() => HandleClient(client));
            }
        }

        async Task CleanupLoop()
        {
            int period = (int)Math.Max(250, Math.Min(5000, _store.TtlMs / 3));
            while (!_stop.IsCancellationRequested)
            {
                try { await Task.Delay(period, _stop.Token).ConfigureAwait(false); }
                catch (OperationCanceledException) { break; }
                try
                {
                    int removed = _store.Sweep();
                    if (removed > 0) _log($"ttl: removed {removed} expired session(s), {_store.Count} active");
                }
                catch (Exception e)
                {
                    _log($"cleanup error: {e.Message}");
                }
            }
        }

        sealed class HttpRequest
        {
            public string Method;
            public string Target;
            public string Path;
            public string Query;
            public readonly Dictionary<string, string> Headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            public byte[] Body = Array.Empty<byte>();
            public bool TooLarge;

            public string Header(string name) => Headers.TryGetValue(name, out string value) ? value : null;
        }

        async Task HandleClient(TcpClient client)
        {
            using (client)
            {
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token);
                timeout.CancelAfter(ClientTimeoutMs);
                var started = Environment.TickCount;
                string method = "?", target = "";
                int status = 500;
                NetworkStream stream = null;
                try
                {
                    client.NoDelay = true;
                    stream = client.GetStream();
                    var parsed = await ReadRequest(stream, timeout.Token).ConfigureAwait(false);
                    if (parsed == null)
                    {
                        status = 400;
                        await WriteResponse(stream, 400, Error("bad_request"), timeout.Token).ConfigureAwait(false);
                        return;
                    }
                    method = parsed.Method;
                    target = parsed.Target;
                    if (parsed.TooLarge)
                    {
                        status = 413;
                        await WriteResponse(stream, 413, Error("body_too_large"), timeout.Token).ConfigureAwait(false);
                        return;
                    }
                    var (code, responseBody) = await Route(parsed).ConfigureAwait(false);
                    status = code;
                    await WriteResponse(stream, code, responseBody, timeout.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (_stop.IsCancellationRequested)
                {
                    return;
                }
                catch (OperationCanceledException)
                {
                    status = 408;
                    _log($"{method} {target} timed out after {Environment.TickCount - started} ms");
                    return;
                }
                catch (Exception e) when (e is IOException || e is SocketException)
                {
                    if (!_stop.IsCancellationRequested) _log($"{method} {target} connection error: {e.Message}");
                    return;
                }
                catch (Exception e)
                {
                    status = 500;
                    _log($"{method} {target} failed: {e.GetType().Name}: {e.Message}");
                    try { if (stream != null) await WriteResponse(stream, 500, Error("internal_error"), timeout.Token).ConfigureAwait(false); } catch { }
                }
                finally
                {
                    int ms = Environment.TickCount - started;
                    _log($"{method} {target} -> {status} ({ms} ms)");
                }
            }
        }

        async Task<HttpRequest> ReadRequest(NetworkStream stream, CancellationToken ct)
        {
            byte[] buffer = new byte[MaxHeaderBytes];
            int total = 0, headerEnd = -1;
            while (headerEnd < 0)
            {
                if (total >= buffer.Length) return null;
                int n = await stream.ReadAsync(buffer, total, buffer.Length - total, ct).ConfigureAwait(false);
                if (n <= 0) return null;
                total += n;
                for (int i = Math.Max(0, total - n - 3); i <= total - 4; i++)
                {
                    if (buffer[i] == 13 && buffer[i + 1] == 10 && buffer[i + 2] == 13 && buffer[i + 3] == 10)
                    {
                        headerEnd = i;
                        break;
                    }
                }
            }
            string head = Encoding.ASCII.GetString(buffer, 0, headerEnd);
            string[] lines = head.Split(new[] { "\r\n" }, StringSplitOptions.None);
            if (lines.Length == 0) return null;
            string[] first = lines[0].Split(' ');
            if (first.Length != 3 || !first[2].StartsWith("HTTP/1.", StringComparison.Ordinal)) return null;

            var req = new HttpRequest { Method = first[0], Target = first[1] };
            int q = req.Target.IndexOf('?');
            req.Path = q < 0 ? req.Target : req.Target.Substring(0, q);
            req.Query = q < 0 ? "" : req.Target.Substring(q + 1);
            for (int i = 1; i < lines.Length; i++)
            {
                int colon = lines[i].IndexOf(':');
                if (colon <= 0) continue;
                req.Headers[lines[i].Substring(0, colon).Trim()] = lines[i].Substring(colon + 1).Trim();
            }
            if (!int.TryParse(req.Header("Content-Length"), out int length)) length = 0;
            if (length < 0) return null;
            if (length > MaxBodyBytes)
            {
                req.TooLarge = true;
                return req;
            }
            int bodyStart = headerEnd + 4;
            int have = total - bodyStart;
            byte[] body = new byte[length];
            int copied = Math.Min(have, length);
            if (copied > 0) Buffer.BlockCopy(buffer, bodyStart, body, 0, copied);
            while (copied < length)
            {
                int n = await stream.ReadAsync(body, copied, length - copied, ct).ConfigureAwait(false);
                if (n <= 0) return null;
                copied += n;
            }
            req.Body = body;
            return req;
        }

        async Task WriteResponse(NetworkStream stream, int status, string body, CancellationToken ct)
        {
            if (stream == null) return;
            byte[] payload = body == null ? Array.Empty<byte>() : Encoding.UTF8.GetBytes(body);
            string reason = status switch
            {
                200 => "OK",
                201 => "Created",
                204 => "No Content",
                400 => "Bad Request",
                401 => "Unauthorized",
                404 => "Not Found",
                405 => "Method Not Allowed",
                408 => "Request Timeout",
                413 => "Payload Too Large",
                500 => "Internal Server Error",
                _ => "Status",
            };
            string header = $"HTTP/1.1 {status} {reason}\r\n" +
                            (status == 204 ? "" : "Content-Type: application/json; charset=utf-8\r\n") +
                            $"Content-Length: {payload.Length}\r\n" +
                            "Cache-Control: no-store\r\n" +
                            "Connection: close\r\n\r\n";
            byte[] headerBytes = Encoding.ASCII.GetBytes(header);
            await stream.WriteAsync(headerBytes, 0, headerBytes.Length, ct).ConfigureAwait(false);
            if (payload.Length > 0) await stream.WriteAsync(payload, 0, payload.Length, ct).ConfigureAwait(false);
            await stream.FlushAsync(ct).ConfigureAwait(false);
        }

        Task<(int status, string body)> Route(HttpRequest request)
        {
            string path = request.Path ?? "/";
            string method = request.Method ?? "";
            if (path == "/health")
            {
                if (method != "GET") return Task.FromResult((405, Error("method_not_allowed")));
                return Task.FromResult((200, JsonSerializer.Serialize(new Health { Status = "ok", Sessions = _store.Count }, Json)));
            }
            if (path == "/sessions")
            {
                if (method == "GET") return Task.FromResult(Search(request.Query));
                if (method == "POST") return Task.FromResult(Register(request));
                return Task.FromResult((405, Error("method_not_allowed")));
            }
            const string itemPrefix = "/sessions/";
            if (path.StartsWith(itemPrefix, StringComparison.Ordinal) && path.Length > itemPrefix.Length)
            {
                string id = Uri.UnescapeDataString(path.Substring(itemPrefix.Length));
                if (id.IndexOf('/') >= 0) return Task.FromResult((404, Error("not_found")));
                switch (method)
                {
                    case "GET":
                        if (!SessionStore.TryValidateId(id)) return Task.FromResult((404, Error("not_found")));
                        var found = _store.Get(id);
                        return Task.FromResult(found == null ? (404, Error("not_found")) : (200, JsonSerializer.Serialize(found, Json)));
                    case "PUT":
                        return Task.FromResult(Heartbeat(request, id));
                    case "DELETE":
                        if (!Authorized(request)) return Task.FromResult((401, Error("unauthorized")));
                        if (!SessionStore.TryValidateId(id)) return Task.FromResult((404, Error("not_found")));
                        return Task.FromResult(_store.Remove(id) ? (204, (string)null) : (404, Error("not_found")));
                    default:
                        return Task.FromResult((405, Error("method_not_allowed")));
                }
            }
            return Task.FromResult((404, Error("not_found")));
        }

        (int status, string body) Search(string query)
        {
            var filter = new SessionFilter { ProjectTag = "", BuildId = "", MapName = "", GameMode = "", IncludeFull = true };
            var form = ParseQuery(query);
            if (form.TryGetValue("projectTag", out string v)) filter.ProjectTag = v;
            if (form.TryGetValue("buildId", out v)) filter.BuildId = v;
            if (form.TryGetValue("mapName", out v)) filter.MapName = v;
            if (form.TryGetValue("gameMode", out v)) filter.GameMode = v;
            if (form.TryGetValue("includeFull", out v))
            {
                if (v == "1" || string.Equals(v, "true", StringComparison.OrdinalIgnoreCase)) filter.IncludeFull = true;
                else if (v == "0" || string.Equals(v, "false", StringComparison.OrdinalIgnoreCase)) filter.IncludeFull = false;
                else return (400, Error("invalid_include_full"));
            }
            var list = new SessionList { Sessions = _store.Search(filter) };
            return (200, JsonSerializer.Serialize(list, Json));
        }

        (int status, string body) Register(HttpRequest request)
        {
            if (!Authorized(request)) return (401, Error("unauthorized"));
            var (session, error) = ReadSession(request);
            if (session == null) return (400, Error(error));
            try
            {
                var stored = _store.Upsert(session, out bool created);
                return (created ? 201 : 200, JsonSerializer.Serialize(stored, Json));
            }
            catch (ArgumentException e)
            {
                return (400, Error(e.Message));
            }
        }

        (int status, string body) Heartbeat(HttpRequest request, string id)
        {
            if (!Authorized(request)) return (401, Error("unauthorized"));
            var (session, error) = ReadSession(request);
            if (session == null) return (400, Error(error));
            if (session.Id != id) return (400, Error("id_mismatch"));
            try
            {
                var stored = _store.Heartbeat(id, session);
                return stored == null ? (404, Error("not_found")) : (200, JsonSerializer.Serialize(stored, Json));
            }
            catch (ArgumentException e)
            {
                return (400, Error(e.Message));
            }
        }

        static (SessionInfo session, string error) ReadSession(HttpRequest request)
        {
            if (request.Body == null || request.Body.Length == 0) return (null, "empty_body");
            try
            {
                var session = JsonSerializer.Deserialize<SessionInfo>(request.Body, Json);
                return session == null ? (null, "empty_body") : (session, null);
            }
            catch (JsonException e)
            {
                return (null, "invalid_json: " + e.Message);
            }
        }

        bool Authorized(HttpRequest request)
        {
            string header = request.Header(SessionContract.TokenHeader);
            if (string.IsNullOrEmpty(header)) return false;
            byte[] got = Encoding.UTF8.GetBytes(header);
            return got.Length == _token.Length && CryptographicOperations.FixedTimeEquals(got, _token);
        }

        static Dictionary<string, string> ParseQuery(string query)
        {
            var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            if (string.IsNullOrEmpty(query)) return map;
            if (query[0] == '?') query = query.Substring(1);
            foreach (string pair in query.Split('&', StringSplitOptions.RemoveEmptyEntries))
            {
                int eq = pair.IndexOf('=');
                string key = eq < 0 ? pair : pair.Substring(0, eq);
                string value = eq < 0 ? "" : pair.Substring(eq + 1);
                map[Uri.UnescapeDataString(key.Replace('+', ' '))] = Uri.UnescapeDataString(value.Replace('+', ' '));
            }
            return map;
        }

        static string Error(string message) => JsonSerializer.Serialize(new ErrorBody { Error = message }, Json);

        public void Stop()
        {
            if (!_started) return;
            _stop.Cancel();
            try { _listener.Stop(); } catch { }
            try { _acceptTask?.Wait(2000); } catch { }
            try { _cleanupTask?.Wait(2000); } catch { }
            _started = false;
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            _stop.Cancel();
            try { _listener.Stop(); } catch { }
            _stop.Dispose();
        }

        sealed class Health
        {
            public string Status;
            public int Sessions;
        }

        sealed class ErrorBody
        {
            public string Error;
        }
    }
}
