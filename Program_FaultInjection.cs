using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text.RegularExpressions;
using System.Threading;
using EngineIO;
using Microsoft.VisualBasic.FileIO;
using ScreenRecorderLib;

namespace Controllers
{
    class Program_FaultInjection
    {
        static readonly FaultOptions Options = new FaultOptions
        {
            Root = @"D:\Code\factoryio-sdk-master\factoryio-sdk-master\samples\Controllers",
            Scene = "AutomatedWarehouse", // ProductionLine, SortingStation, AutomatedWarehouse
            // Available groups: single, compound, compound/round1, compound/round2.
            // RunAll executes these groups in the listed order.
            Groups = new[] { "single" },
            RunAll = false,
            // Exact filenames take priority over Variables/Filter.
            Names = new[]
            {
                "AutomatedWarehouse_forksRight_L126",
                "AutomatedWarehouse_lift_L119"
            },
            Variables = System.Array.Empty<string>(),
            CompoundSizes = System.Array.Empty<int>(), // Empty includes every k.
            Filter = null, // Example: new ManipulationFilter { Variable = "state", Nominal = State.State0, SourceLine = 66 }
            ManipulationScans = 1500,
            CycleTime = 8,
            CsvInterval = 1,
            Logging = true,
            Recording = false,
            OverwriteCsvLogs = false, // False adds a batch timestamp to preserve earlier CSVs.
            OverwriteRecordings = true
        };

        static void Main(string[] args) => Runner.FaultInjection(Options);

        public class RunOptions
        {
            public string Root { get; set; }
            public string Scene { get; set; }
            public int CycleTime { get; set; } = 8;
            public int CsvInterval { get; set; } = 1;
            public bool Logging { get; set; } = true;
            public bool Recording { get; set; }
            public bool Timing { get; set; } = true;
        }

        public class SelectionOptions : RunOptions
        {
            public string[] Groups { get; set; } = new[] { "single", "compound", "compound/round1", "compound/round2" };
            public string[] Names { get; set; } = Array.Empty<string>();
            public bool RunAll { get; set; }
            public string[] Variables { get; set; } = Array.Empty<string>();
            public int[] CompoundSizes { get; set; } = Array.Empty<int>();
            public ManipulationFilter Filter { get; set; }
            public int ManipulationScans { get; set; } = 1500;
            }

        public sealed class ManipulationFilter
        {
            public string Variable { get; set; }
            public object Nominal { get; set; }
            public object Manipulated { get; set; }
            public int? SourceLine { get; set; }
        }

        public sealed class FaultOptions : SelectionOptions
        {
            public bool OverwriteCsvLogs { get; set; }
            public bool OverwriteRecordings { get; set; } = true;
            public FaultOptions() { Timing = false; }
        }

        public static class ControllerScenes
        {
            public static string Validate(string scene)
            {
                string canonical = new[] { "ProductionLine", "SortingStation", "AutomatedWarehouse" }
                    .FirstOrDefault(name => string.Equals(name, scene, StringComparison.OrdinalIgnoreCase));
                return canonical ?? throw new ArgumentException("Unsupported scene: " + scene);
            }
            public static Type NominalType(string scene) => ManipulationFiles.ControllerType(Validate(scene));
            public static void ValidateOptions(RunOptions options)
            {
                options.Scene = Validate(options.Scene);
                if (string.IsNullOrWhiteSpace(options.Root) || options.CycleTime <= 0 || options.CsvInterval <= 0)
                    throw new ArgumentException("Configure a root folder and positive cycle/CSV intervals.");
            }
        }

        public sealed class ManipulationRun
        {
            public string FilePath { get; set; }
            public string GroupPath { get; set; }
            public string Name => System.IO.Path.GetFileNameWithoutExtension(FilePath);
            public string Kind => GroupPath.Length == 0 ? "single" : "compound";
            public string Size => Regex.Match(Name, @"_Compound_K(\d+)_") is Match match && match.Success
                ? match.Groups[1].Value : "1";
            public string Folder(RunOptions options, params string[] prefix) =>
                System.IO.Path.Combine(new[] { options.Root }.Concat(prefix).Concat(new[] { options.Scene, GroupPath }).ToArray());
        }

