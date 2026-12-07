using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using ChumCatch.Net;

namespace ChumCatch.Realtime.Replication
{
    /// <summary>
    /// The ablation study: the real server and the real clients over an in-memory network (with emulated delay and
    /// loss) on a simulated clock, the same seeded world and the same seeded walks every run, once per set of
    /// replication flags. Each run reports the bytes per player and how well the clients still see the world: how
    /// far what they draw is from where the objects really are, and how many of the nearby objects they have.
    /// </summary>
    public static class ReplicationBench
    {
        public sealed class Settings
        {
            public int Players = 8;
            public double WarmupSeconds = 3, Seconds = 20;
            public int LagMs = 40;
            public float LossPercent = 2;
            public ulong Seed = 20261206;
        }

        public struct Result
        {
            public ReplicationFlags Flags;
            /// <summary>Bytes a second per player: everything, WORLD only.</summary>
            public double OutBps, WorldBps;
            public double UpdatesPerSecond;
            /// <summary>Mean and 95th-percentile distance between what a client draws and where the object is (objects within 100 m).</summary>
            public double MeanErrorM, P95ErrorM;
            /// <summary>Share of the objects within 100 m (in front of the camera) that the client has.</summary>
            public double Coverage;
            /// <summary>Server time spent deciding what to send, per tick for all players.</summary>
            public double ServerMsPerTick;
            /// <summary>Objects the server compared with what a client has, a second, all players.</summary>
            public double ComparedPerSecond;
        }

        sealed class Walker
        {
            public NetClient Client;
            public SplitMix64 Rng;
            public float DirX, DirZ, Yaw;
            public bool Run;
            public double TurnAt;
        }

        /// <summary>The runs of the ablation table: the baseline, each optimisation alone, all but each one, all.</summary>
        public static List<ReplicationFlags> AblationSet()
        {
            var list = new List<ReplicationFlags> { ReplicationFlags.None };
            for (int b = 0; b < 7; b++) list.Add((ReplicationFlags)(1 << b));
            for (int b = 0; b < 7; b++) list.Add(ReplicationFlags.All & ~(ReplicationFlags)(1 << b));
            list.Add(ReplicationFlags.All);
            return list;
        }

        public static Result Run(ReplicationFlags flags, Settings settings)
        {
            double now = 1000;
            var net = new LoopbackNetwork();
            var serverEnd = net.Open(NetProtocol.DefaultPort);
            var options = new ServerOptions { WorldSeed = settings.Seed, OriginLat = 55.752, OriginLng = 37.6135 };
            var server = new RealtimeServer(serverEnd, () => now, options, null);
            var walkers = new List<Walker>();
            for (int i = 0; i < settings.Players; i++)
            {
                var emulation = new NetEmulationSettings();
                emulation.Set(settings.LagMs, settings.LagMs, 0, settings.LossPercent, settings.LossPercent);
                var emulator = new NetEmulator(net.Open(), () => now, emulation, 1000 + i);
                var client = new NetClient(emulator, () => now);
                client.Options.Replication = flags;
                // Spread the walkers over the room: each starts somewhere of its own.
                double a = i * 2.39996, d = 60 + 25 * i;
                double lat = 55.752 + Math.Cos(a) * d / 111320.0;
                double lng = 37.6135 + Math.Sin(a) * d / (111320.0 * Math.Cos(55.752 * Math.PI / 180));
                client.Connect(serverEnd.Address, $"bench{i}", lat, lng, SpawnMode.Here);
                walkers.Add(new Walker { Client = client, Rng = new SplitMix64(settings.Seed + (ulong)i * 7919) });
            }

            var errors = new List<double>();
            long near = 0, seen = 0;
            double start = now, measureFrom = now + settings.WarmupSeconds * 1000, end = measureFrom + settings.Seconds * 1000;
            bool measuring = false;
            int frame = 0;
            while (now < end)
            {
                now += 1000.0 / 60;
                frame++;
                foreach (var w in walkers) w.Client.Update(Steer(w, now));
                server.Update();
                if (!measuring && now >= measureFrom)
                {
                    measuring = true;
                    server.Profiler.Reset();
                    server.Profiler.Begin(now);
                }
                if (measuring && frame % 15 == 0) Sample(server, walkers, errors, ref near, ref seen);
            }

            errors.Sort();
            var per = server.Profiler.PerPlayer(flags);
            return new Result
            {
                Flags = flags,
                OutBps = per.total,
                WorldBps = per.world,
                UpdatesPerSecond = per.updates,
                MeanErrorM = errors.Count > 0 ? Average(errors) : 0,
                P95ErrorM = errors.Count > 0 ? errors[(int)(errors.Count * 0.95)] : 0,
                Coverage = near > 0 ? (double)seen / near : 1,
                ServerMsPerTick = server.Profiler.ReplicationMsPerTick,
                ComparedPerSecond = server.Profiler.ComparedPerSecond,
            };
        }

