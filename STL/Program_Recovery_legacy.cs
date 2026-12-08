//-----------------------------------------------------------------------------
// FACTORY I/O (SDK)
//
// Shared recovery runner for the supported scenes.
//-----------------------------------------------------------------------------

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;

using ScreenRecorderLib;

using EngineIO;

namespace Controllers
{
    class Program_Recovery_legacy
    {
        private sealed class CsvSignal
        {
            public string Name { get; }
            public Func<string> ReadValue { get; }

            public CsvSignal(string name, Func<string> readValue)
            {
                Name = name;
                ReadValue = readValue;
            }
        }

        sealed class ManipulationRun
        {
            public string FilePath { get; set; }
            public string CompletedManipulationLogPath { get; set; }
            public string CompoundRound { get; set; }
            public string Label { get; set; }
            public string Split { get; set; }
        }

        sealed class RunTiming
        {
            public string Name, Stage = "reset", Status = "error", Error = "", Conditions = "", Module = "";
            public bool ColdStart;
            public double? Snapshot, Identification, Generation, Compilation, Deployment, Total;
            public double? RecoveryExecution;
            public string RecoveryExecutionStatus = "not_applicable";
            public Stopwatch SetupClock = new Stopwatch();
            public Stopwatch DeploymentClock = new Stopwatch();
        }
        static RunTiming activeTiming;
        static readonly string timingBatchId = DateTime.UtcNow.ToString("yyyyMMdd_HHmmss_fff");
        static string DetailedTimingPath => Path.Combine(recoveryScriptRoot, "recovery_timing.csv");
        static bool UsesDetailedRecoveryTiming => sceneName == "ProductionLine" || sceneName == "SortingStation" || sceneName == "AutomatedWarehouse";

        static Recorder _rec;

        public const int CycleTime = 8;
        public const int CsvLogIntervalExecutions = 1;
        public const int PauseAtExecutionCount = 1500;
        public const int MaxRecoveryExecutions = 1500;
        public const bool EnableRecording = false;
        public const bool EnableManipulatedControllerLogging = true;
        public static readonly bool EnableRecoveryTimingLogging = true;

        static readonly string controllerRoot = @"D:\Code\factoryio-sdk-master\factoryio-sdk-master\samples\Controllers";
        static readonly string sceneName = "AutomatedWarehouse";
        static readonly bool UseCompoundManipulations = true;
        static bool activeUseCompoundManipulations = UseCompoundManipulations;
        static readonly string compoundRound = "Round2";
        static string activeCompoundRound = compoundRound;
        static readonly bool RunAllSelectedManipulations = false;
        static readonly string manipulationRoot = Path.Combine(controllerRoot, "Manipulations");
        static string recoveryScriptRoot => activeUseCompoundManipulations
            ? Path.Combine(controllerRoot, "Recovery", sceneName, "Compound",
                sceneName == "AutomatedWarehouse" ? activeCompoundRound : "")
            : Path.Combine(controllerRoot, "Recovery", sceneName);
        static readonly string recoveryOriginalLogRoot = Path.Combine(controllerRoot, "Logs", "FaultInjection");
        static readonly string recoveryEnhancedLogRoot = Path.Combine(controllerRoot, "Logs", "Recovery", "enhanced");
        static readonly string enhanceCsvScriptPath = Path.Combine(controllerRoot, "Logs", "enhance_csv_with_box_positions.py");
        static readonly string videoRoot = Path.Combine(controllerRoot, "Videos", "Recovery");
        static readonly string inventoryCsvPath = Path.Combine(controllerRoot, "clusters_csv_inventory.csv");
        static readonly string[] specificInventoryLabels =
        {
        
        };
        static readonly string[] specificInventorySplits =
        {
        
        };
        // Filenames without .cs, for the scene selected above. All scenes use this list.
        // PickPlaceXYZ selections must also appear in clusters_csv_inventory.csv.
        static readonly string[] specificManipulationNames =
        {
            "AutomatedWarehouse_rtAtMiddle_false_L94",
            "AutomatedWarehouse_targetPosition_delivery_0",
            "AutomatedWarehouse_Compound_K3_04a66fdf59b4"
        };
        static readonly string[] specificManipulationNameFragments =
        {

        };
        static readonly string[] excludedManipulationNameFragments =
        {
        
        };

        sealed class RecoveryScene
        {
            public Func<string, ManipulationRun[]> SelectRuns { get; set; }
            public Func<Controller, ManipulationRun, RecoverySetup> Prepare { get; set; }
            public Action<string, string> EnhanceLog { get; set; }
        }

        sealed class RecoverySetup
        {
            public Func<Controller> CreateController { get; set; }
            public string Module { get; set; }
            public TimeSpan StateIdentificationElapsed { get; set; }
            public TimeSpan ModuleIdentificationElapsed { get; set; }
            public TimeSpan ScriptWriteElapsed { get; set; }
            public RecoveryRobustnessLog Robustness { get; set; }
        }

        static RecoveryScene GetRecoveryScene(string name)
        {
            var scenes = new Dictionary<string, RecoveryScene>(StringComparer.OrdinalIgnoreCase)
            {
                ["PickPlaceXYZ"] = new RecoveryScene
                {
                    SelectRuns = ReadInventoryManipulationRuns,
                    Prepare = PreparePickPlaceXYZRecovery,
                    EnhanceLog = EnhanceRecoveryLog
                },
                ["ProductionLine"] = new RecoveryScene
                {
                    SelectRuns = ReadSelectedManipulationRuns,
                    Prepare = PrepareProductionLineRecovery,
                    EnhanceLog = (original, enhanced) => { }
                },
                ["AutomatedWarehouse"] = new RecoveryScene
                {
                    SelectRuns = ReadSelectedManipulationRuns,
                    Prepare = PrepareAutomatedWarehouseRecovery,
                    EnhanceLog = (original, enhanced) => { }
                },
                ["SortingStation"] = new RecoveryScene
                {
                    SelectRuns = ReadSelectedManipulationRuns,
                    Prepare = PrepareSortingStationRecovery,
                    EnhanceLog = (original, enhanced) => { }
                },
                ["AssemblerAnalog"] = new RecoveryScene
                {
                    SelectRuns = ReadSelectedManipulationRuns,
                    Prepare = PrepareAssemblerAnalogRecovery,
                    EnhanceLog = (original, enhanced) => { }
                }
            };
            if (!scenes.TryGetValue(name, out RecoveryScene scene))
                throw new InvalidOperationException($"Unsupported recovery scene '{name}'.");
            return scene;
        }

