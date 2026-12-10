using System;
using System.Collections.Generic;
using System.Reflection;
using System.IO;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.VisualBasic.FileIO;
using EngineIO;

namespace Controllers
{
    public sealed class PickPlaceXYZRecoverySnapshot
    {
        public Dictionary<string, object> Values { get; } = new Dictionary<string, object>();

        public static PickPlaceXYZRecoverySnapshot Read(Controller controller)
        {
            if (controller == null) throw new ArgumentNullException(nameof(controller));
            var snapshot = new PickPlaceXYZRecoverySnapshot();
            foreach (FieldInfo field in controller.GetType().GetFields(
                BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic))
            {
                object value = field.GetValue(controller);
                if (value is MemoryBit bit) snapshot.Values[field.Name] = bit.Value;
                else if (value is MemoryFloat number) snapshot.Values[field.Name] = number.Value;
                else if (value is MemoryInt integer) snapshot.Values[field.Name] = integer.Value;
                else if (field.Name != "exitBox" && field.Name != "stopSignal"
                    && (field.FieldType.IsEnum || value is bool || value is int))
                    snapshot.Values[field.Name] = field.FieldType.IsEnum ? value.ToString() : value;
            }
            return snapshot;
        }
    }

    public sealed class PickPlaceXYZFeedingRecoveryDecision
    {
        public bool RestorePartConveyor { get; set; }
        public bool RestoreBoxConveyor { get; set; }
        public bool ResumePicking { get; set; }
        public bool RetrieveBox { get; set; }
        public bool RetrieveBoxHolding { get; set; }
        public bool ResumeHeldPart { get; set; }
        public bool RetractHeldPart { get; set; }
        public bool RestoreCounter { get; set; }
        public bool RestoreCounterReverse { get; set; }
        public bool ReleaseAndRetrievePart { get; set; }
        public bool SeparatePartBoxes { get; set; }
        public bool RelocateBoxes { get; set; }
        public int? RestoredCounter { get; set; }
        public bool Matched => RelocateBoxes || SeparatePartBoxes || ReleaseAndRetrievePart || RestoreCounter || RetrieveBox || ResumeHeldPart || RetractHeldPart || RestorePartConveyor || RestoreBoxConveyor || ResumePicking;
        public int PickingState => ResumeHeldPart || RetrieveBoxHolding ? 3 : RetractHeldPart ? 2 : 0;
        public int GrabState => RetractHeldPart ? 3 : 0;
    }

    public sealed class PickPlaceXYZRecoverySceneModule : IRecoverySceneModule
    {
        public string SceneName => "PickPlaceXYZ";
        public bool RequiresManipulationLog => true;

        public RecoveryObservation Capture(Controller manipulated, string logPath) =>
            new RecoveryObservation
            {
                Snapshot = PickPlaceXYZRecoverySnapshot.Read(manipulated),
                History = PickPlaceXYZRecoveryHistory.Read(logPath)
            };

        public RecoverySelection Identify(RecoveryObservation observation)
        {
            var history = (PickPlaceXYZRecoveryHistory)observation.History;
            // Retrieval, held-part delivery, then general feeding patterns, in that order.
            var decision = new PickPlaceXYZFeedingRecoveryDecision();
            var snapshot = observation.Snapshot as PickPlaceXYZRecoverySnapshot;
            if (MatchesBoxRelocation(snapshot, history))
                decision.RelocateBoxes = true;
            else if (snapshot != null && snapshot.Values.TryGetValue("counter", out object counter)
                && counter is int count && count > history.ConfirmedPlacementCount && history.BoxAtPlaceHadFallingEdge)
            {
                decision.RestoreCounter = true;
                decision.RestoreCounterReverse = history.BoxConveyorForwardTrueFalseTrueFalse;
                decision.RestoredCounter = history.ConfirmedPlacementCount;
            }
            else if (history.BoxConveyorForwardAlwaysTrue || MatchesEmptyPallet(observation, history))
            {
                decision.RetrieveBox = true;
                decision.RetrieveBoxHolding = history.DetectedFalseThenTrue && history.GrabFalseThenTrue
                    && history.BoxAtPlaceTrueFalseTrue
                    && snapshot != null && snapshot.Values.TryGetValue("boxConveyorForward", out object forward)
                    && forward is bool running && running;
            }
            else if (MatchesHeldPart(observation.Snapshot as PickPlaceXYZRecoverySnapshot, true))
                decision.ResumeHeldPart = true;
            else if (MatchesMisplacedDescent(snapshot))
                decision.ReleaseAndRetrievePart = true;
            else if (MatchesHeldPart(observation.Snapshot as PickPlaceXYZRecoverySnapshot, false))
                decision.RetractHeldPart = true;
            else if (MatchesPartOverflow(snapshot, history))
                decision.SeparatePartBoxes = true;
            else if (history.PartAtPlaceAlwaysTrue || history.BoxAtPlaceAlwaysTrue)
            {
                decision.RestorePartConveyor = history.PartAtPlaceAlwaysTrue;
                decision.RestoreBoxConveyor = history.BoxAtPlaceAlwaysTrue;
            }
            else if (snapshot != null && snapshot.Values.TryGetValue("counter", out object pickingCounter)
                && pickingCounter is int currentCounter
                && history.SampleCount > 0 && !history.FinalPartAtPlace
                && history.PartAtPlaceFallingEdgeCount == (long)currentCounter + 1
                && history.BoxAtPlaceTrueThenFalse)
                decision.ResumePicking = true;
            string module = decision.RelocateBoxes ? "RelocateBoxes"
                : decision.RestoreCounter ? "RestoreCounter"
                : decision.RetrieveBox ? "RetrieveBox"
                : decision.ResumeHeldPart ? "ResumeHeldPart"
                : decision.ReleaseAndRetrievePart ? "ReleaseAndRetrievePart"
                : decision.RetractHeldPart ? "RetractHeldPart"
                : decision.SeparatePartBoxes ? "SeparatePartBoxes"
                : decision.RestorePartConveyor && decision.RestoreBoxConveyor
                ? "RestorePartConveyor+RestoreBoxConveyor"
                : decision.RestorePartConveyor ? "RestorePartConveyor"
                : decision.RestoreBoxConveyor ? "RestoreBoxConveyor"
                : decision.ResumePicking ? "ResumePicking" : "no state match";
            return new RecoverySelection
            {
                Matched = decision.Matched, Module = module, Decision = decision,
                Conditions = RecoveryConditions.Serialize(observation, module),
                HasRecoveryOperations = decision.RelocateBoxes || decision.RetrieveBox || decision.RestoreCounter || decision.ReleaseAndRetrievePart || decision.SeparatePartBoxes
            };
        }

