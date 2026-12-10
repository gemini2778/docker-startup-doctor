using System;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Web.Script.Serialization;

internal static class Benchmark
{
    internal static void Run(DockerCommand docker, int timeout, string logPath, bool json)
    {
        WarmupMeasurement measurement = Warmup.Run(docker, timeout, json ? TextWriter.Null : Console.Out);
        int? runningContainers = ReadRunningContainers(docker);
        StartupSample sample = measurement.AlreadyReady ? null : FindMatchingStartup(logPath, measurement);

        if (json)
        {
            var report = new
            {
                started_at = measurement.StartedAt.ToString("o", CultureInfo.InvariantCulture),
                already_ready = measurement.AlreadyReady,
                api_ready_seconds = Math.Round(measurement.ElapsedSeconds, 3),
                server_version = measurement.ServerVersion,
                running_containers = runningContainers,
                engine_phases = sample == null ? null : sample.ToReport()
            };
            Console.WriteLine(new JavaScriptSerializer().Serialize(report));
            return;
        }

        Console.WriteLine("Running containers after readiness: " +
            (runningContainers.HasValue ? runningContainers.Value.ToString(CultureInfo.InvariantCulture) : "unavailable"));
        if (measurement.AlreadyReady)
        {
            Console.WriteLine("Begin with Docker Desktop stopped to measure a startup.");
        }
        else if (sample == null)
        {
            Console.WriteLine("Phase timings are unavailable for this run.");
        }
        else
        {
            Console.WriteLine("Engine listen " + Program.FormatSeconds(sample.EngineListeningSeconds));
            Console.WriteLine("Load containers " + Program.FormatSeconds(sample.LoadContainersSeconds));
            Console.WriteLine("Init BuildKit " + Program.FormatSeconds(sample.BuildKitInitSeconds));
        }
    }

    private static int? ReadRunningContainers(DockerCommand docker)
    {
        DockerResult result = docker.RunOnDesktopLinux(new[] { "ps", "--filter", "status=running", "--quiet" }, 2500);
        if (result.ExitCode == 0)
        {
            return result.Output.Trim().Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries).Length;
        }
        return null;
    }

    private static StartupSample FindMatchingStartup(string logPath, WarmupMeasurement measurement)
    {
        try
        {
            StartupSample latest = StartupLog.Read(logPath).Where(sample =>
                    sample.StartedAt >= measurement.StartedAt && sample.StartedAt <= measurement.ReadyAt)
                .OrderByDescending(sample => sample.StartedAt)
                .FirstOrDefault();
            return latest != null && latest.ListeningAt.HasValue && latest.ListeningAt.Value <= measurement.ReadyAt
                ? latest
                : null;
        }
        catch (IOException)
        {
            return null;
        }
        catch (UnauthorizedAccessException)
        {
            return null;
        }
    }
}
