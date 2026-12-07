using System;
using System.Collections.Generic;
using ChumCatch.Net;
using NUnit.Framework;

namespace ChumCatch.Realtime.Tests
{
    /// <summary>
    /// The real client against the real server over an in-memory network with emulated delay and loss, on a
    /// simulated clock (60 frames a second): the experiments of the course, as assertions.
    /// </summary>
    public sealed class ClientServerTests
    {
        double _now;
        LoopbackNetwork _net;
        RealtimeServer _server;
        LoopbackNetwork.Endpoint _serverEnd;
        readonly List<string> _log = new List<string>();

        sealed class TestClient
        {
            public NetClient Client;
            public NetEmulator Emulator;
            public readonly List<NetEvent> Events = new List<NetEvent>();
        }

        [SetUp]
        public void SetUp()
        {
            _now = 1000;
            _net = new LoopbackNetwork();
            _serverEnd = _net.Open(NetProtocol.DefaultPort);
            _log.Clear();
            _server = new RealtimeServer(_serverEnd, () => _now, new ServerOptions(), _log.Add);
        }

        /// <param name="encryption">
        /// The key exchange adds a round trip before HELLO. How many corrections a teleport causes depends on where in
        /// the server's send cycle it lands, so the counting tests of practice 4 keep their original timing.
        /// </param>
        TestClient Join(string name, int lagEachWayMs = 0, float lossPercent = 0, int variance = 0, bool encryption = true)
        {
            var settings = new NetEmulationSettings();
            settings.Set(lagEachWayMs, lagEachWayMs, variance, lossPercent, lossPercent);
            var emulator = new NetEmulator(_net.Open(), () => _now, settings, name.GetHashCode());
            var c = new TestClient { Emulator = emulator, Client = new NetClient(emulator, () => _now) };
            c.Client.Options.Encryption = encryption;
            c.Client.Event += c.Events.Add;
            c.Client.Connect(_serverEnd.Address, name, 55.752, 37.6135, SpawnMode.NearOthers);
            return c;
        }

        void Run(double seconds, params (TestClient c, Func<double, ControlInput> controls)[] clients)
        {
            double end = _now + seconds * 1000;
            while (_now < end)
            {
                _now += 1000.0 / 60;
                foreach (var (c, controls) in clients) c.Client.Update(controls(_now));
                _server.Update();
            }
        }

        static ControlInput North(double _) => new ControlInput { MoveZ = 1 };
        static ControlInput Idle(double _) => default;

        [Test]
        public void Two_players_see_each_other()
        {
            var a = Join("A");
            var b = Join("B");
            Run(2, (a, North), (b, Idle));
            Assert.That(a.Client.Status, Is.EqualTo(NetClientStatus.Connected));
            Assert.That(b.Client.Remotes.Count, Is.EqualTo(1));
            Assert.That(b.Client.Remotes[0].Name, Is.EqualTo("A"));
            Assert.That(b.Client.Remotes[0].Z, Is.EqualTo(a.Client.ServerSelf.Z).Within(1f), "B sees A where the server has A");
        }

        [Test]
        public void Prediction_under_lag_needs_no_corrections_when_nobody_cheats()
        {
            var a = Join("A", lagEachWayMs: 100);
            Run(1, (a, Idle));
            bool dashed = false;
            Run(6, (a, t =>
            {
                var c = new ControlInput { MoveX = (float)Math.Sin(t / 700), MoveZ = (float)Math.Cos(t / 700), Run = t % 3000 < 1500 };
                if (!dashed && t > 3000) { c.DashPressed = true; dashed = true; }
                return c;
            }));
            Run(6, (a, Idle));
            Assert.That(a.Client.Stats.Corrections, Is.EqualTo(0), "last " + a.Client.Stats.LastCorrectionM + " at " + a.Client.Stats.LastCorrectionAtMs + " now " + _now);
            Assert.That(a.Events.Exists(e => e.Kind == NetEventKind.DashAccepted), Is.True);
            Assert.That(CatcherMotor.Error(a.Client.PredictedSelf, a.Client.ServerSelf), Is.LessThan(0.01f));
            Assert.That(a.Client.Stats.RttSmoothedMs, Is.InRange(190f, 260f));
        }

        [Test]
        public void Without_prediction_the_reaction_waits_for_the_round_trip()
        {
            var a = Join("A", lagEachWayMs: 100);
            a.Client.Options.Prediction = false;
            Run(1, (a, Idle));
            Run(2, (a, North));
            Assert.That(a.Client.Stats.MoveReactionMs, Is.GreaterThan(200f), "the catcher only moves once the server answered");

            var b = Join("B", lagEachWayMs: 100);
            Run(1, (b, Idle));
            Run(2, (b, North));
            Assert.That(b.Client.Stats.MoveReactionMs, Is.EqualTo(0f), "with prediction it moves at once");
        }

        [Test]
        public void A_dash_the_server_refuses_is_corrected_on_the_client()
        {
            var a = Join("A", lagEachWayMs: 100);
            a.Client.Cheats.NoCooldown = true;
            Run(1, (a, Idle));
            int presses = 0;
            double next = _now + 200;
            Run(3, (a, t =>
            {
                var c = new ControlInput { MoveX = 1 };
                if (t >= next && presses < 2) { c.DashPressed = true; presses++; next = t + 600; }
                return c;
            }));
            Run(6, (a, Idle));
            Assert.That(a.Events.FindAll(e => e.Kind == NetEventKind.DashPredicted).Count, Is.EqualTo(2), "the client dashed both times");
            Assert.That(a.Events.Exists(e => e.Kind == NetEventKind.DashRejected && e.Verdict == DashVerdict.Cooldown), Is.True);
            Assert.That(a.Client.Stats.Corrections, Is.EqualTo(1), "only the refused dash is corrected");
            Assert.That(_log.Exists(l => l.Contains("DASH REJECTED")), Is.True);
            Assert.That(CatcherMotor.Error(a.Client.PredictedSelf, a.Client.ServerSelf), Is.LessThan(0.01f), "back on the server's result");
        }

