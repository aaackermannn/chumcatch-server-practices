using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Threading;
using ChumCatch.Net;

namespace ChumCatch.NetBots
{
    /// <summary>
    /// chumcatch-bots [--host 127.0.0.1] [--port 9000] [--count 1] [--seconds 0] [--name Bot]
    ///                [--lag ms] [--in-lag ms] [--lag-variance ms] [--loss %] [--in-loss %] [--no-dash]
    ///                [--replication all|none|Relevancy,Delta,...] [--roam] [--spread m] [--seed n]
    ///                [--plain] [--pin server-public-key-hex] [--corrupt %]
    /// Catchers driven by a script through the real client code (prediction and all): a second player for a demo on
    /// one phone, and the load for the replication experiments. Each walks loops around where it appeared, runs now
    /// and then and dashes every few seconds; with --roam they walk the room in straight stretches instead, and with
    /// --spread they appear that far apart. The camera looks where a bot goes (the server's view cone uses it).
    /// --replication picks the optimisations the bots ask the server for. Bots agree a key and encrypt everything
    /// unless --plain; --pin accepts only the server with that public key; --corrupt flips a byte in that share of
    /// the packets they send (the server should log AUTH_FAIL). Prints the state of the bots every 5 s.
    /// </summary>
    public static class Program
    {
        sealed class Bot
        {
            public NetClient Client;
            public string Name;
            public double Phase, Radius, Speed;
            public double NextDashMs, RetryAtMs;
            public int Index;
            public double Lat, Lng;
            public float DirX, DirZ = 1;
            public bool Run;
            public double TurnAtMs;
        }

