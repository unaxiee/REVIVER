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
        public bool Matched => RetrieveBox || RestorePartConveyor || RestoreBoxConveyor || ResumePicking;
        public int PickingState => 0;
        public int GrabState => 0;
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
            // Retrieval has priority. Sensor-pattern checks run only when it does not match.
            var decision = new PickPlaceXYZFeedingRecoveryDecision();
            if (history.BoxConveyorForwardAlwaysTrue)
                decision.RetrieveBox = true;
            else
            {
                decision.RestorePartConveyor = history.PartAtPlaceAlwaysTrue;
                decision.RestoreBoxConveyor = history.BoxAtPlaceAlwaysTrue;
                decision.ResumePicking = history.PartAtPlaceTrueThenFalse && history.BoxAtPlaceTrueThenFalse;
            }
            string module = decision.RetrieveBox ? "RetrieveBox"
                : decision.RestorePartConveyor && decision.RestoreBoxConveyor
                ? "RestorePartConveyor+RestoreBoxConveyor"
                : decision.RestorePartConveyor ? "RestorePartConveyor"
                : decision.RestoreBoxConveyor ? "RestoreBoxConveyor"
                : decision.ResumePicking ? "ResumePicking" : "no state match";
            return new RecoverySelection
            {
                Matched = decision.Matched, Module = module, Decision = decision,
                Conditions = RecoveryConditions.Serialize(observation, module),
                HasRecoveryOperations = decision.RetrieveBox
            };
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
                initialization.AppendLine("            " + name + " = " + Convert.ToString(value, CultureInfo.InvariantCulture) + ";");
            }
            initialization.AppendLine("            pickingState = State.State" + decision.PickingState + ";");
            initialization.AppendLine("            grabState = State.State0;");
            if (decision.RetrieveBox)
            {
                initialization.AppendLine("            boxRetrieval = new PickPlaceXYZBoxRetrieval(boxAtPlace.Value);");
                initialization.AppendLine("            boxConveyorForward.Value = false;");
                initialization.AppendLine("            boxConveyorBackward.Value = false;");
            }
            Match constructor = Regex.Match(source, @"public\s+PickPlaceXYZ\s*\(\s*\)\s*\{[^{}]*\}");
            if (!constructor.Success) throw new InvalidOperationException("Cannot locate nominal PickPlaceXYZ constructor.");
            source = source.Insert(constructor.Index + constructor.Length - 1, initialization.ToString());
            source = Regex.Replace(source, @"\bPickPlaceXYZ\b", className);
            if (decision.RetrieveBox)
            {
                source = source.Replace("public class " + className + " : Controller",
                    "public class " + className + " : Controller, IRecoveryExecutionTiming");
                const string executeSignature = "public override void Execute(int elapsedMilliseconds)";
                if (!source.Contains(executeSignature)) throw new InvalidOperationException("Cannot locate nominal Execute method.");
                source = source.Replace(executeSignature, @"
        PickPlaceXYZBoxRetrieval boxRetrieval;
        public long? RecoveryStartTimestamp { get; private set; }
        public long? RecoveryEndTimestamp { get; private set; }
        public void StartRecoveryExecutionAfterDeployment()
        {
            if (!RecoveryStartTimestamp.HasValue)
                RecoveryStartTimestamp = System.Diagnostics.Stopwatch.GetTimestamp();
        }
        public override void Execute(int elapsedMilliseconds)
        {
            if (!boxRetrieval.Complete)
            {
                partConveyorForward.Value = false;
                partConveyorBackward.Value = false;
                boxConveyorForward.Value = false;
                exitConveyor.Value = false;
                boxConveyorBackward.Value = !boxRetrieval.Observe(boxAtPlace.Value);
                if (boxRetrieval.Complete)
                {
                    pickingState = State.State0;
                    grabState = State.State0;
                    if (!RecoveryEndTimestamp.HasValue)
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
        public bool BoxAtPlaceTrueThenFalse { get; set; }
        public bool BoxConveyorForwardAlwaysTrue { get; set; }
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
            if (part < 0 || box < 0 || forward < 0)
                throw new InvalidDataException("Log requires partAtPlace, boxAtPlace and boxConveyorForward columns.");
            var history = new PickPlaceXYZRecoveryHistory
            {
                ManipulationLogPath = path, PartAtPlaceAlwaysTrue = true, BoxAtPlaceAlwaysTrue = true,
                BoxConveyorForwardAlwaysTrue = true
            };
            var partPattern = new SensorPattern();
            var boxPattern = new SensorPattern();
            while (!parser.EndOfData)
            {
                string[] row = parser.ReadFields();
                if (row == null || row.Length != header.Length) throw new InvalidDataException("Invalid manipulation log row.");
                bool partValue = ReadBit(row[part]), boxValue = ReadBit(row[box]);
                history.PartAtPlaceAlwaysTrue &= partValue;
                history.BoxAtPlaceAlwaysTrue &= boxValue;
                history.BoxConveyorForwardAlwaysTrue &= ReadBit(row[forward]);
                partPattern.Observe(partValue);
                boxPattern.Observe(boxValue);
                history.SampleCount++;
            }
            if (history.SampleCount == 0)
                history.PartAtPlaceAlwaysTrue = history.BoxAtPlaceAlwaysTrue = history.BoxConveyorForwardAlwaysTrue = false;
            history.PartAtPlaceTrueThenFalse = partPattern.TrueThenFalse;
            history.BoxAtPlaceTrueThenFalse = boxPattern.TrueThenFalse;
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

    // Seed from the actual sensor; stop after a falling edge followed by a rising edge.
    public sealed class PickPlaceXYZBoxRetrieval
    {
        bool previous, sawFalling;
        public bool Complete { get; private set; }
        public PickPlaceXYZBoxRetrieval(bool initialBoxAtPlace) { previous = initialBoxAtPlace; }
        public bool Observe(bool boxAtPlace)
        {
            if (Complete) return true;
            if (previous && !boxAtPlace) sawFalling = true;
            else if (sawFalling && !previous && boxAtPlace) Complete = true;
            previous = boxAtPlace;
            return Complete;
        }
    }
}