        static bool MatchesBoxRelocation(PickPlaceXYZRecoverySnapshot snapshot, PickPlaceXYZRecoveryHistory history)
        {
            if (snapshot == null || !history.BoxPositions.Complete || !history.BoxPositions.AnyMisplaced
                || !history.BoxAtPlaceTrueFalseTrue) return false;
            return snapshot.Values.TryGetValue("grab", out object grab) && grab is bool holding && !holding
                && snapshot.Values.TryGetValue("boxAtPlace", out object box) && box is bool atBox && atBox;
        }

        static bool MatchesEmptyPallet(RecoveryObservation observation, PickPlaceXYZRecoveryHistory history)
        {
            var snapshot = observation.Snapshot as PickPlaceXYZRecoverySnapshot;
            return (history.DetectedAlwaysFalse || history.GrabAlwaysFalse
                    || (history.DetectedFalseThenTrue && history.GrabFalseThenTrue))
                && history.BoxAtPlaceTrueFalseTrue
                && snapshot != null
                && snapshot.Values.TryGetValue("boxConveyorForward", out object forward)
                && forward is bool running && running;
        }

        static bool MatchesHeldPart(PickPlaceXYZRecoverySnapshot snapshot, bool retracted)
        {
            if (snapshot == null) return false;
            var values = snapshot.Values;
            return values.TryGetValue("grab", out object grab) && grab is bool holding && holding
                && values.TryGetValue("detected", out object detected) && detected is bool present && present
                && values.TryGetValue("posZ", out object z) && z is float positionZ
                && !float.IsNaN(positionZ) && !float.IsInfinity(positionZ)
                && (Math.Abs(positionZ) < 0.01f) == retracted
                && (retracted || (values.TryGetValue("partAtPlace", out object part) && part is bool partAtPlace && !partAtPlace))
                && values.TryGetValue("boxAtPlace", out object box) && box is bool boxAtPlace && !boxAtPlace
                && values.TryGetValue("counter", out object counter) && counter is int count && count < 3;
        }

        static bool MatchesMisplacedDescent(PickPlaceXYZRecoverySnapshot snapshot)
        {
            if (snapshot == null) return false;
            var v = snapshot.Values;
            bool Bit(string name, bool expected) => v.TryGetValue(name, out object value)
                && value is bool bit && bit == expected;
            return Bit("partAtPlace", false) && Bit("boxAtPlace", false)
                && v.TryGetValue("posX", out object x) && x is float positionX
                && !float.IsNaN(positionX) && !float.IsInfinity(positionX) && positionX > 6.5f
                && v.TryGetValue("posY", out object y) && y is float positionY
                && Math.Abs(positionY - 5.5f) < 0.01f
                && v.TryGetValue("posZ", out object z) && z is float positionZ
                && !float.IsNaN(positionZ) && !float.IsInfinity(positionZ)
                && positionZ > 5.2f;
        }

        static bool MatchesPartOverflow(PickPlaceXYZRecoverySnapshot snapshot, PickPlaceXYZRecoveryHistory history)
        {
            if (snapshot == null) return false;
            var v = snapshot.Values;
            bool Bit(string name, bool expected) => v.TryGetValue(name, out object value)
                && value is bool bit && bit == expected;
            return v.TryGetValue("counter", out object counter) && counter is int count && count > 0 && count < 3
                && Bit("grab", false) && Bit("detected", false)
                && Bit("partAtPlace", true) && Bit("boxAtPlace", false)
                && history.PickupZExceededAfterFirstPlacement
                && history.PartAtPlaceFallingEdgeCount > 0 && history.BoxAtPlaceHadFallingEdge;
        }

