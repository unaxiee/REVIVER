using System;
using System.Diagnostics;
using System.Text;
using System.IO;
using System.Reflection;
using System.Text.RegularExpressions;
using EngineIO;

namespace Controllers
{
    public sealed class ProductionLineSnapshot
    {
        public bool BasesRawConveyor { get; set; }
        public bool LidsRawConveyor { get; set; }
        public bool BasesCenterStart { get; set; }
        public bool LidsCenterStart { get; set; }
        public bool BasesExitConveyor1 { get; set; }
        public bool BasesExitConveyor2 { get; set; }
        public bool ExitConveyor { get; set; }
        public bool LidsExitConveyor1 { get; set; }
        public bool LidsExitConveyor2 { get; set; }
        public int BasesCounter { get; set; }
        public bool BasesCenterBusy { get; set; }
        public bool BasesAtEntry { get; set; }
        public bool LidsCenterBusy { get; set; }
        public bool LidsAtEntry { get; set; }
        public bool FeedLidMaterial { get; set; }
        public bool FeedBaseMaterial { get; set; }

        public static ProductionLineSnapshot Read(Controller controller)
        {
            if (controller == null) throw new ArgumentNullException(nameof(controller));
            MemoryMap.Instance.Update();
            bool Bit(string name, MemoryType type) =>
                (MemoryMap.Instance.GetBit(name, type)
                    ?? throw new InvalidOperationException("Missing bit tag: " + name)).Value;
            bool Flag(string name)
            {
                FieldInfo field = controller.GetType().GetField(name,
                    BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
                if (field == null || field.FieldType != typeof(bool))
                    throw new InvalidOperationException("Missing Boolean controller field: " + name);
                return (bool)field.GetValue(controller);
            }
            return new ProductionLineSnapshot
            {
                BasesRawConveyor = Bit("Bases raw conveyor", MemoryType.Output),
                LidsRawConveyor = Bit("Lids raw conveyor", MemoryType.Output),
                BasesCenterStart = Bit("Bases center (start)", MemoryType.Output),
                LidsCenterStart = Bit("Lids center (start)", MemoryType.Output),
                BasesExitConveyor1 = Bit("Bases exit conveyor 1", MemoryType.Output),
                BasesExitConveyor2 = Bit("Bases exit conveyor 2", MemoryType.Output),
                ExitConveyor = Bit("Exit conveyor", MemoryType.Output),
                LidsExitConveyor1 = Bit("Lids exit conveyor 1", MemoryType.Output),
                LidsExitConveyor2 = Bit("Lids exit conveyor 2", MemoryType.Output),
                BasesCounter = (MemoryMap.Instance.GetInt("Bases counter", MemoryType.Output)
                    ?? throw new InvalidOperationException("Missing Bases counter output.")).Value,
                BasesCenterBusy = Bit("Bases center (busy)", MemoryType.Input),
                BasesAtEntry = Bit("Bases at entry", MemoryType.Input),
                LidsCenterBusy = Bit("Lids center (busy)", MemoryType.Input),
                LidsAtEntry = Bit("Lids at entry", MemoryType.Input),
                FeedLidMaterial = Flag("feedLidMaterial"),
                FeedBaseMaterial = Flag("feedBaseMaterial")
            };
        }
    }

    public sealed class ProductionLineRecoveryDecision
    {
        public bool StateIdentificationSatisfied { get; set; }
        public bool RestoreBaseFeeding { get; set; }
        public bool RestoreLidFeeding { get; set; }
        public bool RestoreBasesExitConveyor1 { get; set; }
        public bool RestoreBasesExitConveyor2 { get; set; }
        public bool RestoreExitConveyor { get; set; }
        public bool RestoreLidsExitConveyor1 { get; set; }
        public bool RestoreLidsExitConveyor2 { get; set; }
        public bool RestoreExitConveyors => RestoreBasesExitConveyor1 || RestoreBasesExitConveyor2 || RestoreExitConveyor || RestoreLidsExitConveyor1 || RestoreLidsExitConveyor2;
        public bool UseDefaultInitialization { get; set; }
        public string Reason { get; set; }
    }

