using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using ChumCatch.Net.Sessions;
using NUnit.Framework;

namespace ChumCatch.Net.Tests
{
    /// <summary>
    /// The session lifecycle of practice 7 without a network: states, errors, timeouts and stale answers.
    /// </summary>
    public sealed class SessionTests
    {
        sealed class FakeDirectory : ISessionDirectory
        {
            public Func<SessionFilter, CancellationToken, Task<SessionInfo[]>> Find;
            public Func<string, CancellationToken, Task<SessionInfo>> Get;
            public int FindCalls, GetCalls;

            public Task<SessionInfo[]> FindSessionsAsync(SessionFilter filter, CancellationToken cancellationToken)
            {
                FindCalls++;
                return Find != null ? Find(filter, cancellationToken) : Task.FromResult(Array.Empty<SessionInfo>());
            }

            public Task<SessionInfo> GetSessionAsync(string id, CancellationToken cancellationToken)
            {
                GetCalls++;
                return Get != null ? Get(id, cancellationToken) : Task.FromResult<SessionInfo>(null);
            }
        }

        static SessionInfo Session(string id = "room-1", int players = 1, int max = 4)
        {
            return new SessionInfo
            {
                Id = id,
                Name = "Chum Catch test room",
                ProjectTag = SessionContract.ProjectTag,
                BuildId = SessionContract.BuildId,
                MapName = SessionContract.MapName,
                GameMode = SessionContract.GameMode,
                MaxPlayers = max,
                Players = players,
                Host = "203.0.113.10",
                Port = 9000,
                ServerKey = new string('a', 64),
                Version = SessionContract.Version,
                UpdatedAtMs = 1000,
                ExpiresAtMs = 9000,
            };
        }

        static async Task WaitUntil(Func<bool> condition, int timeoutMs = 2000)
        {
            var start = Environment.TickCount;
            while (!condition())
            {
                if (Environment.TickCount - start > timeoutMs) Assert.Fail("condition was not met in time");
                await Task.Delay(5);
            }
        }

        [Test]
        public async Task Search_lists_sessions_with_metadata_and_fill()
        {
            var directory = new FakeDirectory
            {
                Find = (filter, ct) => Task.FromResult(new[]
                {
                    Session("a", 2, 4),
                    Session("b", 4, 4),
                }),
            };
            using var browser = new SessionBrowser(directory);
            await browser.SearchAsync(new SessionFilter { ProjectTag = "ChumCatch", BuildId = "pr7-1" });

            Assert.AreEqual(SessionState.ResultsReady, browser.State);
            Assert.AreEqual(SessionError.None, browser.Error);
            Assert.AreEqual(2, browser.Sessions.Count);
            Assert.AreEqual("Chum Catch test room", browser.Sessions[0].Name);
            Assert.AreEqual("World", browser.Sessions[0].MapName);
            Assert.AreEqual("Explore", browser.Sessions[0].GameMode);
            Assert.AreEqual(2, browser.Sessions[0].Players);
            Assert.AreEqual(4, browser.Sessions[0].MaxPlayers);
            Assert.IsFalse(browser.Sessions[0].IsFull());
            Assert.IsTrue(browser.Sessions[1].IsFull());
            Assert.AreEqual("203.0.113.10:9000", browser.Sessions[0].ConnectString());
        }

        [Test]
        public async Task Empty_search_stays_results_ready_with_no_rows()
        {
            var directory = new FakeDirectory { Find = (f, ct) => Task.FromResult(Array.Empty<SessionInfo>()) };
            using var browser = new SessionBrowser(directory);
            await browser.SearchAsync(new SessionFilter());
            Assert.AreEqual(SessionState.ResultsReady, browser.State);
            Assert.AreEqual(SessionError.None, browser.Error);
            Assert.AreEqual(0, browser.Sessions.Count);
        }

        [Test]
        public async Task Search_failure_reports_directory_unavailable()
        {
            var directory = new FakeDirectory
            {
                Find = (f, ct) => Task.FromException<SessionInfo[]>(new SessionException(SessionError.DirectoryUnavailable)),
            };
            using var browser = new SessionBrowser(directory);
            await browser.SearchAsync(new SessionFilter());
            Assert.AreEqual(SessionState.Error, browser.State);
            Assert.AreEqual(SessionError.DirectoryUnavailable, browser.Error);
        }

        [Test]
        public async Task Search_timeout_reports_error_and_late_result_is_ignored()
        {
            var pending = new TaskCompletionSource<SessionInfo[]>();
            var directory = new FakeDirectory { Find = (f, ct) => pending.Task };
            using var browser = new SessionBrowser(directory, timeoutMs: 40);
            await browser.SearchAsync(new SessionFilter());
            await WaitUntil(() => browser.State == SessionState.Error);
            Assert.AreEqual(SessionError.Timeout, browser.Error);

            pending.SetResult(new[] { Session() });
            await Task.Delay(30);
            Assert.AreEqual(SessionState.Error, browser.State);
            Assert.AreEqual(SessionError.Timeout, browser.Error);
            Assert.AreEqual(0, browser.Sessions.Count);
        }

