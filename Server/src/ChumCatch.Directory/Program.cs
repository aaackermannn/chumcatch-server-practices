using System;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Threading;

namespace ChumCatch.Directory
{
    /// <summary>
    /// chumcatch-directory [--port 8080] [--ttl 15] [--token TOKEN]
    /// The write token is also read from CHUMCATCH_DIRECTORY_TOKEN. Runs until Ctrl+C or SIGTERM.
    /// </summary>
    public static class Program
    {
        public const int DefaultPort = 8080;
        public const double DefaultTtlSeconds = 15;

        public static int Main(string[] args)
        {
            int port = DefaultPort;
            double ttlSeconds = DefaultTtlSeconds;
            string token = Environment.GetEnvironmentVariable("CHUMCATCH_DIRECTORY_TOKEN");
            try
            {
                for (int i = 0; i < args.Length; i++)
                {
                    string Next() => i + 1 < args.Length ? args[++i] : throw new ArgumentException($"{args[i]} needs a value");
                    switch (args[i])
                    {
                        case "--port": port = int.Parse(Next(), CultureInfo.InvariantCulture); break;
                        case "--ttl": ttlSeconds = double.Parse(Next(), CultureInfo.InvariantCulture); break;
                        case "--token": token = Next(); break;
                        case "-h":
                        case "--help":
                            Console.WriteLine("chumcatch-directory [--port 8080] [--ttl 15] [--token TOKEN]\n" +
                                              "  token also comes from CHUMCATCH_DIRECTORY_TOKEN; writes need it in X-Session-Token");
                            return 0;
                        default: throw new ArgumentException($"unknown option {args[i]}");
                    }
                }
            }
            catch (Exception e) when (e is ArgumentException || e is FormatException)
            {
                Console.Error.WriteLine(e.Message);
                return 2;
            }
            if (port < 1 || port > 65535)
            {
                Console.Error.WriteLine("port must be 1..65535");
                return 2;
            }
            if (ttlSeconds < 1 || ttlSeconds > 600)
            {
                Console.Error.WriteLine("ttl must be 1..600 seconds");
                return 2;
            }
            if (string.IsNullOrEmpty(token))
            {
                Console.Error.WriteLine("directory write token is required: --token or CHUMCATCH_DIRECTORY_TOKEN");
                return 2;
            }

            var watch = Stopwatch.StartNew();
            Func<long> clock = () => watch.ElapsedMilliseconds;
            var server = new DirectoryServer("+", port, token, (long)(ttlSeconds * 1000), clock, Log);
            try
            {
                server.Start();
            }
            catch (Exception e)
            {
                Console.Error.WriteLine($"cannot listen on port {port}: {e.Message}");
                server.Dispose();
                return 1;
            }

            using var stop = new ManualResetEventSlim(false);
            Console.CancelKeyPress += (_, e) =>
            {
                e.Cancel = true;
                stop.Set();
            };
            AppDomain.CurrentDomain.ProcessExit += (_, _) => stop.Set();
            using var sigterm = OperatingSystem.IsWindows()
                ? null
                : PosixSignalRegistration.Create(PosixSignal.SIGTERM, ctx =>
                {
                    ctx.Cancel = true;
                    stop.Set();
                });
            stop.Wait();
            server.Stop();
            server.Dispose();
            Log("stopped");
            return 0;
        }

        static void Log(string line) =>
            Console.WriteLine($"{DateTime.UtcNow.ToString("HH:mm:ss.fff", CultureInfo.InvariantCulture)} {line}");
    }
}
