using System;
using System.IO;
using System.Globalization;
using System.Text.RegularExpressions;
using EngineIO;

namespace Controllers
{
    // Implemented only by generated controllers with an additional recovery operation.
    public interface ISortingStationTimedRecovery : IRecoveryExecutionTiming { }

    public sealed class SortingStationSnapshot
    {
        public bool EntryConveyor { get; set; }
        public int VisionSensor { get; set; }
        public bool AtExit { get; set; }
        public bool SortersStopped { get; set; }
        public bool Sorter1Turn { get; set; }
        public bool ExitConveyorForward { get; set; }
        public bool ExitConveyorBackward { get; set; }
        // Null means no usable log from this manipulation run is available.
        public bool? VisionAlwaysZeroInLog { get; set; }
        public int? StableDetectedColorInLog { get; set; }
        public int? VisionNonzeroSegmentsInLog { get; set; }
        public int? LastNonzeroColorInLog { get; set; }
        public int? FirstNonzeroColorInLog { get; set; }
        public int? SecondNonzeroColorInLog { get; set; }
        public int? FinalVisionValueInLog { get; set; }
        public int? AtExitTriggerCountInLog { get; set; }

        public static SortingStationSnapshot Read()
        {
            MemoryMap.Instance.Update();
            bool Bit(string tag, MemoryType type) =>
                (MemoryMap.Instance.GetBit(tag, type)
                    ?? throw new InvalidOperationException("Missing bit tag: " + tag)).Value;
            bool sortersStopped = true;
            for (int i = 1; i <= 3; i++)
            {
                bool belt = Bit($"Sorter {i} belt", MemoryType.Output);
                bool turn = Bit($"Sorter {i} turn", MemoryType.Output);
                sortersStopped &= !belt && !turn;
            }
            return new SortingStationSnapshot
            {
                EntryConveyor = Bit("Belt Conveyor (4m) 1 (+)", MemoryType.Output),
                VisionSensor = (MemoryMap.Instance.GetInt("Vision sensor", MemoryType.Input)
                    ?? throw new InvalidOperationException("Missing Vision sensor input.")).Value,
                AtExit = Bit("At exit", MemoryType.Input),
                SortersStopped = sortersStopped,
                Sorter1Turn = Bit("Sorter 1 turn", MemoryType.Output),
                ExitConveyorForward = Bit("Belt Conveyor (4m) 2 (+)", MemoryType.Output),
                ExitConveyorBackward = Bit("Belt Conveyor (4m) 2 (-)", MemoryType.Output)
            };
        }
    }

    public sealed class SortingStationRecoveryDecision
    {
        public bool RestoreFeeding { get; set; }
        public bool RestoreSorting { get; set; }
        public bool StackOnSorting { get; set; }
        public bool StackOnFeeding { get; set; }
        public bool SeparateSortingFeeding { get; set; }
        public bool SeparateOnFeeding { get; set; }
        public bool StackOnFeedingWithTurn { get; set; }
        public bool RestoreSecondFeeding { get; set; }
        public bool RestoreSecondSorting { get; set; }
        public bool StateIdentificationSatisfied => RestoreFeeding || RestoreSorting
            || StackOnSorting || StackOnFeeding
            || SeparateSortingFeeding || SeparateOnFeeding || StackOnFeedingWithTurn
            || RestoreSecondFeeding || RestoreSecondSorting;
        public string Reason { get; set; }
    }

    public sealed class SortingStationVisionHistory
    {
        public bool? AlwaysZero { get; set; }
        public int? StableNonzeroColorAfterZero { get; set; }
        public int? NonzeroSegmentCount { get; set; }
        public int? LastNonzeroColor { get; set; }
        public int? FirstNonzeroColor { get; set; }
        public int? SecondNonzeroColor { get; set; }
        public int? FinalVisionValue { get; set; }
        public int? AtExitTriggerCount { get; set; }
    }

    public static class SortingStationRecoveryStateDecider
    {
        public static bool? ReadVisionAlwaysZeroInLog(string csvPath) => ReadVisionHistory(csvPath).AlwaysZero;

