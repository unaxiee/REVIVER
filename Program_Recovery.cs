using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using EngineIO;

namespace Controllers
{
    // Scene-specific identification and recovery generation live in each scene module.
    class Program_Recovery
    {
        static readonly RecoveryOptions Options = new RecoveryOptions
        {
            Root = @"D:\Code\factoryio-sdk-master\factoryio-sdk-master\samples\Controllers",
            Scene = "PickPlaceXYZ",
            // Available groups: single, compound, compound/round1, compound/round2.
            Groups = new[] { "compound" },
            RunAll = false,
            Names = new string[]
            {
                "PickPlaceXYZ_Compound_K17_1a21795fd671.cs",
                "PickPlaceXYZ_Compound_K17_b620027d146f.cs",
                "PickPlaceXYZ_Compound_K18_54d6def251c8.cs"
            },
            ManipulationScans = 500,
            RecoveryScans = 2500,
            CycleTime = 8,
            CsvInterval = 1,
            Logging = true,
            Recording = false,
            Timing = true
        };

        static readonly Dictionary<string, IRecoverySceneModule> Modules =
            new Dictionary<string, IRecoverySceneModule>(StringComparer.OrdinalIgnoreCase)
            {
                ["PickPlaceXYZ"] = new PickPlaceXYZRecoverySceneModule(),
                ["ProductionLine"] = new ProductionLineRecoverySceneModule(),
                ["SortingStation"] = new SortingStationRecoverySceneModule(),
                ["AutomatedWarehouse"] = new AutomatedWarehouseRecoverySceneModule(),
                ["AssemblerAnalog"] = new AssemblerAnalogRecoverySceneModule
                {
                    DecisionCsvPath = Path.Combine(Options.Root, "Recovery", "AssemblerAnalog", "decision.csv")
                }
            };

        static void Main(string[] args)
        {
            if (!Modules.TryGetValue(Options.Scene, out IRecoverySceneModule module))
                throw new ArgumentException("Unsupported recovery scene: " + Options.Scene);
            if (module.RequiresManipulationLog && !Options.Logging)
                throw new InvalidOperationException("The selected scene requires manipulation logging.");
            if (Options.CycleTime <= 0 || Options.CsvInterval <= 0 || Options.ManipulationScans <= 0 || Options.RecoveryScans <= 0)
                throw new ArgumentException("Scan counts and intervals must be positive.");
            RecoveryRun[] runs = RecoveryFiles.Select(Options);
            if (module is AssemblerAnalogRecoverySceneModule assemblerAnalog)
                assemblerAnalog.ValidateDecisions(runs.Select(run => run.Name));
            string batch = DateTime.UtcNow.ToString("yyyyMMdd_HHmmss_fff");
            try
            {
                var map = MemoryMap.Instance;
                MemoryBit start = map.GetBit(MemoryMap.BitCount - 16, MemoryType.Output);
                MemoryBit pause = map.GetBit(MemoryMap.BitCount - 48, MemoryType.Output);
                MemoryBit running = map.GetBit(MemoryMap.BitCount - 16, MemoryType.Input);
                for (int i = 0; i < runs.Length; i++) RunOne(runs[i], module, batch, i == 0, start, pause, running);
            }
            finally { MemoryMap.Instance.Dispose(); }
        }