        public static class ManipulationFiles
        {
            public static ManipulationRun[] Select(SelectionOptions options)
            {
                ControllerScenes.ValidateOptions(options);
                string Normalize(string group)
                {
                    switch (group.Replace('\\', '/').Trim('/').ToLowerInvariant())
                    {
                        case "single": return "";
                        case "compound": return "Compound";
                        case "compound/round1": return System.IO.Path.Combine("Compound", "Round1");
                        case "compound/round2": return System.IO.Path.Combine("Compound", "Round2");
                        default: throw new ArgumentException("Unsupported manipulation group: " + group);
                    }
                }
                var candidates = options.Groups.Select(Normalize).Distinct(StringComparer.OrdinalIgnoreCase)
                    .SelectMany(group =>
                    {
                        string folder = System.IO.Path.Combine(options.Root, "Manipulations", options.Scene, group);
                        return Directory.Exists(folder)
                            ? Directory.GetFiles(folder, options.Scene + "_*.cs", System.IO.SearchOption.TopDirectoryOnly)
                                .Select(file => new ManipulationRun { FilePath = file, GroupPath = group })
                            : Enumerable.Empty<ManipulationRun>();
                    }).ToArray();
                ManipulationRun[] selected;
                if (options.RunAll)
                    selected = candidates.GroupBy(run => run.GroupPath)
                        .SelectMany(group => group.OrderBy(run => run.Name, StringComparer.Ordinal))
                        .Where(run => run.Kind != "compound" || options.CompoundSizes.Length == 0
                            || options.CompoundSizes.Contains(int.Parse(run.Size, CultureInfo.InvariantCulture))).ToArray();
                else if (options.Names.Length > 0)
                {
                    selected = options.Names.Distinct(StringComparer.OrdinalIgnoreCase).Select(name =>
                    {
                        if (System.IO.Path.GetFileName(name) != name)
                            throw new ArgumentException("Use a filename without directory components: " + name);
                        string stem = name.EndsWith(".cs", StringComparison.OrdinalIgnoreCase) ? name.Substring(0, name.Length - 3) : name;
                        var matches = candidates.Where(run => string.Equals(run.Name, stem, StringComparison.OrdinalIgnoreCase)).ToArray();
                        if (matches.Length != 1)
                            throw new InvalidOperationException($"Expected exactly one selected manipulation, found {matches.Length}: {name}");
                        return matches[0];
                    }).ToArray();
                }
                else
                {
                    if (options.Variables.Length == 0 && options.Filter == null)
                        throw new InvalidOperationException("Configure Names, Variables, Filter or RunAll.");
                    selected = candidates.Where(run => ManipulationNames.Matches(run, options))
                        .OrderBy(run => run.Name, StringComparer.Ordinal).ToArray();
                }
                if (selected.Length == 0) throw new InvalidOperationException("No recovery manipulations selected.");
                foreach (ManipulationRun run in selected)
                    if (!typeof(Controller).IsAssignableFrom(ControllerType(run.Name)))
                        throw new InvalidOperationException("Selected class is not a controller: " + run.Name);
                return selected;
            }

            public static Type ControllerType(string name) => typeof(Controller).Assembly.GetType("Controllers." + name, true);
        }

        public static class ManipulationNames
        {
            public static bool Matches(ManipulationRun run, SelectionOptions options)
            {
                if (run.Kind == "compound") return false;
                string tail = run.Name.Substring(options.Scene.Length + 1);
                Match line = Regex.Match(tail, @"_L(?<line>\d+)$");
                if (line.Success) tail = tail.Substring(0, line.Index);
                string[] patterns =
                {
                    @"^(?<variable>\w+?)_(?<nominal>State\d+|true|false|(?:neg_)?\d+(?:_\d+)?f?|incrementCurrentPos)_to_(?<manipulated>.+)$",
                    @"^(?<variable>\w+?)_to_(?<manipulated>.+)$",
                    @"^(?<variable>\w+?)_(?:fixed|delivery)_(?<manipulated>.+)$",
                    @"^(?<variable>\w+?)_(?<manipulated>neg|true|false)$",
                    @"^(?<variable>\w+)$"
                };
                Match match = patterns.Select(pattern => Regex.Match(tail, pattern)).First(candidate => candidate.Success);
                string variable = match.Groups["variable"].Value;
                if (options.Variables.Length > 0)
                    return options.Variables.Contains(variable, StringComparer.OrdinalIgnoreCase);
                var filter = options.Filter;
                return string.Equals(variable, filter.Variable, StringComparison.OrdinalIgnoreCase)
                    && (!filter.SourceLine.HasValue || line.Success
                        && int.Parse(line.Groups["line"].Value, CultureInfo.InvariantCulture) == filter.SourceLine.Value)
                    && Value(match.Groups["nominal"].Value, filter.Nominal)
                    && Value(match.Groups["manipulated"].Success ? match.Groups["manipulated"].Value : "neg", filter.Manipulated);
            }
            static bool Value(string token, object selected)
            {
                if (selected == null) return true;
                if (selected is float || selected is double || selected is decimal || selected is int || selected is long)
                    return decimal.TryParse(token.TrimEnd('f').Replace("neg_", "-").Replace('_', '.'),
                        NumberStyles.Float, CultureInfo.InvariantCulture, out decimal number)
                        && number == Convert.ToDecimal(selected, CultureInfo.InvariantCulture);
                return string.Equals(token, selected is bool bit ? bit ? "true" : "false" : selected.ToString(), StringComparison.OrdinalIgnoreCase);
            }
        }

