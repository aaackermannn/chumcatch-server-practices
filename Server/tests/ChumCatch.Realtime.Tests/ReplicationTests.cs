using System;
using System.Collections.Generic;
using ChumCatch.Net;
using ChumCatch.Realtime.Replication;
using NUnit.Framework;

namespace ChumCatch.Realtime.Tests
{
    /// <summary>
    /// Replication of the room's objects (practice 5): the encodings, the client's merge of late packets, and the
    /// real server against real clients over an emulated network with each set of optimisations.
    /// </summary>
    public sealed class ReplicationTests
    {
        double _now;
        LoopbackNetwork _net;
        RealtimeServer _server;
        LoopbackNetwork.Endpoint _serverEnd;

        [SetUp]
        public void SetUp()
        {
            _now = 1000;
            _net = new LoopbackNetwork();
            _serverEnd = _net.Open(NetProtocol.DefaultPort);
            _server = new RealtimeServer(_serverEnd, () => _now,
                new ServerOptions { OriginLat = 55.752, OriginLng = 37.6135 }, null);
        }

        NetClient Join(ReplicationFlags flags, int lagMs = 30, float loss = 0, int seed = 1, double north = 0)
        {
            var settings = new NetEmulationSettings();
            settings.Set(lagMs, lagMs, 0, loss, loss);
            var client = new NetClient(new NetEmulator(_net.Open(), () => _now, settings, seed), () => _now);
            client.Options.Replication = flags;
            client.Connect(_serverEnd.Address, "R" + seed, 55.752 + north / 111320.0, 37.6135, SpawnMode.Here);
            return client;
        }

        void Run(double seconds, params NetClient[] clients)
        {
            double end = _now + seconds * 1000;
            while (_now < end)
            {
                _now += 1000.0 / 60;
                foreach (var c in clients) c.Update(new ControlInput { ViewYaw = 0 });
                _server.Update();
            }
        }

        [Test]
        public void Quantized_updates_round_trip_within_one_step()
        {
            var w = new PacketWriter();
            var state = new EntityState { Kind = EntityKind.Chum, Species = 17, State = ChumMood.Run, Extra = 23, X = -312.347f, Z = 401.991f, Heading = 271.3f, Speed = 4.27f };
            foreach (bool quantized in new[] { false, true })
            {
                w.Begin(PacketType.World);
                WorldCodec.Write(w, new EntityUpdate { Id = 300, Fields = EntityFields.Everything, State = state }, quantized);
                int length = w.Finish(0);
                Assert.That(length - NetProtocol.HeaderSize, Is.EqualTo(WorldCodec.Size(EntityFields.Everything, quantized)));
                var r = new PacketReader().Reset(w.Buffer, NetProtocol.HeaderSize, length - NetProtocol.HeaderSize);
                var u = WorldCodec.Read(r, quantized);
                Assert.That(r.Failed, Is.False);
                Assert.That(u.Id, Is.EqualTo(300));
                Assert.That(u.State.Species, Is.EqualTo(17));
                Assert.That(u.State.Extra, Is.EqualTo(23));
                float tol = quantized ? NetQuant.PosStep / 2 + 1e-4f : 0;
                Assert.That(u.State.X, Is.EqualTo(state.X).Within(tol));
                Assert.That(u.State.Z, Is.EqualTo(state.Z).Within(tol));
                Assert.That(u.State.Heading, Is.EqualTo(state.Heading).Within(quantized ? 360f / 512 + 1e-3f : 0));
                Assert.That(u.State.Speed, Is.EqualTo(state.Speed).Within(quantized ? NetQuant.SpeedStep / 2 + 1e-4f : 0));
            }
            Assert.That(WorldCodec.Size(EntityFields.Everything, true), Is.LessThan(WorldCodec.Size(EntityFields.Everything, false) / 1.5));
        }