        public static int Main(string[] args)
        {
            string host = "127.0.0.1", name = "Bot";
            int port = NetProtocol.DefaultPort, count = 1;
            double seconds = 0;
            bool dash = true, roam = false;
            double spread = 0;
            int seed = Environment.TickCount;
            var replication = ReplicationFlags.All;
            var emulation = new NetEmulationSettings();
            bool encryption = true;
            byte[] pin = null;
            for (int i = 0; i < args.Length; i++)
            {
                string Next() => args[++i];
                switch (args[i])
                {
                    case "--host": host = Next(); break;
                    case "--port": port = int.Parse(Next(), CultureInfo.InvariantCulture); break;
                    case "--count": count = int.Parse(Next(), CultureInfo.InvariantCulture); break;
                    case "--seconds": seconds = double.Parse(Next(), CultureInfo.InvariantCulture); break;
                    case "--name": name = Next(); break;
                    case "--lag": emulation.PktLag = int.Parse(Next(), CultureInfo.InvariantCulture); break;
                    case "--in-lag": emulation.PktIncomingLag = int.Parse(Next(), CultureInfo.InvariantCulture); break;
                    case "--lag-variance": emulation.PktLagVariance = int.Parse(Next(), CultureInfo.InvariantCulture); break;
                    case "--loss": emulation.PktLoss = float.Parse(Next(), CultureInfo.InvariantCulture); break;
                    case "--in-loss": emulation.PktIncomingLoss = float.Parse(Next(), CultureInfo.InvariantCulture); break;
                    case "--no-dash": dash = false; break;
                    case "--roam": roam = true; break;
                    case "--spread": spread = double.Parse(Next(), CultureInfo.InvariantCulture); break;
                    case "--seed": seed = int.Parse(Next(), CultureInfo.InvariantCulture); break;
                    case "--replication": replication = ParseFlags(Next()); break;
                    case "--plain": encryption = false; break;
                    case "--pin":
                        pin = Handshake.ParseKey(Next());
                        if (pin == null)
                        {
                            Console.Error.WriteLine("--pin needs the server's public key, 64 hex digits");
                            return 2;
                        }
                        break;
                    case "--corrupt": emulation.PktCorrupt = float.Parse(Next(), CultureInfo.InvariantCulture); break;
                    default:
                        Console.Error.WriteLine($"unknown option {args[i]}");
                        return 2;
                }
            }

            var address = Dns.GetHostAddresses(host).First(a => a.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork);
            var server = new IPEndPoint(address, port);
            var watch = Stopwatch.StartNew();
            Func<double> clock = () => watch.Elapsed.TotalMilliseconds;
            var random = new Random(seed);
            var bots = new List<Bot>();
            for (int i = 0; i < count; i++)
            {
                IDatagramTransport t = new UdpTransport();
                if (emulation.Enabled) t = new NetEmulator(t, clock, emulation, random.Next());
                var bot = new Bot
                {
                    Client = new NetClient(t, clock),
                    Index = i,
                    Phase = random.NextDouble() * Math.PI * 2,
                    Radius = 6 + random.NextDouble() * 14,
                    Speed = 0.25 + random.NextDouble() * 0.25,
                    NextDashMs = 2000 + random.NextDouble() * 3000,
                };
                int n = i + 1;
                bot.Client.Event += e =>
                {
                    if (e.Kind != NetEventKind.DashPredicted && e.Kind != NetEventKind.DashAccepted)
                        Console.WriteLine($"{watch.Elapsed.TotalSeconds,6:0.0}s {name}{n}: {e}");
                };
                bot.Name = count == 1 ? name : $"{name}{n}";
                bot.Client.Options.Replication = replication;
                bot.Client.Options.Encryption = encryption;
                bot.Client.Options.ServerKey = pin;
                // Spread out on a sunflower spiral around the default centre, or next to the others.
                double a = i * 2.39996, d = spread * Math.Sqrt(i + 0.5);
                bot.Lat = 55.752 + Math.Cos(a) * d / 111320.0;
                bot.Lng = 37.6135 + Math.Sin(a) * d / (111320.0 * Math.Cos(55.752 * Math.PI / 180));
                bot.Client.Connect(server, bot.Name, bot.Lat, bot.Lng, spread > 0 ? SpawnMode.Here : SpawnMode.NearOthers);
                bots.Add(bot);
            }
            Console.WriteLine($"{count} bot(s) -> {server}, replication {replication}, " +
                              (encryption ? pin != null ? "encrypted, server pinned" : "encrypted" : "in the clear") + (roam ? ", roaming" : "") +
                              (emulation.Enabled ? $", emulation {emulation}" : ""));

            using var stop = new CancellationTokenSource();
            Console.CancelKeyPress += (_, e) => { e.Cancel = true; stop.Cancel(); };
            double nextReport = 5000;
            while (!stop.IsCancellationRequested && (seconds <= 0 || clock() < seconds * 1000))
            {
                double now = clock();
                foreach (var b in bots)
                {
                    // The server restarted or the network dropped: come back after a pause, like a player would.
                    var status = b.Client.Status;
                    if (status == NetClientStatus.Lost || status == NetClientStatus.Offline)
                    {
                        if (b.RetryAtMs == 0) b.RetryAtMs = now + 3000;
                        else if (now >= b.RetryAtMs)
                        {
                            b.RetryAtMs = 0;
                            b.Client.Connect(server, b.Name, b.Lat, b.Lng, spread > 0 ? SpawnMode.Here : SpawnMode.NearOthers);
                        }
                    }
                    ControlInput c;
                    if (roam)
                    {
                        // Straight stretches of a few seconds; back towards the centre near the edge of the room.
                        if (now >= b.TurnAtMs)
                        {
                            var me = b.Client.ServerSelf;
                            double angle = me.X * me.X + me.Z * me.Z > 350.0 * 350.0
                                ? Math.Atan2(-me.X, -me.Z) + (random.NextDouble() - 0.5) * 1.2
                                : random.NextDouble() * Math.PI * 2;
                            b.DirX = (float)Math.Sin(angle);
                            b.DirZ = (float)Math.Cos(angle);
                            b.Run = random.NextDouble() < 0.3;
                            b.TurnAtMs = now + 3000 + random.NextDouble() * 4000;
                        }
                        c = new ControlInput { MoveX = b.DirX, MoveZ = b.DirZ, Run = b.Run };
                    }
                    else
                    {
                        double t = now / 1000.0 * b.Speed + b.Phase;
                        c = new ControlInput
                        {
                            // Walking a loop: the direction turns slowly, so the bot draws circles of its radius.
                            MoveX = (float)Math.Cos(t),
                            MoveZ = (float)-Math.Sin(t),
                            Run = Math.Sin(t * 0.37) > 0.6,
                        };
                    }
                    c.ViewYaw = (float)((Math.Atan2(c.MoveX, c.MoveZ) * 180 / Math.PI + 360) % 360);
                    if (dash && now >= b.NextDashMs)
                    {
                        c.DashPressed = true;
                        b.NextDashMs = now + 3500 + random.NextDouble() * 3000;
                    }
                    b.Client.Update(c);
                }
                if (now >= nextReport)
                {
                    nextReport = now + 5000;
                    var on = bots.Where(b => b.Client.Status == NetClientStatus.Connected).ToList();
                    float rtt = on.Count > 0 ? on.Average(b => b.Client.Stats.RttSmoothedMs) : 0;
                    int corrections = bots.Sum(b => b.Client.Stats.Corrections);
                    float outKb = bots.Sum(b => b.Client.Stats.BytesOutPerSec) / 1024f;
                    float inKb = bots.Sum(b => b.Client.Stats.BytesInPerSec) / 1024f;
                    float worldKb = bots.Sum(b => b.Client.Stats.WorldBytesInPerSec) / 1024f;
                    double objects = on.Count > 0 ? on.Average(b => b.Client.World.Count) : 0;
                    long authFails = bots.Sum(b => b.Client.Security.AuthFailures);
                    long replays = bots.Sum(b => b.Client.Security.Replays);
                    string security = !encryption ? "clear" : on.Count > 0 ? $"key {on[0].Client.Security.KeyId}, server {on[0].Client.Security.ServerFingerprint}" +
                        (on[0].Client.Security.ServerVerified ? " (pinned)" : "") + $", auth fails {authFails}, replays {replays}" : "no session";
                    Console.WriteLine($"{watch.Elapsed.TotalSeconds,6:0.0}s connected {on.Count}/{bots.Count}, rtt {rtt:0} ms, corrections {corrections}, " +
                                      $"out {outKb:0.0} KB/s, in {inKb:0.0} KB/s (world {worldKb:0.0}), objects seen {objects:0}, {security}");
                }
                Thread.Sleep(5);
            }
            foreach (var b in bots) b.Client.Dispose();
            return 0;
        }

        static ReplicationFlags ParseFlags(string text)
        {
            switch (text.ToLowerInvariant())
            {
                case "all": return ReplicationFlags.All;
                case "none": return ReplicationFlags.None;
            }
            var flags = ReplicationFlags.None;
            foreach (var part in text.Split(',', '+'))
                flags |= (ReplicationFlags)Enum.Parse(typeof(ReplicationFlags), part.Trim(), ignoreCase: true);
            return flags;
        }
    }
}