        public static SortingStationVisionHistory ReadVisionHistory(string csvPath)
        {
            var unknown = new SortingStationVisionHistory();
            if (string.IsNullOrWhiteSpace(csvPath) || !File.Exists(csvPath)) return unknown;
            using (var reader = new StreamReader(csvPath))
            {
                string header = reader.ReadLine();
                if (header == null) return unknown;
                string[] columns = header.Split(',');
                int visionIndex = Array.IndexOf(columns, "visionSensor");
                int exitIndex = Array.IndexOf(columns, "atExit");
                if (visionIndex < 0) return unknown;
                bool hasSamples = false, allZero = true, sawInitialZero = false, validPattern = true;
                int? stableColor = null;
                int nonzeroSegments = 0;
                bool inNonzeroSegment = false;
                int? lastNonzeroColor = null;
                int? firstNonzeroColor = null, finalVisionValue = null;
                int? secondNonzeroColor = null;
                bool exitHistoryValid = exitIndex >= 0;
                bool? previousExit = null;
                int exitTriggers = 0;
                string line;
                while ((line = reader.ReadLine()) != null)
                {
                    if (string.IsNullOrWhiteSpace(line)) continue;
                    string[] values = line.Split(',');
                    if (values.Length != columns.Length || !int.TryParse(values[visionIndex],
                        NumberStyles.Integer, CultureInfo.InvariantCulture, out int vision)) return unknown;
                    hasSamples = true;
                    if (exitIndex >= 0)
                    {
                        string rawExit = values[exitIndex].Trim();
                        bool currentExit;
                        if (rawExit == "0") currentExit = false;
                        else if (rawExit == "1") currentExit = true;
                        else if (!bool.TryParse(rawExit, out currentExit)) exitHistoryValid = false;
                        // Nominal FTRIG.CLK(!atExit) fires on raw atExit false -> true.
                        // The initial sample is a baseline, not an event.
                        if (exitHistoryValid && previousExit == false && currentExit) exitTriggers++;
                        previousExit = currentExit;
                    }
                    finalVisionValue = vision;
                    if (vision != 0 && !firstNonzeroColor.HasValue) firstNonzeroColor = vision;
                    allZero &= vision == 0;
                    if (vision != 0 && !inNonzeroSegment)
                    {
                        nonzeroSegments++;
                        if (nonzeroSegments == 2) secondNonzeroColor = vision;
                    }
                    inNonzeroSegment = vision != 0;
                    if (vision != 0) lastNonzeroColor = vision;
                    if (!stableColor.HasValue)
                    {
                        if (vision == 0) sawInitialZero = true;
                        else
                        {
                            stableColor = vision;
                            validPattern &= sawInitialZero;
                        }
                    }
                    else if (vision != stableColor.Value)
                        validPattern = false; // Returning to zero or changing color invalidates the whole history.
                }
                return new SortingStationVisionHistory
                {
                    AlwaysZero = hasSamples ? (bool?)allZero : null,
                    NonzeroSegmentCount = hasSamples ? (int?)nonzeroSegments : null,
                    LastNonzeroColor = lastNonzeroColor,
                    FirstNonzeroColor = firstNonzeroColor,
                    SecondNonzeroColor = secondNonzeroColor,
                    FinalVisionValue = finalVisionValue,
                    AtExitTriggerCount = hasSamples && exitHistoryValid ? (int?)exitTriggers : null,
                    StableNonzeroColorAfterZero = hasSamples && validPattern && sawInitialZero
                        ? stableColor : null
                };
            }
        }

        public static SortingStationRecoveryDecision Decide(SortingStationSnapshot snapshot)
        {
            if (snapshot == null) throw new ArgumentNullException(nameof(snapshot));
            bool matched = snapshot.VisionAlwaysZeroInLog == true && !snapshot.EntryConveyor;
            bool detectedMaterial = !snapshot.EntryConveyor && snapshot.StableDetectedColorInLog.HasValue;
            bool restoreSecondFeeding = !snapshot.EntryConveyor && snapshot.VisionSensor != 0
                && snapshot.VisionNonzeroSegmentsInLog == 2 && snapshot.AtExitTriggerCountInLog == 1
                && snapshot.SecondNonzeroColorInLog.HasValue;
            bool restoreSecondSorting = !snapshot.ExitConveyorForward && snapshot.VisionSensor == 0
                && snapshot.VisionNonzeroSegmentsInLog == 2 && snapshot.AtExitTriggerCountInLog == 1
                && snapshot.SortersStopped && snapshot.SecondNonzeroColorInLog.HasValue;
            bool separateSortingFeeding = !snapshot.EntryConveyor && snapshot.ExitConveyorForward
                && snapshot.VisionNonzeroSegmentsInLog == 2
                && snapshot.VisionSensor != 0
                && snapshot.AtExitTriggerCountInLog == 0
                && snapshot.FirstNonzeroColorInLog.HasValue && !restoreSecondFeeding;
            bool stackOnSorting = snapshot.ExitConveyorForward
                && snapshot.VisionNonzeroSegmentsInLog == 2 && snapshot.VisionSensor == 0;
            bool stackOnFeeding = snapshot.EntryConveyor && !snapshot.ExitConveyorForward
                && snapshot.VisionNonzeroSegmentsInLog == 1 && !snapshot.Sorter1Turn
                && snapshot.LastNonzeroColorInLog.HasValue;
            bool stackOnFeedingWithTurn = snapshot.EntryConveyor && !snapshot.ExitConveyorForward
                && (snapshot.VisionNonzeroSegmentsInLog == 1 || snapshot.VisionNonzeroSegmentsInLog == 2)
                && snapshot.Sorter1Turn && snapshot.LastNonzeroColorInLog.HasValue;
            bool separateOnFeeding = !snapshot.EntryConveyor && !snapshot.ExitConveyorForward
                && snapshot.VisionNonzeroSegmentsInLog == 2
                && snapshot.AtExitTriggerCountInLog == 0
                && snapshot.FirstNonzeroColorInLog.HasValue && snapshot.SecondNonzeroColorInLog.HasValue
                && !restoreSecondFeeding;
            return new SortingStationRecoveryDecision
            {
                RestoreFeeding = matched,
                RestoreSorting = detectedMaterial,
                StackOnSorting = stackOnSorting,
                StackOnFeeding = stackOnFeeding,
                SeparateSortingFeeding = separateSortingFeeding,
                SeparateOnFeeding = separateOnFeeding,
                StackOnFeedingWithTurn = stackOnFeedingWithTurn,
                RestoreSecondFeeding = restoreSecondFeeding,
                RestoreSecondSorting = restoreSecondSorting,
                Reason = restoreSecondSorting
                    ? "Exit off, vision zero, two logged vision segments, one exit trigger and all sorter outputs off; reverse exit for 200 scans, sort the second logged color, then resume nominal."
                    : matched
                    ? "Entry conveyor stopped and all vision samples in the current manipulation log zero; restore feeding."
                    : detectedMaterial
                    ? "Entry conveyor stopped; current log begins with zero samples then stays at one constant nonzero color; resume sorting using the logged color."
                    : stackOnSorting
                    ? "Exit conveyor on, current vision zero and exactly two nonzero vision segments in the current log; reverse both conveyors to redetect material and restore its sorting state."
                    : stackOnFeeding
                    ? "Entry on, exit off, one nonzero vision segment and sorter1Turn off; sort using the last nonzero color until two exit events, then resume nominal execution."
                    : separateSortingFeeding
                    ? "Entry off, exit on, two vision segments, current vision nonzero and zero logged exit triggers; reverse exit for 300 cycles, sort the first item, then resume nominal handling of the waiting second item."
                    : separateOnFeeding
                    ? "Entry and exit off, two nonzero vision segments and zero logged exit triggers; sort the first and second items using their respective logged colors, then resume nominal execution."
                    : stackOnFeedingWithTurn
                    ? "Entry on, exit off, one or two nonzero vision segments and sorter1Turn on; keep sorter1Turn on and sorter1Belt off while reversing both conveyors for 100 scans, then sort the logged color until two exit events."
                    : restoreSecondFeeding
                    ? "Entry off, current vision nonzero, two vision segments and exactly one logged exit trigger; resume nominal sorting directly using the second logged color."
                    : "No supported SortingStation recovery condition matched."
            };
        }
    }