        static void Main(string[] args)
        {
            RecoveryScene scene = GetRecoveryScene(sceneName);
            string manipulationFolder = UseCompoundManipulations
                ? Path.Combine(manipulationRoot, sceneName, "Compound", compoundRound)
                : Path.Combine(manipulationRoot, sceneName);
            ManipulationRun[] runs = scene.SelectRuns(manipulationFolder);
            if (runs.Length == 0)
                throw new InvalidOperationException($"No recovery manipulations selected for {sceneName}.");
            // Resolve all selected classes before changing the simulation.
            foreach (ManipulationRun run in runs)
            {
                string name = Path.GetFileNameWithoutExtension(run.FilePath);
                Type type = Type.GetType("Controllers." + name, true);
                if (!typeof(Controller).IsAssignableFrom(type))
                    throw new InvalidOperationException($"{name} is not a controller.");
            }
            MemoryBit start = MemoryMap.Instance.GetBit(MemoryMap.BitCount - 16, MemoryType.Output);
            MemoryBit pause = MemoryMap.Instance.GetBit(MemoryMap.BitCount - 48, MemoryType.Output);
            MemoryBit running = MemoryMap.Instance.GetBit(MemoryMap.BitCount - 16, MemoryType.Input);
            try
            {
                foreach (ManipulationRun run in runs)
                {
                    string name = Path.GetFileNameWithoutExtension(run.FilePath);
                    activeTiming = new RunTiming { Name = name, ColdStart = run == runs[0] };
                    activeCompoundRound = run.CompoundRound ?? compoundRound;
                    activeUseCompoundManipulations = sceneName == "AutomatedWarehouse"
                        ? run.CompoundRound != null : UseCompoundManipulations;
                    InitializeRecoveryTimingLog();
                    Controller manipulated = null;
                    try
                    {
                        pause.Value = false;
                        Shutdown(start);
                        WaitForRunState(running, false);
                        ClearSceneOutputs(run.FilePath);
                        SwitchToRun(start, running);
                        activeTiming.Stage = "manipulation";
                        if (EnableRecording)
                            CreateRecording(Path.Combine(videoRoot, sceneName), name);
                        manipulated = (Controller)Activator.CreateInstance(Type.GetType("Controllers." + name, true));
                        MemoryMap.Instance.Update();
                        Console.WriteLine($"Running manipulation: {name}");
                        Debug.WriteLine($"Running manipulation: {name}");
                        string relativeFolder = Path.GetDirectoryName(Path.GetRelativePath(manipulationFolder, run.FilePath)) ?? string.Empty;
                        if (UseCompoundManipulations && sceneName == "AutomatedWarehouse")
                            relativeFolder = ""; // Each run's round is already included in logFolder.
                        string logFolder = activeUseCompoundManipulations
                            ? Path.Combine(sceneName, "Compound", sceneName == "AutomatedWarehouse" ? activeCompoundRound : "")
                            : sceneName;
                        string csvPath = Path.Combine(recoveryOriginalLogRoot, logFolder, relativeFolder, name + ".csv");
                        string enhancedPath = Path.Combine(recoveryEnhancedLogRoot, logFolder, relativeFolder, name + ".csv");
                        List<CsvSignal> signals = EnableManipulatedControllerLogging
                            ? DiscoverLoggedSignals(run.FilePath, manipulated) : new List<CsvSignal>();
                        StreamWriter writer = null;
                        try
                        {
                            if (EnableManipulatedControllerLogging)
                            {
                                Directory.CreateDirectory(Path.GetDirectoryName(csvPath));
                                writer = new StreamWriter(csvPath, false);
                                WriteCsvHeader(writer, signals);
                            }
                            RunControllerScans(manipulated, running, PauseAtExecutionCount, writer, signals);
                        }
                        finally
                        {
                            writer?.Dispose();
                        }
                        // Only expose a log written and closed during this run, never a previous CSV.
                        run.CompletedManipulationLogPath = EnableManipulatedControllerLogging ? csvPath : null;
                        if (EnableManipulatedControllerLogging)
                            scene.EnhanceLog(csvPath, enhancedPath);

                        pause.Value = true;
                        MemoryMap.Instance.Update();
                        Thread.Sleep(500);
                        Console.WriteLine($"Switching to recovery: {name}");
                        Debug.WriteLine($"Switching to recovery: {name}");
                        activeTiming.Stage = "snapshot";
                        activeTiming.SetupClock.Start();
                        RecoverySetup setup = scene.Prepare(manipulated, run);
                        if (setup.CreateController == null)
                        {
                            activeTiming.Status = "no_match";
                            AppendSetupTiming(run, setup, TimeSpan.Zero, TimeSpan.Zero);
                            continue;
                        }
                        Stopwatch compilation = Stopwatch.StartNew();
                        Controller recovery = setup.CreateController();
                        compilation.Stop();
                        pause.Value = false;
                        MemoryMap.Instance.Update();
                        try
                        {
                            RunControllerScans(recovery, running, MaxRecoveryExecutions, firstScanCompleted: () =>
                            {
                                activeTiming.DeploymentClock.Stop();
                                (recovery as ISortingStationTimedRecovery)?.StartRecoveryExecutionAfterDeployment();
                                (recovery as IAutomatedWarehouseTimedRecovery)?.StartRecoveryExecutionAfterDeployment();
                                activeTiming.SetupClock.Stop();
                                activeTiming.Deployment = activeTiming.DeploymentClock.Elapsed.TotalMilliseconds;
                                activeTiming.Total = activeTiming.SetupClock.Elapsed.TotalMilliseconds;
                                activeTiming.Stage = "recovery_observation";
                            });
                            activeTiming.Status = recovery.stopSignal ? "controller_stopped" : "observation_completed";
                        }
                        finally
                        {
                            CaptureSortingStationRecoveryExecution(recovery);
                            CaptureAutomatedWarehouseRecoveryExecution(recovery);
                            (recovery as IDisposable)?.Dispose();
                        }
                        AppendSetupTiming(run, setup, compilation.Elapsed, GetAdditionalRecoveryModuleExecutionElapsed(recovery));
                    }
                    catch (Exception ex)
                    {
                        activeTiming.Status = "error";
                        activeTiming.Error = ex.ToString();
                    }
                    finally
                    {
                        try
                        {
                            pause.Value = false;
                            Shutdown(start);
                            WaitForRunState(running, false);
                            (manipulated as IDisposable)?.Dispose();
                            if (EnableRecording)
                                EndRecording();
                        }
                        catch (Exception ex)
                        {
                            activeTiming.Status = "error";
                            activeTiming.Stage = "cleanup";
                            activeTiming.Error += Environment.NewLine + ex;
                            AppendDetailedTiming();
                            throw; // Do not continue a batch after an unconfirmed reset.
                        }
                        AppendDetailedTiming();
                    }
                }
            }
            finally
            {
                MemoryMap.Instance.Dispose();
            }
        }

        static ManipulationRun[] ReadSelectedManipulationRuns(string folder)
        {
            if (RunAllSelectedManipulations)
                return Directory.GetFiles(folder, sceneName + "_*.cs", SearchOption.TopDirectoryOnly)
                    .OrderBy(path => Path.GetFileName(path), StringComparer.Ordinal)
                    .Select(path => new ManipulationRun
                    {
                        FilePath = path, Label = "", Split = "",
                        CompoundRound = UseCompoundManipulations && sceneName == "AutomatedWarehouse"
                            ? Path.GetFileName(Path.GetDirectoryName(path)) : null
                    }).ToArray();
            if (specificManipulationNames.Length == 0)
                throw new InvalidOperationException("Configure specificManipulationNames before running recovery.");
            return specificManipulationNames.Distinct(StringComparer.OrdinalIgnoreCase).Select(name =>
            {
                if (Path.GetFileName(name) != name || !name.StartsWith(sceneName + "_", StringComparison.Ordinal))
                    throw new ArgumentException($"Invalid {sceneName} manipulation name: {name}");
                string path = Path.Combine(folder, name + ".cs");
                if (UseCompoundManipulations && sceneName == "AutomatedWarehouse")
                {
                    string compoundRoot = Path.Combine(manipulationRoot, sceneName, "Compound");
                    string[] matches = new[] { "Round1", "Round2" }
                        .Select(round => Path.Combine(compoundRoot, round, name + ".cs"))
                        .Where(File.Exists).ToArray();
                    if (matches.Length > 1)
                        throw new InvalidOperationException($"Manipulation appears in multiple rounds: {name}");
                    if (matches.Length == 1) path = matches[0];
                    else
                    {
                        string singlePath = Path.Combine(manipulationRoot, sceneName, name + ".cs");
                        if (File.Exists(singlePath)) path = singlePath;
                    }
                }
                if (!File.Exists(path))
                    throw new FileNotFoundException("Recovery manipulation not found.", path);
                return new ManipulationRun
                {
                    FilePath = path, Label = "", Split = "",
                    CompoundRound = UseCompoundManipulations && sceneName == "AutomatedWarehouse"
                        && name.Contains("_Compound_", StringComparison.Ordinal)
                        ? Path.GetFileName(Path.GetDirectoryName(path)) : null
                };
            }).ToArray();
        }

        static string FormatSortingStationConditions(SortingStationSnapshot snapshot, string selectedModule)
        {
            // JSON retains actual Boolean/integer values and represents unavailable history as null.
            return System.Text.Json.JsonSerializer.Serialize(new
            {
                EntryConveyorForward = snapshot.EntryConveyor,
                ExitConveyorForward = snapshot.ExitConveyorForward,
                Sorter1Turn = snapshot.Sorter1Turn,
                SortersStopped = snapshot.SortersStopped,
                VisionSensor = snapshot.VisionSensor,
                VisionAlwaysZeroInLog = snapshot.VisionAlwaysZeroInLog,
                StableDetectedColorInLog = snapshot.StableDetectedColorInLog,
                VisionNonzeroSegmentsInLog = snapshot.VisionNonzeroSegmentsInLog,
                FirstNonzeroColorInLog = snapshot.FirstNonzeroColorInLog,
                SecondNonzeroColorInLog = snapshot.SecondNonzeroColorInLog,
                LastNonzeroColorInLog = snapshot.LastNonzeroColorInLog,
                AtExitTriggerCountInLog = snapshot.AtExitTriggerCountInLog,
                SelectedModule = selectedModule
            });
        }