        static void Feed(NetWorld world, ushort seq, byte epoch, params EntityUpdate[] updates)
        {
            var w = new PacketWriter();
            w.Begin(PacketType.World);
            WorldCodec.WriteHeader(w, 1000, epoch, false);
            foreach (var u in updates) WorldCodec.Write(w, u, false);
            WorldCodec.SetCount(w, updates.Length);
            int length = w.Finish(seq);
            world.Apply(new PacketReader().Reset(w.Buffer, NetProtocol.HeaderSize, length - NetProtocol.HeaderSize), seq);
        }

        [Test]
        public void A_late_packet_brings_only_the_fields_nothing_newer_replaced()
        {
            var world = new NetWorld();
            var full = new EntityState { Kind = EntityKind.Altar, X = 10, Z = 20 };
            Feed(world, 10, 0, new EntityUpdate { Id = 5, Fields = EntityFields.Everything, State = full });
            // Packet 12 (state = lure) comes before packet 11 (state = cooldown, extra = 7).
            Feed(world, 12, 0, new EntityUpdate { Id = 5, Fields = EntityFields.State, State = new EntityState { State = AltarBits.Lure } });
            Feed(world, 11, 0, new EntityUpdate { Id = 5, Fields = EntityFields.State | EntityFields.Extra, State = new EntityState { State = AltarBits.Cooldown, Extra = 7 } });
            Assert.That(world.TryGet(5, out var e), Is.True);
            Assert.That(e.State.State, Is.EqualTo(AltarBits.Lure), "the newer state stays");
            Assert.That(e.State.Extra, Is.EqualTo(7), "the late packet's other field still applies");

            // A removal, then the late create from before it: the object stays removed.
            Feed(world, 14, 0, new EntityUpdate { Id = 5, Fields = EntityFields.Gone });
            Feed(world, 13, 0, new EntityUpdate { Id = 5, Fields = EntityFields.Everything, State = full });
            Assert.That(world.TryGet(5, out _), Is.False);

            // A new epoch starts over; a late packet of the old one is ignored.
            Feed(world, 15, 1, new EntityUpdate { Id = 6, Fields = EntityFields.Everything, State = full });
            Feed(world, 9, 0, new EntityUpdate { Id = 7, Fields = EntityFields.Everything, State = full });
            Assert.That(world.Count, Is.EqualTo(1));
        }

        [Test]
        public void The_same_seed_makes_the_same_world()
        {
            var a = new RoomWorld();
            var b = new RoomWorld();
            a.Generate(42);
            b.Generate(42);
            for (int i = 0; i < 600; i++)
            {
                a.Step(0.05);
                b.Step(0.05);
            }
            Assert.That(a.Objects.Count, Is.EqualTo(80));
            for (int i = 0; i < a.Objects.Count; i++)
            {
                var sa = a.Objects[i].State;
                var sb = b.Objects[i].State;
                Assert.That(sa.Diff(sb), Is.EqualTo(EntityFields.None), $"object {a.Objects[i].Id}");
            }
            var c = new RoomWorld();
            c.Generate(43);
            Assert.That(c.Objects[0].State.X, Is.Not.EqualTo(a.Objects[0].State.X));
        }

        [Test]
        public void Baseline_sends_every_object()
        {
            var c = Join(ReplicationFlags.None);
            Run(2, c);
            Assert.That(c.World.Count, Is.EqualTo(_server.World.Objects.Count));
        }

        [Test]
        public void Relevancy_sends_what_is_near_and_takes_back_what_falls_behind()
        {
            var c = Join(ReplicationFlags.Relevancy);
            Run(2, c);
            var settings = new ReplicationSettings();
            var me = c.ServerSelf;
            int near = 0;
            foreach (var o in _server.World.Objects)
            {
                float dx = o.State.X - me.X, dz = o.State.Z - me.Z;
                float d = (float)Math.Sqrt(dx * dx + dz * dz);
                bool has = c.World.TryGet(o.Id, out _);
                if (d < settings.RelevanceRadius - 5) Assert.That(has, Is.True, $"object {o.Id} at {d:0} m");
                if (d > settings.RelevanceRadius + settings.RelevanceMargin + 5) Assert.That(has, Is.False, $"object {o.Id} at {d:0} m");
                if (d < settings.RelevanceRadius) near++;
            }
            Assert.That(near, Is.GreaterThan(5).And.LessThan(_server.World.Objects.Count / 2));
        }

