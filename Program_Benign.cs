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
    class Program_Benign
    {
        static readonly BenignOptions Options = new BenignOptions
        {
            Root = @"D:\Code\factoryio-sdk-master\factoryio-sdk-master\samples\Controllers",
            Scene = "SortingStation", // ProductionLine, SortingStation, AutomatedWarehouse
            MaxScans = null, // Continuous execution; set 4000 for a bounded run.
            CycleTime = 8,
            CsvInterval = 1,
            Logging = false,
            Recording = false,
            Timing = false,
            OverwriteCsvLogs = true,
            OverwriteRecordings = true
        };

        static void Main(string[] args) => Runner.Benign(Options);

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

        public sealed class BenignOptions : RunOptions
        {
            // Null preserves continuous benign execution until stopSignal or the debugger stops it.
            public int? MaxScans { get; set; }
            public bool OverwriteCsvLogs { get; set; } = true;
            public bool OverwriteRecordings { get; set; } = true;
            public BenignOptions() { Logging = false; Timing = false; }
        }

        public static class ControllerScenes
        {
            public static string Validate(string scene)
            {
                string canonical = new[] { "ProductionLine", "SortingStation", "AutomatedWarehouse" }
                    .FirstOrDefault(name => string.Equals(name, scene, StringComparison.OrdinalIgnoreCase));
                return canonical ?? throw new ArgumentException("Unsupported scene: " + scene);
            }
            public static Type NominalType(string scene) => ControllerFiles.ControllerType(Validate(scene));
            public static void ValidateOptions(RunOptions options)
            {
                options.Scene = Validate(options.Scene);
                if (string.IsNullOrWhiteSpace(options.Root) || options.CycleTime <= 0 || options.CsvInterval <= 0)
                    throw new ArgumentException("Configure a root folder and positive cycle/CSV intervals.");
            }
        }

        public sealed class SceneRun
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

        static class ControllerFiles
        {
            public static Type ControllerType(string name) => typeof(Controller).Assembly.GetType("Controllers." + name, true);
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
            public static void CopyManifest(SceneRun run, string folder)
            {
                if (run.Kind != "compound") return;
                string source = System.IO.Path.Combine(System.IO.Path.GetDirectoryName(run.FilePath), "manifest.json");
                if (!File.Exists(source)) return;
                Directory.CreateDirectory(folder);
                File.Copy(source, System.IO.Path.Combine(folder, "manifest.json"), true);
            }
            public static void AppendBenignTiming(string root, string scene, int scans, TimeSpan elapsed)
            {
                string folder = System.IO.Path.Combine(root, "Logs", "Benign");
                Directory.CreateDirectory(folder);
                string path = System.IO.Path.Combine(folder, "benign_timing.csv");
                const string header = "scene,executions,duration_ms";
                if (!File.Exists(path) || new FileInfo(path).Length == 0) File.WriteAllText(path, header + Environment.NewLine);
                else
                {
                    using var parser = new TextFieldParser(path);
                    parser.SetDelimiters(","); parser.HasFieldsEnclosedInQuotes = true;
                    if (!parser.ReadFields().SequenceEqual(header.Split(',')))
                        throw new InvalidDataException("Unexpected benign timing schema: " + path);
                }
                using var writer = new StreamWriter(path, true);
                Csv.Write(writer, new[] { scene, scans.ToString(CultureInfo.InvariantCulture),
                    elapsed.TotalMilliseconds.ToString("F3", CultureInfo.InvariantCulture) });
            }
        }

        public static class Runner
        {
            public static void Benign(BenignOptions options)
            {
                ControllerScenes.ValidateOptions(options);
                if (options.MaxScans.HasValue && options.MaxScans <= 0) throw new ArgumentException("MaxScans must be positive or null.");
                string source = System.IO.Path.Combine(options.Root, "Scenes", options.Scene + ".cs");
                if (!File.Exists(source)) throw new FileNotFoundException("Nominal scene source not found.", source);
                ControllerScenes.NominalType(options.Scene);
                var run = new SceneRun { FilePath = source, GroupPath = "" };
                string batch = DateTime.Now.ToString("yyyyMMdd_HHmmss_fff", CultureInfo.InvariantCulture);
                WithScene(options, (start, pause, running) =>
                {
                    var result = Execute(run, options, options.MaxScans, "Benign", options.OverwriteCsvLogs,
                        options.OverwriteRecordings, batch, start, pause, running);
                    if (options.Timing) RunArtifacts.AppendBenignTiming(options.Root, options.Scene, result.Scans, result.Elapsed);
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

            static (int Scans, TimeSpan Elapsed) Execute(SceneRun run, RunOptions options, int? maxScans,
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
                    controller = (Controller)Activator.CreateInstance(ControllerFiles.ControllerType(run.Name));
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