        static RecoverySetup PrepareSortingStationRecovery(Controller controller, ManipulationRun run)
        {
            activeTiming.Stage = "snapshot";
            Stopwatch snapshotClock = Stopwatch.StartNew();
            SortingStationSnapshot snapshot = SortingStationSnapshot.Read();
            SortingStationVisionHistory visionHistory = SortingStationRecoveryStateDecider.ReadVisionHistory(
                run.CompletedManipulationLogPath);
            snapshot.VisionAlwaysZeroInLog = visionHistory.AlwaysZero;
            snapshot.StableDetectedColorInLog = visionHistory.StableNonzeroColorAfterZero;
            snapshot.VisionNonzeroSegmentsInLog = visionHistory.NonzeroSegmentCount;
            snapshot.LastNonzeroColorInLog = visionHistory.LastNonzeroColor;
            snapshot.FirstNonzeroColorInLog = visionHistory.FirstNonzeroColor;
            snapshot.SecondNonzeroColorInLog = visionHistory.SecondNonzeroColor;
            snapshot.FinalVisionValueInLog = visionHistory.FinalVisionValue;
            snapshot.AtExitTriggerCountInLog = visionHistory.AtExitTriggerCount;
            snapshotClock.Stop();
            // Snapshot timing includes reading the completed manipulation log.
            activeTiming.Snapshot = snapshotClock.Elapsed.TotalMilliseconds;
            activeTiming.Stage = "state_identification";
            Stopwatch identification = Stopwatch.StartNew();
            SortingStationRecoveryDecision decision = SortingStationRecoveryStateDecider.Decide(snapshot);
            identification.Stop();
            activeTiming.Identification = identification.Elapsed.TotalMilliseconds;
            activeTiming.Module = !decision.StateIdentificationSatisfied ? "no state match"
                : decision.RestoreSecondSorting ? nameof(SortingStationRestoreSecondSortingRecoveryModule)
                : decision.RestoreSecondFeeding ? nameof(SortingStationRestoreSecondFeedingRecoveryModule)
                : decision.StackOnFeedingWithTurn ? nameof(SortingStationStackOnFeedingWithTurnRecoveryModule)
                : decision.SeparateOnFeeding ? nameof(SortingStationSeparateOnFeedingRecoveryModule)
                : decision.SeparateSortingFeeding ? nameof(SortingStationSeparateSortingFeedingRecoveryModule)
                : decision.StackOnFeeding ? nameof(SortingStationStackOnFeedingRecoveryModule)
                : decision.StackOnSorting ? nameof(SortingStationStackOnSortingRecoveryModule)
                : decision.RestoreSorting ? nameof(SortingStationRestoreSortingRecoveryModule)
                : nameof(SortingStationRestoreFeedingRecoveryModule);
            activeTiming.Conditions = FormatSortingStationConditions(snapshot, activeTiming.Module);
            if (!decision.StateIdentificationSatisfied)
                return new RecoverySetup { Module = "no state match", StateIdentificationElapsed = identification.Elapsed };
            activeTiming.Stage = "controller_generation";
            Stopwatch writing = Stopwatch.StartNew();
            string nominalPath = Path.Combine(controllerRoot, "Scenes", "SortingStation.cs");
            string manipulationName = Path.GetFileNameWithoutExtension(run.FilePath);
            var script = decision.RestoreSecondSorting
                ? SortingStationRestoreSecondSortingRecoveryModule.Write(
                    nominalPath, recoveryScriptRoot, manipulationName, snapshot, decision)
                : decision.RestoreSecondFeeding
                ? SortingStationRestoreSecondFeedingRecoveryModule.Write(
                    nominalPath, recoveryScriptRoot, manipulationName, snapshot, decision)
                : decision.StackOnFeedingWithTurn
                ? SortingStationStackOnFeedingWithTurnRecoveryModule.Write(
                    nominalPath, recoveryScriptRoot, manipulationName, snapshot, decision)
                : decision.SeparateOnFeeding
                ? SortingStationSeparateOnFeedingRecoveryModule.Write(
                    nominalPath, recoveryScriptRoot, manipulationName, snapshot, decision)
                : decision.SeparateSortingFeeding
                ? SortingStationSeparateSortingFeedingRecoveryModule.Write(
                    nominalPath, recoveryScriptRoot, manipulationName, snapshot, decision)
                : decision.StackOnFeeding
                ? SortingStationStackOnFeedingRecoveryModule.Write(
                    nominalPath, recoveryScriptRoot, manipulationName, snapshot, decision)
                : decision.StackOnSorting
                ? SortingStationStackOnSortingRecoveryModule.Write(
                    nominalPath, recoveryScriptRoot, manipulationName, snapshot, decision)
                : decision.RestoreSorting
                ? SortingStationRestoreSortingRecoveryModule.Write(
                    nominalPath, recoveryScriptRoot, manipulationName, snapshot, decision)
                : SortingStationRestoreFeedingRecoveryModule.Write(
                    nominalPath, recoveryScriptRoot, manipulationName, snapshot, decision);
            writing.Stop();
            activeTiming.Generation = writing.Elapsed.TotalMilliseconds;
            return new RecoverySetup
            {
                Module = activeTiming.Module,
                StateIdentificationElapsed = identification.Elapsed,
                ScriptWriteElapsed = writing.Elapsed,
                CreateController = () =>
                {
                    activeTiming.Stage = "controller_compilation";
                    Stopwatch compileClock = Stopwatch.StartNew();
                    string assemblyPath = CompileRecoveryScript(script.Path, script.ClassName);
                    compileClock.Stop();
                    activeTiming.Compilation = compileClock.Elapsed.TotalMilliseconds;
                    activeTiming.Stage = "controller_deployment";
                    activeTiming.DeploymentClock.Start();
                    Type type = Assembly.LoadFrom(assemblyPath).GetType("Controllers." + script.ClassName, true);
                    return (Controller)Activator.CreateInstance(type);
                }
            };
        }

        static RecoverySetup PrepareAutomatedWarehouseRecovery(Controller controller, ManipulationRun run)
        {
            activeTiming.Stage = "snapshot";
            Stopwatch snapshotClock = Stopwatch.StartNew();
            AutomatedWarehouseFeedingHistory history = AutomatedWarehouseRecoveryStateDecider.ReadFeedingHistory(
                run.CompletedManipulationLogPath);
            AutomatedWarehouseSnapshot snapshot = AutomatedWarehouseSnapshot.Read(controller);
            snapshotClock.Stop();
            activeTiming.Snapshot = snapshotClock.Elapsed.TotalMilliseconds;
            activeTiming.Stage = "state_identification";
            Stopwatch identification = Stopwatch.StartNew();
            AutomatedWarehouseRecoveryDecision decision = AutomatedWarehouseRecoveryStateDecider.Decide(history, snapshot);
            identification.Stop();
            activeTiming.Identification = identification.Elapsed.TotalMilliseconds;
            string module = decision.RestoreReturnToLoading ? "RestoreReturnToLoading"
                : decision.RestoreLowering ? "RestoreLowering" : decision.RestoreReturning ? "RestoreReturning"
                : decision.RestoreMoving ? "RestoreMoving"
                : decision.RestoreStorage ? "RestoreStorage" : decision.RestoreUnloading ? "RestoreUnloading"
                : decision.RestoreLoadFeeding ? "RestoreLoadFeeding" : decision.RestoreRetracting ? "RestoreRetracting"
                : decision.RestoreLifting ? "RestoreLifting" : decision.RestoreLoading ? "RestoreLoading"
                : decision.RestoreFeeding ? "RestoreFeeding" : "no state match";
            activeTiming.Conditions = System.Text.Json.JsonSerializer.Serialize(new
            {
                history.EntryConveyorAlwaysFalse,
                history.EntryConveyorEverTrue,
                history.AtLoadFallingEdgeObserved,
                history.LoadConveyorAlwaysFalse,
                history.AtLoadAlwaysTrue,
                history.FinalTargetPosition,
                history.MovementEndedAfterTargetChange,
                history.PickupRetractionObserved,
                history.TransportMovementsStarted,
                history.TransportMovementsCompleted,
                history.StorageRetractionObserved,
                history.ReturnMovementsStarted,
                snapshot.AtMiddle,
                snapshot.AtLeft,
                snapshot.Lift,
                snapshot.ForksRight,
                snapshot.AtLoad,
                snapshot.AtRight,
                snapshot.MovingX,
                snapshot.MovingZ,
                snapshot.TargetPosition,
                snapshot.CurrentPos,
                SelectedModule = module
            });
            activeTiming.Module = module;
            if (!decision.StateIdentificationSatisfied)
                return new RecoverySetup { Module = "no state match", StateIdentificationElapsed = identification.Elapsed };

            activeTiming.Stage = "controller_generation";
            Stopwatch writing = Stopwatch.StartNew();
            var script = decision.RestoreReturnToLoading
                ? AutomatedWarehouseRestoreReturnToLoadingRecoveryModule.Write(
                    Path.Combine(controllerRoot, "Scenes", "AutomatedWarehouse.cs"), recoveryScriptRoot,
                    Path.GetFileNameWithoutExtension(run.FilePath), snapshot, decision)
                : decision.RestoreLowering
                ? AutomatedWarehouseRestoreLoweringRecoveryModule.Write(
                    Path.Combine(controllerRoot, "Scenes", "AutomatedWarehouse.cs"), recoveryScriptRoot,
                    Path.GetFileNameWithoutExtension(run.FilePath), snapshot, decision)
                : decision.RestoreReturning
                ? AutomatedWarehouseRestoreReturningRecoveryModule.Write(
                    Path.Combine(controllerRoot, "Scenes", "AutomatedWarehouse.cs"), recoveryScriptRoot,
                    Path.GetFileNameWithoutExtension(run.FilePath), snapshot, decision)
                : decision.RestoreMoving
                ? AutomatedWarehouseRestoreMovingRecoveryModule.Write(
                    Path.Combine(controllerRoot, "Scenes", "AutomatedWarehouse.cs"), recoveryScriptRoot,
                    Path.GetFileNameWithoutExtension(run.FilePath), snapshot, decision)
                : decision.RestoreStorage
                ? AutomatedWarehouseRestoreStorageRecoveryModule.Write(
                    Path.Combine(controllerRoot, "Scenes", "AutomatedWarehouse.cs"), recoveryScriptRoot,
                    Path.GetFileNameWithoutExtension(run.FilePath), snapshot, decision)
                : decision.RestoreUnloading
                ? AutomatedWarehouseRestoreUnloadingRecoveryModule.Write(
                    Path.Combine(controllerRoot, "Scenes", "AutomatedWarehouse.cs"), recoveryScriptRoot,
                    Path.GetFileNameWithoutExtension(run.FilePath), snapshot, decision)
                : decision.RestoreLoadFeeding
                ? AutomatedWarehouseRestoreLoadFeedingRecoveryModule.Write(
                    Path.Combine(controllerRoot, "Scenes", "AutomatedWarehouse.cs"), recoveryScriptRoot,
                    Path.GetFileNameWithoutExtension(run.FilePath), snapshot, decision)
                : decision.RestoreRetracting
                ? AutomatedWarehouseRestoreRetractingRecoveryModule.Write(
                    Path.Combine(controllerRoot, "Scenes", "AutomatedWarehouse.cs"), recoveryScriptRoot,
                    Path.GetFileNameWithoutExtension(run.FilePath), snapshot, decision)
                : decision.RestoreLifting
                ? AutomatedWarehouseRestoreLiftingRecoveryModule.Write(
                    Path.Combine(controllerRoot, "Scenes", "AutomatedWarehouse.cs"), recoveryScriptRoot,
                    Path.GetFileNameWithoutExtension(run.FilePath), snapshot, decision)
                : decision.RestoreLoading
                ? AutomatedWarehouseRestoreLoadingRecoveryModule.Write(
                    Path.Combine(controllerRoot, "Scenes", "AutomatedWarehouse.cs"), recoveryScriptRoot,
                    Path.GetFileNameWithoutExtension(run.FilePath), snapshot, decision)
                : AutomatedWarehouseRestoreFeedingRecoveryModule.Write(
                Path.Combine(controllerRoot, "Scenes", "AutomatedWarehouse.cs"), recoveryScriptRoot,
                Path.GetFileNameWithoutExtension(run.FilePath), decision);
            writing.Stop();
            activeTiming.Generation = writing.Elapsed.TotalMilliseconds;
            return new RecoverySetup
            {
                Module = module,
                StateIdentificationElapsed = identification.Elapsed,
                ScriptWriteElapsed = writing.Elapsed,
                CreateController = () =>
                {
                    activeTiming.Stage = "controller_compilation";
                    Stopwatch compileClock = Stopwatch.StartNew();
                    string assemblyPath = CompileRecoveryScript(script.Path, script.ClassName);
                    compileClock.Stop();
                    activeTiming.Compilation = compileClock.Elapsed.TotalMilliseconds;
                    activeTiming.Stage = "controller_deployment";
                    activeTiming.DeploymentClock.Start();
                    Type type = Assembly.LoadFrom(assemblyPath).GetType("Controllers." + script.ClassName, true);
                    return (Controller)Activator.CreateInstance(type);
                }
            };
        }

