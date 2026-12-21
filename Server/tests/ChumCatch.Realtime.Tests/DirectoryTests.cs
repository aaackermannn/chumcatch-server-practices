using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using ChumCatch.Directory;
using ChumCatch.Net.Sessions;
using ChumCatch.Realtime.Sessions;
using NUnit.Framework;

namespace ChumCatch.Directory.Tests
{
    /// <summary>
    /// Practice 7 without phones: the directory store, its HTTP contract and the real-time server's publisher
    /// (register, heartbeat with occupancy, re-register after a directory restart, remove on a clean stop).
    /// </summary>
    public sealed class DirectoryTests
    {
        static readonly JsonSerializerOptions Json = new JsonSerializerOptions { IncludeFields = true };
        const string Token = "test-directory-token";

        static SessionInfo Session(string id = "room-1", int players = 0, int max = 4, string map = "World", string mode = "Explore")
        {
            return new SessionInfo
            {
                Id = id,
                Name = "Chum Catch test room",
                ProjectTag = SessionContract.ProjectTag,
                BuildId = SessionContract.BuildId,
                MapName = map,
                GameMode = mode,
                MaxPlayers = max,
                Players = players,
                Host = "203.0.113.10",
                Port = 9000,
                ServerKey = new string('a', 64),
                Version = SessionContract.Version,
            };
        }

        static int FreePort()
        {
            var l = new TcpListener(IPAddress.Loopback, 0);
            l.Start();
            int port = ((IPEndPoint)l.LocalEndpoint).Port;
            l.Stop();
            return port;
        }

        static DirectoryServer StartDirectory(int port, Func<long> now, long ttlMs, List<string> log = null)
        {
            var server = new DirectoryServer("127.0.0.1", port, Token, ttlMs, now, log == null ? null : new Action<string>(log.Add));
            server.Start();
            return server;
        }

        static async Task WaitUntil(Func<bool> condition, int timeoutMs = 3000)
        {
            int start = Environment.TickCount;
            while (!condition())
            {
                if (Environment.TickCount - start > timeoutMs) Assert.Fail("condition was not met in time");
                await Task.Delay(15);
            }
        }

        static StringContent JsonBody(object value)
        {
            return new StringContent(JsonSerializer.Serialize(value, Json), Encoding.UTF8, "application/json");
        }

        static HttpRequestMessage Write(HttpMethod method, string url, object body = null, string token = Token)
        {
            var request = new HttpRequestMessage(method, url);
            if (token != null) request.Headers.TryAddWithoutValidation(SessionContract.TokenHeader, token);
            if (body != null) request.Content = JsonBody(body);
            return request;
        }

        [Test]
        public void Store_registers_renews_and_expires_by_ttl()
        {
            long now = 1000;
            var store = new SessionStore(() => now, 15000);
            var stored = store.Upsert(Session(), out bool created);
            Assert.IsTrue(created);
            Assert.AreEqual(1000, stored.UpdatedAtMs);
            Assert.AreEqual(16000, stored.ExpiresAtMs);

            now = 5000;
            var renewed = store.Heartbeat("room-1", Session(players: 2));
            Assert.IsNotNull(renewed);
            Assert.AreEqual(2, renewed.Players);
            Assert.AreEqual(5000, renewed.UpdatedAtMs);
            Assert.AreEqual(20000, renewed.ExpiresAtMs);

            now = 19999;
            Assert.IsNotNull(store.Get("room-1"));
            now = 20000;
            Assert.IsNull(store.Get("room-1"));
            Assert.AreEqual(0, store.Count);
            Assert.IsNull(store.Heartbeat("room-1", Session()));
        }

        [Test]
        public void Store_filters_by_metadata_and_fullness()
        {
            long now = 0;
            var store = new SessionStore(() => now, 15000);
            store.Upsert(Session("a", players: 1, max: 4, map: "World", mode: "Explore"), out _);
            store.Upsert(Session("b", players: 4, max: 4, map: "World", mode: "Explore"), out _);
            store.Upsert(Session("c", players: 1, max: 4, map: "Crater", mode: "Battle"), out _);

            Assert.AreEqual(3, store.Search(new SessionFilter { ProjectTag = "chumcatch" }).Length);
            Assert.AreEqual(1, store.Search(new SessionFilter { MapName = "World", GameMode = "Explore", IncludeFull = false }).Length);
            Assert.AreEqual(1, store.Search(new SessionFilter { MapName = "Crater", GameMode = "Battle" }).Length);
            Assert.AreEqual(2, store.Search(new SessionFilter { MapName = "World", IncludeFull = true }).Length);
            Assert.AreEqual(0, store.Search(new SessionFilter { BuildId = "other" }).Length);
            Assert.AreEqual(2, store.Search(new SessionFilter { IncludeFull = false }).Length);
        }

