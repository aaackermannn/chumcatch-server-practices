using System.Collections.Generic;
using NUnit.Framework;

namespace ChumCatch.Net.Tests
{
    public sealed class MotorAndProtocolTests
    {
        static readonly MotorRules Rules = MotorRules.Default;

        static InputCmd Walk(uint seq, float x, float z, bool run = false, bool dash = false) => InputCmd.From(seq, x, z, run, dash);

        [Test]
        public void Walking_one_second_covers_the_walking_speed()
        {
            var s = CatcherState.Spawn(0, 0, Rules);
            for (uint i = 1; i <= (uint)Rules.TickRate; i++) CatcherMotor.Step(ref s, Walk(i, 0, 1), Rules);
            Assert.That(s.Z, Is.EqualTo(Rules.WalkSpeed).Within(0.05f));
            Assert.That(s.X, Is.EqualTo(0).Within(0.001f));
            Assert.That(s.Heading, Is.EqualTo(0).Within(0.5f));
        }

        [Test]
        public void Dash_is_refused_during_cooldown_and_allowed_after_it()
        {
            var s = CatcherState.Spawn(0, 0, Rules);
            uint seq = 0;
            Assert.That(CatcherMotor.Step(ref s, Walk(++seq, 1, 0, dash: true), Rules), Is.EqualTo(DashVerdict.Accepted));
            Assert.That(s.Dashing, Is.True);
            for (int i = 0; i < Rules.DashTicks; i++) CatcherMotor.Step(ref s, Walk(++seq, 1, 0), Rules);
            Assert.That(CatcherMotor.Step(ref s, Walk(++seq, 1, 0, dash: true), Rules), Is.EqualTo(DashVerdict.Cooldown));
            while (s.Tick < s.DashReadyAt) CatcherMotor.Step(ref s, Walk(++seq, 1, 0), Rules);
            Assert.That(CatcherMotor.Step(ref s, Walk(++seq, 1, 0, dash: true), Rules), Is.EqualTo(DashVerdict.Accepted));
        }

        [Test]
        public void Dash_from_a_standstill_goes_where_the_catcher_faces_and_needs_stamina()
        {
            var s = CatcherState.Spawn(0, 0, Rules);
            CatcherMotor.Step(ref s, Walk(1, 1, 0), Rules); // turn east
            float x0 = s.X;
            Assert.That(CatcherMotor.Step(ref s, Walk(2, 0, 0, dash: true), Rules), Is.EqualTo(DashVerdict.Accepted));
            Assert.That(s.X - x0, Is.GreaterThan(0.5f));
            Assert.That(s.Heading, Is.EqualTo(90f).Within(0.5f));
            s = CatcherState.Spawn(0, 0, Rules);
            s.Stamina = Rules.DashStaminaCost - 1;
            Assert.That(CatcherMotor.Step(ref s, Walk(2, 0, 1, dash: true), Rules), Is.EqualTo(DashVerdict.NoStamina));
        }

        [Test]
        public void Dash_covers_its_distance()
        {
            var s = CatcherState.Spawn(0, 0, Rules);
            uint seq = 0;
            CatcherMotor.Step(ref s, Walk(++seq, 1, 0, dash: true), Rules);
            for (int i = 1; i < Rules.DashTicks; i++) CatcherMotor.Step(ref s, Walk(++seq, 0, 0), Rules);
            Assert.That(s.X, Is.EqualTo(Rules.DashSpeed * Rules.DashTicks / Rules.TickRate).Within(0.01f));
        }

        [Test]
        public void The_room_edge_stops_the_catcher()
        {
            var s = CatcherState.Spawn(Rules.RoomRadius - 1, 0, Rules);
            for (uint i = 1; i <= 60; i++) CatcherMotor.Step(ref s, Walk(i, 1, 0, run: true), Rules);
            Assert.That(s.X, Is.LessThanOrEqualTo(Rules.RoomRadius + 0.001f));
        }

        [Test]
        public void Input_direction_longer_than_one_is_cut_to_one()
        {
            var cmd = InputCmd.From(1, 3, 4, false, false);
            Assert.That(cmd.X * cmd.X + cmd.Z * cmd.Z, Is.EqualTo(1).Within(0.02f));
        }