    public static class ProductionLineRecoveryStateDecider
    {
        public static ProductionLineRecoveryDecision Decide(ProductionLineSnapshot snapshot)
        {
            if (snapshot == null) throw new ArgumentNullException(nameof(snapshot));
            // Evaluate each line independently; both matches may apply.
            // An idle line can be blocked by stopped feeding or a disabled processing center.
            bool restoreBase = !snapshot.BasesCenterBusy
                && (!snapshot.BasesRawConveyor || !snapshot.BasesCenterStart);
            bool restoreLid = !snapshot.LidsCenterBusy
                && (!snapshot.LidsRawConveyor || !snapshot.LidsCenterStart);
            bool restoreBasesExitConveyor1 = !snapshot.BasesExitConveyor1;
            bool restoreBasesExitConveyor2 = !snapshot.BasesExitConveyor2;
            bool restoreExitConveyor = !snapshot.ExitConveyor;
            bool restoreLidsExitConveyor1 = !snapshot.LidsExitConveyor1;
            bool restoreLidsExitConveyor2 = !snapshot.LidsExitConveyor2;
            bool matched = restoreBase || restoreLid
                || restoreBasesExitConveyor1 || restoreBasesExitConveyor2 || restoreExitConveyor || restoreLidsExitConveyor1 || restoreLidsExitConveyor2;
            return new ProductionLineRecoveryDecision
            {
                StateIdentificationSatisfied = matched,
                RestoreBaseFeeding = restoreBase,
                RestoreLidFeeding = restoreLid,
                RestoreBasesExitConveyor1 = restoreBasesExitConveyor1,
                RestoreBasesExitConveyor2 = restoreBasesExitConveyor2,
                RestoreExitConveyor = restoreExitConveyor,
                RestoreLidsExitConveyor1 = restoreLidsExitConveyor1,
                RestoreLidsExitConveyor2 = restoreLidsExitConveyor2,
                UseDefaultInitialization = !matched,
                Reason = matched
                    ? $"Restore feeding: base={restoreBase}, lid={restoreLid}; exit conveyors: BasesExitConveyor1={restoreBasesExitConveyor1}, BasesExitConveyor2={restoreBasesExitConveyor2}, ExitConveyor={restoreExitConveyor}, LidsExitConveyor1={restoreLidsExitConveyor1}, LidsExitConveyor2={restoreLidsExitConveyor2}."
                    : "No ProductionLine state match; use default initialization, preserving feed flags and enabling the base center."
            };
        }
    }

    public static class ProductionLineRecoveryScriptWriter
    {
        public static (string Path, string ClassName) Write(string nominalSourcePath,
            string outputFolder, string sourceControllerName, ProductionLineSnapshot snapshot,
            ProductionLineRecoveryDecision decision)
        {
            if (snapshot == null) throw new ArgumentNullException(nameof(snapshot));
            if (decision == null) throw new ArgumentNullException(nameof(decision));
            if (!(decision.StateIdentificationSatisfied && (decision.RestoreBaseFeeding || decision.RestoreLidFeeding || decision.RestoreExitConveyors))
                && !decision.UseDefaultInitialization)
                throw new InvalidOperationException("Cannot generate recovery: no supported ProductionLine state matched.");
            if (sourceControllerName == null || !Regex.IsMatch(sourceControllerName, @"^[A-Za-z_]\w*$"))
                throw new ArgumentException("Invalid controller name.", nameof(sourceControllerName));

            string source = File.ReadAllText(nominalSourcePath);
            string className = "Recovery_" + sourceControllerName;
            Regex constructor = new Regex(@"public\s+ProductionLine\s*\(\s*\)\s*\{[^{}]*\}");
            if (constructor.Matches(source).Count != 1)
                throw new InvalidOperationException("Expected exactly one ProductionLine constructor.");
            // Replace reset initialization; leave all counters and other output values intact.
            // Seed edge history from the paused snapshot to avoid synthetic arrival/completion events.
            string baseOutputs = decision.RestoreBaseFeeding || decision.UseDefaultInitialization
                ? "            basesCenterStart.Value = true;\n            basesRawConveyor.Value = feedBaseMaterial && !basesCenterBusy.Value;"
                : "";
            string lidOutputs = decision.RestoreLidFeeding
                ? "            lidsCenterStart.Value = true;\n            lidsRawConveyor.Value = feedLidMaterial && !lidsCenterBusy.Value;"
                : "";
            var conveyorOutputs = new StringBuilder();
            if (decision.RestoreBasesExitConveyor1)
                conveyorOutputs.AppendLine("            basesExitConveyor1.Value = true;");
            if (decision.RestoreBasesExitConveyor2)
                conveyorOutputs.AppendLine("            basesExitConveyor2.Value = true;");
            if (decision.RestoreExitConveyor)
                conveyorOutputs.AppendLine("            exitConveyor.Value = true;");
            if (decision.RestoreLidsExitConveyor1)
                conveyorOutputs.AppendLine("            lidsExitConveyor1.Value = true;");
            if (decision.RestoreLidsExitConveyor2)
                conveyorOutputs.AppendLine("            lidsExitConveyor2.Value = true;");
            string initialization = $@"public {className}()
        {{
            feedLidMaterial = {Bool(decision.RestoreLidFeeding || snapshot.FeedLidMaterial)};
            feedBaseMaterial = {Bool(decision.RestoreBaseFeeding || snapshot.FeedBaseMaterial)};
            ftLidsAtEntry.CLK({Bool(!snapshot.LidsAtEntry)});
            ftLidsCenterBusy.CLK({Bool(snapshot.LidsCenterBusy)});
            ftBasesAtEntry.CLK({Bool(!snapshot.BasesAtEntry)});
            ftBasesCenterBusy.CLK({Bool(snapshot.BasesCenterBusy)});
{baseOutputs}
{lidOutputs}
{conveyorOutputs}        }}";
            source = constructor.Replace(source, _ => initialization);
            Regex declaration = new Regex(@"\bclass\s+ProductionLine\b");
            if (declaration.Matches(source).Count != 1)
                throw new InvalidOperationException("Expected exactly one ProductionLine class.");
            source = declaration.Replace(source, "class " + className);
            Directory.CreateDirectory(outputFolder);
            string path = System.IO.Path.Combine(outputFolder, className + ".cs");
            File.WriteAllText(path, source);
            return (path, className);
        }

