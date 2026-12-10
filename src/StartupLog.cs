using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Web.Script.Serialization;

internal sealed class StartupSample
{
    internal readonly DateTimeOffset StartedAt;
    internal DateTimeOffset? ListeningAt;
    internal DateTimeOffset? LoadingStartedAt;
    internal DateTimeOffset? LoadingEndedAt;
    internal DateTimeOffset? BuildKitStartedAt;
    internal DateTimeOffset? BuildKitEndedAt;

    internal StartupSample(DateTimeOffset startedAt)
    {
        StartedAt = startedAt;
    }

    internal double? EngineListeningSeconds { get { return Duration(StartedAt, ListeningAt); } }
    internal double? LoadContainersSeconds { get { return Duration(LoadingStartedAt, LoadingEndedAt); } }
    internal double? BuildKitInitSeconds { get { return Duration(BuildKitStartedAt, BuildKitEndedAt); } }

    internal object ToReport()
    {
        return new
        {
            started_at = StartedAt.ToString("o", CultureInfo.InvariantCulture),
            engine_listening_seconds = EngineListeningSeconds,
            load_containers_seconds = LoadContainersSeconds,
            buildkit_init_seconds = BuildKitInitSeconds
        };
    }

    private static double? Duration(DateTimeOffset? start, DateTimeOffset? end)
    {
        if (!start.HasValue || !end.HasValue || end.Value < start.Value)
        {
            return null;
        }
        return Math.Round((end.Value - start.Value).TotalSeconds, 3);
    }
}

internal static class StartupLog
{
    internal static string DefaultPath()
    {
        return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "Docker", "log", "vm", "init.log");
    }

    internal static List<StartupSample> Read(string path)
    {
        string fullPath = Path.GetFullPath(path);
        var samples = new List<StartupSample>();
        var deserializer = new JavaScriptSerializer();
        StartupSample active = null;
        bool openedLog = false;

        foreach (string log in LogPaths(fullPath))
        {
            FileStream stream;
            try
            {
                stream = new FileStream(log, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            }
            catch (FileNotFoundException)
            {
                continue; // Docker Desktop may rotate a log after directory enumeration.
            }
            openedLog = true;

            using (stream)
            using (var reader = new StreamReader(stream))
            {
                string line;
                while ((line = reader.ReadLine()) != null)
                {
                    if (line.IndexOf("\"dockerd\"", StringComparison.Ordinal) < 0)
                    {
                        continue;
                    }
                    Dictionary<string, object> entry = ReadEntry(deserializer, line);
                    if (entry == null || Text(entry, "component") != "dockerd")
                    {
                        continue;
                    }
                    var message = Text(entry, "msg") ?? Text(entry, "message");
                    DateTimeOffset at;
                    if (message == null || !DateTimeOffset.TryParse(Text(entry, "time") ?? Text(entry, "timestamp"),
                        CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out at))
                    {
                        continue;
                    }

                    if (message == "Starting up")
                    {
                        if (active == null || active.StartedAt != at)
                        {
                            active = new StartupSample(at);
                            samples.Add(active);
                        }
                    }
                    else if (active != null && at >= active.StartedAt && !active.ListeningAt.HasValue)
                    {
                        TrackPhase(active, message, at);
                    }
                }
            }
        }

        if (!openedLog)
        {
            throw new FileNotFoundException("Docker startup log not found at " + fullPath);
        }
        return samples;
    }

    private static IEnumerable<string> LogPaths(string fullPath)
    {
        string directory = Path.GetDirectoryName(fullPath);
        string baseName = Path.GetFileName(fullPath);
        if (Directory.Exists(directory))
        {
            var rotations = new SortedDictionary<int, string>();
            foreach (string candidate in Directory.EnumerateFiles(directory, baseName + ".*"))
            {
                string name = Path.GetFileName(candidate);
                string prefix = baseName + ".";
                int number;
                if (name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) &&
                    int.TryParse(name.Substring(prefix.Length), NumberStyles.None, CultureInfo.InvariantCulture, out number))
                {
                    rotations[number] = candidate;
                }
            }
            foreach (string rotated in rotations.Values.Reverse())
            {
                yield return rotated;
            }
        }
        if (File.Exists(fullPath))
        {
            yield return fullPath;
        }
    }

    private static Dictionary<string, object> ReadEntry(JavaScriptSerializer deserializer, string line)
    {
        try
        {
            return deserializer.DeserializeObject(line) as Dictionary<string, object>;
        }
        catch (ArgumentException)
        {
            return null;
        }
        catch (InvalidOperationException)
        {
            return null;
        }
        catch (FormatException)
        {
            return null;
        }
    }

    private static string Text(Dictionary<string, object> entry, string key)
    {
        object value;
        return entry.TryGetValue(key, out value) ? value as string : null;
    }

    private static void TrackPhase(StartupSample sample, string message, DateTimeOffset at)
    {
        switch (message.ToLowerInvariant())
        {
            case "loading containers: start.":
                sample.LoadingStartedAt = sample.LoadingStartedAt ?? at;
                break;
            case "loading containers: done.":
                sample.LoadingEndedAt = sample.LoadingEndedAt ?? at;
                break;
            case "initializing buildkit":
                sample.BuildKitStartedAt = sample.BuildKitStartedAt ?? at;
                break;
            case "completed buildkit initialization":
                sample.BuildKitEndedAt = sample.BuildKitEndedAt ?? at;
                break;
            default:
                if (message == "API listen on" || message.StartsWith("API listen on ", StringComparison.Ordinal))
                {
                    sample.ListeningAt = at;
                }
                break;
        }
    }
}