        [Test]
        public void State_round_trips_through_a_packet()
        {
            var others = new List<RemoteSnapshot> { new RemoteSnapshot { Id = 7, X = 1.5f, Z = -2, Heading = 90, Speed = 3, Dashing = true } };
            var msg = new StateMsg
            {
                ServerTimeMs = 123456,
                EchoClientTimeMs = 999,
                HoldMs = 12,
                LastInputSeq = 42,
                Self = new CatcherState { X = 10, Z = 20, Heading = 45, Stamina = 60, Tick = 42, DashUntil = 50, DashReadyAt = 132 },
                LastDashSeq = 41,
                LastDashVerdict = DashVerdict.Cooldown,
                Others = others,
            };
            var w = new PacketWriter();
            msg.Write(w.Begin(PacketType.State));
            int length = w.Finish(77);

            Assert.That(PacketHeader.TryRead(w.Buffer, length, out var header), Is.True);
            Assert.That(header.Type, Is.EqualTo(PacketType.State));
            Assert.That(header.Seq, Is.EqualTo(77));
            var r = new PacketReader().Reset(w.Buffer, NetProtocol.HeaderSize, header.PayloadSize);
            var back = StateMsg.Read(r, new List<RemoteSnapshot>());
            Assert.That(r.Failed, Is.False);
            Assert.That(back.LastInputSeq, Is.EqualTo(42));
            Assert.That(back.Self.DashReadyAt, Is.EqualTo(132));
            Assert.That(back.LastDashVerdict, Is.EqualTo(DashVerdict.Cooldown));
            Assert.That(back.Others.Count, Is.EqualTo(1));
            Assert.That(back.Others[0].Dashing, Is.True);
        }

        [Test]
        public void A_truncated_packet_is_detected_not_thrown()
        {
            var w = new PacketWriter();
            new HelloMsg { Version = 1, Lat = 55, Lng = 37, Name = "Ловец" }.Write(w.Begin(PacketType.Hello));
            int length = w.Finish(0);
            Assert.That(PacketHeader.TryRead(w.Buffer, length - 3, out _), Is.False, "the length in the header no longer matches");
            var r = new PacketReader().Reset(w.Buffer, NetProtocol.HeaderSize, length - NetProtocol.HeaderSize - 3);
            HelloMsg.Read(r);
            Assert.That(r.Failed, Is.True);
        }

        [Test]
        public void Names_are_cut_on_a_character_boundary()
        {
            var w = new PacketWriter();
            w.Begin(PacketType.Roster).Str("ЛовецЛовецЛовецЛовец", 9);
            var r = new PacketReader().Reset(w.Buffer, NetProtocol.HeaderSize, w.Length - NetProtocol.HeaderSize);
            Assert.That(r.Str(), Is.EqualTo("Лове"));
        }

        [Test]
        public void Room_frame_round_trips_metres()
        {
            var f = new RoomFrame(55.752, 37.6135);
            f.ToGeo(120, -80, out double lat, out double lng);
            f.ToLocal(lat, lng, out float x, out float z);
            Assert.That(x, Is.EqualTo(120).Within(0.01f));
            Assert.That(z, Is.EqualTo(-80).Within(0.01f));
        }

        [Test]
        public void Emulator_delays_and_drops()
        {
            double now = 0;
            var net = new LoopbackNetwork();
            var a = net.Open();
            var b = net.Open();
            var settings = new NetEmulationSettings();
            settings.Set(100, 0, 0, 0, 0);
            var slow = new NetEmulator(a, () => now, settings);
            slow.Send(new byte[] { 1, 2, 3 }, 3, b.Address);
            slow.Flush();
            Assert.That(b.TryReceive(out _, out _, out _), Is.False);
            now = 100;
            slow.Flush();
            Assert.That(b.TryReceive(out var data, out int n, out _), Is.True);
            Assert.That(n, Is.EqualTo(3));
            Assert.That(data[2], Is.EqualTo(3));

            settings.Set(0, 0, 0, 100, 0);
            for (int i = 0; i < 50; i++) slow.Send(new byte[] { 1 }, 1, b.Address);
            Assert.That(slow.DroppedOut, Is.EqualTo(50));
        }
    }
}
