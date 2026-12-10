using System;
using System.ComponentModel;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Web.Script.Serialization;

internal static class Program
{
    private const string Metadata = "{\"SchemaVersion\":\"0.1.0\",\"Vendor\":\"Startup Doctor contributors\"," +
        "\"Version\":\"v0.2.0\",\"ShortDescription\":\"Measure and prestart Docker Desktop for Windows\"}";

    private const string BenchmarkUsage = "docker startup benchmark [--timeout SECONDS] [--log PATH] [--json]";

    private static readonly string[] DockerLongOptionsWithValue =
    {
        "--config", "--context", "--host", "--log-level",
        "--tlscacert", "--tlscert", "--tlskey"
    };

    private static int Main(string[] args)
    {
        if (args.Length == 1 && args[0] == "docker-cli-plugin-metadata")
        {
            Console.WriteLine(Metadata);
            return 0;
        }

        try
        {
            string configDirectory;
            string[] command = ReadPluginArguments(args, out configDirectory);
            if (command.Length == 0 || command[0] == "help" || IsHelp(command[0]))
            {
                Console.WriteLine("Usage: docker startup report [--last N] [--log PATH] [--json]");
                Console.WriteLine("       docker startup warmup [--timeout SECONDS]");
                Console.WriteLine("       " + BenchmarkUsage);
                return 0;
            }

            switch (command[0])
            {
                case "report":
                    Report(command.Skip(1).ToArray());
                    break;
                case "warmup":
                case "benchmark":
                    RunStartup(command[0], command.Skip(1).ToArray(), configDirectory);
                    break;
                default:
                    throw new ArgumentException("Unknown command '" + command[0] + "'. Run docker startup --help.");
            }
            return 0;
        }
        catch (Exception error)
        {
            if (!IsExpected(error))
            {
                throw;
            }
            Console.Error.WriteLine("startup: " + error.Message);
            return 1;
        }
    }

    private static bool IsExpected(Exception error)
    {
        return error is ArgumentException || error is IOException || error is UnauthorizedAccessException ||
            error is InvalidOperationException || error is NotSupportedException || error is TimeoutException ||
            error is Win32Exception;
    }

    private static string[] ReadPluginArguments(string[] args, out string configDirectory)
    {
        configDirectory = null;
        for (int index = 0; index < args.Length; index++)
        {
            string arg = args[index];
            if (arg == "startup")
            {
                return args.Skip(index + 1).ToArray();
            }
            if (!arg.StartsWith("-", StringComparison.Ordinal))
            {
                break;
            }
            if (arg.StartsWith("--config=", StringComparison.Ordinal))
            {
                configDirectory = arg.Substring("--config=".Length);
            }
            if (DockerOptionTakesNextArgument(arg))
            {
                string value = ReadValue(args, ref index);
                if (arg == "--config")
                {
                    configDirectory = value;
                }
            }
        }
        return args;
    }

    private static bool DockerOptionTakesNextArgument(string option)
    {
        if (option.StartsWith("--", StringComparison.Ordinal))
        {
            return DockerLongOptionsWithValue.Contains(option);
        }
        for (int index = 1; index < option.Length; index++)
        {
            // A value-taking short flag consumes the rest of its group, or the next argument.
            if ("cHl".IndexOf(option[index]) >= 0)
            {
                return index == option.Length - 1;
            }
        }
        return false;
    }

    private static void Report(string[] options)
    {
        string path = StartupLog.DefaultPath();
        int last = 5;
        bool json = false;
        for (int index = 0; index < options.Length; index++)
        {
            string option = options[index];
            if (IsHelp(option))
            {
                Console.WriteLine("Usage: docker startup report [--last N] [--log PATH] [--json]");
                Console.WriteLine("Show the latest engine startups from Docker Desktop's local logs.");
                return;
            }
            switch (option)
            {
                case "--last":
                    last = ReadNumber(options, ref index, 100);
                    break;
                case "--log":
                    path = ReadValue(options, ref index);
                    break;
                case "--json":
                    json = true;
                    break;
                default:
                    throw new ArgumentException("Unknown report option '" + option + "'.");
            }
        }

        StartupSample[] samples = StartupLog.Read(path)
            .OrderByDescending(sample => sample.StartedAt).Take(last).ToArray();
        if (json)
        {
            var report = samples.Select(sample => sample.ToReport()).ToArray();
            Console.WriteLine(new JavaScriptSerializer().Serialize(report));
            return;
        }
        if (samples.Length == 0)
        {
            Console.WriteLine("No Docker engine startups found in the available logs.");
            return;
        }

        const string rowFormat = "{0,-27} {1,13} {2,15} {3,13}";
        Console.WriteLine(rowFormat, "Started (local time)", "Engine listen", "Load containers", "Init BuildKit");
        foreach (StartupSample sample in samples)
        {
            Console.WriteLine(rowFormat,
                sample.StartedAt.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss zzz", CultureInfo.InvariantCulture),
                FormatSeconds(sample.EngineListeningSeconds),
                FormatSeconds(sample.LoadContainersSeconds),
                FormatSeconds(sample.BuildKitInitSeconds));
        }
        Console.WriteLine("- = phase duration unavailable in the log");
    }

    private static void RunStartup(string command, string[] options, string configDirectory)
    {
        bool benchmark = command == "benchmark";
        int timeout = benchmark ? 420 : 240;
        string path = benchmark ? StartupLog.DefaultPath() : null;
        bool json = false;
        for (int index = 0; index < options.Length; index++)
        {
            string option = options[index];
            if (IsHelp(option))
            {
                if (benchmark)
                {
                    Console.WriteLine("Usage: " + BenchmarkUsage);
                    Console.WriteLine("Measure Windows-side engine readiness and record startup phases and the running container count (default 420 seconds).");
                }
                else
                {
                    Console.WriteLine("Usage: docker startup warmup [--timeout SECONDS]");
                    Console.WriteLine("Start Docker Desktop if needed and wait for its local Linux engine (default 240 seconds).");
                }
                return;
            }
            if (option == "--timeout")
            {
                timeout = ReadNumber(options, ref index, 3600);
            }
            else if (benchmark && option == "--log")
            {
                path = Path.GetFullPath(ReadValue(options, ref index));
            }
            else if (benchmark && option == "--json")
            {
                json = true;
            }
            else
            {
                throw new ArgumentException("Unknown " + command + " option '" + option + "'.");
            }
        }

        var docker = new DockerCommand(configDirectory);
        if (benchmark)
        {
            Benchmark.Run(docker, timeout, path, json);
        }
        else
        {
            Warmup.Run(docker, timeout, Console.Out);
        }
    }

    private static bool IsHelp(string arg)
    {
        return arg == "--help" || arg == "-h";
    }

    private static string ReadValue(string[] args, ref int index)
    {
        string option = args[index];
        index++;
        if (index == args.Length || args[index].Length == 0 || args[index].StartsWith("--", StringComparison.Ordinal))
        {
            throw new ArgumentException(option + " requires a value.");
        }
        return args[index];
    }

    private static int ReadNumber(string[] args, ref int index, int max)
    {
        string option = args[index];
        int number;
        if (!int.TryParse(ReadValue(args, ref index), NumberStyles.None, CultureInfo.InvariantCulture, out number) ||
            number < 1 || number > max)
        {
            throw new ArgumentException(option + " must be an integer from 1 to " + max + ".");
        }
        return number;
    }

    internal static string FormatSeconds(double? value)
    {
        return value.HasValue ? value.Value.ToString("0.0", CultureInfo.InvariantCulture) + "s" : "-";
    }
}