        static RecoverySetup PrepareProductionLineRecovery(Controller controller, ManipulationRun run)
        {
            Stopwatch snapshotClock = Stopwatch.StartNew();
            ProductionLineSnapshot snapshot = ProductionLineSnapshot.Read(controller);
            snapshotClock.Stop();
            activeTiming.Snapshot = snapshotClock.Elapsed.TotalMilliseconds;
            activeTiming.Stage = "state_identification";
            Stopwatch identification = Stopwatch.StartNew();
            ProductionLineRecoveryDecision decision = ProductionLineRecoveryStateDecider.Decide(snapshot);
            identification.Stop();
            activeTiming.Identification = identification.Elapsed.TotalMilliseconds;
            activeTiming.Conditions = decision.Reason;
            activeTiming.Stage = "controller_generation";
            if (!decision.StateIdentificationSatisfied && !decision.UseDefaultInitialization)
                return new RecoverySetup
                {
                    Module = "no state match",
                    StateIdentificationElapsed = identification.Elapsed
                };

            Stopwatch writing = Stopwatch.StartNew();
            var script = ProductionLineRecoveryScriptWriter.Write(
                Path.Combine(controllerRoot, "Scenes", "ProductionLine.cs"), recoveryScriptRoot,
                Path.GetFileNameWithoutExtension(run.FilePath), snapshot, decision);
            writing.Stop();
            activeTiming.Generation = writing.Elapsed.TotalMilliseconds;
            return new RecoverySetup
            {
                Module = decision.UseDefaultInitialization ? "DefaultInitialization"
                    : decision.RestoreExitConveyors ? "RestoreExitConveyors"
                    : decision.RestoreBaseFeeding && decision.RestoreLidFeeding ? "RestoreBaseAndLidFeeding"
                    : decision.RestoreLidFeeding ? "RestoreLidFeeding" : "RestoreBaseFeeding",
                StateIdentificationElapsed = identification.Elapsed,
                ScriptWriteElapsed = writing.Elapsed,
                CreateController = () =>
                {
                    activeTiming.Stage = "controller_compilation";
                    Stopwatch compileClock = Stopwatch.StartNew();
                    string assemblyPath = CompileRecoveryScript(script.Path, script.ClassName);
                    compileClock.Stop();
                    activeTiming.Compilation = compileClock.Elapsed.TotalMilliseconds;
                    activeTiming.Stage = "controller_deployment";
                    activeTiming.DeploymentClock.Start();
                    Type type = Assembly.LoadFrom(assemblyPath).GetType("Controllers." + script.ClassName, true);
                    return (Controller)Activator.CreateInstance(type);
                }
            };
        }

        static RecoverySetup PrepareAssemblerAnalogRecovery(Controller controller, ManipulationRun run)
        {
            string name = Path.GetFileNameWithoutExtension(run.FilePath);
            AssemblerAnalogSnapshot snapshot = AssemblerAnalogSnapshot.Read(controller);
            Stopwatch identification = Stopwatch.StartNew();
            AssemblerAnalogRecoveryDecision decision = AssemblerAnalogRecoveryStateDecider.Decide(snapshot);
            identification.Stop();
            TimeSpan moduleIdentificationElapsed = TimeSpan.Zero;
            if (!decision.StateIdentificationSatisfied)
            {
                Stopwatch moduleIdentification = Stopwatch.StartNew();
                decision = AssemblerAnalogRecoveryModuleIdentifier.Decide(snapshot, decision);
                moduleIdentification.Stop();
                moduleIdentificationElapsed = moduleIdentification.Elapsed;
                if (!decision.ReverseBaseWithoutLid && !decision.RecoverSeparatedLidAndBase
                    && !decision.RecoverStackedLids && !decision.RecoverHeldLidWaitForBase
                    && !decision.RecoverTwoBasesTwoLids && !decision.RecoverAlternatingLidBase && !decision.RecoverHeldAssemblyTwoBases && !decision.RecoverMisplacedAssembly && !decision.RecoverBaseAndLid && !decision.RepositionBase)
                {
                    return new RecoverySetup
                    {
                        Module = "no module match",
                        StateIdentificationElapsed = identification.Elapsed,
                        ModuleIdentificationElapsed = moduleIdentificationElapsed
                    };
                }
            }
            Stopwatch writing = Stopwatch.StartNew();
            var script = AssemblerAnalogRecoveryScriptWriter.Write(
                Path.Combine(controllerRoot, "Scenes", "AssemblerAnalog.cs"), recoveryScriptRoot, name, snapshot, decision);
            writing.Stop();
            return new RecoverySetup
            {
                Module = decision.RepositionBase ? "RepositionBase"
                    : decision.RecoverBaseAndLid ? "RetrieveBaseAndLid"
                    : decision.RecoverMisplacedAssembly ? "MisplacedAssembly"
                    : decision.RecoverHeldAssemblyTwoBases ? "HeldAssemblyTwoBases"
                    : decision.RecoverAlternatingLidBase ? "AlternatingLidBase"
                    : decision.RecoverTwoBasesTwoLids ? "TwoBasesTwoLids"
                    : decision.RecoverHeldLidWaitForBase ? "HeldLidWaitForBase"
                    : decision.RecoverStackedLids ? "StackedLids"
                    : decision.RecoverSeparatedLidAndBase ? "SeparatedLidAndBase"
                    : decision.ReverseBaseWithoutLid
                    ? (decision.ClearBaseBeforeReverse ? "ClearBaseThenReverse" : "BaseWithoutLidReverse")
                    : "BenignResume",
                StateIdentificationElapsed = identification.Elapsed,
                ModuleIdentificationElapsed = moduleIdentificationElapsed,
                ScriptWriteElapsed = writing.Elapsed,
                CreateController = () =>
                {
                    string assemblyPath = CompileRecoveryScript(script.Path, script.ClassName);
                    Type type = Assembly.LoadFrom(assemblyPath).GetType("Controllers." + script.ClassName, true);
                    return (Controller)Activator.CreateInstance(type);
                }
            };
        }

        static RecoverySetup PreparePickPlaceXYZRecovery(Controller controller, ManipulationRun run)
        {
            string name = Path.GetFileNameWithoutExtension(run.FilePath);
            PickPlaceXYZSnapshot snapshot = PickPlaceXYZSnapshot.Read(controller);
            Stopwatch identification = Stopwatch.StartNew();
            PickPlaceXYZRecoveryDecision decision = PickPlaceXYZRecoveryStateDecider.Decide(snapshot, run.Label);
            identification.Stop();
            var setup = new RecoverySetup { StateIdentificationElapsed = identification.Elapsed };
            if (!decision.StateIdentificationSatisfied)
            {
                Stopwatch moduleIdentification = Stopwatch.StartNew();
                PickPlaceXYZRecoveryModuleDecision moduleDecision =
                    PickPlaceXYZRecoveryModuleIdentifier.Decide(snapshot, decision, run.Label, name);
                decision = moduleDecision.RecoveryDecision;
                moduleIdentification.Stop();
                setup.ModuleIdentificationElapsed = moduleIdentification.Elapsed;
                if (moduleDecision.ClassificationFailed)
                {
                    setup.Module = "classify failed";
                    setup.Robustness = BuildFailedClassificationRobustnessLog(run.Label, moduleDecision.Classification);
                    return setup;
                }
                if (IsUnexpectedRecoveryModuleDecision(run.Label, decision.RecoveryModule))
                {
                    setup.Module = decision.RecoveryModule.ToString();
                    setup.Robustness = BuildMismatchRobustnessLog(run.Label, decision.RecoveryModule, moduleDecision.Classification);
                    return setup;
                }
            }
            Stopwatch writing = Stopwatch.StartNew();
            var script = WriteRecoveryScript(name, snapshot, decision);
            writing.Stop();
            setup.ScriptWriteElapsed = writing.Elapsed;
            setup.Module = decision.RecoveryModule.ToString();
            setup.CreateController = () => CreateRuntimeCompiledRecoveryController(script.Path, script.ClassName, decision);
            return setup;
        }

        static void AppendSetupTiming(ManipulationRun run, RecoverySetup setup, TimeSpan compilation, TimeSpan additionalExecution)
        {
            AppendRecoveryTimingLog(Path.GetFileNameWithoutExtension(run.FilePath), run.Split, run.Label,
                setup.Module, setup.StateIdentificationElapsed, setup.ModuleIdentificationElapsed,
                setup.ScriptWriteElapsed, compilation, additionalExecution, setup.Robustness);
        }

