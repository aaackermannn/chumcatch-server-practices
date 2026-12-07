using System;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Collections.Generic;
using System.Threading;
using ChumCatch.Net;
using ChumCatch.Realtime.Replication;
using ChumCatch.Realtime.Security;

namespace ChumCatch.Realtime
{
    /// <summary>
    /// chumcatch-realtime [--port 9000] [--send-rate 20] [--origin lat,lng]
    ///                    [--lag ms] [--in-lag ms] [--lag-variance ms] [--loss %] [--in-loss %]
    ///                    [--world-seed n] [--chums n] [--altars n] [--craters n]
    ///                    [--profile report.md] [--profile-seconds 60] [--profile-warmup 5] [--profile-players 1] [--profile-exit]
    ///                    [--crypto off|optional|required] [--identity key-file]
    /// chumcatch-realtime --bench [--bench-players 8] [--bench-seconds 20] [--bench-lag 40] [--bench-loss 2] [--profile table.md]
    /// Runs the real-time room on UDP until stopped (Ctrl+C or SIGTERM from systemd). The --lag/--loss options make
    /// the server's own side of the network worse, for experiments without touching the clients. --profile writes
    /// the network profile (bytes by packet type, object kind, field and replication flags) once enough players
    /// have been in the room for the warm-up and the given time; with --profile-exit the server then stops.
    /// --crypto sets the encryption of practice 6 (optional by default); --identity keeps the server's long-term key in
    /// a file (made on the first run, readable by the owner only) so clients can pin its public half.
    /// </summary>
    public static class Program
    {
        public static int Main(string[] args)
        {
            var options = new ServerOptions();
            var emulation = new NetEmulationSettings();
            string profilePath = null;
            double profileSeconds = 60, profileWarmup = 5;
            int profilePlayers = 1;
            bool profileExit = false;
            bool bench = false;
            var benchSettings = new ReplicationBench.Settings();
            string identityPath = null;
            try
            {
                for (int i = 0; i < args.Length; i++)
                {
                    string Next() => i + 1 < args.Length ? args[++i] : throw new ArgumentException($"{args[i]} needs a value");
                    switch (args[i])
                    {
                        case "--port": options.Port = int.Parse(Next(), CultureInfo.InvariantCulture); break;
                        case "--send-rate": options.SendRate = int.Parse(Next(), CultureInfo.InvariantCulture); break;
                        case "--origin":
                            var parts = Next().Split(',');
                            options.OriginLat = double.Parse(parts[0], CultureInfo.InvariantCulture);
                            options.OriginLng = double.Parse(parts[1], CultureInfo.InvariantCulture);
                            break;
                        case "--lag": emulation.PktLag = int.Parse(Next(), CultureInfo.InvariantCulture); break;
                        case "--in-lag": emulation.PktIncomingLag = int.Parse(Next(), CultureInfo.InvariantCulture); break;
                        case "--lag-variance": emulation.PktLagVariance = int.Parse(Next(), CultureInfo.InvariantCulture); break;
                        case "--loss": emulation.PktLoss = float.Parse(Next(), CultureInfo.InvariantCulture); break;
                        case "--in-loss": emulation.PktIncomingLoss = float.Parse(Next(), CultureInfo.InvariantCulture); break;
                        case "--world-seed": options.WorldSeed = ulong.Parse(Next(), CultureInfo.InvariantCulture); break;
                        case "--chums": options.Chums = int.Parse(Next(), CultureInfo.InvariantCulture); break;
                        case "--altars": options.Altars = int.Parse(Next(), CultureInfo.InvariantCulture); break;
                        case "--craters": options.Craters = int.Parse(Next(), CultureInfo.InvariantCulture); break;
                        case "--profile": profilePath = Next(); break;
                        case "--profile-seconds": profileSeconds = double.Parse(Next(), CultureInfo.InvariantCulture); break;
                        case "--profile-warmup": profileWarmup = double.Parse(Next(), CultureInfo.InvariantCulture); break;
                        case "--profile-players": profilePlayers = int.Parse(Next(), CultureInfo.InvariantCulture); break;
                        case "--profile-exit": profileExit = true; break;
                        case "--crypto": options.Crypto = Enum.Parse<CryptoPolicy>(Next(), ignoreCase: true); break;
                        case "--identity": identityPath = Next(); break;
                        case "--bench": bench = true; break;
                        case "--bench-players": benchSettings.Players = int.Parse(Next(), CultureInfo.InvariantCulture); break;
                        case "--bench-seconds": benchSettings.Seconds = double.Parse(Next(), CultureInfo.InvariantCulture); break;
                        case "--bench-lag": benchSettings.LagMs = int.Parse(Next(), CultureInfo.InvariantCulture); break;
                        case "--bench-loss": benchSettings.LossPercent = float.Parse(Next(), CultureInfo.InvariantCulture); break;
                        case "-h":
                        case "--help":
                            Console.WriteLine("chumcatch-realtime [--port 9000] [--send-rate 20] [--origin lat,lng] [--lag ms] [--in-lag ms] [--lag-variance ms] [--loss %] [--in-loss %]\n" +
                                              "                   [--world-seed n] [--chums n] [--altars n] [--craters n]\n" +
                                              "                   [--profile report.md] [--profile-seconds 60] [--profile-warmup 5] [--profile-players 1] [--profile-exit]\n" +
                                              "                   [--crypto off|optional|required] [--identity key-file]");
                            return 0;
                        default: throw new ArgumentException($"unknown option {args[i]}");
                    }
                }
            }
            catch (Exception e) when (e is ArgumentException || e is FormatException || e is IndexOutOfRangeException)
            {
                Console.Error.WriteLine(e.Message);
                return 2;
            }

            if (bench) return Bench(benchSettings, options.WorldSeed, profilePath);
            if (identityPath != null)
            {
                try
                {
                    options.Identity = LoadIdentity(identityPath);
                }
                catch (Exception e) when (e is IOException || e is UnauthorizedAccessException || e is ArgumentException)
                {
                    Console.Error.WriteLine($"identity {identityPath}: {e.Message}");
                    return 2;
                }
            }

            var watch = Stopwatch.StartNew();
            Func<double> clock = () => watch.Elapsed.TotalMilliseconds;
            IDatagramTransport transport = new UdpTransport(options.Port);
            if (emulation.Enabled) transport = new NetEmulator(transport, clock, emulation, Environment.TickCount);

            var server = new RealtimeServer(transport, clock, options, Log);
            if (options.Crypto != CryptoPolicy.Off)
                Log($"server public key (pin it in the client): {server.Security.Identity.PublicHex}" +
                    (identityPath == null ? " — a new one for this run only (no --identity)" : ""));
            Log($"Chum Catch real-time server on UDP {options.Port}, protocol {NetProtocol.Version}, " +
                $"{options.Rules.TickRate} steps/s, {options.SendRate} states/s" + (emulation.Enabled ? $", emulation {emulation}" : ""));

            using var stop = new CancellationTokenSource();
            Console.CancelKeyPress += (_, e) => { e.Cancel = true; stop.Cancel(); };
            AppDomain.CurrentDomain.ProcessExit += (_, _) =>
            {
                // At a normal exit (the profile is done) the source is already disposed.
                try { stop.Cancel(); }
                catch (ObjectDisposedException) { }
            };

            double profileFrom = double.NaN;
            bool profiling = false;
            while (!stop.IsCancellationRequested)
            {
                server.Update();
                if (profilePath != null)
                {
                    double now = clock();
                    if (double.IsNaN(profileFrom) && server.PlayerCount >= profilePlayers)
                    {
                        profileFrom = now + profileWarmup * 1000;
                        Log($"profile: {server.PlayerCount} players in, measuring after {profileWarmup:0} s of warm-up");
                    }
                    if (!profiling && !double.IsNaN(profileFrom) && now >= profileFrom)
                    {
                        server.Profiler.Reset();
                        server.Profiler.Begin(now);
                        profiling = true;
                    }
                    if (profiling && server.Profiler.Seconds >= profileSeconds)
                    {
                        string world = $"{server.World.Chums} chums, {server.World.Altars} altars, {server.World.Craters} craters, seed {server.World.Seed}; " +
                                       $"{server.PlayerCount} players; send rate {options.SendRate}/s";
                        File.WriteAllText(profilePath, server.Profiler.Report("Network profile", world));
                        Log($"profile written to {profilePath}");
                        profilePath = null;
                        if (profileExit) break;
                    }
                }
                Thread.Sleep(2);
            }
            Log("stopped");
            transport.Dispose();
            return 0;
        }