        [Test]
        public void Store_refuses_invalid_records()
        {
            var store = new SessionStore(() => 0, 15000);
            Assert.Throws<ArgumentException>(() => store.Upsert(null, out _));
            Assert.Throws<ArgumentException>(() => store.Upsert(With(s => s.Id = "bad id"), out _));
            Assert.Throws<ArgumentException>(() => store.Upsert(With(s => s.Name = " "), out _));
            Assert.Throws<ArgumentException>(() => store.Upsert(With(s => s.MaxPlayers = 0), out _));
            Assert.Throws<ArgumentException>(() => store.Upsert(With(s => { s.Players = 5; s.MaxPlayers = 4; }), out _));
            Assert.Throws<ArgumentException>(() => store.Upsert(With(s => s.Host = "bad host"), out _));
            Assert.Throws<ArgumentException>(() => store.Upsert(With(s => s.Port = 0), out _));
            Assert.Throws<ArgumentException>(() => store.Upsert(With(s => s.ServerKey = "xyz"), out _));
            Assert.Throws<ArgumentException>(() => store.Upsert(With(s => s.MapName = ""), out _));
        }

        static SessionInfo With(Action<SessionInfo> change)
        {
            var s = Session();
            change(s);
            return s;
        }

        [Test]
        public async Task Http_directory_serves_search_and_protects_writes()
        {
            int port = FreePort();
            long now = 1000;
            var log = new List<string>();
            using var directory = StartDirectory(port, () => now, 15000, log);
            using var http = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{port}/") };

            var health = await http.GetAsync("health");
            Assert.AreEqual(HttpStatusCode.OK, health.StatusCode);
            StringAssert.Contains("\"Sessions\":0", await health.Content.ReadAsStringAsync());

            var noToken = await http.SendAsync(Write(HttpMethod.Post, "sessions", Session(), token: null));
            Assert.AreEqual(HttpStatusCode.Unauthorized, noToken.StatusCode);
            var wrongToken = await http.SendAsync(Write(HttpMethod.Post, "sessions", Session(), token: "wrong"));
            Assert.AreEqual(HttpStatusCode.Unauthorized, wrongToken.StatusCode);

            var created = await http.SendAsync(Write(HttpMethod.Post, "sessions", Session()));
            Assert.AreEqual(HttpStatusCode.Created, created.StatusCode);
            var createdBody = JsonSerializer.Deserialize<SessionInfo>(await created.Content.ReadAsStringAsync(), Json);
            Assert.AreEqual("room-1", createdBody.Id);
            Assert.AreEqual(1000, createdBody.UpdatedAtMs);
            Assert.AreEqual(16000, createdBody.ExpiresAtMs);

            var again = await http.SendAsync(Write(HttpMethod.Post, "sessions", Session(players: 1)));
            Assert.AreEqual(HttpStatusCode.OK, again.StatusCode);

            var list = JsonSerializer.Deserialize<SessionList>(
                await http.GetStringAsync("sessions?projectTag=ChumCatch&buildId=pr7-1&mapName=World&gameMode=Explore&includeFull=1"), Json);
            Assert.AreEqual(1, list.Sessions.Length);
            Assert.AreEqual("Chum Catch test room", list.Sessions[0].Name);
            Assert.AreEqual(1, list.Sessions[0].Players);
            Assert.AreEqual(4, list.Sessions[0].MaxPlayers);
            Assert.AreEqual("203.0.113.10:9000", list.Sessions[0].ConnectString());

            var filtered = JsonSerializer.Deserialize<SessionList>(await http.GetStringAsync("sessions?mapName=Other"), Json);
            Assert.AreEqual(0, filtered.Sessions.Length);

            now = 5000;
            var beat = await http.SendAsync(Write(HttpMethod.Put, "sessions/room-1", Session(players: 2)));
            Assert.AreEqual(HttpStatusCode.OK, beat.StatusCode);
            var beatBody = JsonSerializer.Deserialize<SessionInfo>(await beat.Content.ReadAsStringAsync(), Json);
            Assert.AreEqual(2, beatBody.Players);
            Assert.AreEqual(20000, beatBody.ExpiresAtMs);

            var single = JsonSerializer.Deserialize<SessionInfo>(await http.GetStringAsync("sessions/room-1"), Json);
            Assert.AreEqual(2, single.Players);
            Assert.AreEqual("World", single.MapName);

            Assert.AreEqual(HttpStatusCode.NotFound, (await http.GetAsync("sessions/missing")).StatusCode);
            Assert.AreEqual(HttpStatusCode.NotFound, (await http.SendAsync(Write(HttpMethod.Put, "sessions/missing", Session("missing")))).StatusCode);
            Assert.AreEqual(HttpStatusCode.NotFound, (await http.GetAsync("unknown")).StatusCode);

            var badJson = new StringContent("{", Encoding.UTF8, "application/json");
            var badRequest = new HttpRequestMessage(HttpMethod.Post, "sessions") { Content = badJson };
            badRequest.Headers.TryAddWithoutValidation(SessionContract.TokenHeader, Token);
            Assert.AreEqual(HttpStatusCode.BadRequest, (await http.SendAsync(badRequest)).StatusCode);

            var mismatch = await http.SendAsync(Write(HttpMethod.Put, "sessions/room-1", Session("other")));
            Assert.AreEqual(HttpStatusCode.BadRequest, mismatch.StatusCode);

            var methodNotAllowed = await http.SendAsync(new HttpRequestMessage(HttpMethod.Patch, "sessions"));
            Assert.AreEqual(HttpStatusCode.MethodNotAllowed, methodNotAllowed.StatusCode);

            var deleteNoToken = await http.SendAsync(Write(HttpMethod.Delete, "sessions/room-1", token: null));
            Assert.AreEqual(HttpStatusCode.Unauthorized, deleteNoToken.StatusCode);
            var deleted = await http.SendAsync(Write(HttpMethod.Delete, "sessions/room-1"));
            Assert.AreEqual(HttpStatusCode.NoContent, deleted.StatusCode);
            Assert.AreEqual(HttpStatusCode.NotFound, (await http.GetAsync("sessions/room-1")).StatusCode);
            Assert.AreEqual(HttpStatusCode.NotFound, (await http.SendAsync(Write(HttpMethod.Delete, "sessions/room-1"))).StatusCode);
            Assert.IsTrue(log.Exists(l => l.Contains("POST /sessions -> 201")));
            Assert.IsTrue(log.Exists(l => l.Contains("DELETE /sessions/room-1 -> 204")));
        }