        static void RunControllerScans(Controller controller, MemoryBit running, int maxExecutions,
            StreamWriter writer = null, List<CsvSignal> signals = null, Action firstScanCompleted = null)
        {
            Stopwatch cycle = Stopwatch.StartNew();
            Stopwatch noScans = Stopwatch.StartNew();
            Stopwatch elapsed = Stopwatch.StartNew();
            int count = 0;
            while (!controller.stopSignal && count < maxExecutions)
            {
                MemoryMap.Instance.Update();
                if (running.Value)
                {
                    controller.executionCount = count;
                    controller.Execute((int)cycle.ElapsedMilliseconds);
                    if (count == 0 && firstScanCompleted != null)
                    {
                        MemoryMap.Instance.Update(); // Publish the first recovery scan before completing deployment.
                        firstScanCompleted();
                    }
                    if (writer != null && count % CsvLogIntervalExecutions == 0)
                        WriteCsvRowIfEnabled(writer, elapsed.ElapsedMilliseconds, count, signals);
                    controller.captureSignal = false;
                    count++;
                    cycle.Restart();
                    noScans.Restart();
                }
                else if (noScans.ElapsedMilliseconds > 15000)
                    throw new TimeoutException("Factory I/O has not reported running for 15 seconds.");
                Thread.Sleep(CycleTime);
            }
            MemoryMap.Instance.Update();
            if (writer != null)
                WriteCsvRowIfEnabled(writer, elapsed.ElapsedMilliseconds, count, signals);
        }

        static void WaitForRunState(MemoryBit running, bool expected)
        {
            Stopwatch wait = Stopwatch.StartNew();
            do
            {
                MemoryMap.Instance.Update();
                if (running.Value == expected)
                    return;
                Thread.Sleep(CycleTime);
            } while (wait.ElapsedMilliseconds < 15000);
            throw new TimeoutException($"Factory I/O did not enter {(expected ? "Run" : "Stop")} mode within 15 seconds.");
        }

        static void ClearSceneOutputs(string sourcePath)
        {
            // Reset only outputs declared by this scene; do not overwrite system control bits.
            string source = File.ReadAllText(sourcePath);
            source = Regex.Replace(source, @"/\*[\s\S]*?\*/", "");
            var outputs = Regex.Matches(source,
                @"^[ \t]*Memory(?<type>Bit|Float|Int)\s+\w+\s*=\s*MemoryMap\.Instance\.Get(?:Bit|Float|Int)\(@?""(?<name>[^""]+)"",\s*MemoryType\.Output\);",
                RegexOptions.Multiline);
            foreach (Match output in outputs)
            {
                string name = output.Groups["name"].Value;
                string type = output.Groups["type"].Value;
                string missing = $"Missing Factory I/O output tag '{name}' (Memory{type}) while initializing {Path.GetFileName(sourcePath)}. Check the loaded scene and SDK tag mapping.";
                switch (type)
                {
                    case "Bit":
                        var bit = MemoryMap.Instance.GetBit(name, MemoryType.Output)
                            ?? throw new InvalidOperationException(missing);
                        bit.Value = false;
                        break;
                    case "Float":
                        var number = MemoryMap.Instance.GetFloat(name, MemoryType.Output)
                            ?? throw new InvalidOperationException(missing);
                        number.Value = 0f;
                        break;
                    case "Int":
                        var integer = MemoryMap.Instance.GetInt(name, MemoryType.Output)
                            ?? throw new InvalidOperationException(missing);
                        integer.Value = 0;
                        break;
                }
            }
            MemoryMap.Instance.Update();
        }

        static void SwitchToRun(MemoryBit start, MemoryBit running)
        {
            start.Value = true;
            MemoryMap.Instance.Update();
            WaitForRunState(running, true);
        }

        static void Shutdown(MemoryBit start)
        {
            start.Value = false;
            MemoryMap.Instance.Update();
            Thread.Sleep(500);
        }

        static void CreateRecording(string videoFolder, string videoName)
        {
            Directory.CreateDirectory(videoFolder);
            string videoPath = Path.Combine(videoFolder, $"{videoName}.mp4");
            _rec = Recorder.CreateRecorder();
            _rec.OnRecordingComplete += Rec_OnRecordingComplete;
            _rec.OnRecordingFailed += Rec_OnRecordingFailed;
            _rec.OnStatusChanged += Rec_OnStatusChanged;
            _rec.Record(videoPath);
        }

        static void EndRecording()
        {
            if (_rec == null)
                return;

            _rec.Stop();
            _rec = null;
            Thread.Sleep(500);
        }

        static void Rec_OnRecordingComplete(object sender, RecordingCompleteEventArgs e)
        {
        }

        static void Rec_OnRecordingFailed(object sender, RecordingFailedEventArgs e)
        {
        }

        static void Rec_OnStatusChanged(object sender, RecordingStatusEventArgs e)
        {
        }

        static List<CsvSignal> DiscoverLoggedSignals(string controllerSourcePath, Controller controller)
        {
            List<CsvSignal> signals = new List<CsvSignal>();

            string source = File.ReadAllText(controllerSourcePath);
            Regex signalPattern = new Regex(
                @"Memory(?<signalType>Bit|Float|Int)\s+(?<fieldName>\w+)\s*=\s*MemoryMap\.Instance\.Get(?<getterType>Bit|Float|Int)\(""(?<memoryName>[^""]+)"",\s*MemoryType\.(?<memoryType>Input|Output)\);");
            HashSet<string> seenNames = new HashSet<string>(signals.Select(signal => signal.Name));

            foreach (Match match in signalPattern.Matches(source))
            {
                string signalType = match.Groups["signalType"].Value;
                string getterType = match.Groups["getterType"].Value;
                if (signalType != getterType)
                    continue;

                string fieldName = match.Groups["fieldName"].Value;
                if (!seenNames.Add(fieldName))
                    continue;

                string memoryName = match.Groups["memoryName"].Value;
                MemoryType memoryType = (MemoryType)Enum.Parse(typeof(MemoryType), match.Groups["memoryType"].Value);

                if (signalType == "Bit")
                    TryAddMemoryBit(signals, fieldName, memoryName, memoryType);
                else if (signalType == "Float")
                    TryAddMemoryFloat(signals, fieldName, memoryName, memoryType);
                else
                {
                    MemoryInt memoryInt = MemoryMap.Instance.GetInt(memoryName, memoryType);
                    if (memoryInt == null)
                        throw new InvalidOperationException($"Missing CSV log integer tag '{memoryName}'.");
                    signals.Add(new CsvSignal(fieldName, () => memoryInt.Value.ToString(CultureInfo.InvariantCulture)));
                }
            }

            AddControllerFieldSignal<int>(signals, controller, "counter", value => value.ToString(CultureInfo.InvariantCulture));
            foreach (string name in new[] { "stateLids", "stateBases", "pickingState", "grabState" })
                AddControllerFieldSignal<State>(signals, controller, name, value => value.ToString());

            return signals;
        }

