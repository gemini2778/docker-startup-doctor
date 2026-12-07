using System;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

internal static class Warmup
{
    private static readonly string[] ProbeArguments =
    {
        "--host", "npipe:////./pipe/dockerDesktopLinuxEngine", "version", "--format", "{{.Server.Version}}"
    };

    internal static void Run(string configDirectory, int timeoutSeconds)
    {
        var elapsed = Stopwatch.StartNew();
        int budget = timeoutSeconds * 1000;
        var docker = new DockerCommand(configDirectory);

        DockerResult probe = docker.Run(ProbeArguments, Math.Min(budget, 2500));
        ThrowIfDenied(probe);
        if (IsReady(probe))
        {
            ShowReady(probe, elapsed, "already reachable");
            return;
        }

        int remaining = Remaining(budget, elapsed);
        if (remaining > 0)
        {
            Console.WriteLine("Requesting Docker Desktop startup...");
            DockerResult launch = docker.Run(new[] { "desktop", "start", "--detach" }, Math.Min(remaining, 15000));
            ThrowIfDenied(launch);
            // A timed-out CLI may have reached Desktop. Use the remaining budget to check readiness.
            if (!launch.TimedOut && launch.ExitCode != 0 &&
                launch.Details.IndexOf("already running", StringComparison.OrdinalIgnoreCase) < 0 &&
                launch.Output.IndexOf("already running", StringComparison.OrdinalIgnoreCase) < 0)
            {
                throw new InvalidOperationException("Could not start Docker Desktop. " + launch.Details);
            }
        }

        while ((remaining = Remaining(budget, elapsed)) > 0)
        {
            probe = docker.Run(ProbeArguments, Math.Min(remaining, 2500));
            ThrowIfDenied(probe);
            if (IsReady(probe))
            {
                ShowReady(probe, elapsed, "reachable");
                return;
            }
            Thread.Sleep(Math.Min(Remaining(budget, elapsed), 800));
        }
        throw new TimeoutException("The Docker Desktop Linux engine was not reachable within " + timeoutSeconds +
            "s. Check Docker Desktop and run docker startup report. " + probe.Details);
    }

    private static int Remaining(int budget, Stopwatch elapsed)
    {
        return Math.Max(0, budget - (int)Math.Min(budget, elapsed.ElapsedMilliseconds));
    }

    private static bool IsReady(DockerResult probe)
    {
        return probe.ExitCode == 0 && !string.IsNullOrWhiteSpace(probe.Output) &&
            probe.Output.TrimStart()[0] != '<';
    }

    private static void ShowReady(DockerResult probe, Stopwatch elapsed, string state)
    {
        string seconds = elapsed.Elapsed.TotalSeconds.ToString("0.0", CultureInfo.InvariantCulture);
        Console.WriteLine("Docker Desktop Linux engine " + state + " (" + probe.Output.Trim() + ") after " + seconds + "s.");
    }

    private static void ThrowIfDenied(DockerResult result)
    {
        if (result.ExitCode == 0)
        {
            return;
        }
        string details = string.Join(Environment.NewLine, result.Details.Split('\n').Where(
            line => !line.Contains("Failed to fire hook:")));
        if (details.IndexOf("access is denied", StringComparison.OrdinalIgnoreCase) >= 0 ||
            details.IndexOf("permission denied", StringComparison.OrdinalIgnoreCase) >= 0 ||
            details.Contains("\u62d2\u7edd\u8bbf\u95ee"))
        {
            throw new UnauthorizedAccessException("Docker Desktop access was denied. Run warmup in your Windows user session. " +
                details);
        }
    }
}

internal sealed class DockerCommand
{
    private static readonly string[] EndpointOverrides =
    {
        "DOCKER_HOST", "DOCKER_CONTEXT", "DOCKER_TLS", "DOCKER_TLS_VERIFY", "DOCKER_CERT_PATH", "DOCKER_API_VERSION"
    };

    private readonly string executable;
    private readonly string[] globalArguments;

    internal DockerCommand(string configDirectory)
    {
        executable = Environment.GetEnvironmentVariable("DOCKER_CLI_PLUGIN_ORIGINAL_CLI_COMMAND") ?? "docker.exe";
        globalArguments = string.IsNullOrEmpty(configDirectory) ? new string[0] : new[] { "--config", configDirectory };
    }

    internal DockerResult Run(string[] arguments, int timeoutMilliseconds)
    {
        var settings = new ProcessStartInfo(executable, string.Join(" ", globalArguments.Concat(arguments).Select(Quote)))
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };
        foreach (string variable in EndpointOverrides)
        {
            settings.EnvironmentVariables.Remove(variable);
        }

        var elapsed = Stopwatch.StartNew();
        using (var process = Process.Start(settings))
        {
            Task<string> output = process.StandardOutput.ReadToEndAsync();
            Task<string> errors = process.StandardError.ReadToEndAsync();
            if (!process.WaitForExit(timeoutMilliseconds))
            {
                try
                {
                    process.Kill();
                }
                catch (InvalidOperationException)
                {
                    // The subprocess can exit between WaitForExit and Kill.
                }
                return DockerResult.Timeout();
            }
            int remaining = Math.Max(0, timeoutMilliseconds - (int)elapsed.ElapsedMilliseconds);
            if (!Task.WaitAll(new Task[] { output, errors }, remaining))
            {
                return DockerResult.Timeout();
            }
            return new DockerResult(process.ExitCode, output.Result, errors.Result);
        }
    }

    private static string Quote(string value)
    {
        var result = new StringBuilder("\"");
        int backslashes = 0;
        foreach (char character in value)
        {
            if (character == '\\')
            {
                backslashes++;
                continue;
            }
            result.Append('\\', character == '"' ? backslashes * 2 + 1 : backslashes);
            result.Append(character);
            backslashes = 0;
        }
        return result.Append('\\', backslashes * 2).Append('"').ToString();
    }
}

internal sealed class DockerResult
{
    internal readonly int ExitCode;
    internal readonly string Output;
    internal readonly bool TimedOut;
    private readonly string errors;

    internal DockerResult(int exitCode, string output, string errors, bool timedOut = false)
    {
        ExitCode = exitCode;
        Output = output;
        this.errors = errors;
        TimedOut = timedOut;
    }

    internal string Details { get { return string.IsNullOrWhiteSpace(errors) ? Output.Trim() : errors.Trim(); } }

    internal static DockerResult Timeout()
    {
        return new DockerResult(1, "", "Docker command timed out.", timedOut: true);
    }
}