        static class Csv
        {
            public static string Escape(string value)
            {
                value = value ?? "";
                return value.IndexOfAny(new[] { ',', '\"', '\r', '\n' }) < 0
                    ? value : "\"" + value.Replace("\"", "\"\"") + "\"";
            }
            public static void Write(StreamWriter writer, IEnumerable<string> values)
            {
                writer.WriteLine(string.Join(",", values.Select(Escape)));
                writer.Flush();
            }
        }

        public sealed class LogSignals
        {
            public readonly List<string> Names = new List<string>();
            readonly List<Func<string>> readers = new List<Func<string>>();
            public IEnumerable<string> Read() => readers.Select(read => read());
            public static LogSignals Discover(string sourcePath)
            {
                var result = new LogSignals();
                foreach (Match match in Simulation.Declarations(File.ReadAllText(sourcePath)))
                {
                    string name = match.Groups["name"].Value, variable = match.Groups["variable"].Value;
                    var type = (MemoryType)Enum.Parse(typeof(MemoryType), match.Groups["memory"].Value);
                    Func<string> read;
                    switch (match.Groups["type"].Value)
                    {
                        case "Bit":
                            MemoryBit bit = MemoryMap.Instance.GetBit(name, type) ?? throw new InvalidOperationException("Missing tag: " + name);
                            read = () => bit.Value ? "1" : "0"; break;
                        case "Float":
                            MemoryFloat number = MemoryMap.Instance.GetFloat(name, type) ?? throw new InvalidOperationException("Missing tag: " + name);
                            read = () => number.Value.ToString("G", CultureInfo.InvariantCulture); break;
                        default:
                            MemoryInt integer = MemoryMap.Instance.GetInt(name, type) ?? throw new InvalidOperationException("Missing tag: " + name);
                            read = () => integer.Value.ToString(CultureInfo.InvariantCulture); break;
                    }
                    result.Names.Add(variable); result.readers.Add(read);
                }
                return result;
            }
        }

        public static class Simulation
        {
            public static MatchCollection Declarations(string source) => Regex.Matches(
                Regex.Replace(source, @"/\*[\s\S]*?\*/", ""),
                @"^[ \t]*Memory(?<type>Bit|Float|Int)\s+(?<variable>\w+)\s*=\s*MemoryMap\.Instance\.Get(?:Bit|Float|Int)\(@?""(?<name>[^""]+)"",\s*MemoryType\.(?<memory>Input|Output)\);", RegexOptions.Multiline);

            public static void ResetOutputs(string sourcePath)
            {
                foreach (Match match in Declarations(File.ReadAllText(sourcePath)))
                {
                    if (match.Groups["memory"].Value != "Output") continue;
                    string name = match.Groups["name"].Value;
                    switch (match.Groups["type"].Value)
                    {
                        case "Bit":
                            (MemoryMap.Instance.GetBit(name, MemoryType.Output) ?? throw new InvalidOperationException("Missing tag: " + name)).Value = false; break;
                        case "Float":
                            (MemoryMap.Instance.GetFloat(name, MemoryType.Output) ?? throw new InvalidOperationException("Missing tag: " + name)).Value = 0f; break;
                        case "Int":
                            (MemoryMap.Instance.GetInt(name, MemoryType.Output) ?? throw new InvalidOperationException("Missing tag: " + name)).Value = 0; break;
                    }
                }
                MemoryMap.Instance.Update();
            }