        /// <summary>The ablation table of the replication optimisations (simulated clock, no sockets).</summary>
        static int Bench(ReplicationBench.Settings settings, ulong seed, string path)
        {
            settings.Seed = seed;
            var results = new List<ReplicationBench.Result>();
            foreach (var flags in ReplicationBench.AblationSet())
            {
                var r = ReplicationBench.Run(flags, settings);
                results.Add(r);
                Log($"{NetProfiler.Describe(flags),-60} world {r.WorldBps / 1024:0.00} KB/s per player, error {r.MeanErrorM:0.00} m, coverage {r.Coverage * 100:0} %");
            }
            string table = ReplicationBench.Table(results, settings);
            Console.WriteLine();
            Console.WriteLine(table);
            if (path != null) File.WriteAllText(path, table);
            return 0;
        }

        /// <summary>The long-term key from its file (64 hex digits), or a new one written there.</summary>
        static ServerIdentity LoadIdentity(string path)
        {
            if (File.Exists(path))
            {
                var key = Handshake.ParseKey(File.ReadAllText(path).Trim());
                if (key == null) throw new ArgumentException("expected 64 hex digits");
                return ServerIdentity.FromPrivateKey(key);
            }
            var identity = ServerIdentity.Generate();
            string dir = Path.GetDirectoryName(Path.GetFullPath(path));
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            var hex = Convert.ToHexString(identity.PrivateKey).ToLowerInvariant();
            if (OperatingSystem.IsWindows())
            {
                File.WriteAllText(path, hex + "\n");
            }
            else
            {
                using var f = new FileStream(path, new FileStreamOptions
                {
                    Mode = FileMode.CreateNew,
                    Access = FileAccess.Write,
                    UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite,
                });
                var bytes = System.Text.Encoding.ASCII.GetBytes(hex + "\n");
                f.Write(bytes, 0, bytes.Length);
            }
            Log($"new server identity written to {path}");
            return identity;
        }

        static void Log(string line) =>
            Console.WriteLine($"{DateTime.UtcNow.ToString("HH:mm:ss.fff", CultureInfo.InvariantCulture)} {line}");
    }
}