        public RecoveryScript Generate(string nominalPath, string outputFolder, string manipulationName,
            RecoveryObservation observation, RecoverySelection selection)
        {
            if (!(selection.Decision is PickPlaceXYZFeedingRecoveryDecision decision) || !decision.Matched)
                throw new InvalidOperationException("No PickPlaceXYZ recovery condition matched.");
            if (!Regex.IsMatch(manipulationName, @"^PickPlaceXYZ_[A-Za-z0-9_]+$"))
                throw new ArgumentException("Invalid PickPlaceXYZ manipulation name.", nameof(manipulationName));
            string className = "Recovery_" + manipulationName;
            string source = File.ReadAllText(nominalPath);
            var snapshot = (PickPlaceXYZRecoverySnapshot)observation.Snapshot;
            var initialization = new StringBuilder();
            // Preserve observed outputs and progress; only the two requested states reset.
            foreach (Match field in Regex.Matches(source,
                @"^[ \t]*Memory(?:Bit|Float|Int)\s+(\w+)\s*=.*?MemoryType\.Output\);", RegexOptions.Multiline))
            {
                string name = field.Groups[1].Value;
                if (!snapshot.Values.TryGetValue(name, out object value))
                    throw new InvalidOperationException("Missing snapshot output: " + name);
                string literal = value is bool bit ? (bit ? "true" : "false")
                    : value is float number ? number.ToString("R", CultureInfo.InvariantCulture) + "f"
                    : Convert.ToString(value, CultureInfo.InvariantCulture);
                initialization.AppendLine("            " + name + ".Value = " + literal + ";");
            }
            foreach (string name in new[] { "counter" })
            {
                if (!snapshot.Values.TryGetValue(name, out object value))
                    throw new InvalidOperationException("Missing snapshot field: " + name);
                initialization.AppendLine("            " + name + " = " + Convert.ToString(
                    decision.RestoredCounter.HasValue ? (object)decision.RestoredCounter.Value : value, CultureInfo.InvariantCulture) + ";");
            }
            initialization.AppendLine("            pickingState = State.State" + decision.PickingState + ";");
            initialization.AppendLine("            grabState = State.State" + decision.GrabState + ";");
            if (decision.PickingState == 3 && decision.GrabState == 0 && !decision.RetrieveBox)
                initialization.AppendLine("            c.Value = false;");
            if (decision.RetrieveBox || decision.RestoreCounter)
            {
                if (decision.RestoreCounter)
                    initialization.AppendLine("            counterPartRetrieval = new PickPlaceXYZPartRetrieval(partAtPlace.Value);");
                else
                    initialization.AppendLine("            boxRetrieval = new PickPlaceXYZBoxRetrieval(boxAtPlace.Value);");
                initialization.AppendLine("            boxConveyorForward.Value = false;");
                initialization.AppendLine("            boxConveyorBackward.Value = false;");
                initialization.AppendLine("            exitConveyorBackward.Value = false;");
            }
            Match constructor = Regex.Match(source, @"public\s+PickPlaceXYZ\s*\(\s*\)\s*\{[^{}]*\}");
            if (!constructor.Success) throw new InvalidOperationException("Cannot locate nominal PickPlaceXYZ constructor.");
            source = source.Insert(constructor.Index + constructor.Length - 1, initialization.ToString());
            source = Regex.Replace(source, @"\bPickPlaceXYZ\b", className);
            if (decision.RetrieveBox || decision.RestoreCounter)
            {
                source = source.Replace("public class " + className + " : Controller",
                    "public class " + className + " : Controller, IRecoveryExecutionTiming");
                const string executeSignature = "public override void Execute(int elapsedMilliseconds)";
                if (!source.Contains(executeSignature)) throw new InvalidOperationException("Cannot locate nominal Execute method.");
                source = source.Replace(executeSignature, @"
        MemoryBit exitConveyorBackward = MemoryMap.Instance.GetBit(""Roller Conveyor (4m) 1 (-)"", MemoryType.Output);
        PickPlaceXYZBoxRetrieval boxRetrieval;
        PickPlaceXYZPartRetrieval counterPartRetrieval;
        public long? RecoveryStartTimestamp { get; private set; }
        public long? RecoveryEndTimestamp { get; private set; }
        public void StartRecoveryExecutionAfterDeployment()
        {
            if (!RecoveryStartTimestamp.HasValue)
                RecoveryStartTimestamp = System.Diagnostics.Stopwatch.GetTimestamp();
        }
        public override void Execute(int elapsedMilliseconds)
        {
            if (counterPartRetrieval != null && !counterPartRetrieval.Complete)
            {
                partConveyorForward.Value = false;
                boxConveyorForward.Value = false;
                boxConveyorBackward.Value = false;
                exitConveyor.Value = false;
                exitConveyorBackward.Value = false;
                partConveyorBackward.Value = !counterPartRetrieval.Observe(partAtPlace.Value);
                if (counterPartRetrieval.Complete)
                {
                    __COUNTER_BOX_CONTINUATION__
                }
                return;
            }
            if (boxRetrieval != null && !boxRetrieval.Complete)
            {
                partConveyorForward.Value = false;
                partConveyorBackward.Value = false;
                boxConveyorForward.Value = false;
                exitConveyor.Value = false;
                boxConveyorBackward.Value = !boxRetrieval.Observe(boxAtPlace.Value);
                exitConveyorBackward.Value = __REVERSE_EXIT__;
                if (boxRetrieval.Complete)
                {
                    pickingState = State.State__RETRIEVAL_PICKING_STATE__;
                    grabState = State.State0;
                    __RETRIEVAL_C_INITIALIZATION__
                    if (!RecoveryEndTimestamp.HasValue)
                        RecoveryEndTimestamp = System.Diagnostics.Stopwatch.GetTimestamp();
                }
                return;
            }
            exitConveyorBackward.Value = false;
            ExecuteNominal(elapsedMilliseconds);
        }
        void ExecuteNominal(int elapsedMilliseconds)");
                source = source.Replace("__REVERSE_EXIT__", decision.RestoreCounter ? "false" : "boxConveyorBackward.Value");
                source = source.Replace("__COUNTER_BOX_CONTINUATION__", decision.RestoreCounterReverse
                    ? "boxRetrieval = new PickPlaceXYZBoxRetrieval(boxAtPlace.Value, true);"
                    : "RecoveryEndTimestamp = System.Diagnostics.Stopwatch.GetTimestamp();");
                source = source.Replace("__RETRIEVAL_PICKING_STATE__", decision.PickingState.ToString(CultureInfo.InvariantCulture));
                source = source.Replace("__RETRIEVAL_C_INITIALIZATION__",
                    decision.PickingState == 3 && decision.GrabState == 0 ? "c.Value = false;" : "");
            }
            if (decision.ReleaseAndRetrievePart)
            {
                source = source.Replace("public class " + className + " : Controller",
                    "public class " + className + " : Controller, IRecoveryExecutionTiming");
                const string signature = "public override void Execute(int elapsedMilliseconds)";
                if (!source.Contains(signature)) throw new InvalidOperationException("Cannot locate nominal Execute method.");
                source = source.Replace(signature, @"
        PickPlaceXYZPartRetrieval partRetrieval;
        public long? RecoveryStartTimestamp { get; private set; }
        public long? RecoveryEndTimestamp { get; private set; }
        public void StartRecoveryExecutionAfterDeployment()
        {
            if (!RecoveryStartTimestamp.HasValue)
                RecoveryStartTimestamp = System.Diagnostics.Stopwatch.GetTimestamp();
        }
        public override void Execute(int elapsedMilliseconds)
        {
            if (partRetrieval == null || !partRetrieval.Complete)
            {
                grab.Value = false;
                spZ.Value = 0f;
                partConveyorForward.Value = false;
                partConveyorBackward.Value = false;
                boxConveyorForward.Value = false;
                boxConveyorBackward.Value = false;
                exitConveyor.Value = false;
                if (partRetrieval == null)
                {
                    // Publish release before reversing on the following scan.
                    partRetrieval = new PickPlaceXYZPartRetrieval(partAtPlace.Value);
                    return;
                }
                partConveyorBackward.Value = !partRetrieval.Observe(partAtPlace.Value);
                if (partRetrieval.Complete)
                {
                    pickingState = State.State0;
                    grabState = State.State0;
                    RecoveryEndTimestamp = System.Diagnostics.Stopwatch.GetTimestamp();
                }
                return;
            }
            ExecuteNominal(elapsedMilliseconds);
        }
        void ExecuteNominal(int elapsedMilliseconds)");
            }
            if (decision.SeparatePartBoxes)
            {
                source = source.Replace("public class " + className + " : Controller",
                    "public class " + className + " : Controller, IRecoveryExecutionTiming");
                const string signature = "public override void Execute(int elapsedMilliseconds)";
                if (!source.Contains(signature)) throw new InvalidOperationException("Cannot locate nominal Execute method.");
                source = source.Replace(signature, @"
        bool initialRetraction = true;
        bool separationComplete;
        public long? RecoveryStartTimestamp { get; private set; }
        public long? RecoveryEndTimestamp { get; private set; }
        public void StartRecoveryExecutionAfterDeployment()
        {
            if (!RecoveryStartTimestamp.HasValue)
                RecoveryStartTimestamp = System.Diagnostics.Stopwatch.GetTimestamp();
        }
        public override void Execute(int elapsedMilliseconds)
        {
            bool wasRetractingHeldPart = grab.Value && grabState == State.State3;
            ExecuteNominal(elapsedMilliseconds);
            if (separationComplete) return;
            if (counter >= 3)
            {
                separationComplete = true;
                partConveyorBackward.Value = false;
                RecoveryEndTimestamp = System.Diagnostics.Stopwatch.GetTimestamp();
                return;
            }
            bool retracting = initialRetraction || wasRetractingHeldPart
                || (grab.Value && grabState == State.State3 && Math.Abs(spZ.Value) < 0.01f);
            if (retracting)
            {
                // Reverse only during initial retraction or lifting a held box.
                // Check the actual height so the transition scan also stops both directions.
                partConveyorForward.Value = false;
                partConveyorBackward.Value = Math.Abs(posZ.Value) >= 0.01f;
                if (Math.Abs(posZ.Value) < 0.01f) initialRetraction = false;
            }
        }
        void ExecuteNominal(int elapsedMilliseconds)");
            }
            if (decision.RelocateBoxes)
            {
                var history = (PickPlaceXYZRecoveryHistory)observation.History;
                var transfers = history.BoxPositions.CreateTransfers();
                var transferCode = new StringBuilder();
                foreach (var transfer in transfers)
                    transferCode.AppendLine("                " + transfer.ToSource() + ",");
                // Insert initialization separately, after snapshot restoration.
                Match recoveryConstructor = Regex.Match(source, @"public\s+" + className + @"\s*\(\s*\)\s*\{[^{}]*\}");
                if (!recoveryConstructor.Success) throw new InvalidOperationException("Cannot locate recovery constructor.");
                source = source.Insert(recoveryConstructor.Index + recoveryConstructor.Length - 1,
                    "            relocation = new PickPlaceXYZBoxRelocation(new PickPlaceXYZBoxTransfer[] {\n"
                    + transferCode + "            });\n");
                source = source.Replace("public class " + className + " : Controller",
                    "public class " + className + " : Controller, IRecoveryExecutionTiming");
                const string signature = "public override void Execute(int elapsedMilliseconds)";
                if (!source.Contains(signature)) throw new InvalidOperationException("Cannot locate nominal Execute method.");
                source = source.Replace(signature, @"
        PickPlaceXYZBoxRelocation relocation;
        public long? RecoveryStartTimestamp { get; private set; }
        public long? RecoveryEndTimestamp { get; private set; }
        public void StartRecoveryExecutionAfterDeployment()
        {
            if (!RecoveryStartTimestamp.HasValue)
                RecoveryStartTimestamp = System.Diagnostics.Stopwatch.GetTimestamp();
        }
        public override void Execute(int elapsedMilliseconds)
        {
            if (!relocation.Complete)
            {
                relocation.Execute(elapsedMilliseconds);
                if (relocation.Complete)
                {
                    counter = 3;
                    pickingState = State.State0;
                    grabState = State.State0;
                    grabTimer.IN = false;
                    RecoveryEndTimestamp = System.Diagnostics.Stopwatch.GetTimestamp();
                }
                return;
            }
            ExecuteNominal(elapsedMilliseconds);
        }
        void ExecuteNominal(int elapsedMilliseconds)");
            }
            Directory.CreateDirectory(outputFolder);
            string path = Path.Combine(outputFolder, className + ".cs");
            File.WriteAllText(path, source);
            return new RecoveryScript(path, className);
        }
    }

    public sealed class PickPlaceXYZRecoveryHistory
    {
        public string ManipulationLogPath { get; set; }
        public bool PartAtPlaceAlwaysTrue { get; set; }
        public bool BoxAtPlaceAlwaysTrue { get; set; }
        public bool PartAtPlaceTrueThenFalse { get; set; }
        public int PartAtPlaceFallingEdgeCount { get; set; }
        public bool FinalPartAtPlace { get; set; }
        public bool BoxAtPlaceTrueThenFalse { get; set; }
        public bool BoxConveyorForwardAlwaysTrue { get; set; }
        public bool BoxConveyorForwardTrueFalseTrueFalse { get; set; }
        public bool DetectedAlwaysFalse { get; set; }
        public bool GrabAlwaysFalse { get; set; }
        public bool DetectedFalseThenTrue { get; set; }
        public bool GrabFalseThenTrue { get; set; }
        public bool BoxAtPlaceTrueFalseTrue { get; set; }
        public bool BoxAtPlaceHadFallingEdge { get; set; }
        public int ConfirmedPlacementCount { get; set; }
        public bool PickupZExceededAfterFirstPlacement { get; set; }
        public PickPlaceXYZBoxPositionHistory BoxPositions { get; set; } = new PickPlaceXYZBoxPositionHistory();
        public int SampleCount { get; set; }

        public static PickPlaceXYZRecoveryHistory Read(string path)
        {
            if (string.IsNullOrWhiteSpace(path)) throw new ArgumentException("Manipulation log is required.", nameof(path));
            using var parser = new TextFieldParser(path);
            parser.SetDelimiters(",");
            parser.HasFieldsEnclosedInQuotes = true;
            string[] header = parser.ReadFields() ?? throw new InvalidDataException("Empty manipulation log.");
            int part = Array.IndexOf(header, "partAtPlace"), box = Array.IndexOf(header, "boxAtPlace");
            int forward = Array.IndexOf(header, "boxConveyorForward");
            int detected = Array.IndexOf(header, "detected");
            int grab = Array.IndexOf(header, "grab");
            int posX = Array.IndexOf(header, "posX"), posY = Array.IndexOf(header, "posY"), posZ = Array.IndexOf(header, "posZ");
            if (part < 0 || box < 0 || forward < 0 || detected < 0 || grab < 0)
                throw new InvalidDataException("Log requires partAtPlace, boxAtPlace, boxConveyorForward, detected and grab columns.");
            var history = new PickPlaceXYZRecoveryHistory
            {
                ManipulationLogPath = path, PartAtPlaceAlwaysTrue = true, BoxAtPlaceAlwaysTrue = true,
                BoxConveyorForwardAlwaysTrue = true, DetectedAlwaysFalse = true, GrabAlwaysFalse = true
            };
            var partPattern = new SensorPattern();
            var boxPattern = new SensorPattern();
            var detectedInvertedPattern = new SensorPattern();
            var grabInvertedPattern = new SensorPattern();
            bool sawBoxTrue = false, sawBoxFall = false;
            bool previousBox = false, previousPart = false, previousGrab = false, confirmedHolding = false;
            int forwardPatternStage = 0;
            while (!parser.EndOfData)
            {
                string[] row = parser.ReadFields();
                if (row == null || row.Length != header.Length) throw new InvalidDataException("Invalid manipulation log row.");
                bool partValue = ReadBit(row[part]), boxValue = ReadBit(row[box]);
                bool grabValue = ReadBit(row[grab]), detectedValue = ReadBit(row[detected]);
                detectedInvertedPattern.Observe(!detectedValue);
                grabInvertedPattern.Observe(!grabValue);
                if (history.SampleCount > 0 && previousPart && !partValue)
                    history.PartAtPlaceFallingEdgeCount++;
                previousPart = partValue;
                history.FinalPartAtPlace = partValue;
                if (history.SampleCount > 0 && previousBox && !boxValue)
                {
                    history.BoxAtPlaceHadFallingEdge = true;
                    // Count placements for the most recently arrived pallet.
                    history.ConfirmedPlacementCount = 0;
                    history.PickupZExceededAfterFirstPlacement = false;
                }
                if (grabValue && detectedValue) confirmedHolding = true;
                if (history.SampleCount > 0 && previousGrab && !grabValue)
                {
                    if (confirmedHolding && detectedValue) history.ConfirmedPlacementCount++;
                    confirmedHolding = false;
                }
                // Pickup area is a region, rather than an exact X/Y arrival point.
                if (history.ConfirmedPlacementCount >= 1 && posX >= 0 && posY >= 0 && posZ >= 0
                    && float.TryParse(row[posX], NumberStyles.Float, CultureInfo.InvariantCulture, out float x)
                    && float.TryParse(row[posY], NumberStyles.Float, CultureInfo.InvariantCulture, out float y)
                    && float.TryParse(row[posZ], NumberStyles.Float, CultureInfo.InvariantCulture, out float z)
                    && Math.Abs(x - 8.3f) < 0.1f && Math.Abs(y - 5.5f) < 0.1f
                    && !float.IsInfinity(z) && z > 5.3f)
                    history.PickupZExceededAfterFirstPlacement = true;
                previousBox = boxValue;
                previousGrab = grabValue;
                history.PartAtPlaceAlwaysTrue &= partValue;
                history.BoxAtPlaceAlwaysTrue &= boxValue;
                bool forwardValue = ReadBit(row[forward]);
                history.BoxConveyorForwardAlwaysTrue &= forwardValue;
                // Recognize a true -> false -> true -> false sequence, ignoring repeated levels.
                if (forwardPatternStage < 4 && forwardValue == (forwardPatternStage % 2 == 0))
                    forwardPatternStage++;
                history.BoxConveyorForwardTrueFalseTrueFalse = forwardPatternStage == 4;
                history.DetectedAlwaysFalse &= !detectedValue;
                history.GrabAlwaysFalse &= !grabValue;
                if (boxValue)
                {
                    if (sawBoxFall) history.BoxAtPlaceTrueFalseTrue = true;
                    sawBoxTrue = true;
                }
                else if (sawBoxTrue) sawBoxFall = true;
                partPattern.Observe(partValue);
                boxPattern.Observe(boxValue);
                history.SampleCount++;
            }
            if (history.SampleCount == 0)
                history.PartAtPlaceAlwaysTrue = history.BoxAtPlaceAlwaysTrue = history.BoxConveyorForwardAlwaysTrue
                    = history.DetectedAlwaysFalse = history.GrabAlwaysFalse = false;
            history.PartAtPlaceTrueThenFalse = partPattern.TrueThenFalse;
            history.BoxAtPlaceTrueThenFalse = boxPattern.TrueThenFalse;
            history.DetectedFalseThenTrue = detectedInvertedPattern.TrueThenFalse;
            history.GrabFalseThenTrue = grabInvertedPattern.TrueThenFalse;
            history.BoxPositions = PickPlaceXYZBoxPositionHistory.Read(path);
            return history;
        }

        // Accept one or more initial true samples followed only by false samples.
        sealed class SensorPattern
        {
            bool started, initiallyTrue, sawFalse, returnedTrue;
            public bool TrueThenFalse => started && initiallyTrue && sawFalse && !returnedTrue;
            public void Observe(bool value)
            {
                if (!started) { started = true; initiallyTrue = value; }
                if (!value) sawFalse = true;
                else if (sawFalse) returnedTrue = true;
            }
        }

        static bool ReadBit(string text)
        {
            text = text.Trim();
            if (text == "1" || text.Equals("true", StringComparison.OrdinalIgnoreCase)) return true;
            if (text == "0" || text.Equals("false", StringComparison.OrdinalIgnoreCase)) return false;
            throw new InvalidDataException("Invalid Boolean log value: " + text);
        }
    }

    public sealed class PickPlaceXYZBoxPlacement
    {
        public int BoxNumber { get; set; }
        public float PickupX { get; set; }
        public float PickupY { get; set; }
        public float PickupZ { get; set; }
        public bool PickupC { get; set; }
        public float ReleaseX { get; set; }
        public float ReleaseY { get; set; }
        public float ReleaseZ { get; set; }
        public bool ReleaseC { get; set; }
        public float EstimatedX { get; set; }
        public float EstimatedY { get; set; }
        public float NominalX => 3.1f;
        public float NominalY => BoxNumber == 1 ? 3.8f : BoxNumber == 2 ? 6.7f : 5.3f;
        public float NominalZ => BoxNumber < 3 ? 10f : 5f;
        // Correct orientation is relative to this box's original pickup direction.
        public bool NominalC => BoxNumber == 3 ? !PickupC : PickupC;
        // Larger than the scan-to-scan physical settling noise in the existing logs.
        public bool Misplaced => Math.Abs(EstimatedX - NominalX) > 0.05f
            || Math.Abs(EstimatedY - NominalY) > 0.05f
            || Math.Abs(ReleaseZ - NominalZ) > 0.1f || ReleaseC != NominalC;
    }

    public sealed class PickPlaceXYZBoxPositionHistory
    {
        public List<PickPlaceXYZBoxPlacement> Boxes { get; } = new List<PickPlaceXYZBoxPlacement>();
        public bool UnpairedEvents { get; private set; }
        public bool Complete => Boxes.Count == 3 && !UnpairedEvents;
        public bool AnyMisplaced => Boxes.Exists(box => box.Misplaced);
        public bool NeedsThirdBoxParking => Boxes.Exists(box => box.BoxNumber < 3 && box.Misplaced);
        public string PositionModel => "Release position plus pickup-center offset. Assumed C transform: world dx=local dy/2, world dy=-2*local dx; inverse applied at pickup. User-proposed calibration; assumes no slip or post-release displacement.";

        public static PickPlaceXYZBoxPositionHistory Read(string path)
        {
            var result = new PickPlaceXYZBoxPositionHistory();
            using var parser = new TextFieldParser(path);
            parser.SetDelimiters(","); parser.HasFieldsEnclosedInQuotes = true;
            string[] header = parser.ReadFields();
            if (header == null) return result;
            var columns = new Dictionary<string, int>();
            for (int i = 0; i < header.Length; i++) columns[header[i]] = i;
            foreach (string name in new[] { "grab", "detected", "posX", "posY", "posZ", "c", "boxAtPlace" })
                if (!columns.ContainsKey(name)) return result;
            bool previousGrab = false, previousBox = false, started = false, heldDetected = false;
            PickPlaceXYZBoxPlacement active = null;
            while (!parser.EndOfData)
            {
                string[] row = parser.ReadFields();
                if (row == null || row.Length != header.Length) throw new InvalidDataException("Invalid box-position log row.");
                bool Bit(string name)
                {
                    string text = row[columns[name]].Trim();
                    if (text == "1" || text.Equals("true", StringComparison.OrdinalIgnoreCase)) return true;
                    if (text == "0" || text.Equals("false", StringComparison.OrdinalIgnoreCase)) return false;
                    throw new InvalidDataException("Invalid bit in box-position log: " + name);
                }
                float Number(string name)
                {
                    if (!float.TryParse(row[columns[name]], NumberStyles.Float, CultureInfo.InvariantCulture, out float value)
                        || float.IsNaN(value) || float.IsInfinity(value))
                        throw new InvalidDataException("Invalid coordinate in box-position log: " + name);
                    return value;
                }
                bool grab = Bit("grab"), detected = Bit("detected"), boxAtPlace = Bit("boxAtPlace");
                if (started && previousBox && !boxAtPlace)
                {
                    result.Boxes.Clear(); result.UnpairedEvents = false;
                }
                if (started && !previousGrab && grab)
                {
                    active = new PickPlaceXYZBoxPlacement
                    {
                        PickupX = Number("posX"), PickupY = Number("posY"), PickupZ = Number("posZ"), PickupC = Bit("c")
                    };
                    heldDetected = detected;
                }
                if (grab && detected) heldDetected = true;
                if (started && previousGrab && !grab)
                {
                    // Position reconstruction is separate from ConfirmedPlacementCount:
                    // a released box can stop being detected on the same sampled scan.
                    if (active != null && heldDetected)
                    {
                        active.BoxNumber = result.Boxes.Count + 1;
                        active.ReleaseX = Number("posX"); active.ReleaseY = Number("posY");
                        active.ReleaseZ = Number("posZ"); active.ReleaseC = Bit("c");
                        float dx = 8.3f - active.PickupX, dy = 5.5f - active.PickupY;
                        // Undo pickup C first, then apply release C. Unchanged C preserves the offset.
                        if (active.PickupC) { float previousX = dx; dx = -dy / 2f; dy = previousX * 2f; }
                        if (active.ReleaseC) { float previousX = dx; dx = dy / 2f; dy = -previousX * 2f; }
                        active.EstimatedX = active.ReleaseX + dx;
                        active.EstimatedY = active.ReleaseY + dy;
                        result.Boxes.Add(active);
                    }
                    else result.UnpairedEvents = true;
                    active = null; heldDetected = false;
                }
                if (!started && grab) result.UnpairedEvents = true;
                previousGrab = grab; previousBox = boxAtPlace; started = true;
            }
            if (active != null) result.UnpairedEvents = true;
            return result;
        }

        public List<PickPlaceXYZBoxTransfer> CreateTransfers()
        {
            if (!Complete || !AnyMisplaced) throw new InvalidOperationException("Three released boxes with at least one misplaced box are required.");
            var transfers = new List<PickPlaceXYZBoxTransfer>();
            var third = Boxes[2];
            if (NeedsThirdBoxParking)
            {
                transfers.Add(new PickPlaceXYZBoxTransfer(third.EstimatedX, third.EstimatedY, 5f, third.ReleaseC,
                    8.3f, 5.5f, 5.3f, false));
                // Use the same 0.05 Y-error tolerance as placement classification.
                // When both need to move toward larger Y, clear box 2 first.
                // Both moving toward smaller Y (and all other cases) retain box 1 first.
                bool secondFirst = Boxes[0].NominalY - Boxes[0].EstimatedY > 0.05f
                    && Boxes[1].NominalY - Boxes[1].EstimatedY > 0.05f;
                foreach (int i in secondFirst ? new[] { 1, 0 } : new[] { 0, 1 })
                    if (Boxes[i].Misplaced)
                    {
                        var box = Boxes[i];
                        transfers.Add(new PickPlaceXYZBoxTransfer(box.EstimatedX, box.EstimatedY, 10f, box.ReleaseC,
                            box.NominalX, box.NominalY, box.NominalZ, box.NominalC));
                    }
                transfers.Add(new PickPlaceXYZBoxTransfer(8.3f, 5.5f, 5.3f, false,
                    third.NominalX, third.NominalY, third.NominalZ, third.NominalC));
            }
            else
                transfers.Add(new PickPlaceXYZBoxTransfer(third.EstimatedX, third.EstimatedY, 5f, third.ReleaseC,
                    third.NominalX, third.NominalY, third.NominalZ, third.NominalC));
            return transfers;
        }
    }

    public sealed class PickPlaceXYZBoxTransfer
    {
        public float PickupX { get; }
        public float PickupY { get; }
        public float PickupDepth { get; }
        public bool PickupC { get; }
        public float PlaceX { get; }
        public float PlaceY { get; }
        public float PlaceDepth { get; }
        public bool PlaceC { get; }
        public PickPlaceXYZBoxTransfer(float pickupX, float pickupY, float pickupDepth, bool pickupC,
            float placeX, float placeY, float placeDepth, bool placeC)
        {
            foreach (float value in new[] { pickupX, pickupY, pickupDepth, placeX, placeY, placeDepth })
                if (float.IsNaN(value) || float.IsInfinity(value)) throw new ArgumentException("Non-finite relocation coordinate.");
            PickupX = pickupX; PickupY = pickupY; PickupDepth = pickupDepth; PickupC = pickupC;
            PlaceX = placeX; PlaceY = placeY; PlaceDepth = placeDepth; PlaceC = placeC;
        }
        public string ToSource()
        {
            string F(float value) => value.ToString("R", CultureInfo.InvariantCulture) + "f";
            return "new PickPlaceXYZBoxTransfer(" + F(PickupX) + ", " + F(PickupY) + ", " + F(PickupDepth)
                + ", " + (PickupC ? "true" : "false") + ", " + F(PlaceX) + ", " + F(PlaceY)
                + ", " + F(PlaceDepth) + ", " + (PlaceC ? "true" : "false") + ")";
        }
    }

    public sealed class PickPlaceXYZBoxRelocation
    {
        enum Phase { RetractBeforeRetrieval, RetrievePallet, AlignPallet, RaiseBeforePickup, MoveToPickup,
            LowerToPickup, Grip, LiftHolding, MoveToPlacement, LowerToPlacement, Release, RetractReleased, Complete }
        Phase phase;
        readonly PickPlaceXYZBoxTransfer[] transfers;
        int index, gripMilliseconds;
        float contactZ;
        PickPlaceXYZBoxRetrieval retrieval;
        readonly MemoryBit partForward, partBackward, boxForward, boxBackward, exitForward, exitBackward;
        readonly MemoryBit grab, c, detected, boxAtPlace;
        readonly MemoryFloat x, y, z, targetX, targetY, targetZ;
        public bool Complete => phase == Phase.Complete;
        public PickPlaceXYZBoxRelocation(PickPlaceXYZBoxTransfer[] transfers)
        {
            if (transfers == null || transfers.Length == 0) throw new ArgumentException("Relocation transfers are required.");
            this.transfers = transfers;
            partForward = Bit("Belt Conveyor (4m) 1 (+)", MemoryType.Output);
            partBackward = Bit("Belt Conveyor (4m) 1 (-)", MemoryType.Output);
            boxForward = Bit("Roller Conveyor (6m) 1 (+)", MemoryType.Output);
            boxBackward = Bit("Roller Conveyor (6m) 1 (-)", MemoryType.Output);
            exitForward = Bit("Roller Conveyor (4m) 1 (+)", MemoryType.Output);
            exitBackward = Bit("Roller Conveyor (4m) 1 (-)", MemoryType.Output);
            grab = Bit("Grab", MemoryType.Output); c = Bit("C +", MemoryType.Output);
            detected = Bit("Detected", MemoryType.Input); boxAtPlace = Bit("Box at place", MemoryType.Input);
            x = Float("X", MemoryType.Input); y = Float("Y", MemoryType.Input); z = Float("Z", MemoryType.Input);
            targetX = Float("SP X", MemoryType.Output); targetY = Float("SP Y", MemoryType.Output); targetZ = Float("SP Z", MemoryType.Output);
        }
        public void Execute(int elapsedMilliseconds)
        {
            if (Complete) return;
            partForward.Value = partBackward.Value = boxForward.Value = boxBackward.Value
                = exitForward.Value = exitBackward.Value = false;
            var transfer = transfers[index];
            switch (phase)
            {
                case Phase.RetractBeforeRetrieval:
                    grab.Value = false; targetZ.Value = 0f;
                    if (Near(z.Value, 0f))
                    {
                        retrieval = new PickPlaceXYZBoxRetrieval(boxAtPlace.Value);
                        phase = Phase.RetrievePallet;
                    }
                    break;
                case Phase.RetrievePallet:
                    grab.Value = false; targetZ.Value = 0f;
                    boxBackward.Value = exitBackward.Value = !retrieval.Observe(boxAtPlace.Value);
                    if (retrieval.Complete) phase = Phase.AlignPallet;
                    break;
                case Phase.AlignPallet:
                    grab.Value = false; targetZ.Value = 0f;
                    if (!boxAtPlace.Value) phase = Phase.RaiseBeforePickup;
                    else boxForward.Value = true;
                    break;
                case Phase.RaiseBeforePickup:
                    grab.Value = false; targetZ.Value = 0f;
                    if (Near(z.Value, 0f)) phase = Phase.MoveToPickup;
                    break;
                case Phase.MoveToPickup:
                    grab.Value = false; c.Value = transfer.PickupC;
                    targetZ.Value = 0f; targetX.Value = transfer.PickupX; targetY.Value = transfer.PickupY;
                    if (Near(x.Value, transfer.PickupX) && Near(y.Value, transfer.PickupY) && Near(z.Value, 0f))
                        phase = Phase.LowerToPickup;
                    break;
                case Phase.LowerToPickup:
                    grab.Value = false; targetZ.Value = transfer.PickupDepth;
                    if (detected.Value)
                    {
                        contactZ = z.Value; targetZ.Value = contactZ;
                        gripMilliseconds = 0; phase = Phase.Grip;
                    }
                    break;
                case Phase.Grip:
                    grab.Value = true; targetZ.Value = contactZ;
                    gripMilliseconds += Math.Max(0, elapsedMilliseconds);
                    if (gripMilliseconds >= 1000) phase = Phase.LiftHolding;
                    break;
                case Phase.LiftHolding:
                    grab.Value = true; targetZ.Value = 0f;
                    if (Near(z.Value, 0f)) phase = Phase.MoveToPlacement;
                    break;
                case Phase.MoveToPlacement:
                    grab.Value = true; c.Value = transfer.PlaceC;
                    targetZ.Value = 0f; targetX.Value = transfer.PlaceX; targetY.Value = transfer.PlaceY;
                    if (Near(x.Value, transfer.PlaceX) && Near(y.Value, transfer.PlaceY) && Near(z.Value, 0f))
                        phase = Phase.LowerToPlacement;
                    break;
                case Phase.LowerToPlacement:
                    grab.Value = true; targetZ.Value = transfer.PlaceDepth;
                    if (Math.Abs(z.Value - transfer.PlaceDepth) < 0.1f) phase = Phase.Release;
                    break;
                case Phase.Release:
                    grab.Value = false; targetZ.Value = transfer.PlaceDepth;
                    phase = Phase.RetractReleased;
                    break;
                case Phase.RetractReleased:
                    grab.Value = false; targetZ.Value = 0f;
                    if (Near(z.Value, 0f))
                    {
                        index++;
                        phase = index == transfers.Length ? Phase.Complete : Phase.RaiseBeforePickup;
                    }
                    break;
            }
        }
        static bool Near(float actual, float target) => Math.Abs(actual - target) < 0.01f;
        static MemoryBit Bit(string tag, MemoryType type) => MemoryMap.Instance.GetBit(tag, type)
            ?? throw new InvalidOperationException("Missing bit tag: " + tag);
        static MemoryFloat Float(string tag, MemoryType type) => MemoryMap.Instance.GetFloat(tag, type)
            ?? throw new InvalidOperationException("Missing float tag: " + tag);
    }

    public sealed class PickPlaceXYZPartRetrieval
    {
        bool previous;
        public bool Complete { get; private set; }
        public PickPlaceXYZPartRetrieval(bool initialPartAtPlace) { previous = initialPartAtPlace; }
        public bool Observe(bool partAtPlace)
        {
            if (!previous && partAtPlace) Complete = true;
            previous = partAtPlace;
            return Complete;
        }
    }

    // Seed from the actual sensor; stop after a falling edge followed by a rising edge.
    public sealed class PickPlaceXYZBoxRetrieval
    {
        bool previous, sawFalling;
        readonly bool risingOnly;
        public bool Complete { get; private set; }
        public PickPlaceXYZBoxRetrieval(bool initialBoxAtPlace, bool risingOnly = false)
        { previous = initialBoxAtPlace; this.risingOnly = risingOnly; }
        public bool Observe(bool boxAtPlace)
        {
            if (Complete) return true;
            if (previous && !boxAtPlace) sawFalling = true;
            else if ((sawFalling || risingOnly) && !previous && boxAtPlace) Complete = true;
            previous = boxAtPlace;
            return Complete;
        }
    }
}