        [Test]
        public void With_every_optimisation_clients_still_converge_under_loss()
        {
            var a = Join(ReplicationFlags.All, lagMs: 60, loss: 10, seed: 1);
            var b = Join(ReplicationFlags.All, lagMs: 60, loss: 10, seed: 2, north: 120);
            Run(30, a, b);
            int checkedObjects = 0;
            foreach (var c in new[] { a, b })
            {
                var me = c.ServerSelf;
                foreach (var o in _server.World.Objects)
                {
                    float dx = o.State.X - me.X, dz = o.State.Z - me.Z;
                    if (dx * dx + dz * dz > 150f * 150f) continue;
                    double bearing = Math.Atan2(dx, dz) * 180 / Math.PI;
                    bool inCone = dx * dx + dz * dz < 50f * 50f || Math.Abs(((bearing - 0) % 360 + 540) % 360 - 180) < 70;
                    if (!inCone) continue;
                    Assert.That(c.World.TryGet(o.Id, out var e), Is.True, $"object {o.Id}");
                    Assert.That(e.State.State, Is.EqualTo(o.State.State), $"state of {o.State.Kind} {o.Id}");
                    Assert.That(e.State.Extra, Is.EqualTo(o.State.Extra), $"extra of {o.State.Kind} {o.Id}");
                    Assert.That(e.State.Species, Is.EqualTo(o.State.Species));
                    float ex = e.ShowX - o.State.X, ez = e.ShowZ - o.State.Z;
                    Assert.That(Math.Sqrt(ex * ex + ez * ez), Is.LessThan(1.0), $"{o.State.Kind} {o.Id} drawn off");
                    checkedObjects++;
                }
            }
            Assert.That(checkedObjects, Is.GreaterThan(5));
        }

        [Test]
        public void Switching_optimisations_starts_the_view_over()
        {
            var c = Join(ReplicationFlags.All);
            Run(2, c);
            int relevant = c.World.Count;
            Assert.That(relevant, Is.LessThan(_server.World.Objects.Count));
            c.Options.Replication = ReplicationFlags.None;
            Run(1, c);
            Assert.That(c.World.Count, Is.EqualTo(_server.World.Objects.Count));
            c.Options.Replication = ReplicationFlags.All;
            Run(1, c);
            Assert.That(c.World.Count, Is.LessThanOrEqualTo(relevant + 5));
        }

        [Test]
        public void Every_optimisation_together_costs_far_less_than_the_baseline()
        {
            var settings = new ReplicationBench.Settings { Players = 4, WarmupSeconds = 2, Seconds = 6 };
            var none = ReplicationBench.Run(ReplicationFlags.None, settings);
            var all = ReplicationBench.Run(ReplicationFlags.All, settings);
            TestContext.WriteLine(ReplicationBench.Table(new[] { none, all }, settings));
            Assert.That(all.WorldBps, Is.LessThan(none.WorldBps * 0.6));
            Assert.That(all.Coverage, Is.GreaterThan(0.95));
            Assert.That(all.MeanErrorM, Is.LessThan(0.5));
        }

        [Test]
        public void Each_optimisation_alone_saves_bytes()
        {
            var settings = new ReplicationBench.Settings { Players = 4, WarmupSeconds = 2, Seconds = 5 };
            var none = ReplicationBench.Run(ReplicationFlags.None, settings);
            for (int b = 0; b < 7; b++)
            {
                var flag = (ReplicationFlags)(1 << b);
                var r = ReplicationBench.Run(flag, settings);
                Assert.That(r.WorldBps, Is.LessThan(none.WorldBps * 0.9), flag.ToString());
            }
        }
    }
}