        [Test]
        public void A_client_side_teleport_is_undone_by_the_server()
        {
            var a = Join("A", lagEachWayMs: 75);
            Run(1, (a, Idle));
            var before = a.Client.ServerSelf;
            a.Client.CheatTeleport(20, 0);
            Run(1, (a, Idle));
            Assert.That(a.Client.Stats.Corrections, Is.EqualTo(1));
            Assert.That(a.Client.SelfX, Is.EqualTo(before.X).Within(0.05f));
            Assert.That(_log.Exists(l => l.Contains("client claims")), Is.True, string.Join(" | ", _log));
        }

        [Test]
        public void A_sped_up_client_does_not_move_faster_on_the_server()
        {
            var honest = Join("Honest");
            var cheat = Join("Cheat");
            cheat.Client.Cheats.TimeScale = 1.5f;
            Run(1, (honest, Idle), (cheat, Idle));
            float h0 = honest.Client.ServerSelf.Z, c0 = cheat.Client.ServerSelf.Z;
            Run(5, (honest, North), (cheat, North));
            float honestRun = honest.Client.ServerSelf.Z - h0, cheatRun = cheat.Client.ServerSelf.Z - c0;
            Assert.That(cheatRun, Is.LessThanOrEqualTo(honestRun * 1.1f), "the server holds the speed hack to real time");
            Assert.That(cheat.Client.Stats.Corrections, Is.GreaterThan(0));
            Assert.That(_log.Exists(l => l.Contains("faster than real time")), Is.True);
        }

        [Test]
        public void An_honest_client_catches_up_after_the_server_stalls()
        {
            var a = Join("A", lagEachWayMs: 30);
            Run(2, (a, North));
            // The server freezes for a second (garbage collection, a busy host): the client's inputs pile up and
            // arrive at once, more than the half-second burst allows.
            double end = _now + 1000;
            while (_now < end)
            {
                _now += 1000.0 / 60;
                a.Client.Update(North(_now));
            }
            Run(0.5, (a, North));
            int backlog = a.Client.Stats.PendingInputs;
            Run(15, (a, North));
            Assert.That(backlog, Is.GreaterThan(12), "the stall left inputs waiting");
            Assert.That(a.Client.Stats.PendingInputs, Is.LessThanOrEqualTo(4), "the drift allowance drains the backlog");
            Assert.That(a.Client.Stats.Corrections, Is.EqualTo(0), "last " + a.Client.Stats.LastCorrectionM + " at " + a.Client.Stats.LastCorrectionAtMs + " now " + _now);
        }

        [Test]
        public void Switching_prediction_back_on_is_not_a_correction()
        {
            var a = Join("A", lagEachWayMs: 75);
            Run(1, (a, Idle));
            a.Client.Options.Prediction = false;
            Run(2, (a, North));
            a.Client.Options.Prediction = true;
            Run(2, (a, North));
            Assert.That(a.Client.Stats.Corrections, Is.EqualTo(0), "last " + a.Client.Stats.LastCorrectionM + " at " + a.Client.Stats.LastCorrectionAtMs + " now " + _now);
            Assert.That(a.Client.SelfZ, Is.GreaterThan(a.Client.ServerSelf.Z), "predicting ahead of the server again");
        }

        [Test]
        public void Lag_and_loss_still_converge_on_the_server_state()
        {
            var a = Join("A", lagEachWayMs: 90, lossPercent: 5, variance: 25);
            Run(1, (a, Idle));
            Run(6, (a, t => new ControlInput { MoveX = (float)Math.Cos(t / 900), MoveZ = (float)Math.Sin(t / 900), DashPressed = t % 2000 < 20 }));
            Run(8, (a, Idle));
            Assert.That(a.Client.Status, Is.EqualTo(NetClientStatus.Connected));
            Assert.That(CatcherMotor.Error(a.Client.PredictedSelf, a.Client.ServerSelf), Is.LessThan(0.05f));
            Assert.That(a.Client.Stats.LossPercent, Is.LessThan(20f));
        }

        [Test]
        public void Measured_loss_matches_the_emulated_loss()
        {
            var a = Join("A", lagEachWayMs: 150, lossPercent: 5, variance: 25);
            Run(6, (a, Idle));
            var readings = new List<float>();
            for (int i = 0; i < 24; i++)
            {
                Run(5, (a, Idle));
                readings.Add(a.Client.Stats.LossPercent);
            }
            float mean = 0;
            foreach (var r in readings) mean += r / readings.Count;
            Assert.That(mean, Is.InRange(3.5f, 6.5f), string.Join(" ", readings));
        }

        [Test]
        public void Without_replay_corrections_rubber_band()
        {
            var a = Join("A", lagEachWayMs: 100, encryption: false);
            a.Client.Options.Replay = false;
            Run(1, (a, Idle));
            a.Client.CheatTeleport(5, 0);
            Run(2, (a, North));
            Assert.That(a.Client.Stats.Corrections, Is.GreaterThan(5), "every state pulls the catcher back by a round trip");
        }

        [Test]
        public void Silent_clients_time_out()
        {
            var a = Join("A");
            Run(1, (a, Idle));
            Assert.That(_server.PlayerCount, Is.EqualTo(1));
            for (int i = 0; i < 11 * 60; i++)
            {
                _now += 1000.0 / 60;
                _server.Update();
            }
            Assert.That(_server.PlayerCount, Is.EqualTo(0));
        }
    }
}