        static string Bool(bool value) => value ? "true" : "false";
    }

    public sealed class ProductionLineRecoverySceneModule : IRecoverySceneModule
    {
        public string SceneName => "ProductionLine";
        public bool RequiresManipulationLog => false;

        public RecoveryObservation Capture(Controller manipulated, string logPath) =>
            new RecoveryObservation { Snapshot = ProductionLineSnapshot.Read(manipulated) };

        public RecoverySelection Identify(RecoveryObservation observation)
        {
            var decision = ProductionLineRecoveryStateDecider.Decide((ProductionLineSnapshot)observation.Snapshot);
            var rules = new System.Collections.Generic.List<string>();
            if (decision.RestoreBaseFeeding) rules.Add("RestoreBaseFeeding");
            if (decision.RestoreLidFeeding) rules.Add("RestoreLidFeeding");
            if (decision.RestoreBasesExitConveyor1) rules.Add("RestoreBasesExitConveyor1");
            if (decision.RestoreBasesExitConveyor2) rules.Add("RestoreBasesExitConveyor2");
            if (decision.RestoreExitConveyor) rules.Add("RestoreExitConveyor");
            if (decision.RestoreLidsExitConveyor1) rules.Add("RestoreLidsExitConveyor1");
            if (decision.RestoreLidsExitConveyor2) rules.Add("RestoreLidsExitConveyor2");
            string module = decision.UseDefaultInitialization ? "DefaultInitialization"
                : rules.Count > 0 ? string.Join("+", rules) : "no state match";
            return new RecoverySelection
            {
                Matched = decision.StateIdentificationSatisfied || decision.UseDefaultInitialization,
                Module = module, Decision = decision, HasRecoveryOperations = false,
                Conditions = RecoveryConditions.Serialize(new RecoveryObservation
                    { Snapshot = observation.Snapshot, History = decision }, module)
            };
        }

        public RecoveryScript Generate(string nominalPath, string outputFolder, string manipulationName,
            RecoveryObservation observation, RecoverySelection selection)
        {
            var script = ProductionLineRecoveryScriptWriter.Write(nominalPath, outputFolder, manipulationName,
                (ProductionLineSnapshot)observation.Snapshot, (ProductionLineRecoveryDecision)selection.Decision);
            return new RecoveryScript(script.Path, script.ClassName);
        }
    }

}