        [Test]
        public async Task Repeated_search_while_pending_starts_one_request()
        {
            var pending = new TaskCompletionSource<SessionInfo[]>();
            var directory = new FakeDirectory { Find = (f, ct) => pending.Task };
            using var browser = new SessionBrowser(directory);
            var first = browser.SearchAsync(new SessionFilter());
            await browser.SearchAsync(new SessionFilter());
            Assert.AreEqual(1, directory.FindCalls);
            Assert.AreEqual(SessionState.Searching, browser.State);
            pending.SetResult(new[] { Session() });
            await first;
            Assert.AreEqual(SessionState.ResultsReady, browser.State);
            Assert.AreEqual(1, browser.Sessions.Count);
        }

        [Test]
        public async Task Join_of_a_full_session_is_refused_without_asking_the_directory()
        {
            var full = Session(players: 4, max: 4);
            var directory = new FakeDirectory();
            using var browser = new SessionBrowser(directory);
            Assert.IsFalse(await browser.JoinAsync(full));
            Assert.AreEqual(SessionState.Error, browser.State);
            Assert.AreEqual(SessionError.Full, browser.Error);
            Assert.AreEqual(0, directory.GetCalls);
        }

        [Test]
        public async Task Join_of_a_disappeared_session_reports_not_found()
        {
            var directory = new FakeDirectory { Get = (id, ct) => Task.FromResult<SessionInfo>(null) };
            using var browser = new SessionBrowser(directory);
            Assert.IsFalse(await browser.JoinAsync(Session()));
            Assert.AreEqual(SessionState.Error, browser.State);
            Assert.AreEqual(SessionError.NotFound, browser.Error);
        }

        [Test]
        public async Task Join_detects_a_session_that_became_full()
        {
            var directory = new FakeDirectory { Get = (id, ct) => Task.FromResult(Session(players: 4, max: 4)) };
            using var browser = new SessionBrowser(directory);
            Assert.IsFalse(await browser.JoinAsync(Session(players: 1, max: 4)));
            Assert.AreEqual(SessionState.Error, browser.State);
            Assert.AreEqual(SessionError.Full, browser.Error);
        }

        [Test]
        public async Task Join_refuses_a_session_without_a_valid_connect_string()
        {
            var broken = Session();
            broken.Host = "bad host";
            var directory = new FakeDirectory { Get = (id, ct) => Task.FromResult(broken) };
            using var browser = new SessionBrowser(directory);
            Assert.IsFalse(await browser.JoinAsync(Session()));
            Assert.AreEqual(SessionState.Error, browser.State);
            Assert.AreEqual(SessionError.BadConnect, browser.Error);

            broken = Session();
            broken.Port = 0;
            directory.Get = (id, ct) => Task.FromResult(broken);
            Assert.IsFalse(await browser.JoinAsync(Session()));
            Assert.AreEqual(SessionError.BadConnect, browser.Error);
        }

        [Test]
        public async Task Join_resolves_connect_string_and_connected_moves_to_ingame()
        {
            var chosen = Session();
            var fresh = Session();
            fresh.Players = 2;
            var directory = new FakeDirectory { Get = (id, ct) => Task.FromResult(fresh) };
            using var browser = new SessionBrowser(directory);
            Assert.IsTrue(await browser.JoinAsync(chosen));
            Assert.AreEqual(SessionState.Joining, browser.State);
            Assert.AreEqual("203.0.113.10:9000", browser.ConnectString);
            browser.Connected();
            Assert.AreEqual(SessionState.InGame, browser.State);
            Assert.AreEqual(SessionError.None, browser.Error);
        }

        [Test]
        public async Task Join_timeout_ignores_a_late_answer()
        {
            var pending = new TaskCompletionSource<SessionInfo>();
            var directory = new FakeDirectory { Get = (id, ct) => pending.Task };
            using var browser = new SessionBrowser(directory, timeoutMs: 40);
            Assert.IsFalse(await browser.JoinAsync(Session()));
            Assert.AreEqual(SessionState.Error, browser.State);
            Assert.AreEqual(SessionError.Timeout, browser.Error);

            pending.SetResult(Session());
            await Task.Delay(30);
            Assert.AreEqual(SessionState.Error, browser.State);
            Assert.AreEqual(SessionError.Timeout, browser.Error);
            Assert.IsNull(browser.ConnectString);
        }