        static double Average(List<double> v)
        {
            double s = 0;
            foreach (double x in v) s += x;
            return s / v.Count;
        }

        /// <summary>Walks in a direction for a few seconds, sometimes running, the camera looking where it goes.</summary>
        static ControlInput Steer(Walker w, double now)
        {
            if (now >= w.TurnAt)
            {
                var c = w.Client.ServerSelf;
                double dist = Math.Sqrt(c.X * c.X + c.Z * c.Z);
                double angle = dist > 350 ? Math.Atan2(-c.X, -c.Z) + w.Rng.Range(-0.6, 0.6) : w.Rng.Range(0, Math.PI * 2);
                w.DirX = (float)Math.Sin(angle);
                w.DirZ = (float)Math.Cos(angle);
                w.Yaw = (float)((angle * 180 / Math.PI + 360) % 360);
                w.Run = w.Rng.Next01() < 0.3;
                w.TurnAt = now + w.Rng.Range(3000, 7000);
            }
            return new ControlInput { MoveX = w.DirX, MoveZ = w.DirZ, Run = w.Run, ViewYaw = w.Yaw };
        }

        /// <summary>For every client: objects within 100 m in front of its camera — does it have them, and how far off are they drawn.</summary>
        static void Sample(RealtimeServer server, List<Walker> walkers, List<double> errors, ref long near, ref long seen)
        {
            foreach (var w in walkers)
            {
                if (w.Client.Status != NetClientStatus.Connected) continue;
                var me = w.Client.ServerSelf;
                foreach (var o in server.World.Objects)
                {
                    float dx = o.State.X - me.X, dz = o.State.Z - me.Z;
                    float d2 = dx * dx + dz * dz;
                    if (d2 > 100f * 100f) continue;
                    if (d2 > 50f * 50f)
                    {
                        double bearing = Math.Atan2(dx, dz) * 180 / Math.PI;
                        double off = Math.Abs(((bearing - w.Yaw) % 360 + 540) % 360 - 180);
                        if (off > 60) continue; // behind the camera: not drawn, so not judged
                    }
                    near++;
                    if (!w.Client.World.TryGet(o.Id, out var e)) continue;
                    seen++;
                    double ex = e.ShowX - o.State.X, ez = e.ShowZ - o.State.Z;
                    errors.Add(Math.Sqrt(ex * ex + ez * ez));
                }
            }
        }

        /// <summary>The ablation table in Markdown.</summary>
        public static string Table(IList<Result> results, Settings settings)
        {
            double baseline = double.NaN;
            foreach (var r in results)
                if (r.Flags == ReplicationFlags.None) baseline = r.WorldBps;
            string N(double v, string f) => v.ToString(f, CultureInfo.InvariantCulture);
            var b = new StringBuilder();
            b.AppendLine($"{settings.Players} players, {N(settings.Seconds, "0")} s measured after {N(settings.WarmupSeconds, "0")} s, " +
                         $"{settings.LagMs} ms each way, {N(settings.LossPercent, "0.#")} % loss each way, world seed {settings.Seed}.");
            b.AppendLine();
            b.AppendLine("| Flags | WORLD, KB/s per player | vs baseline | All packets, KB/s | Updates/s | Error mean / p95, m | Coverage | Compared/s | Server, ms/tick |");
            b.AppendLine("|---|---:|---:|---:|---:|---:|---:|---:|---:|");
            foreach (var r in results)
            {
                string share = double.IsNaN(baseline) || baseline <= 0 ? "" : N(100 * r.WorldBps / baseline, "0") + " %";
                b.AppendLine($"| {NetProfiler.Describe(r.Flags)} | {N(r.WorldBps / 1024, "0.00")} | {share} | {N(r.OutBps / 1024, "0.00")} | " +
                             $"{N(r.UpdatesPerSecond, "0")} | {N(r.MeanErrorM, "0.00")} / {N(r.P95ErrorM, "0.00")} | {N(r.Coverage * 100, "0")} % | {N(r.ComparedPerSecond, "0")} | {N(r.ServerMsPerTick, "0.000")} |");
            }
            return b.ToString();
        }
    }
}