        static void AddControllerFieldSignal<T>(List<CsvSignal> signals, Controller controller, string fieldName, Func<T, string> formatValue)
        {
            FieldInfo field = controller.GetType().GetField(fieldName, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
            if (field == null || field.FieldType != typeof(T))
                return;

            signals.Add(new CsvSignal(fieldName, () => formatValue((T)field.GetValue(controller))));
        }

        static void TryAddMemoryBit(List<CsvSignal> signals, string csvName, string memoryName, MemoryType memoryType)
        {
            try
            {
                MemoryBit bit = MemoryMap.Instance.GetBit(memoryName, memoryType);
                if (bit == null)
                {
                    return;
                }

                signals.Add(new CsvSignal(csvName, () => bit.Value ? "1" : "0"));
            }
            catch (Exception ex)
            {
            }
        }

        static void TryAddMemoryFloat(List<CsvSignal> signals, string csvName, string memoryName, MemoryType memoryType)
        {
            try
            {
                MemoryFloat memoryFloat = MemoryMap.Instance.GetFloat(memoryName, memoryType);
                if (memoryFloat == null)
                {
                    return;
                }

                signals.Add(new CsvSignal(csvName, () => memoryFloat.Value.ToString("G", CultureInfo.InvariantCulture)));
            }
            catch (Exception ex)
            {
            }
        }

        static void WriteCsvHeader(StreamWriter writer, List<CsvSignal> signals)
        {
            string header = "timestamp_ms,execution_count," + string.Join(",", signals.Select(signal => EscapeCsv(signal.Name)));
            writer.WriteLine(header);
            writer.Flush();
        }

        static void WriteCsvRow(StreamWriter writer, long elapsedMs, int executionCount, List<CsvSignal> signals)
        {
            string[] values = signals
                .Select(signal => EscapeCsv(signal.ReadValue()))
                .ToArray();

            writer.WriteLine($"{elapsedMs},{executionCount},{string.Join(",", values)}");
            writer.Flush();
        }

        static void WriteCsvRowIfEnabled(StreamWriter writer, long elapsedMs, int executionCount, List<CsvSignal> signals)
        {
            if (!EnableManipulatedControllerLogging || writer == null)
                return;

            WriteCsvRow(writer, elapsedMs, executionCount, signals);
        }

        static void EnhanceRecoveryLog(string originalCsvPath, string enhancedCsvPath)
        {
            if (!File.Exists(enhanceCsvScriptPath))
            {
                return;
            }

            Directory.CreateDirectory(Path.GetDirectoryName(enhancedCsvPath));

            string code =
                "import sys\n" +
                "from enhance_csv_with_box_positions import enhance_csv_with_box_positions\n" +
                $"success, message, _ = enhance_csv_with_box_positions({PythonString(originalCsvPath)}, {PythonString(enhancedCsvPath)})\n" +
                "print(message)\n" +
                "sys.exit(0 if success else 1)\n";

            ProcessStartInfo startInfo = new ProcessStartInfo
            {
                FileName = "python",
                WorkingDirectory = Path.GetDirectoryName(enhanceCsvScriptPath),
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true
            };
            startInfo.ArgumentList.Add("-c");
            startInfo.ArgumentList.Add(code);

            try
            {
                using (Process process = Process.Start(startInfo))
                {
                    string stdout = process.StandardOutput.ReadToEnd();
                    string stderr = process.StandardError.ReadToEnd();
                    process.WaitForExit();


                }
            }
            catch (Exception ex)
            {
            }
        }

        static string PythonString(string value)
        {
            return "'" + value.Replace("\\", "\\\\").Replace("'", "\\'") + "'";
        }

        static ManipulationRun[] ReadInventoryManipulationRuns(string manipulationFolder)
        {
            if (!File.Exists(inventoryCsvPath))
                throw new FileNotFoundException("Could not find clusters_csv_inventory.csv for recovery input.", inventoryCsvPath);

            Dictionary<string, string> manipulationFilesByName = Directory
                .GetFiles(manipulationFolder, "*.cs", SearchOption.AllDirectories)
                .GroupBy(path => Path.GetFileName(path), StringComparer.OrdinalIgnoreCase)
                .ToDictionary(group => group.Key, group => group.First(), StringComparer.OrdinalIgnoreCase);

            return File.ReadLines(inventoryCsvPath)
                .Skip(1)
                .Select(ParseInventoryRow)
                .Where(row => !string.IsNullOrWhiteSpace(row.FileName))
                .Where(row => MatchesSpecificLabels(row.Label))
                .Where(row => MatchesSpecificSplits(row.Split))
                .Where(row => MatchesSpecificManipulationNames(Path.GetFileNameWithoutExtension(row.FileName)))
                .Where(row => MatchesSpecificNameFragments(Path.GetFileNameWithoutExtension(row.FileName)))
                .Where(row => DoesNotMatchExcludedNameFragments(Path.GetFileNameWithoutExtension(row.FileName)))
                .Select(row => new ManipulationRun
                {
                    FilePath = ResolveManipulationFilePath(
                        manipulationFilesByName,
                        Path.ChangeExtension(row.FileName, ".cs")),
                    Label = row.Label,
                    Split = row.Split
                })
                .Where(run =>
                {
                    if (!string.IsNullOrWhiteSpace(run.FilePath) && File.Exists(run.FilePath))
                        return true;

                    return false;
                })
                .GroupBy(run => run.FilePath)
                .Select(group => group.First())
                .ToArray();
        }

        static string ResolveManipulationFilePath(
            Dictionary<string, string> manipulationFilesByName,
            string manipulationFileName)
        {
            if (manipulationFilesByName.TryGetValue(manipulationFileName, out string path))
                return path;

            return null;
        }

        static bool MatchesSpecificLabels(string label)
        {
            if (specificInventoryLabels.Length == 0)
                return true;

            return specificInventoryLabels.Any(specificLabel =>
                string.Equals(label, specificLabel, StringComparison.OrdinalIgnoreCase));
        }

        static bool MatchesSpecificSplits(string split)
        {
            if (specificInventorySplits.Length == 0)
                return true;

            return specificInventorySplits.Any(specificSplit =>
                string.Equals(split, specificSplit, StringComparison.OrdinalIgnoreCase));
        }

        static bool MatchesSpecificManipulationNames(string manipulationName)
        {
            if (specificManipulationNames.Length == 0)
                return true;

            return specificManipulationNames.Any(specificName =>
                string.Equals(manipulationName, specificName, StringComparison.OrdinalIgnoreCase));
        }

        static bool MatchesSpecificNameFragments(string manipulationName)
        {
            if (specificManipulationNameFragments.Length == 0)
                return true;

            return specificManipulationNameFragments.All(fragment =>
                manipulationName.IndexOf(fragment, StringComparison.OrdinalIgnoreCase) >= 0);
        }

        static bool DoesNotMatchExcludedNameFragments(string manipulationName)
        {
            if (excludedManipulationNameFragments.Length == 0)
                return true;

            return !excludedManipulationNameFragments.Any(fragment =>
                manipulationName.IndexOf(fragment, StringComparison.OrdinalIgnoreCase) >= 0);
        }

        static (string FileName, string Split, string Label) ParseInventoryRow(string line)
        {
            string[] columns = line.Split(',');
            if (columns.Length < 3)
                return (string.Empty, string.Empty, string.Empty);

            return (columns[0].Trim(), columns[1].Trim(), columns[2].Trim());
        }

        static void CaptureSortingStationRecoveryExecution(Controller controller)
        {
            if (!(controller is ISortingStationTimedRecovery timed)) return;
            if (!timed.RecoveryStartTimestamp.HasValue)
            {
                activeTiming.RecoveryExecutionStatus = "not_started";
                return;
            }
            if (!timed.RecoveryEndTimestamp.HasValue)
            {
                activeTiming.RecoveryExecutionStatus = "not_completed";
                return;
            }
            activeTiming.RecoveryExecution = Math.Max(0, timed.RecoveryEndTimestamp.Value
                - timed.RecoveryStartTimestamp.Value) * 1000.0 / Stopwatch.Frequency;
            activeTiming.RecoveryExecutionStatus = "completed";
        }

        static void CaptureAutomatedWarehouseRecoveryExecution(Controller controller)
        {
            if (!(controller is IAutomatedWarehouseTimedRecovery timed)) return;
            if (!timed.RecoveryStartTimestamp.HasValue)
            {
                activeTiming.RecoveryExecutionStatus = "not_started";
                return;
            }
            if (!timed.RecoveryEndTimestamp.HasValue)
            {
                activeTiming.RecoveryExecutionStatus = "not_completed";
                return;
            }
            activeTiming.RecoveryExecution = Math.Max(0, timed.RecoveryEndTimestamp.Value
                - timed.RecoveryStartTimestamp.Value) * 1000.0 / Stopwatch.Frequency;
            activeTiming.RecoveryExecutionStatus = "completed";
        }

        static void AppendDetailedTiming()
        {
            if (!EnableRecoveryTimingLogging || !UsesDetailedRecoveryTiming) return;
            string Number(double? value) => value?.ToString("F6", CultureInfo.InvariantCulture) ?? "";
            Match size = Regex.Match(activeTiming.Name, @"_Compound_K(\d+)_");
            string[] row = {
                timingBatchId, activeTiming.Name, activeUseCompoundManipulations ? "compound" : "single",
                size.Success ? size.Groups[1].Value : "1", activeTiming.ColdStart.ToString(),
                activeTiming.Conditions, Number(activeTiming.Snapshot), Number(activeTiming.Identification),
                Number(activeTiming.Generation), Number(activeTiming.Compilation),
                Number(activeTiming.Deployment), Number(activeTiming.Total), activeTiming.Status,
                activeTiming.Stage, activeTiming.Error
            };
            if (sceneName == "SortingStation" || sceneName == "AutomatedWarehouse")
            {
                var values = row.ToList();
                values.RemoveAt(13); // Stage is internal diagnostic state, no longer a CSV column.
                if (sceneName == "SortingStation" || sceneName == "AutomatedWarehouse")
                {
                    values.Add(Number(activeTiming.RecoveryExecution));
                    values.Add(activeTiming.RecoveryExecutionStatus);
                }
                row = values.ToArray();
            }
            File.AppendAllText(DetailedTimingPath, string.Join(",", row.Select(EscapeCsv)) + Environment.NewLine);
        }

        static void InitializeRecoveryTimingLog()
        {
            if (!EnableRecoveryTimingLogging)
                return;
            Directory.CreateDirectory(recoveryScriptRoot);
            if (UsesDetailedRecoveryTiming)
            {
                string header = "batch_id,manipulation,type,k,cold_start,matched_conditions,snapshot_ms,state_identification_ms,controller_generation_ms,controller_compilation_ms,controller_deployment_ms,total_recovery_setup_ms,status,stage,error";
                if (sceneName == "SortingStation")
                {
                    header = header.Replace("status,stage,error", "status,error")
                        + ",recovery_execution_ms,recovery_execution_status";
                    EnsureSortingStationTimingHeader(DetailedTimingPath, header);
                }
                else if (sceneName == "AutomatedWarehouse")
                    EnsureAutomatedWarehouseTimingHeader(DetailedTimingPath,
                        header.Replace("status,stage,error", "status,error") + ",recovery_execution_ms,recovery_execution_status");
                else EnsureCsvHeader(DetailedTimingPath, header);
                return;
            }
            string path = Path.Combine(recoveryScriptRoot, "recovery_timing.csv");
            EnsureCsvHeader(path, "manipulation,split,label,recovery_module,state_identification_ms,recovery_module_identification_ms,script_write_ms,compilation_load_ms,recovery_execution_ms,expected_module_robustness,selected_module_robustness,max_robustness_module,max_robustness");
        }

        static void EnsureAutomatedWarehouseTimingHeader(string path, string header)
        {
            if (File.Exists(path) && new FileInfo(path).Length > 0)
            {
                using (var parser = new Microsoft.VisualBasic.FileIO.TextFieldParser(path))
                {
                    parser.SetDelimiters(",");
                    parser.HasFieldsEnclosedInQuotes = true;
                    string[] columns = parser.ReadFields();
                    if (columns.SequenceEqual(header.Split(','))) return;
                    string[] expanded = header.Split(',');
                    if (expanded.Length == columns.Length + 2
                        && expanded.Take(columns.Length).SequenceEqual(columns))
                    {
                        string temporary = path + ".schema-upgrade.tmp";
                        try
                        {
                            using (var writer = new StreamWriter(temporary, false))
                            {
                                writer.WriteLine(header);
                                while (!parser.EndOfData)
                                {
                                    string[] fields = parser.ReadFields();
                                    if (fields.Length != columns.Length)
                                        throw new InvalidDataException("Invalid historical timing row; original preserved.");
                                    writer.WriteLine(string.Join(",", fields.Concat(new[] { "", "not_recorded" }).Select(EscapeCsv)));
                                }
                            }
                            parser.Close();
                            File.Move(temporary, path, true);
                        }
                        finally
                        {
                            if (File.Exists(temporary)) File.Delete(temporary);
                        }
                        return;
                    }
                    string legacy = "manipulation,split,label,recovery_module,state_identification_ms,recovery_module_identification_ms,script_write_ms,compilation_load_ms,recovery_execution_ms,expected_module_robustness,selected_module_robustness,max_robustness_module,max_robustness";
                    if (!columns.SequenceEqual(legacy.Split(',')))
                        throw new InvalidOperationException("Unexpected AutomatedWarehouse timing CSV schema: " + path);
                }
                // Historical metrics used different boundaries; preserve them without mixing schemas.
                string backup = Path.Combine(Path.GetDirectoryName(path), "recovery_timing_legacy.csv");
                int suffix = 1;
                while (File.Exists(backup))
                    backup = Path.Combine(Path.GetDirectoryName(path), $"recovery_timing_legacy_{suffix++}.csv");
                File.Move(path, backup);
            }
            File.WriteAllText(path, header + Environment.NewLine);
        }

        static void EnsureSortingStationTimingHeader(string path, string header)
        {
            if (!File.Exists(path) || new FileInfo(path).Length == 0)
            {
                File.WriteAllText(path, header + Environment.NewLine);
                return;
            }
            string currentHeader = File.ReadLines(path).First();
            if (currentHeader == header) return;
            string[] oldColumns = currentHeader.Split(',');
            string[] newColumns = header.Split(',');
            bool optionalColumn(string column) => column == "recovery_execution_ms" || column == "recovery_execution_status";
            if (oldColumns.Distinct(StringComparer.Ordinal).Count() != oldColumns.Length
                || oldColumns.Any(column => column != "stage" && column != "recovery_module" && !newColumns.Contains(column))
                || newColumns.Any(column => !optionalColumn(column) && !oldColumns.Contains(column)))
                throw new InvalidOperationException("Unexpected recovery timing CSV schema: " + path);
            // Preserve historical records, including quoted multiline error messages.
            string temporary = path + ".schema-upgrade.tmp";
            try
            {
                using (var parser = new Microsoft.VisualBasic.FileIO.TextFieldParser(path))
                using (var writer = new StreamWriter(temporary, false))
                {
                    parser.SetDelimiters(",");
                    parser.HasFieldsEnclosedInQuotes = true;
                    parser.TrimWhiteSpace = false;
                    parser.ReadFields();
                    writer.WriteLine(header);
                    int expectedColumns = oldColumns.Length;
                    while (!parser.EndOfData)
                    {
                        string[] fields = parser.ReadFields();
                        if (fields.Length != expectedColumns)
                            throw new InvalidOperationException("Invalid historical timing row; original CSV preserved.");
                        string[] reordered = newColumns.Select(column =>
                        {
                            int index = Array.IndexOf(oldColumns, column);
                            return index >= 0 ? fields[index] : column == "recovery_execution_status" ? "not_recorded" : "";
                        }).ToArray();
                        writer.WriteLine(string.Join(",", reordered.Select(EscapeCsv)));
                    }
                }
                File.Move(temporary, path, true);
            }
            finally
            {
                if (File.Exists(temporary)) File.Delete(temporary);
            }
        }

        static void EnsureCsvHeader(string path, string header)
        {
            if (File.Exists(path) && new FileInfo(path).Length > 0)
            {
                if (File.ReadLines(path).Any(line => line == header
                    || string.Join(",", line.TrimStart('\uFEFF').Split(',')
                        .Select(column => column.Trim().Trim('"'))) == header))
                    return;

                File.AppendAllText(path, header + Environment.NewLine);
                return;
            }

            File.WriteAllText(path, header + Environment.NewLine);
        }

        static void AppendRecoveryTimingLog(
            string manipulationName,
            string split,
            string label,
            string recoveryModule,
            TimeSpan stateIdentificationElapsed,
            TimeSpan recoveryModuleIdentificationElapsed,
            TimeSpan scriptWriteElapsed,
            TimeSpan compilationElapsed,
            TimeSpan recoveryExecutionElapsed,
            RecoveryRobustnessLog robustnessLog = null)
        {
            if (!EnableRecoveryTimingLogging || UsesDetailedRecoveryTiming)
                return;
            string path = Path.Combine(recoveryScriptRoot, "recovery_timing.csv");
            bool hasAdditionalRecoveryModule =
                recoveryModule != RecoveryModule.BenignResume.ToString() &&
                recoveryModule != "classify failed";
            string[] values =
            {
                manipulationName,
                split,
                label,
                recoveryModule,
                stateIdentificationElapsed.TotalMilliseconds.ToString("F3", CultureInfo.InvariantCulture),
                recoveryModuleIdentificationElapsed.TotalMilliseconds.ToString("F3", CultureInfo.InvariantCulture),
                scriptWriteElapsed.TotalMilliseconds.ToString("F3", CultureInfo.InvariantCulture),
                compilationElapsed.TotalMilliseconds.ToString("F3", CultureInfo.InvariantCulture),
                hasAdditionalRecoveryModule
                    ? recoveryExecutionElapsed.TotalMilliseconds.ToString("F3", CultureInfo.InvariantCulture)
                    : string.Empty,
                FormatNullableFloat(robustnessLog?.ExpectedModuleRobustness),
                FormatNullableFloat(robustnessLog?.SelectedModuleRobustness),
                robustnessLog?.MaxRobustnessModule ?? string.Empty,
                FormatNullableFloat(robustnessLog?.MaxRobustness)
            };

            File.AppendAllText(path, string.Join(",", values.Select(EscapeCsv)) + Environment.NewLine);
        }

        sealed class RecoveryRobustnessLog
        {
            public float? ExpectedModuleRobustness { get; set; }
            public float? SelectedModuleRobustness { get; set; }
            public string MaxRobustnessModule { get; set; }
            public float? MaxRobustness { get; set; }
        }

        static RecoveryRobustnessLog BuildMismatchRobustnessLog(
            string label,
            RecoveryModule selectedModule,
            PickPlaceXYZRecoveryModuleClassification classification)
        {
            return new RecoveryRobustnessLog
            {
                ExpectedModuleRobustness = GetRobustness(classification, ClassNameForLabel(label)),
                SelectedModuleRobustness = GetRobustness(classification, ClassNameForRecoveryModule(selectedModule)),
                MaxRobustnessModule = classification?.BestClassName ?? string.Empty,
                MaxRobustness = classification?.BestRobustness
            };
        }

        static RecoveryRobustnessLog BuildFailedClassificationRobustnessLog(
            string label,
            PickPlaceXYZRecoveryModuleClassification classification)
        {
            return new RecoveryRobustnessLog
            {
                ExpectedModuleRobustness = GetRobustness(classification, ClassNameForLabel(label)),
                MaxRobustnessModule = classification?.BestClassName ?? string.Empty,
                MaxRobustness = classification?.BestRobustness
            };
        }

        static float? GetRobustness(PickPlaceXYZRecoveryModuleClassification classification, string className)
        {
            if (classification?.RobustnessByClass == null || string.IsNullOrWhiteSpace(className))
                return null;

            if (classification.RobustnessByClass.TryGetValue(className, out float robustness))
                return robustness;

            return null;
        }

        static string FormatNullableFloat(float? value)
        {
            return value.HasValue
                ? value.Value.ToString("G", CultureInfo.InvariantCulture)
                : string.Empty;
        }

        static bool IsUnexpectedRecoveryModuleDecision(string label, RecoveryModule recoveryModule)
        {
            RecoveryModule? expectedModule = ExpectedRecoveryModuleForLabel(label);
            return expectedModule.HasValue && recoveryModule != expectedModule.Value;
        }

        static RecoveryModule? ExpectedRecoveryModuleForLabel(string label)
        {
            switch (label)
            {
                case "complete":
                    return RecoveryModule.BenignResume;
                case "overflow":
                    return RecoveryModule.Overflow;
                case "underflow":
                    return RecoveryModule.Underflow;
                case "misalignment_beltconveyor":
                    return RecoveryModule.MisalignmentBeltConveyor;
                case "misalignment_first_box":
                    return RecoveryModule.MisalignmentFirstBox;
                case "misalignment_second_box":
                    return RecoveryModule.MisalignmentSecondBox;
                case "misalignment_third_box":
                    return RecoveryModule.MisalignmentThirdBox;
                default:
                    return null;
            }
        }

        static string ClassNameForLabel(string label)
        {
            switch (label)
            {
                case "overflow":
                case "underflow":
                case "misalignment_beltconveyor":
                case "misalignment_first_box":
                case "misalignment_second_box":
                case "misalignment_third_box":
                    return label;
                default:
                    return null;
            }
        }

        static string ClassNameForRecoveryModule(RecoveryModule recoveryModule)
        {
            switch (recoveryModule)
            {
                case RecoveryModule.Overflow:
                    return "overflow";
                case RecoveryModule.Underflow:
                    return "underflow";
                case RecoveryModule.MisalignmentBeltConveyor:
                    return "misalignment_beltconveyor";
                case RecoveryModule.MisalignmentFirstBox:
                    return "misalignment_first_box";
                case RecoveryModule.MisalignmentSecondBox:
                    return "misalignment_second_box";
                case RecoveryModule.MisalignmentThirdBox:
                    return "misalignment_third_box";
                default:
                    return null;
            }
        }

        static string EscapeCsv(string value)
        {
            if (value.Contains(",") || value.Contains("\"") || value.Contains(Environment.NewLine))
                return $"\"{value.Replace("\"", "\"\"")}\"";