        [Test]
        public async Task Repeated_join_while_pending_is_ignored()
        {
            var pending = new TaskCompletionSource<SessionInfo>();
            var directory = new FakeDirectory { Get = (id, ct) => pending.Task };
            using var browser = new SessionBrowser(directory);
            var first = browser.JoinAsync(Session());
            Assert.IsFalse(await browser.JoinAsync(Session()));
            Assert.AreEqual(1, directory.GetCalls);
            pending.SetResult(Session());
            Assert.IsTrue(await first);
            Assert.AreEqual(SessionState.Joining, browser.State);
        }

        [Test]
        public async Task Connect_failure_reports_error_and_search_works_again()
        {
            var directory = new FakeDirectory
            {
                Find = (f, ct) => Task.FromResult(new[] { Session() }),
                Get = (id, ct) => Task.FromResult(Session()),
            };
            using var browser = new SessionBrowser(directory);
            await browser.SearchAsync(new SessionFilter());
            Assert.IsTrue(await browser.JoinAsync(browser.Sessions[0]));
            browser.FailConnect();
            Assert.AreEqual(SessionState.Error, browser.State);
            Assert.AreEqual(SessionError.ConnectFailed, browser.Error);
            Assert.IsNull(browser.ConnectString);

            await browser.SearchAsync(new SessionFilter());
            Assert.AreEqual(SessionState.ResultsReady, browser.State);
            Assert.IsTrue(await browser.JoinAsync(browser.Sessions[0]));
            browser.Connected();
            Assert.AreEqual(SessionState.InGame, browser.State);
        }

        [Test]
        public async Task Lost_connection_moves_ingame_to_error_and_allows_rejoin()
        {
            var directory = new FakeDirectory
            {
                Find = (f, ct) => Task.FromResult(new[] { Session() }),
                Get = (id, ct) => Task.FromResult(Session()),
            };
            using var browser = new SessionBrowser(directory);
            await browser.SearchAsync(new SessionFilter());
            Assert.IsTrue(await browser.JoinAsync(browser.Sessions[0]));
            browser.Connected();
            browser.NotifyConnectionLost();
            Assert.AreEqual(SessionState.Error, browser.State);
            Assert.AreEqual(SessionError.ConnectionLost, browser.Error);

            await browser.SearchAsync(new SessionFilter());
            Assert.AreEqual(SessionState.ResultsReady, browser.State);
            Assert.IsTrue(await browser.JoinAsync(browser.Sessions[0]));
            Assert.AreEqual(SessionState.Joining, browser.State);
        }

        [Test]
        public async Task Leaving_clears_state_cancels_the_request_and_ignores_a_late_answer()
        {
            var pending = new TaskCompletionSource<SessionInfo[]>();
            bool cancelled = false;
            var directory = new FakeDirectory
            {
                Find = (f, ct) =>
                {
                    ct.Register(() => cancelled = true);
                    return pending.Task;
                },
            };
            using var browser = new SessionBrowser(directory);
            var search = browser.SearchAsync(new SessionFilter());
            await WaitUntil(() => directory.FindCalls == 1);
            browser.Leave();
            Assert.IsTrue(cancelled);
            Assert.AreEqual(SessionState.Idle, browser.State);
            Assert.AreEqual(0, browser.Sessions.Count);
            Assert.IsNull(browser.CurrentSession);

            pending.SetResult(new[] { Session() });
            await search;
            await Task.Delay(20);
            Assert.AreEqual(SessionState.Idle, browser.State);
            Assert.AreEqual(0, browser.Sessions.Count);
        }

        [Test]
        public async Task Dispose_cancels_a_pending_request_and_ignores_its_answer()
        {
            var pending = new TaskCompletionSource<SessionInfo[]>();
            var directory = new FakeDirectory { Find = (f, ct) => pending.Task };
            var browser = new SessionBrowser(directory);
            var search = browser.SearchAsync(new SessionFilter());
            await WaitUntil(() => directory.FindCalls == 1);
            browser.Dispose();
            pending.SetResult(new[] { Session() });
            await search;
            await Task.Delay(20);
            Assert.AreEqual(SessionState.Searching, browser.State);
        }

        [Test]
        public void Filter_query_string_carries_metadata_and_escapes_values()
        {
            var q = new SessionFilter
            {
                ProjectTag = "Chum Catch",
                BuildId = "pr7-1",
                MapName = "World",
                GameMode = "Explore",
                IncludeFull = false,
            }.ToQueryString();
            StringAssert.Contains("projectTag=Chum%20Catch", q);
            StringAssert.Contains("buildId=pr7-1", q);
            StringAssert.Contains("mapName=World", q);
            StringAssert.Contains("gameMode=Explore", q);
            StringAssert.Contains("includeFull=0", q);
        }
    }
}