        static void RunOne(RecoveryRun run, IRecoverySceneModule module, string batch, bool coldStart,
            MemoryBit start, MemoryBit pause, MemoryBit running)
        {
            string outputFolder = run.Folder(Options, "Recovery");
            string timingPath = Path.Combine(outputFolder, "recovery_timing.csv");
            if (Options.Timing) RecoveryCsv.EnsureTiming(timingPath);
            var timing = new RecoveryTiming { Batch = batch, Name = run.Name, Kind = run.Kind, Size = run.Size, ColdStart = coldStart };
            Controller manipulated = null, recovery = null;
            RecoveryRecording recording = null;
            try
            {
                pause.Value = false;
                RecoverySimulation.Stop(start, running, Options.CycleTime);
                RecoverySimulation.ResetOutputs(run.FilePath);
                start.Value = true; MemoryMap.Instance.Update();
                RecoverySimulation.Wait(running, true, Options.CycleTime);
                timing.Stage = "manipulation";
                if (Options.Recording)
                    recording = new RecoveryRecording(Path.Combine(run.Folder(Options, "Videos", "Recovery"), run.Name + ".mp4"));
                manipulated = (Controller)Activator.CreateInstance(RecoveryFiles.ControllerType(run.Name));
                MemoryMap.Instance.Update();
                Progress("Running manipulation: " + run.Name);
                string logPath = null;
                if (Options.Logging)
                {
                    string folder = run.Folder(Options, "Logs");
                    Directory.CreateDirectory(folder);
                    logPath = Path.Combine(folder, run.Name + ".csv");
                    RecoverySignals signals = RecoverySignals.Discover(run.FilePath);
                    using var writer = new StreamWriter(logPath, false);
                    RecoveryCsv.Write(writer, new[] { "timestamp_ms", "execution_count" }.Concat(signals.Names));
                    RecoverySimulation.Scans(manipulated, running, Options.ManipulationScans, Options, writer, signals,
                        beforeScan: () => recording?.ThrowIfFailed());
                }
                else RecoverySimulation.Scans(manipulated, running, Options.ManipulationScans, Options,
                    beforeScan: () => recording?.ThrowIfFailed());

                pause.Value = true; MemoryMap.Instance.Update(); Thread.Sleep(500);
                Progress("Switching to recovery: " + run.Name);
                timing.SetupClock.Start();
                RecoveryObservation observation = timing.Measure("snapshot", () =>
                {
                    MemoryMap.Instance.Update();
                    return module.Capture(manipulated, logPath);
                });
                RecoverySelection selection = timing.Measure("state_identification", () => module.Identify(observation));
                timing.Conditions = selection.Conditions;
                timing.ExecutionStatus = selection.HasRecoveryOperations ? "not_started" : "not_applicable";
                if (!selection.Matched) { timing.Status = "no_match"; return; }
                RecoveryScript script = timing.Measure("controller_generation", () => module.Generate(
                    Path.Combine(Options.Root, "Scenes", module.SceneName + ".cs"), outputFolder, run.Name, observation, selection));
                string assembly = timing.Measure("controller_compilation", () => RecoveryCompiler.Compile(script));
                timing.Stage = "controller_deployment";
                timing.DeploymentClock.Start();
                recovery = RecoveryCompiler.Load(assembly, script.ClassName);
                pause.Value = false; MemoryMap.Instance.Update();
                RecoverySimulation.Scans(recovery, running, Options.RecoveryScans, Options,
                    firstScan: () => timing.DeploymentCompleted(recovery), beforeScan: () => recording?.ThrowIfFailed());
                timing.Status = recovery.stopSignal ? "controller_stopped" : "observation_completed";
            }
            catch (Exception ex) { timing.Status = "error"; timing.Error = ex.ToString(); }
            finally
            {
                timing.CaptureExecution(recovery);
                Exception cleanupFailure = null;
                try
                {
                    try { recording?.Dispose(); }
                    finally { pause.Value = false; RecoverySimulation.Stop(start, running, Options.CycleTime); }
                }
                catch (Exception ex)
                {
                    cleanupFailure = ex;
                    timing.Status = "error";
                    timing.Error += Environment.NewLine + ex;
                }
                finally
                {
                    try { (recovery as IDisposable)?.Dispose(); (manipulated as IDisposable)?.Dispose(); }
                    catch (Exception ex) { cleanupFailure = ex; timing.Status = "error"; timing.Error += Environment.NewLine + ex; }
                    finally { if (Options.Timing) RecoveryCsv.AppendTiming(timingPath, timing); }
                }
                if (cleanupFailure != null) throw new InvalidOperationException("Scene cleanup failed; batch stopped.", cleanupFailure);
            }
        }

        static void Progress(string message) { Console.WriteLine(message); Debug.WriteLine(message); }
    }
}
