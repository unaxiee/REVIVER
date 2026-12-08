using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Security;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using EngineIO;
using Microsoft.VisualBasic.FileIO;
using ScreenRecorderLib;

namespace Controllers
{
    public interface IRecoveryExecutionTiming
    {
        long? RecoveryStartTimestamp { get; }
        long? RecoveryEndTimestamp { get; }
        void StartRecoveryExecutionAfterDeployment();
    }

    public sealed class RecoveryObservation
    {
        public object Snapshot { get; set; }
        public object History { get; set; }
    }

    public sealed class RecoverySelection
    {
        public bool Matched { get; set; }
        public string Module { get; set; } = "no state match";
        public string Conditions { get; set; } = "";
        public object Decision { get; set; }
        public bool HasRecoveryOperations { get; set; }
    }

    public sealed class RecoveryScript
    {
        public string Path { get; }
        public string ClassName { get; }
        public RecoveryScript(string path, string className) { Path = path; ClassName = className; }
    }

    public interface IRecoverySceneModule
    {
        string SceneName { get; }
        bool RequiresManipulationLog { get; }
        RecoveryObservation Capture(Controller manipulated, string logPath);
        RecoverySelection Identify(RecoveryObservation observation);
        RecoveryScript Generate(string nominalPath, string outputFolder, string manipulationName,
            RecoveryObservation observation, RecoverySelection selection);
    }

    public static class RecoveryConditions
    {
        public static string Serialize(RecoveryObservation observation, string module)
        {
            var values = new Dictionary<string, object>();
            foreach (object source in new[] { observation.Snapshot, observation.History }.Where(value => value != null))
                foreach (PropertyInfo property in source.GetType().GetProperties())
                    if (property.CanRead && property.Name != "SampleCount")
                        values[property.Name] = property.GetValue(source);
            values["SelectedModule"] = module;
            return JsonSerializer.Serialize(values);
        }
    }

    public class ControllerRunOptions
    {
        public string Root { get; set; }
        public string Scene { get; set; }
        public int CycleTime { get; set; } = 8;
        public int CsvInterval { get; set; } = 1;
        public bool Logging { get; set; } = true;
        public bool Recording { get; set; }
        public bool Timing { get; set; } = true;
    }

    public class RecoveryOptions : ControllerRunOptions
    {
        public string[] Groups { get; set; } = new[] { "single", "compound", "compound/round1", "compound/round2" };
        public string[] Names { get; set; } = Array.Empty<string>();
        public bool RunAll { get; set; }
        public string[] Variables { get; set; } = Array.Empty<string>();
        public int[] CompoundSizes { get; set; } = Array.Empty<int>();
        public ManipulationFilter Filter { get; set; }
        public int ManipulationScans { get; set; } = 1500;
        public int RecoveryScans { get; set; } = 1500;
    }

    public sealed class ManipulationFilter
    {
        public string Variable { get; set; }
        public object Nominal { get; set; }
        public object Manipulated { get; set; }
        public int? SourceLine { get; set; }
    }





    public static class ControllerScenes
    {
        public static string Validate(string scene)
        {
            string canonical = new[] { "ProductionLine", "SortingStation", "AutomatedWarehouse", "AssemblerAnalog", "PickPlaceXYZ" }
                .FirstOrDefault(name => string.Equals(name, scene, StringComparison.OrdinalIgnoreCase));
            return canonical ?? throw new ArgumentException("Unsupported scene: " + scene);
        }
        public static Type NominalType(string scene) => RecoveryFiles.ControllerType(Validate(scene));
        public static void ValidateOptions(ControllerRunOptions options)
        {
            options.Scene = Validate(options.Scene);
            if (string.IsNullOrWhiteSpace(options.Root) || options.CycleTime <= 0 || options.CsvInterval <= 0)
                throw new ArgumentException("Configure a root folder and positive cycle/CSV intervals.");
        }
    }

    public sealed class RecoveryRun
    {
        public string FilePath { get; set; }
        public string GroupPath { get; set; }
        public string Name => System.IO.Path.GetFileNameWithoutExtension(FilePath);
        public string Kind => GroupPath.Length == 0 ? "single" : "compound";
        public string Size => Regex.Match(Name, @"_Compound_K(\d+)_") is Match match && match.Success
            ? match.Groups[1].Value : "1";
        public string Folder(ControllerRunOptions options, params string[] prefix) =>
            System.IO.Path.Combine(new[] { options.Root }.Concat(prefix).Concat(new[] { options.Scene, GroupPath }).ToArray());
    }