    public static class SortingStationRestoreFeedingRecoveryModule
    {
        public static (string Path, string ClassName) Write(string nominalSourcePath,
            string outputFolder, string manipulationName, SortingStationSnapshot snapshot,
            SortingStationRecoveryDecision decision)
        {
            if (decision == null || !decision.RestoreFeeding || decision.RestoreSorting)
                throw new InvalidOperationException("Empty entry-feeding condition was not satisfied.");
            return SortingStationRecoveryScriptWriter.Write(nominalSourcePath, outputFolder, manipulationName, snapshot, decision);
        }
    }

    public static class SortingStationRestoreSortingRecoveryModule
    {
        public static (string Path, string ClassName) Write(string nominalSourcePath,
            string outputFolder, string manipulationName, SortingStationSnapshot snapshot,
            SortingStationRecoveryDecision decision)
        {
            if (decision == null || !decision.RestoreSorting || decision.RestoreFeeding)
                throw new InvalidOperationException("Detected-material feeding condition was not satisfied.");
            return SortingStationRecoveryScriptWriter.Write(nominalSourcePath, outputFolder, manipulationName, snapshot, decision);
        }
    }

    public static class SortingStationStackOnSortingRecoveryModule
    {
        public static (string Path, string ClassName) Write(string nominalSourcePath,
            string outputFolder, string manipulationName, SortingStationSnapshot snapshot,
            SortingStationRecoveryDecision decision)
        {
            if (decision == null || !decision.StackOnSorting)
                throw new InvalidOperationException("Running-exit retrieval condition was not satisfied.");
            return SortingStationRecoveryScriptWriter.Write(nominalSourcePath, outputFolder, manipulationName, snapshot, decision);
        }
    }

    public static class SortingStationStackOnFeedingRecoveryModule
    {
        public static (string Path, string ClassName) Write(string nominalSourcePath,
            string outputFolder, string manipulationName, SortingStationSnapshot snapshot,
            SortingStationRecoveryDecision decision)
        {
            if (decision == null || !decision.StackOnFeeding)
                throw new InvalidOperationException("Logged-pair recovery condition was not satisfied.");
            return SortingStationRecoveryScriptWriter.Write(nominalSourcePath, outputFolder, manipulationName, snapshot, decision);
        }
    }

    public static class SortingStationSeparateSortingFeedingRecoveryModule
    {
        public const int ReverseCycleCount = 300;

        public static (string Path, string ClassName) Write(string nominalSourcePath,
            string outputFolder, string manipulationName, SortingStationSnapshot snapshot,
            SortingStationRecoveryDecision decision)
        {
            if (decision == null || !decision.SeparateSortingFeeding)
                throw new InvalidOperationException("Reverse-exit/first-item recovery condition was not satisfied.");
            return SortingStationRecoveryScriptWriter.Write(nominalSourcePath, outputFolder, manipulationName, snapshot, decision);
        }
    }

    public static class SortingStationSeparateOnFeedingRecoveryModule
    {
        public static (string Path, string ClassName) Write(string nominalSourcePath,
            string outputFolder, string manipulationName, SortingStationSnapshot snapshot,
            SortingStationRecoveryDecision decision)
        {
            if (decision == null || !decision.SeparateOnFeeding)
                throw new InvalidOperationException("Two logged items recovery condition was not satisfied.");
            return SortingStationRecoveryScriptWriter.Write(nominalSourcePath, outputFolder, manipulationName, snapshot, decision);
        }
    }

    public static class SortingStationStackOnFeedingWithTurnRecoveryModule
    {
        public const int ReverseScanCount = 100;

        public static (string Path, string ClassName) Write(string nominalSourcePath,
            string outputFolder, string manipulationName, SortingStationSnapshot snapshot,
            SortingStationRecoveryDecision decision)
        {
            if (decision == null || !decision.StackOnFeedingWithTurn)
                throw new InvalidOperationException("Sorter1 reset/pair sorting recovery condition was not satisfied.");
            return SortingStationRecoveryScriptWriter.Write(nominalSourcePath, outputFolder, manipulationName, snapshot, decision);
        }
    }