            return value;
        }

        static TimeSpan GetAdditionalRecoveryModuleExecutionElapsed(Controller controller)
        {
            Recovery_PickPlaceXYZ recoveryController = controller as Recovery_PickPlaceXYZ;
            if (recoveryController == null)
                return TimeSpan.Zero;

            return recoveryController.AdditionalRecoveryModuleExecutionElapsed;
        }

        static (string Path, string ClassName) WriteRecoveryScript(
            string sourceControllerName,
            PickPlaceXYZSnapshot snapshot,
            PickPlaceXYZRecoveryDecision decision)
        {
            string className = $"Recovery_{sourceControllerName}";
            Directory.CreateDirectory(recoveryScriptRoot);
            string path = Path.Combine(recoveryScriptRoot, $"{className}.cs");

            StringBuilder builder = new StringBuilder();
            builder.AppendLine("// Auto-generated by Program_TestRecovery.");
            builder.AppendLine("// This class is compiled at runtime and loaded after Factory I/O is paused.");
            builder.AppendLine();
            builder.AppendLine("namespace Controllers");
            builder.AppendLine("{");
            builder.AppendLine($"    public sealed class {className} : Recovery_PickPlaceXYZ");
            builder.AppendLine("    {");
            builder.AppendLine($"        public {className}()");
            builder.AppendLine("            : base(new PickPlaceXYZRecoveryDecision");
            builder.AppendLine("            {");
            builder.AppendLine($"                PickingState = State.{decision.PickingState},");
            builder.AppendLine($"                GrabState = State.{decision.GrabState},");
            builder.AppendLine($"                Counter = {decision.Counter.ToString(CultureInfo.InvariantCulture)},");
            builder.AppendLine($"                ExitBox = {decision.ExitBox.ToString(CultureInfo.InvariantCulture)},");
            builder.AppendLine($"                StopExitBox = {decision.StopExitBox.ToString(CultureInfo.InvariantCulture)},");
            builder.AppendLine($"                StateIdentificationSatisfied = {decision.StateIdentificationSatisfied.ToString().ToLowerInvariant()},");
            builder.AppendLine($"                RecoveryModule = RecoveryModule.{decision.RecoveryModule},");
            if (decision.OverrideSpZ)
            {
                builder.AppendLine("                OverrideSpZ = true,");
                builder.AppendLine($"                RecoverySpZ = {decision.RecoverySpZ.ToString("G", CultureInfo.InvariantCulture)}f,");
            }
            if (decision.SafeGrabCompletionThreshold != 6)
                builder.AppendLine($"                SafeGrabCompletionThreshold = {decision.SafeGrabCompletionThreshold.ToString(CultureInfo.InvariantCulture)},");
            if (decision.GrabReleaseOperations != null && decision.GrabReleaseOperations.Length > 0)
            {
                builder.AppendLine("                GrabReleaseOperations = new[]");
                builder.AppendLine("                {");

                foreach (PickPlaceXYZGrabReleaseOperation operation in decision.GrabReleaseOperations)
                {
                    builder.AppendLine(
                        "                    new PickPlaceXYZGrabReleaseOperation(" +
                        $"{Fmt(operation.PickupX)}f, {Fmt(operation.PickupY)}f, {Fmt(operation.PickupZ)}f, " +
                        $"{Fmt(operation.PlaceX)}f, {Fmt(operation.PlaceY)}f, {Fmt(operation.PlaceZ)}f, " +
                        $"{operation.GrabCValue.ToString().ToLowerInvariant()}, " +
                        $"{operation.ReleaseCValue.ToString().ToLowerInvariant()}),");
                }

                builder.AppendLine("                },");
            }
            builder.AppendLine($"                Reason = @\"{decision.Reason.Replace("\"", "\"\"")}\"");
            builder.AppendLine("            })");
            builder.AppendLine("        {");
            builder.AppendLine("        }");
            builder.AppendLine();
            builder.AppendLine("        // Paused snapshot used to make the decision:");
            builder.AppendLine($"        // partAtPlace={snapshot.PartAtPlace}, boxAtPlace={snapshot.BoxAtPlace}, detected={snapshot.Detected}");
            builder.AppendLine($"        // partConveyorForward={snapshot.PartConveyorForward}, boxConveyorForward={snapshot.BoxConveyorForward}, exitConveyor={snapshot.ExitConveyor}");
            builder.AppendLine($"        // grab={snapshot.Grab}, c={snapshot.C}");
            builder.AppendLine($"        // spX={Fmt(snapshot.SpX)}, spY={Fmt(snapshot.SpY)}, spZ={Fmt(snapshot.SpZ)}");
            builder.AppendLine($"        // posX={Fmt(snapshot.PosX)}, posY={Fmt(snapshot.PosY)}, posZ={Fmt(snapshot.PosZ)}");
            builder.AppendLine($"        // counter={snapshot.Counter}, exitBox={snapshot.ExitBox}");
            builder.AppendLine("    }");
            builder.AppendLine("}");

            File.WriteAllText(path, builder.ToString());
            return (path, className);
        }

        static Controller CreateRuntimeCompiledRecoveryController(
            string recoveryScriptPath,
            string recoveryClassName,
            PickPlaceXYZRecoveryDecision fallbackDecision)
        {
            try
            {
                string assemblyPath = CompileRecoveryScript(recoveryScriptPath, recoveryClassName);
                Assembly assembly = Assembly.LoadFrom(assemblyPath);
                Type recoveryType = assembly.GetType($"Controllers.{recoveryClassName}", true);
                return (Controller)Activator.CreateInstance(recoveryType);
            }
            catch (Exception ex)
            {
                return new Recovery_PickPlaceXYZ(fallbackDecision);
            }
        }

        static string CompileRecoveryScript(string recoveryScriptPath, string recoveryClassName)
        {
            string scriptFolder = Path.GetDirectoryName(recoveryScriptPath);
            // Full class names plus Round folders can push intermediate DLL paths over MAX_PATH.
            string buildKey;
            using (var hash = System.Security.Cryptography.SHA256.Create())
                buildKey = BitConverter.ToString(hash.ComputeHash(Encoding.UTF8.GetBytes(
                    Path.GetFullPath(recoveryScriptPath)))).Replace("-", "").Substring(0, 12);
            string buildFolder = Path.Combine(scriptFolder, ".runtime_build", "build_" + buildKey);
            Directory.CreateDirectory(buildFolder);

            string projectPath = Path.Combine(buildFolder, $"{recoveryClassName}.csproj");
            string outputFolder = Path.Combine(buildFolder, "bin");
            string currentAssemblyPath = Assembly.GetExecutingAssembly().Location;

            File.WriteAllText(projectPath, BuildRecoveryProjectXml(currentAssemblyPath, recoveryScriptPath));

            ProcessStartInfo startInfo = new ProcessStartInfo
            {
                FileName = "dotnet",
                Arguments = $"build \"{projectPath}\" -c Debug -o \"{outputFolder}\"",
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true
            };

            using (Process process = Process.Start(startInfo))
            {
                string stdout = process.StandardOutput.ReadToEnd();
                string stderr = process.StandardError.ReadToEnd();
                process.WaitForExit();

                if (process.ExitCode != 0)
                    throw new InvalidOperationException(
                        $"dotnet build failed with exit code {process.ExitCode}.{Environment.NewLine}{stdout}{Environment.NewLine}{stderr}");

            }

            string assemblyPath = Path.Combine(outputFolder, $"{recoveryClassName}.dll");
            if (!File.Exists(assemblyPath))
                throw new FileNotFoundException("Runtime-compiled recovery assembly was not produced.", assemblyPath);

            return assemblyPath;
        }

        static string BuildRecoveryProjectXml(string currentAssemblyPath, string recoveryScriptPath)
        {
            return $@"<Project Sdk=""Microsoft.NET.Sdk"">
  <PropertyGroup>
    <TargetFramework>net5.0-windows</TargetFramework>
    <OutputType>Library</OutputType>
    <PlatformTarget>x64</PlatformTarget>
  </PropertyGroup>
  <ItemGroup>
    <Compile Include=""{EscapeXml(recoveryScriptPath)}"" />
    <Reference Include=""Controllers"">
      <HintPath>{EscapeXml(currentAssemblyPath)}</HintPath>
    </Reference>
    <Reference Include=""Engine IO"">
      <HintPath>{EscapeXml(typeof(MemoryMap).Assembly.Location)}</HintPath>
    </Reference>
  </ItemGroup>
</Project>
";
        }

        static string EscapeXml(string value)
        {
            return value
                .Replace("&", "&amp;")
                .Replace("<", "&lt;")
                .Replace(">", "&gt;")
                .Replace("\"", "&quot;");
        }

        static string Fmt(float value)
        {
            return value.ToString("G", CultureInfo.InvariantCulture);
        }
    }
}