    public static class RecoveryFiles
    {
        public static RecoveryRun[] Select(RecoveryOptions options)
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
                            .Select(file => new RecoveryRun { FilePath = file, GroupPath = group })
                        : Enumerable.Empty<RecoveryRun>();
                }).ToArray();
            RecoveryRun[] selected;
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
            foreach (RecoveryRun run in selected)
                if (!typeof(Controller).IsAssignableFrom(ControllerType(run.Name)))
                    throw new InvalidOperationException("Selected class is not a controller: " + run.Name);
            return selected;
        }

        public static Type ControllerType(string name) => typeof(Controller).Assembly.GetType("Controllers." + name, true);
    }

    public static class ManipulationNames
    {
        public static bool Matches(RecoveryRun run, RecoveryOptions options)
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

    public sealed class RecoveryTiming
    {
        public string Batch, Name, Kind, Size, Conditions = "", Status = "error", Error = "", Stage = "reset";
        public bool ColdStart;
        public double? Snapshot, Identification, Generation, Compilation, Deployment, Total, Execution;
        public string ExecutionStatus = "not_applicable";
        public Stopwatch SetupClock { get; } = new Stopwatch();
        public Stopwatch DeploymentClock { get; } = new Stopwatch();

        public T Measure<T>(string stage, Func<T> action)
        {
            Stage = stage;
            var watch = Stopwatch.StartNew();
            try { return action(); }
            finally
            {
                double elapsed = watch.Elapsed.TotalMilliseconds;
                switch (stage)
                {
                    case "snapshot": Snapshot = elapsed; break;
                    case "state_identification": Identification = elapsed; break;
                    case "controller_generation": Generation = elapsed; break;
                    case "controller_compilation": Compilation = elapsed; break;
                }
            }
        }

        public void DeploymentCompleted(Controller controller)
        {
            DeploymentClock.Stop();
            SetupClock.Stop();
            Deployment = DeploymentClock.Elapsed.TotalMilliseconds;
            Total = SetupClock.Elapsed.TotalMilliseconds;
            Stage = "recovery_observation";
            (controller as IRecoveryExecutionTiming)?.StartRecoveryExecutionAfterDeployment();
        }

        public void CaptureExecution(Controller controller)
        {
            if (!(controller is IRecoveryExecutionTiming timed)) return;
            ExecutionStatus = !timed.RecoveryStartTimestamp.HasValue ? "not_started"
                : !timed.RecoveryEndTimestamp.HasValue ? "not_completed" : "completed";
            if (ExecutionStatus == "completed")
                Execution = Math.Max(0, timed.RecoveryEndTimestamp.Value - timed.RecoveryStartTimestamp.Value)
                    * 1000.0 / Stopwatch.Frequency;
        }

        public string[] Fields()
        {
            string Number(double? value) => value?.ToString("F6", CultureInfo.InvariantCulture) ?? "";
            return new[] { Batch, Name, Kind, Size, ColdStart.ToString(), Conditions,
                Number(Snapshot), Number(Identification), Number(Generation), Number(Compilation),
                Number(Deployment), Number(Total), Status, Error, Number(Execution), ExecutionStatus };
        }
    }

    public static class RecoveryCsv
    {
        public const string TimingHeader = "batch_id,manipulation,type,k,cold_start,matched_conditions,snapshot_ms,state_identification_ms,controller_generation_ms,controller_compilation_ms,controller_deployment_ms,total_recovery_setup_ms,status,error,recovery_execution_ms,recovery_execution_status";
        public static string Escape(string value)
        {
            value = value ?? "";
            return value.IndexOfAny(new[] { ',', '"', '\r', '\n' }) < 0
                ? value : "\"" + value.Replace("\"", "\"\"") + "\"";
        }
        public static void Write(StreamWriter writer, IEnumerable<string> values)
        {
            writer.WriteLine(string.Join(",", values.Select(Escape)));
            writer.Flush();
        }
        public static void AppendTiming(string path, RecoveryTiming timing)
        {
            using var writer = new StreamWriter(path, true);
            Write(writer, timing.Fields());
        }
        public static void EnsureTiming(string path)
        {
            Directory.CreateDirectory(System.IO.Path.GetDirectoryName(path));
            if (!File.Exists(path) || new FileInfo(path).Length == 0)
            {
                File.WriteAllText(path, TimingHeader + Environment.NewLine);
                return;
            }
            using var parser = new TextFieldParser(path);
            parser.SetDelimiters(","); parser.HasFieldsEnclosedInQuotes = true; parser.TrimWhiteSpace = false;
            string[] old = parser.ReadFields(), expected = TimingHeader.Split(',');
            if (old.SequenceEqual(expected)) return;
            if (old.Length > 0 && old[0] == "manipulation" && old.Contains("compilation_load_ms"))
            {
                parser.Close();
                string backup = System.IO.Path.Combine(System.IO.Path.GetDirectoryName(path), "recovery_timing_legacy.csv");
                int count = 1;
                while (File.Exists(backup)) backup = System.IO.Path.Combine(System.IO.Path.GetDirectoryName(path), $"recovery_timing_legacy_{count++}.csv");
                File.Move(path, backup);
                File.WriteAllText(path, TimingHeader + Environment.NewLine);
                return;
            }
            string[] required = expected.Take(14).ToArray();
            if (old.Distinct().Count() != old.Length || required.Any(column => !old.Contains(column))
                || old.Any(column => !expected.Contains(column) && column != "stage"))
                throw new InvalidDataException("Unexpected timing CSV schema: " + path);
            string temporary = path + ".schema-upgrade.tmp";
            try
            {
                using (var writer = new StreamWriter(temporary, false))
                {
                    writer.WriteLine(TimingHeader);
                    while (!parser.EndOfData)
                    {
                        string[] row = parser.ReadFields();
                        if (row.SequenceEqual(old)) continue;
                        if (row.Length != old.Length) throw new InvalidDataException("Invalid historical timing row; original preserved.");
                        Write(writer, expected.Select(column =>
                        {
                            int index = Array.IndexOf(old, column);
                            return index >= 0 ? row[index] : column == "recovery_execution_status" ? "not_recorded" : "";
                        }));
                    }
                }
                parser.Close();
                File.Move(temporary, path, true);
            }
            finally { if (File.Exists(temporary)) File.Delete(temporary); }
        }
    }

    public sealed class RecoverySignals
    {
        public readonly List<string> Names = new List<string>();
        readonly List<Func<string>> readers = new List<Func<string>>();
        public IEnumerable<string> Read() => readers.Select(read => read());
        public static RecoverySignals Discover(string sourcePath)
        {
            var result = new RecoverySignals();
            foreach (Match match in RecoverySimulation.Declarations(File.ReadAllText(sourcePath)))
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

    public static class RecoverySimulation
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

        public static int Scans(Controller controller, MemoryBit running, int? count, ControllerRunOptions options,
            StreamWriter writer = null, RecoverySignals signals = null, Action firstScan = null, Action beforeScan = null)
        {
            var cycle = Stopwatch.StartNew(); var idle = Stopwatch.StartNew(); var elapsed = Stopwatch.StartNew();
            int scan = 0;
            void Log() => RecoveryCsv.Write(writer, new[] { elapsed.ElapsedMilliseconds.ToString(CultureInfo.InvariantCulture),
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

    public static class RecoveryCompiler
    {
        public static string Compile(RecoveryScript script)
        {
            string key;
            using (var hash = SHA256.Create())
                key = BitConverter.ToString(hash.ComputeHash(Encoding.UTF8.GetBytes(System.IO.Path.GetFullPath(script.Path))))
                    .Replace("-", "").Substring(0, 12);
            string folder = System.IO.Path.Combine(System.IO.Path.GetDirectoryName(script.Path), ".runtime_build", "build_" + key);
            Directory.CreateDirectory(folder);
            string projectPath = System.IO.Path.Combine(folder, "RecoveryController.csproj"), output = System.IO.Path.Combine(folder, "bin");
            string Xml(string value) => SecurityElement.Escape(value);
            File.WriteAllText(projectPath, $@"<Project Sdk=""Microsoft.NET.Sdk"">
  <PropertyGroup><TargetFramework>net5.0-windows</TargetFramework><OutputType>Library</OutputType><PlatformTarget>x64</PlatformTarget><EnableDefaultCompileItems>false</EnableDefaultCompileItems><AssemblyName>{Xml(script.ClassName)}</AssemblyName></PropertyGroup>
  <ItemGroup>
    <Compile Include=""{Xml(script.Path)}"" />
    <Reference Include=""Controllers""><HintPath>{Xml(typeof(Controller).Assembly.Location)}</HintPath></Reference>
    <Reference Include=""Engine IO""><HintPath>{Xml(typeof(MemoryMap).Assembly.Location)}</HintPath></Reference>
  </ItemGroup>
</Project>");
            var info = new ProcessStartInfo("dotnet", $"build \"{projectPath}\" -c Debug -o \"{output}\"")
            { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true, CreateNoWindow = true };
            using var process = Process.Start(info);
            var stdout = process.StandardOutput.ReadToEndAsync(); var stderr = process.StandardError.ReadToEndAsync();
            process.WaitForExit();
            string outputText = stdout.GetAwaiter().GetResult(), errorText = stderr.GetAwaiter().GetResult();
            if (process.ExitCode != 0) throw new InvalidOperationException("Runtime build failed.\n" + outputText + errorText);
            string assembly = System.IO.Path.Combine(output, script.ClassName + ".dll");
            if (!File.Exists(assembly)) throw new FileNotFoundException("Runtime assembly was not produced.", assembly);
            return assembly;
        }

        public static Controller Load(string assembly, string className) =>
            (Controller)Activator.CreateInstance(Assembly.LoadFrom(assembly).GetType("Controllers." + className, true));
    }





    public sealed class RecoveryRecording : IDisposable
    {
        readonly Recorder recorder;
        readonly ManualResetEventSlim started = new ManualResetEventSlim(), finished = new ManualResetEventSlim();
        string error;
        bool requested, disposed;
        public RecoveryRecording(string path)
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