            public static void Wait(MemoryBit running, bool expected, int cycle)
            {
                var clock = Stopwatch.StartNew();
                do
                {
                    MemoryMap.Instance.Update();
                    if (running.Value == expected) return;
                    Thread.Sleep(cycle);
                } while (clock.ElapsedMilliseconds < 15000);
                throw new TimeoutException("Factory I/O did not reach the requested Run/Stop state.");
            }

            public static void Stop(MemoryBit start, MemoryBit running, int cycle)
            {
                start.Value = false; MemoryMap.Instance.Update(); Thread.Sleep(500); Wait(running, false, cycle);
            }

            public static int Scans(Controller controller, MemoryBit running, int? count, RunOptions options,
                StreamWriter writer = null, LogSignals signals = null, Action firstScan = null, Action beforeScan = null)
            {
                var cycle = Stopwatch.StartNew(); var idle = Stopwatch.StartNew(); var elapsed = Stopwatch.StartNew();
                int scan = 0;
                void Log() => Csv.Write(writer, new[] { elapsed.ElapsedMilliseconds.ToString(CultureInfo.InvariantCulture),
                    scan.ToString(CultureInfo.InvariantCulture) }.Concat(signals.Read()));
                while (!controller.stopSignal && (!count.HasValue || scan < count.Value))
                {
                    beforeScan?.Invoke();
                    MemoryMap.Instance.Update();
                    if (running.Value)
                    {
                        controller.executionCount = scan;
                        controller.Execute((int)cycle.ElapsedMilliseconds);
                        if (scan == 0 && firstScan != null) { MemoryMap.Instance.Update(); firstScan(); }
                        if (writer != null && scan % options.CsvInterval == 0) Log();
                        controller.captureSignal = false;
                        scan++; cycle.Restart(); idle.Restart();
                    }
                    else if (idle.ElapsedMilliseconds > 15000) throw new TimeoutException("Factory I/O has not reported running for 15 seconds.");
                    Thread.Sleep(options.CycleTime);
                }
                MemoryMap.Instance.Update();
                if (writer != null) Log();
                return scan;
            }
        }

        public static class RunArtifacts
        {
            public static string LogPath(string folder, string name, bool overwrite, string batch)
            {
                Directory.CreateDirectory(folder);
                string stem = overwrite ? name : name + "_" + batch;
                string path = System.IO.Path.Combine(folder, stem + ".csv");
                if (overwrite) return path;
                for (int suffix = 1; File.Exists(path); suffix++)
                    path = System.IO.Path.Combine(folder, stem + "_" + suffix + ".csv");
                return path;
            }
            public static string VideoPath(string folder, string name, bool overwrite)
            {
                Directory.CreateDirectory(folder);
                string path = System.IO.Path.Combine(folder, name + ".mp4");
                if (overwrite) { if (File.Exists(path)) File.Delete(path); return path; }
                for (int suffix = 1; File.Exists(path); suffix++)
                    path = System.IO.Path.Combine(folder, name + "_" + suffix + ".mp4");
                return path;
            }
            public static void CopyManifest(ManipulationRun run, string folder)
            {
                if (run.Kind != "compound") return;
                string source = System.IO.Path.Combine(System.IO.Path.GetDirectoryName(run.FilePath), "manifest.json");
                if (!File.Exists(source)) return;
                Directory.CreateDirectory(folder);
                File.Copy(source, System.IO.Path.Combine(folder, "manifest.json"), true);
            }
        }

        public static class Runner
        {
            public static void FaultInjection(FaultOptions options)
            {
                if (options.ManipulationScans <= 0) throw new ArgumentException("ManipulationScans must be positive.");
                ManipulationRun[] runs = ManipulationFiles.Select(options);
                string batch = DateTime.Now.ToString("yyyyMMdd_HHmmss_fff", CultureInfo.InvariantCulture);
                WithScene(options, (start, pause, running) =>
                {
                    foreach (ManipulationRun run in runs)
                        Execute(run, options, options.ManipulationScans, "FaultInjection", options.OverwriteCsvLogs,
                            options.OverwriteRecordings, batch, start, pause, running);
                });
            }

            static void WithScene(RunOptions options, Action<MemoryBit, MemoryBit, MemoryBit> action)
            {
                try
                {
                    var map = MemoryMap.Instance;
                    action(map.GetBit(MemoryMap.BitCount - 16, MemoryType.Output),
                        map.GetBit(MemoryMap.BitCount - 48, MemoryType.Output),
                        map.GetBit(MemoryMap.BitCount - 16, MemoryType.Input));
                }
                finally { MemoryMap.Instance.Dispose(); }
            }

