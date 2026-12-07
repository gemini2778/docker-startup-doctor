using System;
using System.IO;
using System.Linq;
using System.Threading;

internal static class DockerStub
{
    private static int Main(string[] args)
    {
        string tracePath = Environment.GetEnvironmentVariable("STARTUP_TEST_TRACE");
        string mode = Environment.GetEnvironmentVariable("STARTUP_TEST_MODE");
        File.AppendAllLines(tracePath, new[] { string.Join(" ", args) });

        if (args.Contains("version"))
        {
            if (!args.Contains("npipe:////./pipe/dockerDesktopLinuxEngine") ||
                new[] { "DOCKER_CONTEXT", "DOCKER_HOST", "DOCKER_TLS", "DOCKER_TLS_VERIFY",
                    "DOCKER_CERT_PATH", "DOCKER_API_VERSION" }.Any(
                    name => Environment.GetEnvironmentVariable(name) != null))
            {
                Console.Error.WriteLine("Probe used something other than the local Desktop Linux engine.");
                return 3;
            }
            if (mode == "slow")
            {
                Thread.Sleep(15000);
            }
            if (mode == "warn")
            {
                Console.Error.WriteLine("Warning: unable to open a log file. Access is denied.");
            }
            if (mode == "ready" || mode == "warn" || (mode == "cold" && File.Exists(tracePath + ".launched")))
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
}