    public static class SortingStationRestoreSecondFeedingRecoveryModule
    {
        public static (string Path, string ClassName) Write(string nominalSourcePath,
            string outputFolder, string manipulationName, SortingStationSnapshot snapshot,
            SortingStationRecoveryDecision decision)
        {
            if (decision == null || !decision.RestoreSecondFeeding)
                throw new InvalidOperationException("Second logged item resume condition was not satisfied.");
            return SortingStationRecoveryScriptWriter.Write(nominalSourcePath, outputFolder, manipulationName, snapshot, decision);
        }
    }

    public static class SortingStationRestoreSecondSortingRecoveryModule
    {
        public const int ReverseScanCount = 200;

        public static (string Path, string ClassName) Write(string nominalSourcePath,
            string outputFolder, string manipulationName, SortingStationSnapshot snapshot,
            SortingStationRecoveryDecision decision)
        {
            if (decision == null || !decision.RestoreSecondSorting)
                throw new InvalidOperationException("Second sorting recovery condition was not satisfied.");
            return SortingStationRecoveryScriptWriter.Write(nominalSourcePath, outputFolder, manipulationName, snapshot, decision);
        }
    }

    // Generates a controller that restores feeding once, then resumes nominal Execute().
    public static class SortingStationRecoveryScriptWriter
    {
        public static (string Path, string ClassName) Write(string nominalSourcePath,
            string outputFolder, string manipulationName, SortingStationSnapshot snapshot,
            SortingStationRecoveryDecision decision)
        {
            if (snapshot == null) throw new ArgumentNullException(nameof(snapshot));
            if (decision == null || !decision.StateIdentificationSatisfied)
                throw new InvalidOperationException("Entry-feeding recovery condition was not satisfied.");
            if (manipulationName == null || !Regex.IsMatch(manipulationName, @"^SortingStation_\w+$"))
                throw new ArgumentException("Invalid SortingStation manipulation name.", nameof(manipulationName));
            bool resumeVisibleMaterial = decision.RestoreSorting || decision.StackOnFeeding
                || decision.RestoreSecondFeeding;
            bool retrievingMaterial = decision.StackOnSorting
                || decision.SeparateSortingFeeding || decision.SeparateOnFeeding || decision.StackOnFeedingWithTurn
                || decision.RestoreSecondSorting;
            int feeder = resumeVisibleMaterial ? 1 : 0;
            int detectedColor = decision.RestoreSecondFeeding
                ? snapshot.SecondNonzeroColorInLog ?? throw new InvalidOperationException("Missing second logged item color.")
                : decision.StackOnFeeding || decision.StackOnFeedingWithTurn
                ? snapshot.LastNonzeroColorInLog ?? throw new InvalidOperationException("Missing logged pair color.")
                : decision.RestoreSorting
                ? snapshot.StableDetectedColorInLog ?? snapshot.VisionSensor : snapshot.VisionSensor;
            int sorter = resumeVisibleMaterial
                ? (detectedColor == 1 ? 1 : detectedColor == 4 ? 2 : 3) : 0;
            string Bool(bool value) => value ? "true" : "false";
            string source = File.ReadAllText(nominalSourcePath);
            string originalOutput = "MemoryBit exitConveyor = MemoryMap.Instance.GetBit(\"Exit conveyor\", MemoryType.Output);";
            if (Regex.Matches(source, Regex.Escape(originalOutput)).Count != 1)
                throw new InvalidOperationException("Expected one nominal exit conveyor declaration.");
            source = source.Replace(originalOutput,
                "MemoryBit exitConveyorForward = MemoryMap.Instance.GetBit(\"Belt Conveyor (4m) 2 (+)\", MemoryType.Output);\n"
                + "        MemoryBit exitConveyorBackward = MemoryMap.Instance.GetBit(\"Belt Conveyor (4m) 2 (-)\", MemoryType.Output);");
            source = Regex.Replace(source, @"\bexitConveyor\b", "exitConveyorForward");
            string originalEntry = "MemoryBit entryConveyor = MemoryMap.Instance.GetBit(\"Entry conveyor\", MemoryType.Output);";
            if (Regex.Matches(source, Regex.Escape(originalEntry)).Count != 1)
                throw new InvalidOperationException("Expected one nominal entry conveyor declaration.");
            source = source.Replace(originalEntry,
                "MemoryBit entryConveyorForward = MemoryMap.Instance.GetBit(\"Belt Conveyor (4m) 1 (+)\", MemoryType.Output);\n"
                + "        MemoryBit entryConveyorBackward = MemoryMap.Instance.GetBit(\"Belt Conveyor (4m) 1 (-)\", MemoryType.Output);");
            source = Regex.Replace(source, @"\bentryConveyor\b", "entryConveyorForward");
            string className = "Recovery_" + manipulationName;
            var constructor = new Regex(@"public\s+SortingStation\s*\(\s*\)\s*\{[^{}]*\}");
            if (constructor.Matches(source).Count != 1)
                throw new InvalidOperationException("Expected exactly one SortingStation constructor.");
            source = constructor.Replace(source, _ => $@"public {className}()
        {{
            feederState = State.State{feeder};
            sorterState = State.State{sorter};
            sorter1Belt.Value = {Bool(sorter == 1)};
            sorter1Turn.Value = {Bool(decision.StackOnFeedingWithTurn || sorter == 1)};
            sorter2Belt.Value = {Bool(sorter == 2)};
            sorter2Turn.Value = {Bool(sorter == 2)};
            sorter3Belt.Value = {Bool(sorter == 3)};
            sorter3Turn.Value = {Bool(sorter == 3)};
            exitConveyorForward.Value = {Bool(sorter != 0)};
            exitConveyorBackward.Value = false;
            ftAtExit.CLK({(!snapshot.AtExit ? "true" : "false")});
            entryConveyorBackward.Value = false;
            entryConveyorForward.Value = {Bool(!retrievingMaterial)};
        }}");
            if (decision.RestoreSecondSorting)
            {
                int secondColor = snapshot.SecondNonzeroColorInLog
                    ?? throw new InvalidOperationException("Missing second logged item color.");
                int secondSorter = secondColor == 1 ? 1 : secondColor == 4 ? 2 : 3;
                var execute = new Regex(@"public\s+override\s+void\s+Execute\s*\(\s*int\s+elapsedMilliseconds\s*\)\s*\{");
                if (execute.Matches(source).Count != 1)
                    throw new InvalidOperationException("Expected exactly one Execute method.");
                string secondSortingExecution = @"int secondSortingPhase;
        int secondSortingReverseScans;
        const int secondSortingReverseLimit = __REVERSE_SCANS__;
        const int secondLoggedSorter = __SECOND_SORTER__;

        public override void Execute(int elapsedMilliseconds)
        {
            if (secondSortingPhase < 2)
            {
                entryConveyorForward.Value = false;
                entryConveyorBackward.Value = false;
                exitConveyorForward.Value = false;
                exitConveyorBackward.Value = false;
                sorter1Belt.Value = false;
                sorter1Turn.Value = false;
                sorter2Belt.Value = false;
                sorter2Turn.Value = false;
                sorter3Belt.Value = false;
                sorter3Turn.Value = false;
                if (secondSortingPhase == 0)
                {
                    if (secondSortingReverseScans < secondSortingReverseLimit)
                    {
                        exitConveyorBackward.Value = true;
                        secondSortingReverseScans++;
                        return;
                    }
                    ftAtExit.CLK(!atExit.Value); // Ignore historical and reverse-phase exit events.
                    secondSortingPhase = 1;
                    return; // Commit reverse-off before enabling forward next scan.
                }
                ftAtExit.CLK(!atExit.Value);
                exitConveyorForward.Value = true;
                sorter1Belt.Value = secondLoggedSorter == 1;
                sorter1Turn.Value = secondLoggedSorter == 1;
                sorter2Belt.Value = secondLoggedSorter == 2;
                sorter2Turn.Value = secondLoggedSorter == 2;
                sorter3Belt.Value = secondLoggedSorter == 3;
                sorter3Turn.Value = secondLoggedSorter == 3;
                if (ftAtExit.Q)
                {
                    exitConveyorForward.Value = false;
                    sorter1Belt.Value = false;
                    sorter1Turn.Value = false;
                    sorter2Belt.Value = false;
                    sorter2Turn.Value = false;
                    sorter3Belt.Value = false;
                    sorter3Turn.Value = false;
                    feederState = State.State0;
                    sorterState = State.State0;
                    secondSortingPhase = 2;
                    MarkRecoveryExecutionComplete();
                }
                return; // The remaining item has exited; nominal resumes next scan.
            }";
                source = execute.Replace(source, _ => secondSortingExecution
                    .Replace("__REVERSE_SCANS__", SortingStationRestoreSecondSortingRecoveryModule.ReverseScanCount.ToString(CultureInfo.InvariantCulture))
                    .Replace("__SECOND_SORTER__", secondSorter.ToString(CultureInfo.InvariantCulture)));
            }
            else if (decision.SeparateOnFeeding)
            {
                int firstColor = snapshot.FirstNonzeroColorInLog
                    ?? throw new InvalidOperationException("Missing first logged item color.");
                int secondColor = snapshot.SecondNonzeroColorInLog
                    ?? throw new InvalidOperationException("Missing second logged item color.");
                int firstSorter = firstColor == 1 ? 1 : firstColor == 4 ? 2 : 3;
                int secondSorter = secondColor == 1 ? 1 : secondColor == 4 ? 2 : 3;
                var execute = new Regex(@"public\s+override\s+void\s+Execute\s*\(\s*int\s+elapsedMilliseconds\s*\)\s*\{");
                if (execute.Matches(source).Count != 1)
                    throw new InvalidOperationException("Expected exactly one Execute method.");
                string twoItemExecution = @"int loggedItemsPhase;
        const int firstLoggedSorter = __FIRST_SORTER__;
        const int secondLoggedSorter = __SECOND_SORTER__;

        public override void Execute(int elapsedMilliseconds)
        {
            if (loggedItemsPhase < 2)
            {
                ftAtExit.CLK(!atExit.Value);
                entryConveyorBackward.Value = false;
                exitConveyorBackward.Value = false;
                // Hold the second item until the first item's exit event.
                entryConveyorForward.Value = loggedItemsPhase == 1;
                exitConveyorForward.Value = true;
                int activeSorter = loggedItemsPhase == 0 ? firstLoggedSorter : secondLoggedSorter;
                sorter1Belt.Value = activeSorter == 1;
                sorter1Turn.Value = activeSorter == 1;
                sorter2Belt.Value = activeSorter == 2;
                sorter2Turn.Value = activeSorter == 2;
                sorter3Belt.Value = activeSorter == 3;
                sorter3Turn.Value = activeSorter == 3;
                if (ftAtExit.Q)
                {
                    loggedItemsPhase++;
                    entryConveyorForward.Value = false;
                    exitConveyorForward.Value = false;
                    sorter1Belt.Value = false;
                    sorter1Turn.Value = false;
                    sorter2Belt.Value = false;
                    sorter2Turn.Value = false;
                    sorter3Belt.Value = false;
                    sorter3Turn.Value = false;
                    if (loggedItemsPhase == 2)
                    {
                        feederState = State.State0;
                        sorterState = State.State0;
                        MarkRecoveryExecutionComplete();
                    }
                }
                return; // First exit switches colors next scan; second exit hands off to nominal.
            }";
                source = execute.Replace(source, _ => twoItemExecution
                    .Replace("__FIRST_SORTER__", firstSorter.ToString(CultureInfo.InvariantCulture))
                    .Replace("__SECOND_SORTER__", secondSorter.ToString(CultureInfo.InvariantCulture)));
            }
            else if (decision.SeparateSortingFeeding)
            {
                int firstColor = snapshot.FirstNonzeroColorInLog
                    ?? throw new InvalidOperationException("Missing first-item color in log.");
                int secondColor = snapshot.LastNonzeroColorInLog
                    ?? throw new InvalidOperationException("Missing second-item color in log.");
                int firstSorter = firstColor == 1 ? 1 : firstColor == 4 ? 2 : 3;
                var execute = new Regex(@"public\s+override\s+void\s+Execute\s*\(\s*int\s+elapsedMilliseconds\s*\)\s*\{");
                if (execute.Matches(source).Count != 1)
                    throw new InvalidOperationException("Expected exactly one Execute method.");
                string firstItemExecution = @"int firstItemRecoveryPhase;
        int exitReverseCycles;
        const int exitReverseCycleLimit = __REVERSE_CYCLES__;
        const int firstItemSorter = __FIRST_SORTER__;
        const int waitingSecondColor = __SECOND_COLOR__;

        public override void Execute(int elapsedMilliseconds)
        {
            if (firstItemRecoveryPhase < 2)
            {
                // Keep the second item waiting throughout reverse and first-item sorting.
                entryConveyorForward.Value = false;
                entryConveyorBackward.Value = false;
                exitConveyorForward.Value = false;
                exitConveyorBackward.Value = false;
                sorter1Belt.Value = false;
                sorter1Turn.Value = false;
                sorter2Belt.Value = false;
                sorter2Turn.Value = false;
                sorter3Belt.Value = false;
                sorter3Turn.Value = false;
                if (firstItemRecoveryPhase == 0)
                {
                    if (exitReverseCycles < exitReverseCycleLimit)
                    {
                        exitConveyorBackward.Value = true;
                        exitReverseCycles++;
                        return;
                    }
                    // Publish reverse-off before moving forward; ignore reverse-phase exit edges.
                    ftAtExit.CLK(!atExit.Value);
                    firstItemRecoveryPhase = 1;
                    return;
                }
                ftAtExit.CLK(!atExit.Value);
                exitConveyorForward.Value = true;
                sorter1Belt.Value = firstItemSorter == 1;
                sorter1Turn.Value = firstItemSorter == 1;
                sorter2Belt.Value = firstItemSorter == 2;
                sorter2Turn.Value = firstItemSorter == 2;
                sorter3Belt.Value = firstItemSorter == 3;
                sorter3Turn.Value = firstItemSorter == 3;
                if (ftAtExit.Q)
                {
                    exitConveyorForward.Value = false;
                    sorter1Belt.Value = false;
                    sorter1Turn.Value = false;
                    sorter2Belt.Value = false;
                    sorter2Turn.Value = false;
                    sorter3Belt.Value = false;
                    sorter3Turn.Value = false;
                    int secondColor = visionSensor.Value != 0 ? visionSensor.Value : waitingSecondColor;
                    feederState = State.State1;
                    sorterState = secondColor == 1 ? State.State1
                        : secondColor == 4 ? State.State2 : State.State3;
                    ftAtExit.CLK(!atExit.Value);
                    firstItemRecoveryPhase = 2;
                    MarkRecoveryExecutionComplete();
                }
                return; // Nominal starts next scan and releases the second item.
            }";
                source = execute.Replace(source, _ => firstItemExecution
                    .Replace("__REVERSE_CYCLES__", SortingStationSeparateSortingFeedingRecoveryModule.ReverseCycleCount.ToString(CultureInfo.InvariantCulture))
                    .Replace("__FIRST_SORTER__", firstSorter.ToString(CultureInfo.InvariantCulture))
                    .Replace("__SECOND_COLOR__", secondColor.ToString(CultureInfo.InvariantCulture)));
            }
            else if (decision.StackOnFeeding || decision.StackOnFeedingWithTurn)
            {
                var execute = new Regex(@"public\s+override\s+void\s+Execute\s*\(\s*int\s+elapsedMilliseconds\s*\)\s*\{");
                if (execute.Matches(source).Count != 1)
                    throw new InvalidOperationException("Expected exactly one Execute method.");
                string pairExecution = @"int loggedPairExitCount;
        bool sortingLoggedPair = true;
        const int loggedPairSorter = __SORTER__;

        public override void Execute(int elapsedMilliseconds)
        {
            if (sortingLoggedPair)
            {
                ftAtExit.CLK(!atExit.Value);
                entryConveyorBackward.Value = false;
                exitConveyorBackward.Value = false;
                entryConveyorForward.Value = true;
                exitConveyorForward.Value = true;
                sorter1Belt.Value = loggedPairSorter == 1;
                sorter1Turn.Value = loggedPairSorter == 1;
                sorter2Belt.Value = loggedPairSorter == 2;
                sorter2Turn.Value = loggedPairSorter == 2;
                sorter3Belt.Value = loggedPairSorter == 3;
                sorter3Turn.Value = loggedPairSorter == 3;
                if (ftAtExit.Q && ++loggedPairExitCount >= 2)
                {
                    feederState = State.State0;
                    sorterState = State.State0;
                    sorter1Belt.Value = false;
                    sorter1Turn.Value = false;
                    sorter2Belt.Value = false;
                    sorter2Turn.Value = false;
                    sorter3Belt.Value = false;
                    sorter3Turn.Value = false;
                    entryConveyorForward.Value = false;
                    exitConveyorForward.Value = false;
                    sortingLoggedPair = false;
                    MarkRecoveryExecutionComplete();
                }
                return; // Nominal Execute resumes on the scan after the second exit event.
            }";
                if (decision.StackOnFeedingWithTurn)
                {
                    pairExecution = pairExecution.Replace("int loggedPairExitCount;",
                        "int sorter1ResetReverseScans;\n        bool sorter1ResetReverseComplete;\n        int loggedPairExitCount;");
                    string reversePrelude = @"
            if (!sorter1ResetReverseComplete)
            {
                entryConveyorForward.Value = false;
                exitConveyorForward.Value = false;
                entryConveyorBackward.Value = false;
                exitConveyorBackward.Value = false;
                sorter1Belt.Value = false;
                sorter1Turn.Value = true;
                sorter2Belt.Value = false;
                sorter2Turn.Value = false;
                sorter3Belt.Value = false;
                sorter3Turn.Value = false;
                if (sorter1ResetReverseScans < __REVERSE_SCANS__)
                {
                    entryConveyorBackward.Value = true;
                    exitConveyorBackward.Value = true;
                    sorter1ResetReverseScans++;
                }
                else
                {
                    ftAtExit.CLK(!atExit.Value); // Ignore any exit events during reversing.
                    sorter1ResetReverseComplete = true;
                }
                return; // Commit reverse-off before starting forward sorting next scan.
            }
";
                    pairExecution = execute.Replace(pairExecution, match => match.Value + reversePrelude.Replace(
                        "__REVERSE_SCANS__", SortingStationStackOnFeedingWithTurnRecoveryModule.ReverseScanCount.ToString(CultureInfo.InvariantCulture)));
                }
                int loggedSorter = detectedColor == 1 ? 1 : detectedColor == 4 ? 2 : 3;
                source = execute.Replace(source, _ => pairExecution.Replace("__SORTER__", loggedSorter.ToString(CultureInfo.InvariantCulture)));
            }
            else if (retrievingMaterial)
            {
                var execute = new Regex(@"public\s+override\s+void\s+Execute\s*\(\s*int\s+elapsedMilliseconds\s*\)\s*\{");
                if (execute.Matches(source).Count != 1)
                    throw new InvalidOperationException("Expected exactly one Execute method.");
                source = execute.Replace(source, _ => @"bool retrievingForRedetection = true;

        public override void Execute(int elapsedMilliseconds)
        {
            if (retrievingForRedetection)
            {
                // Forward and reverse outputs must never be enabled together.
                entryConveyorForward.Value = false;
                exitConveyorForward.Value = false;
                sorter1Belt.Value = false;
                sorter1Turn.Value = false;
                sorter2Belt.Value = false;
                sorter2Turn.Value = false;
                sorter3Belt.Value = false;
                sorter3Turn.Value = false;
                int detectedColor = visionSensor.Value;
                if (detectedColor == 0)
                {
                    entryConveyorBackward.Value = true;
                    exitConveyorBackward.Value = true;
                    return;
                }
                entryConveyorBackward.Value = false;
                exitConveyorBackward.Value = false;
                feederState = State.State1;
                sorterState = detectedColor == 1 ? State.State1
                    : detectedColor == 4 ? State.State2 : State.State3;
                ftAtExit.CLK(!atExit.Value);
                retrievingForRedetection = false;
                return; // Commit reverse-off before enabling forward on the next scan.
            }");
            }
            if (decision.StackOnSorting)
            {
                // This recovery handles two adjacent items of the same color.
                // Count only fresh exit events after reverse retrieval has finished.
                source = source.Replace("bool retrievingForRedetection = true;",
                    "int redetectedExitCount;\n        bool retrievingForRedetection = true;");
                var reset = new Regex(@"if\s*\(ftAtExit\.Q\)\s*sorterState\s*=\s*State\.State0;");
                if (reset.Matches(source).Count != 3)
                    throw new InvalidOperationException("Expected three nominal sorter exit resets.");
                source = reset.Replace(source,
                    "if (ftAtExit.Q && (redetectedExitCount >= 2 || ++redetectedExitCount >= 2))\n"
                    + "                {\n                    sorterState = State.State0;\n"
                    + "                    MarkRecoveryExecutionComplete();\n                }");
                // After the pair is delivered, count >= 2 restores normal single-event resets.
            }
            var declaration = new Regex(@"\bclass\s+SortingStation\b");
            if (declaration.Matches(source).Count != 1)
                throw new InvalidOperationException("Expected exactly one SortingStation class.");
            source = declaration.Replace(source, "class " + className);
            if (decision.StackOnSorting || decision.StackOnFeeding
                || decision.SeparateSortingFeeding || decision.SeparateOnFeeding || decision.StackOnFeedingWithTurn
                || decision.RestoreSecondSorting)
            {
                var classBody = new Regex(@"(\bclass\s+" + Regex.Escape(className) + @"\s*:\s*Controller)\s*\{");
                if (classBody.Matches(source).Count != 1)
                    throw new InvalidOperationException("Expected one recovery controller declaration for timing.");
                source = classBody.Replace(source, match => match.Groups[1].Value + @", ISortingStationTimedRecovery
    {
        public long? RecoveryStartTimestamp { get; private set; }
        public long? RecoveryEndTimestamp { get; private set; }

        public void StartRecoveryExecutionAfterDeployment()
        {
            if (!RecoveryStartTimestamp.HasValue)
                RecoveryStartTimestamp = System.Diagnostics.Stopwatch.GetTimestamp();
        }

        void MarkRecoveryExecutionComplete()
        {
            if (!RecoveryEndTimestamp.HasValue)
                RecoveryEndTimestamp = System.Diagnostics.Stopwatch.GetTimestamp();
        }
");
            }
            Directory.CreateDirectory(outputFolder);
            string path = System.IO.Path.Combine(outputFolder, className + ".cs");
            File.WriteAllText(path, source);
            return (path, className);
        }
    }

    public sealed class SortingStationRecoverySceneModule : IRecoverySceneModule
    {
        public string SceneName => "SortingStation";
        public bool RequiresManipulationLog => true;

        public RecoveryObservation Capture(Controller manipulated, string logPath)
        {
            var snapshot = SortingStationSnapshot.Read();
            var history = SortingStationRecoveryStateDecider.ReadVisionHistory(logPath);
            snapshot.VisionAlwaysZeroInLog = history.AlwaysZero;
            snapshot.StableDetectedColorInLog = history.StableNonzeroColorAfterZero;
            snapshot.VisionNonzeroSegmentsInLog = history.NonzeroSegmentCount;
            snapshot.LastNonzeroColorInLog = history.LastNonzeroColor;
            snapshot.FirstNonzeroColorInLog = history.FirstNonzeroColor;
            snapshot.SecondNonzeroColorInLog = history.SecondNonzeroColor;
            snapshot.FinalVisionValueInLog = history.FinalVisionValue;
            snapshot.AtExitTriggerCountInLog = history.AtExitTriggerCount;
            return new RecoveryObservation { Snapshot = snapshot };
        }

        public RecoverySelection Identify(RecoveryObservation observation)
        {
            var decision = SortingStationRecoveryStateDecider.Decide((SortingStationSnapshot)observation.Snapshot);
            string module = decision.RestoreSecondSorting ? nameof(SortingStationRestoreSecondSortingRecoveryModule)
                : decision.RestoreSecondFeeding ? nameof(SortingStationRestoreSecondFeedingRecoveryModule)
                : decision.StackOnFeedingWithTurn ? nameof(SortingStationStackOnFeedingWithTurnRecoveryModule)
                : decision.SeparateOnFeeding ? nameof(SortingStationSeparateOnFeedingRecoveryModule)
                : decision.SeparateSortingFeeding ? nameof(SortingStationSeparateSortingFeedingRecoveryModule)
                : decision.StackOnFeeding ? nameof(SortingStationStackOnFeedingRecoveryModule)
                : decision.StackOnSorting ? nameof(SortingStationStackOnSortingRecoveryModule)
                : decision.RestoreSorting ? nameof(SortingStationRestoreSortingRecoveryModule)
                : decision.RestoreFeeding ? nameof(SortingStationRestoreFeedingRecoveryModule) : "no state match";
            return new RecoverySelection
            {
                Matched = decision.StateIdentificationSatisfied, Module = module, Decision = decision,
                HasRecoveryOperations = decision.StackOnSorting || decision.StackOnFeeding || decision.SeparateSortingFeeding
                    || decision.SeparateOnFeeding || decision.StackOnFeedingWithTurn || decision.RestoreSecondSorting,
                Conditions = RecoveryConditions.Serialize(observation, module)
            };
        }

        public RecoveryScript Generate(string nominalPath, string outputFolder, string manipulationName,
            RecoveryObservation observation, RecoverySelection selection)
        {
            var snapshot = (SortingStationSnapshot)observation.Snapshot;
            var decision = (SortingStationRecoveryDecision)selection.Decision;
            var script = selection.Module switch
            {
                nameof(SortingStationRestoreSecondSortingRecoveryModule) => SortingStationRestoreSecondSortingRecoveryModule.Write(nominalPath, outputFolder, manipulationName, snapshot, decision),
                nameof(SortingStationRestoreSecondFeedingRecoveryModule) => SortingStationRestoreSecondFeedingRecoveryModule.Write(nominalPath, outputFolder, manipulationName, snapshot, decision),
                nameof(SortingStationStackOnFeedingWithTurnRecoveryModule) => SortingStationStackOnFeedingWithTurnRecoveryModule.Write(nominalPath, outputFolder, manipulationName, snapshot, decision),
                nameof(SortingStationSeparateOnFeedingRecoveryModule) => SortingStationSeparateOnFeedingRecoveryModule.Write(nominalPath, outputFolder, manipulationName, snapshot, decision),
                nameof(SortingStationSeparateSortingFeedingRecoveryModule) => SortingStationSeparateSortingFeedingRecoveryModule.Write(nominalPath, outputFolder, manipulationName, snapshot, decision),
                nameof(SortingStationStackOnFeedingRecoveryModule) => SortingStationStackOnFeedingRecoveryModule.Write(nominalPath, outputFolder, manipulationName, snapshot, decision),
                nameof(SortingStationStackOnSortingRecoveryModule) => SortingStationStackOnSortingRecoveryModule.Write(nominalPath, outputFolder, manipulationName, snapshot, decision),
                nameof(SortingStationRestoreSortingRecoveryModule) => SortingStationRestoreSortingRecoveryModule.Write(nominalPath, outputFolder, manipulationName, snapshot, decision),
                nameof(SortingStationRestoreFeedingRecoveryModule) => SortingStationRestoreFeedingRecoveryModule.Write(nominalPath, outputFolder, manipulationName, snapshot, decision),
                _ => throw new InvalidOperationException("No SortingStation recovery module selected.")
            };
            return new RecoveryScript(script.Path, script.ClassName);
        }
    }

}