        [Test]
        public async Task Http_directory_drops_a_session_after_its_ttl()
        {
            int port = FreePort();
            long now = 1000;
            using var directory = StartDirectory(port, () => now, 15000);
            using var http = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{port}/") };
            Assert.AreEqual(HttpStatusCode.Created, (await http.SendAsync(Write(HttpMethod.Post, "sessions", Session()))).StatusCode);

            now = 16000;
            Assert.AreEqual(HttpStatusCode.NotFound, (await http.GetAsync("sessions/room-1")).StatusCode);
            var list = JsonSerializer.Deserialize<SessionList>(await http.GetStringAsync("sessions"), Json);
            Assert.AreEqual(0, list.Sessions.Length);
        }

        [Test]
        public async Task Publisher_registers_renews_occupancy_and_removes_on_stop()
        {
            int port = FreePort();
            var log = new List<string>();
            using var directory = StartDirectory(port, () => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), 15000, log);
            int players = 0;
            var template = Session();
            template.UpdatedAtMs = template.ExpiresAtMs = 123; // ignored: the directory sets its own times
            using var publisher = new SessionPublisher($"http://127.0.0.1:{port}/", Token, template, () => players,
                heartbeatMs: 80, log: log.Add);
            publisher.Start();
            await WaitUntil(() => directory.Store.Get("room-1") != null);
            var stored = directory.Store.Get("room-1");
            Assert.AreEqual(0, stored.Players);
            Assert.AreEqual(4, stored.MaxPlayers);
            Assert.AreEqual("203.0.113.10:9000", stored.ConnectString());
            Assert.AreEqual(new string('a', 64), stored.ServerKey);

            players = 2;
            await WaitUntil(() => directory.Store.Get("room-1")?.Players == 2);
            Assert.IsTrue(log.Exists(l => l.Contains("session registered")));
            Assert.IsTrue(log.Exists(l => l.Contains("session occupancy: 2/4")));

            await publisher.StopAsync();
            Assert.IsNull(directory.Store.Get("room-1"));
        }

        [Test]
        public async Task Publisher_reregisters_after_the_directory_restarts()
        {
            int port = FreePort();
            var log = new List<string>();
            var template = Session("restart-room");
            var first = StartDirectory(port, () => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), 15000);
            using var publisher = new SessionPublisher($"http://127.0.0.1:{port}", Token, template, () => 1,
                heartbeatMs: 80, log: log.Add);
            publisher.Start();
            await WaitUntil(() => first.Store.Get("restart-room") != null);

            first.Stop();
            first.Dispose();
            var second = StartDirectory(port, () => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), 15000);
            try
            {
                await WaitUntil(() => second.Store.Get("restart-room") != null, 4000);
                Assert.IsTrue(log.Exists(l => l.Contains("registering again")));
                Assert.AreEqual(1, second.Store.Get("restart-room").Players);
            }
            finally
            {
                await publisher.StopAsync();
                second.Stop();
                second.Dispose();
            }
        }

        [Test]
        public async Task Publisher_keeps_retrying_while_the_directory_is_down_and_publishes_when_it_starts()
        {
            int port = FreePort();
            var log = new List<string>();
            using var publisher = new SessionPublisher($"http://127.0.0.1:{port}", Token, Session("late-room"), () => 0,
                heartbeatMs: 80, log: log.Add);
            publisher.Start();
            await WaitUntil(() => log.Exists(l => l.Contains("session directory unreachable")), 3000);

            var directory = StartDirectory(port, () => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), 15000);
            try
            {
                await WaitUntil(() => directory.Store.Get("late-room") != null, 4000);
                await publisher.StopAsync();
                Assert.IsNull(directory.Store.Get("late-room"));
            }
            finally
            {
                directory.Stop();
                directory.Dispose();
            }
        }
    }
}