            static (int Scans, TimeSpan Elapsed) Execute(ManipulationRun run, RunOptions options, int? maxScans,
                string category, bool overwriteLogs, bool overwriteVideos, string batch,
                MemoryBit start, MemoryBit pause, MemoryBit running)
            {
                Controller controller = null;
                ScreenRecording recording = null;
                StreamWriter writer = null;
                try
                {
                    if (options.Recording)
                    {
                        string folder = run.Folder(options, "Videos", category);
                        RunArtifacts.CopyManifest(run, folder);
                        recording = new ScreenRecording(RunArtifacts.VideoPath(folder, run.Name, overwriteVideos));
                    }
                    pause.Value = false;
                    Simulation.Stop(start, running, options.CycleTime);
                    Simulation.ResetOutputs(run.FilePath);
                    start.Value = true; MemoryMap.Instance.Update();
                    Simulation.Wait(running, true, options.CycleTime);
                    controller = (Controller)Activator.CreateInstance(ManipulationFiles.ControllerType(run.Name));
                    MemoryMap.Instance.Update();
                    string message = "Running " + category + ": " + run.Name;
                    Console.WriteLine(message); Debug.WriteLine(message);
                    LogSignals signals = null;
                    if (options.Logging)
                    {
                        string folder = run.Folder(options, "Logs", category);
                        RunArtifacts.CopyManifest(run, folder);
                        string path = RunArtifacts.LogPath(folder, run.Name, overwriteLogs, batch);
                        signals = LogSignals.Discover(run.FilePath);
                        writer = new StreamWriter(new FileStream(path, overwriteLogs ? FileMode.Create : FileMode.CreateNew, FileAccess.Write));
                        Csv.Write(writer, new[] { "timestamp_ms", "execution_count" }.Concat(signals.Names));
                    }
                    var elapsed = Stopwatch.StartNew();
                    int scans = Simulation.Scans(controller, running, maxScans, options, writer, signals,
                        beforeScan: () => recording?.ThrowIfFailed());
                    elapsed.Stop();
                    return (scans, elapsed.Elapsed);
                }
                finally
                {
                    // Finalize the last video frame before the scene is stopped/reset.
                    try { recording?.Dispose(); }
                    finally
                    {
                        try { pause.Value = false; Simulation.Stop(start, running, options.CycleTime); }
                        finally
                        {
                            try { (controller as IDisposable)?.Dispose(); }
                            finally { writer?.Dispose(); }
                        }
                    }
                }
            }
        }

        public sealed class ScreenRecording : IDisposable
        {
            readonly Recorder recorder;
            readonly ManualResetEventSlim started = new ManualResetEventSlim(), finished = new ManualResetEventSlim();
            string error;
            bool requested, disposed;
            public ScreenRecording(string path)
            {
                Directory.CreateDirectory(System.IO.Path.GetDirectoryName(path));
                recorder = Recorder.CreateRecorder(new RecorderOptions { AudioOptions = new AudioOptions { IsAudioEnabled = false } });
                recorder.OnStatusChanged += (sender, e) => { if (e.Status == RecorderStatus.Recording) started.Set(); };
                recorder.OnRecordingComplete += (sender, e) => finished.Set();
                recorder.OnRecordingFailed += (sender, e) => { error = e.Error; started.Set(); finished.Set(); };
                try
                {
                    requested = true;
                    recorder.Record(path);
                    if (!started.Wait(TimeSpan.FromSeconds(15))) throw new TimeoutException("Screen recording did not start within 15 seconds.");
                    ThrowIfFailed();
                }
                catch { try { Dispose(); } catch { } throw; }
            }
            public void ThrowIfFailed()
            {
                string message = Volatile.Read(ref error);
                if (message != null) throw new InvalidOperationException("Screen recording failed: " + message);
            }
            public void Dispose()
            {
                if (disposed) return;
                disposed = true;
                try
                {
                    if (requested && !finished.IsSet)
                    {
                        recorder.Stop();
                        if (!finished.Wait(TimeSpan.FromSeconds(30))) throw new TimeoutException("Screen recording did not finish within 30 seconds.");
                    }
                    ThrowIfFailed();
                }
                finally { recorder.Dispose(); started.Dispose(); finished.Dispose(); }
            }
        }

    }
}
