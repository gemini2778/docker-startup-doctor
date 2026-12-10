using System;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;

internal static class DockerStub
{
    private static int Main(string[] args)
    {
        string tracePath = Environment.GetEnvironmentVariable("STARTUP_TEST_TRACE");
        string mode = Environment.GetEnvironmentVariable("STARTUP_TEST_MODE");
        bool cold = mode == "cold" || mode == "cold-overlap";
        File.AppendAllLines(tracePath, new[] { string.Join(" ", args) });

        if (args.Contains("version") || args.Contains("ps"))
        {
            if (!args.Contains("npipe:////./pipe/dockerDesktopLinuxEngine") ||
                new[] { "DOCKER_CONTEXT", "DOCKER_HOST", "DOCKER_TLS", "DOCKER_TLS_VERIFY",
                    "DOCKER_CERT_PATH", "DOCKER_API_VERSION" }.Any(
                    name => Environment.GetEnvironmentVariable(name) != null))
            {
                Console.Error.WriteLine("Probe used something other than the local Desktop Linux engine.");
                return 3;
            }
            if (args.Contains("ps"))
            {
                if (!args.Skip(Array.IndexOf(args, "ps") + 1).SequenceEqual(new[] { "--filter", "status=running", "--quiet" }))
                {
                    Console.Error.WriteLine("Expected a quiet query for running containers.");
                    return 4;
                }
                if (mode == "ready-without-count")
                {
                    Console.Error.WriteLine("Container count unavailable.");
                    return 1;
                }
                if (!cold)
                {
                    Console.WriteLine("111111111111");
                    Console.WriteLine("222222222222");
                    Console.WriteLine("333333333333");
                }
                return 0;
            }
            if (mode == "slow")
            {
                Thread.Sleep(15000);
            }
            if (mode == "warn")
            {
                Console.Error.WriteLine("Warning: unable to open a log file. Access is denied.");
            }
            if (mode == "ready" || mode == "warn" || mode == "ready-without-count" ||
                (cold && File.Exists(tracePath + ".launched")))
            {
                Console.WriteLine("28.5.1");
                return 0;
            }
            if (mode == "denied")
            {
                Console.Error.WriteLine("Named pipe: Access is denied.");
                return 1;
            }
            Console.Error.WriteLine("Could not connect to the engine.");
            return 1;
        }

        if (args.Length >= 3 && args.Skip(args.Length - 3).SequenceEqual(new[] { "desktop", "start", "--detach" }))
        {
            string log = Environment.GetEnvironmentVariable("STARTUP_TEST_BOOT_LOG");
            if (cold && !string.IsNullOrEmpty(log))
            {
                WriteBootLog(log, mode == "cold-overlap");
            }
            File.WriteAllText(tracePath + ".launched", "yes");
            if (mode == "slow-start")
            {
                Thread.Sleep(15000);
            }
            return 0;
        }

        Console.Error.WriteLine("Unexpected Docker command.");
        return 4;
    }

    private static void WriteBootLog(string path, bool overlappingStartup)
    {
        DateTimeOffset time = DateTimeOffset.UtcNow;
        string[] messages =
        {
            "Starting up", "Loading containers: start.", "Loading containers: done.",
            "Initializing buildkit", "Completed buildkit initialization", "API listen on /engine.sock"
        };
        var events = overlappingStartup ? messages.Concat(new[] { "Starting up" }) : messages;
        File.AppendAllLines(path, events.Select((message, index) =>
            "{\"component\":\"dockerd\",\"msg\":\"" + message + "\",\"time\":\"" +
            time.AddMilliseconds(index * 10).ToString("o", CultureInfo.InvariantCulture) + "\"}"));
        Thread.Sleep(70);
    }
}
