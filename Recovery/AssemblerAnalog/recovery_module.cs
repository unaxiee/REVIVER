using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Reflection;
using System.Text.RegularExpressions;
using EngineIO;

namespace Controllers
{
    public sealed class AssemblerAnalogSnapshot
    {
        public State LidsState { get; set; }
        public State BasesState { get; set; }
        public int Counter { get; set; }
        public bool LidAtPlace { get; set; }
        public bool BaseAtPlace { get; set; }
        public bool PartLeaving { get; set; }
        public bool ItemDetected { get; set; }
        public bool Grab { get; set; }
        public float PositionX { get; set; }
        public float PositionZ { get; set; }
        public float SetX { get; set; }
        public float SetZ { get; set; }

        public static AssemblerAnalogSnapshot Read(Controller controller)
        {
            if (controller == null) throw new ArgumentNullException(nameof(controller));
            MemoryMap.Instance.Update();
            State ReadState(string name)
            {
                FieldInfo field = controller.GetType().GetField(name,
                    BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
                if (field == null || field.FieldType != typeof(State))
                    throw new InvalidOperationException("Missing controller state field: " + name);
                return (State)field.GetValue(controller);
            }
            bool Bit(string tag, MemoryType type) => (MemoryMap.Instance.GetBit(tag, type)
                ?? throw new InvalidOperationException("Missing bit tag: " + tag)).Value;
            float Float(string tag, MemoryType type) => (MemoryMap.Instance.GetFloat(tag, type)
                ?? throw new InvalidOperationException("Missing float tag: " + tag)).Value;
            return new AssemblerAnalogSnapshot
            {
                LidsState = ReadState("stateLids"), BasesState = ReadState("stateBases"),
                Counter = (MemoryMap.Instance.GetInt("Counter", MemoryType.Output)
                    ?? throw new InvalidOperationException("Missing integer tag: Counter")).Value,
                LidAtPlace = Bit("Lid at place", MemoryType.Input),
                BaseAtPlace = Bit("Base at place", MemoryType.Input),
                PartLeaving = Bit("Part leaving", MemoryType.Input),
                ItemDetected = Bit("Item detected", MemoryType.Input),
                Grab = Bit("Grab", MemoryType.Output),
                PositionX = Float("X", MemoryType.Input), PositionZ = Float("Z", MemoryType.Input),
                SetX = Float("Set X", MemoryType.Output), SetZ = Float("Set Z", MemoryType.Output)
            };
        }
    }

    [Flags]
    public enum AssemblerAnalogLidRecoveryKind { None = 0, Relocate = 1, Grab = 2, Nominal = 4 }
    public enum AssemblerAnalogGrabMode { Direct, Align, Reverse }
    public enum AssemblerAnalogBaseRecoveryKind { NoMatch, Nominal, RetrieveTwo, AdjacentBases, Place, RetrieveOne, Reposition, Relocate }

    public sealed class AssemblerAnalogLidRecoveryPlan
    {
        public AssemblerAnalogLidRecoveryKind Kind { get; set; }
        public string Reason { get; set; }
        public bool Relocate => (Kind & AssemblerAnalogLidRecoveryKind.Relocate) != 0;
        public bool Grab => (Kind & AssemblerAnalogLidRecoveryKind.Grab) != 0;
        public AssemblerAnalogGrabMode GrabMode { get; set; }
        public State LidState { get; set; }
        public bool Matched => true;
        public bool HasRecoveryOperations => Relocate || Grab;
    }

    public sealed class AssemblerAnalogBaseRecoveryPlan
    {
        public AssemblerAnalogBaseRecoveryKind Kind { get; set; }
        public State BaseState { get; set; }
        public bool FirstBaseAssembled { get; set; }
        public bool AdjacentBasesReverse { get; set; }
        public bool PlaceReverse { get; set; }
        public State? LidStateAfterRecovery => Kind == AssemblerAnalogBaseRecoveryKind.AdjacentBases
            ? State.State0 : (State?)null;
        public string Reason { get; set; }
        public bool Matched => Kind != AssemblerAnalogBaseRecoveryKind.NoMatch;
        public float? PickupX { get; set; }
        public float? PickupZ { get; set; }
        public AssemblerAnalogRepositionAnalysis RepositionAnalysis { get; set; }
        public bool HasRecoveryOperations => Kind == AssemblerAnalogBaseRecoveryKind.RetrieveTwo
            || Kind == AssemblerAnalogBaseRecoveryKind.Relocate
            || Kind == AssemblerAnalogBaseRecoveryKind.Reposition
            || Kind == AssemblerAnalogBaseRecoveryKind.RetrieveOne
            || Kind == AssemblerAnalogBaseRecoveryKind.Place
            || Kind == AssemblerAnalogBaseRecoveryKind.AdjacentBases;
    }

    public sealed class AssemblerAnalogBranchRecoveryPlan
    {
        public AssemblerAnalogCsvDecision CsvDecision { get; set; }
        public AssemblerAnalogLidRecoveryPlan Lid { get; set; }
        public AssemblerAnalogBaseRecoveryPlan Base { get; set; }
        public State FinalLidState => Base.LidStateAfterRecovery ?? Lid.LidState;
        public bool Matched => Lid != null && Lid.Matched && Base != null && Base.Matched;
        public bool HasRecoveryOperations => (Lid?.HasRecoveryOperations ?? false)
            || (Base?.HasRecoveryOperations ?? false);
    }

    // Only the AssemblerAnalog scene reads this decision table.
    public sealed class AssemblerAnalogCsvDecision
    {
        public const string Header = "manipulation_file,group,configured,lid_relocate,lid_grab,lid_grab_reverse,lid_grab_align,lid_nominal,lid_nominal_state,base_nominal,base_nominal_state,base_retrieve_one,base_retrieve_two,base_adjacent_bases,base_first_assembled,base_adjacent_reverse,base_place,base_place_reverse,base_reposition,base_relocate";
        readonly Dictionary<string, string> values;
        AssemblerAnalogCsvDecision(Dictionary<string, string> values) { this.values = values; }
        public string ManipulationFile => values["manipulation_file"];
        public string Group => values["group"];
        public bool Configured => Boolean("configured");
        public bool LidRelocate => Boolean("lid_relocate");
        public bool LidGrab => Boolean("lid_grab");
        public bool LidGrabReverse => Boolean("lid_grab_reverse");
        public bool LidGrabAlign => Boolean("lid_grab_align");
        public bool LidNominal => Boolean("lid_nominal");
        public State LidNominalState => StateValue("lid_nominal_state", 5);
        public bool BaseNominal => Boolean("base_nominal");
        public State BaseNominalState => StateValue("base_nominal_state", 2);
        public bool BaseRetrieveOne => Boolean("base_retrieve_one");
        public bool BaseRetrieveTwo => Boolean("base_retrieve_two");
        public bool BaseAdjacentBases => Boolean("base_adjacent_bases");
        public bool BaseFirstAssembled => Boolean("base_first_assembled");
        public bool BaseAdjacentReverse => Boolean("base_adjacent_reverse");
        public bool BasePlace => Boolean("base_place");
        public bool BasePlaceReverse => Boolean("base_place_reverse");
        public bool BaseReposition => Boolean("base_reposition");
        public bool BaseRelocate => Boolean("base_relocate");

        bool Boolean(string column)
        {
            string value = values[column];
            if (value == "1") return true;
            if (value == "0") return false;
            if (bool.TryParse(value, out bool result)) return result;
            throw new InvalidDataException($"decision.csv: {ManipulationFile}: {column} must be true/false or 1/0.");
        }
        State StateValue(string column, int maximum)
        {
            if (int.TryParse(values[column], NumberStyles.Integer, CultureInfo.InvariantCulture, out int value)
                && value >= 0 && value <= maximum)
                return (State)Enum.Parse(typeof(State), "State" + value.ToString(CultureInfo.InvariantCulture));
            throw new InvalidDataException($"decision.csv: {ManipulationFile}: {column} must be 0 through {maximum}.");
        }
        static string Key(string name)
        {
            name = name?.Trim();
            if (name != null && name.EndsWith(".cs", StringComparison.OrdinalIgnoreCase)) name = name.Substring(0, name.Length - 3);
            if (name == null || !Regex.IsMatch(name, @"^AssemblerAnalog_\w+$"))
                throw new InvalidDataException("Invalid AssemblerAnalog manipulation name in decision.csv: " + name);
            return name;
        }
        public static AssemblerAnalogCsvDecision Read(string path, string manipulationName)
        {
            if (!File.Exists(path)) throw new FileNotFoundException("AssemblerAnalog decision.csv was not found.", path);
            string requested = Key(manipulationName);
            using var parser = new Microsoft.VisualBasic.FileIO.TextFieldParser(path);
            parser.SetDelimiters(","); parser.HasFieldsEnclosedInQuotes = true;
            string[] header = parser.ReadFields();
            if (header == null) throw new InvalidDataException("AssemblerAnalog decision.csv is empty.");
            var columns = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            for (int i = 0; i < header.Length; i++)
            {
                string column = header[i].Trim().TrimStart('\uFEFF');
                if (columns.ContainsKey(column)) throw new InvalidDataException("Duplicate decision.csv column: " + column);
                columns.Add(column, i);
            }
            foreach (string column in Header.Split(','))
                if (!columns.ContainsKey(column)) throw new InvalidDataException("Missing decision.csv column: " + column);
            var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            AssemblerAnalogCsvDecision selected = null;
            while (!parser.EndOfData)
            {
                string[] row = parser.ReadFields();
                if (row == null) continue;
                if (row.Length != header.Length) throw new InvalidDataException("Incorrect decision.csv field count at line " + parser.LineNumber);
                string name = Key(row[columns["manipulation_file"]]);
                if (!names.Add(name)) throw new InvalidDataException("Duplicate manipulation in decision.csv: " + name);
                if (!string.Equals(name, requested, StringComparison.OrdinalIgnoreCase)) continue;
                var values = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                foreach (string column in Header.Split(',')) values[column] = row[columns[column]].Trim();
                selected = new AssemblerAnalogCsvDecision(values);
            }
            if (selected == null) throw new InvalidDataException("No decision.csv record for " + manipulationName);
            selected.Validate();
            return selected;
        }
        void Validate()
        {
            if (!Configured) throw new InvalidOperationException("AssemblerAnalog decision is not configured: " + ManipulationFile + ". Fill its decision.csv row and set configured=true.");
            foreach (string column in Header.Split(','))
                if (column != "manipulation_file" && column != "group" && !column.EndsWith("_state", StringComparison.Ordinal)) Boolean(column);
            _ = LidNominalState; _ = BaseNominalState;
            if (Group != "single" && Group != "compound" && Group != "compound/round1" && Group != "compound/round2")
                throw new InvalidDataException("Unsupported decision.csv group for " + ManipulationFile);
            if (LidNominal != (!LidRelocate && !LidGrab))
                throw new InvalidDataException("lid_nominal must be true exactly when lid_relocate and lid_grab are both false: " + ManipulationFile);
            if (LidGrab && LidGrabReverse && LidGrabAlign)
                throw new InvalidDataException("Grab Reverse and Align are mutually exclusive: " + ManipulationFile);
            int count = (BaseNominal ? 1 : 0) + (BaseRetrieveOne ? 1 : 0) + (BaseRetrieveTwo ? 1 : 0)
                + (BaseAdjacentBases ? 1 : 0) + (BasePlace ? 1 : 0) + (BaseReposition ? 1 : 0) + (BaseRelocate ? 1 : 0);
            if (count != 1) throw new InvalidDataException("Select exactly one base branch in decision.csv: " + ManipulationFile);
        }
        public AssemblerAnalogBranchRecoveryPlan CreatePlan(AssemblerAnalogSnapshot snapshot)
        {
            var lidKind = (LidRelocate ? AssemblerAnalogLidRecoveryKind.Relocate : AssemblerAnalogLidRecoveryKind.None)
                | (LidGrab ? AssemblerAnalogLidRecoveryKind.Grab : AssemblerAnalogLidRecoveryKind.None);
            var grabMode = LidGrabReverse ? AssemblerAnalogGrabMode.Reverse
                : LidGrabAlign ? AssemblerAnalogGrabMode.Align : AssemblerAnalogGrabMode.Direct;
            // Construct Nominal directly so its placeholder is never evaluated in CSV mode.
            var lid = LidNominal ? new AssemblerAnalogLidRecoveryPlan
            {
                Kind = AssemblerAnalogLidRecoveryKind.Nominal, LidState = LidNominalState,
                Reason = "Nominal lid state read from AssemblerAnalog decision.csv."
            } : AssemblerAnalogLidRecoveryDecider.Decide(snapshot, lidKind, grabMode);
            var baseKind = BaseNominal ? AssemblerAnalogBaseRecoveryKind.Nominal
                : BaseRetrieveOne ? AssemblerAnalogBaseRecoveryKind.RetrieveOne
                : BaseRetrieveTwo ? AssemblerAnalogBaseRecoveryKind.RetrieveTwo
                : BaseAdjacentBases ? AssemblerAnalogBaseRecoveryKind.AdjacentBases
                : BaseRelocate ? AssemblerAnalogBaseRecoveryKind.Relocate
                : BasePlace ? AssemblerAnalogBaseRecoveryKind.Place : AssemblerAnalogBaseRecoveryKind.Reposition;
            var basis = AssemblerAnalogBaseRecoveryDecider.Decide(snapshot, baseKind,
                BaseFirstAssembled, BaseAdjacentReverse, BasePlaceReverse);
            if (BaseNominal)
            {
                basis.BaseState = BaseNominalState;
                basis.Reason = "Nominal base state read from AssemblerAnalog decision.csv: " + BaseNominalState + ".";
            }
            return new AssemblerAnalogBranchRecoveryPlan { CsvDecision = this, Lid = lid, Base = basis };
        }
    }

    public static class AssemblerAnalogLidRecoveryDecider
    {
        // TODO: Replace both independent predicates with sensor/history conditions.
        public static bool MatchesRelocate(AssemblerAnalogSnapshot snapshot) => false;
        public static bool MatchesGrab(AssemblerAnalogSnapshot snapshot) => false;
        public static bool MatchesGrabReverse(AssemblerAnalogSnapshot snapshot) => false;
        public static bool MatchesGrabAlign(AssemblerAnalogSnapshot snapshot) => false;
        public static bool MatchesNominal(AssemblerAnalogSnapshot snapshot) => false;

        public static State DecideNominalState(AssemblerAnalogSnapshot snapshot)
        {
            if (snapshot == null) throw new ArgumentNullException(nameof(snapshot));
            // TODO: Add nominal-state conditions and their corresponding return states.
            if (MatchesNominal(snapshot)) return State.State3;
            return State.State3; // Temporary fallback until identification is defined.
        }

        public static AssemblerAnalogLidRecoveryPlan Decide(AssemblerAnalogSnapshot snapshot,
            AssemblerAnalogLidRecoveryKind? testSelection = null, AssemblerAnalogGrabMode? grabModeForTesting = null)
        {
            if (snapshot == null) throw new ArgumentNullException(nameof(snapshot));
            bool relocate = testSelection.HasValue
                ? (testSelection.Value & AssemblerAnalogLidRecoveryKind.Relocate) != 0 : MatchesRelocate(snapshot);
            bool grab = testSelection.HasValue
                ? (testSelection.Value & AssemblerAnalogLidRecoveryKind.Grab) != 0 : MatchesGrab(snapshot);
            var plan = new AssemblerAnalogLidRecoveryPlan
            {
                Kind = AssemblerAnalogLidRecoveryKind.None,
                LidState = State.State0,
                Reason = "No lid operation matched; resume lid state 0."
            };
            if (relocate)
            {
                plan.Kind |= AssemblerAnalogLidRecoveryKind.Relocate;
                plan.LidState = State.State0;
                plan.Reason = "Relocate lids, then resume lid state 0.";
            }
            // Independent second check: Grab runs after Relocate and overrides its state.
            if (grab)
            {
                plan.Kind |= AssemblerAnalogLidRecoveryKind.Grab;
                bool reverse = grabModeForTesting.HasValue
                    ? grabModeForTesting.Value == AssemblerAnalogGrabMode.Reverse : MatchesGrabReverse(snapshot);
                bool align = grabModeForTesting.HasValue
                    ? grabModeForTesting.Value == AssemblerAnalogGrabMode.Align : MatchesGrabAlign(snapshot);
                if (reverse && align) throw new InvalidOperationException("Multiple Grab preparation conditions matched.");
                if (grabModeForTesting.HasValue && !Enum.IsDefined(typeof(AssemblerAnalogGrabMode), grabModeForTesting.Value))
                    throw new ArgumentOutOfRangeException(nameof(grabModeForTesting));
                plan.GrabMode = reverse ? AssemblerAnalogGrabMode.Reverse
                    : align ? AssemblerAnalogGrabMode.Align : AssemblerAnalogGrabMode.Direct;
                plan.LidState = State.State3;
                plan.Reason = relocate
                    ? "Relocate lids, then grab and hold a lid from the base conveyor; resume lid state 3."
                    : "Grab and hold a lid from the base conveyor; resume lid state 3.";
                if (plan.GrabMode == AssemblerAnalogGrabMode.Reverse)
                    plan.Reason += " Before pickup, lower base blade, reverse both base conveyors until BaseAtPlace falls, then raise blade and align forward.";
                else if (plan.GrabMode == AssemblerAnalogGrabMode.Align)
                    plan.Reason += " Before pickup, raise base blade and run base conveyor 1 forward until BaseAtPlace is true.";
                else
                    plan.Reason += " Pick up directly without base-conveyor alignment or reversal.";
            }
            if (!relocate && !grab)
            {
                plan.Kind = AssemblerAnalogLidRecoveryKind.Nominal;
                plan.LidState = DecideNominalState(snapshot);
                plan.Reason = "Relocate and Grab are false; nominal identification is a placeholder returning lid state 3.";
            }
            return plan;
        }
    }

    public static class AssemblerAnalogBaseRecoveryDecider
    {
        // TODO: Replace these predicates with sensor/history conditions.
        public static bool MatchesNominal(AssemblerAnalogSnapshot snapshot) => false;
        public static bool MatchesRetrieveTwo(AssemblerAnalogSnapshot snapshot) => false;
        public static bool MatchesRetrieveOne(AssemblerAnalogSnapshot snapshot) => false;
        public static bool MatchesFirstBaseAssembled(AssemblerAnalogSnapshot snapshot) => false;
        public static bool MatchesAdjacentBases(AssemblerAnalogSnapshot snapshot) => false;
        public static bool MatchesAdjacentBasesReverse(AssemblerAnalogSnapshot snapshot) => false;
        public static bool MatchesPlace(AssemblerAnalogSnapshot snapshot) => false;
        public static bool MatchesReposition(AssemblerAnalogSnapshot snapshot) => false;
        public static bool MatchesRelocate(AssemblerAnalogSnapshot snapshot) => false;
        public static bool MatchesPlaceReverse(AssemblerAnalogSnapshot snapshot) => false;
        public static AssemblerAnalogBaseRecoveryPlan Decide(AssemblerAnalogSnapshot snapshot,
            AssemblerAnalogBaseRecoveryKind? testSelection = null, bool? firstBaseAssembledForTesting = null,
            bool? adjacentBasesReverseForTesting = null, bool? placeReverseForTesting = null)
        {
            if (snapshot == null) throw new ArgumentNullException(nameof(snapshot));
            bool direct = testSelection.HasValue
                ? testSelection.Value == AssemblerAnalogBaseRecoveryKind.Nominal : MatchesNominal(snapshot);
            bool reverse = testSelection.HasValue
                ? testSelection.Value == AssemblerAnalogBaseRecoveryKind.RetrieveTwo : MatchesRetrieveTwo(snapshot);
            bool retrieveOne = testSelection.HasValue
                ? testSelection.Value == AssemblerAnalogBaseRecoveryKind.RetrieveOne : MatchesRetrieveOne(snapshot);
            bool adjacentBases = testSelection.HasValue
                ? testSelection.Value == AssemblerAnalogBaseRecoveryKind.AdjacentBases : MatchesAdjacentBases(snapshot);
            bool place = testSelection.HasValue
                ? testSelection.Value == AssemblerAnalogBaseRecoveryKind.Place : MatchesPlace(snapshot);
            bool reposition = testSelection.HasValue
                ? testSelection.Value == AssemblerAnalogBaseRecoveryKind.Reposition : MatchesReposition(snapshot);
            bool relocate = testSelection.HasValue
                ? testSelection.Value == AssemblerAnalogBaseRecoveryKind.Relocate : MatchesRelocate(snapshot);
            if ((direct ? 1 : 0) + (reverse ? 1 : 0) + (retrieveOne ? 1 : 0) + (adjacentBases ? 1 : 0) + (place ? 1 : 0) + (reposition ? 1 : 0) + (relocate ? 1 : 0) > 1)
                throw new InvalidOperationException("Multiple base recovery conditions matched.");
            return new AssemblerAnalogBaseRecoveryPlan
            {
                Kind = direct ? AssemblerAnalogBaseRecoveryKind.Nominal
                    : reverse ? AssemblerAnalogBaseRecoveryKind.RetrieveTwo
                    : retrieveOne ? AssemblerAnalogBaseRecoveryKind.RetrieveOne
                    : place ? AssemblerAnalogBaseRecoveryKind.Place
                    : reposition ? AssemblerAnalogBaseRecoveryKind.Reposition
                    : relocate ? AssemblerAnalogBaseRecoveryKind.Relocate
                    : adjacentBases ? AssemblerAnalogBaseRecoveryKind.AdjacentBases : AssemblerAnalogBaseRecoveryKind.NoMatch,
                BaseState = reposition ? State.State2 : State.State0,
                FirstBaseAssembled = adjacentBases && (firstBaseAssembledForTesting ?? MatchesFirstBaseAssembled(snapshot)),
                AdjacentBasesReverse = adjacentBases && (adjacentBasesReverseForTesting ?? MatchesAdjacentBasesReverse(snapshot)),
                PlaceReverse = place && (placeReverseForTesting ?? MatchesPlaceReverse(snapshot)),
                Reason = direct ? "No base recovery operations; resume base state 0."
                    : relocate ? "Lower base blade, reverse both base conveyors until one fresh BaseAtPlace falling edge, stop with blade lowered and resume base state 0."
                    : reposition ? "Lower base blade, reverse both base conveyors to a fresh BaseAtPlace falling edge; raise blade and align using conveyor 1 until BaseAtPlace is true. Keep blade raised while picking up the lid at its last logged release X and pickup Z=9, and replacing at nominal X=8.85/Z=10; release, retract and resume base state 2."
                    : retrieveOne ? "Raise base blade, run only base conveyor 2 forward for 50 scans and stop; lower blade, reverse both base conveyors until a fresh PartLeaving rising edge followed on a later scan by a BaseAtPlace falling edge, stop; run only base conveyor 2 forward for another 50 scans with blade lowered, stop and resume base state 0."
                    : place ? "Optionally reverse both base conveyors for 150 scans first. Keep base blade lowered; return the held base to its logged pickup position, release and retract, reverse base conveyor 1 until a fresh BaseAtPlace falling edge, stop and resume base state 0."
                    : reverse ? "Lower base blade, reverse both base conveyors until two new BaseAtPlace falling edges, stop and raise base blade, then resume nominal state pair (0, 0)."
                    : adjacentBases ? "Optionally reverse and align bases first, preserving holding. Treat lid branch state 3 as holding a lid; acquire a lid otherwise. If the first base is assembled, advance before placement, otherwise assemble it first. Advance both conveyors 45 scans, complete the second assembly and deliver until one fresh PartLeaving falling edge; resume (0, 0)."
                    : "No base recovery condition matched; identification predicates are placeholders."
            };
        }
    }

    public interface IAssemblerAnalogRecoveryBranch : IDisposable
    {
        bool Complete { get; }
        void Execute(int elapsedMilliseconds);
    }

    public sealed class AssemblerAnalogLidRecoverySequence : IAssemblerAnalogRecoveryBranch
    {
        IAssemblerAnalogRecoveryBranch active;
        bool grabPending;
        readonly AssemblerAnalogGrabMode grabMode;
        public bool Complete { get; private set; }
        public AssemblerAnalogLidRecoverySequence(bool relocate, bool grab, AssemblerAnalogGrabMode grabMode = AssemblerAnalogGrabMode.Direct)
        {
            this.grabMode = grabMode;
            grabPending = grab;
            if (relocate) active = new AssemblerAnalogReverseLidConveyors();
            else if (!grab) Complete = true;
        }
        public void Execute(int elapsedMilliseconds)
        {
            if (Complete) return;
            if (active == null)
            {
                active = new AssemblerAnalogGrabLid(grabMode);
                grabPending = false;
            }
            active.Execute(elapsedMilliseconds);
            if (!active.Complete) return;
            active.Dispose();
            active = null;
            if (!grabPending) Complete = true;
            // A pending Grab starts on the next scan, seeding sensor history then.
        }
        public void Dispose() => active?.Dispose();
    }

    public sealed class AssemblerAnalogReverseLidConveyors : IAssemblerAnalogRecoveryBranch
    {
        enum Phase { Reverse, RaiseBlade, Complete }
        readonly MemoryBit forward1, forward2, reverse1, reverse2, blade, lidAtPlace;
        bool previousLidAtPlace;
        Phase phase;
        public bool Complete => phase == Phase.Complete;

        public AssemblerAnalogReverseLidConveyors()
        {
            forward1 = Bit("Belt Conveyor (2m) 1 (+)", MemoryType.Output);
            forward2 = Bit("Belt Conveyor (2m) 2 (+)", MemoryType.Output);
            reverse1 = Bit("Belt Conveyor (2m) 1 (-)", MemoryType.Output);
            reverse2 = Bit("Belt Conveyor (2m) 2 (-)", MemoryType.Output);
            blade = Bit("Stop blade 1", MemoryType.Output);
            lidAtPlace = Bit("Lid at place", MemoryType.Input);
            previousLidAtPlace = lidAtPlace.Value;
            Stop();
        }

        public void Execute(int elapsedMilliseconds)
        {
            if (Complete) return;
            Stop();
            if (phase == Phase.RaiseBlade)
            {
                blade.Value = true;
                phase = Phase.Complete;
                return;
            }
            blade.Value = false;
            bool falling = previousLidAtPlace && !lidAtPlace.Value;
            previousLidAtPlace = lidAtPlace.Value;
            if (falling) phase = Phase.RaiseBlade;
            else reverse1.Value = reverse2.Value = true;
        }

        void Stop()
        {
            forward1.Value = forward2.Value = false;
            reverse1.Value = reverse2.Value = false;
        }
        public void Dispose() => Stop();
        static MemoryBit Bit(string tag, MemoryType type) => MemoryMap.Instance.GetBit(tag, type)
            ?? throw new InvalidOperationException("Missing bit tag: " + tag);
    }

    public class AssemblerAnalogReverseBaseConveyors : IAssemblerAnalogRecoveryBranch
    {
        enum Phase { AdvanceSecond, StopSecond, Reverse, AdvanceSecondAfterReverse, StopAfterReverse, RaiseBlade, Complete }
        readonly MemoryBit forward1, forward2, reverse1, reverse2, blade, baseAtPlace;
        readonly int advanceSecondScans;
        readonly int advanceSecondAfterReverseScans;
        readonly MemoryBit partLeaving;
        bool previousPartLeaving, partLeavingRiseObserved;
        int advanceScans;
        bool previousBaseAtPlace;
        readonly int requiredFallingEdges;
        readonly bool raiseBladeAfterReverse;
        Phase phase;
        public int FallingEdgesObserved { get; private set; }
        public bool Complete => phase == Phase.Complete;

        public AssemblerAnalogReverseBaseConveyors() : this(2, true) { }
        protected AssemblerAnalogReverseBaseConveyors(int requiredFallingEdges, bool raiseBladeAfterReverse,
            int advanceSecondScans = 0, bool requirePartLeavingRise = false, int advanceSecondAfterReverseScans = 0)
        {
            this.advanceSecondAfterReverseScans = advanceSecondAfterReverseScans;
            this.advanceSecondScans = advanceSecondScans;
            phase = advanceSecondScans > 0 ? Phase.AdvanceSecond : Phase.Reverse;
            this.requiredFallingEdges = requiredFallingEdges;
            this.raiseBladeAfterReverse = raiseBladeAfterReverse;
            forward1 = Bit("Belt Conveyor (2m) 0 (+)", MemoryType.Output);
            forward2 = Bit("Belt Conveyor (6m) 0 (+)", MemoryType.Output);
            reverse1 = Bit("Belt Conveyor (2m) 0 (-)", MemoryType.Output);
            reverse2 = Bit("Belt Conveyor (6m) 0 (-)", MemoryType.Output);
            blade = Bit("Stop blade 2", MemoryType.Output);
            baseAtPlace = Bit("Base at place", MemoryType.Input);
            previousBaseAtPlace = baseAtPlace.Value;
            if (requirePartLeavingRise)
            {
                partLeaving = Bit("Part leaving", MemoryType.Input);
                previousPartLeaving = partLeaving.Value;
            }
            Stop();
        }

        public void Execute(int elapsedMilliseconds)
        {
            if (Complete) return;
            Stop();
            if (phase == Phase.AdvanceSecondAfterReverse)
            {
                blade.Value = false;
                forward2.Value = true;
                if (++advanceScans >= advanceSecondAfterReverseScans) phase = Phase.StopAfterReverse;
                return;
            }
            if (phase == Phase.StopAfterReverse)
            {
                blade.Value = false;
                phase = raiseBladeAfterReverse ? Phase.RaiseBlade : Phase.Complete;
                return;
            }
            if (phase == Phase.AdvanceSecond)
            {
                blade.Value = true;
                forward2.Value = true;
                if (++advanceScans >= advanceSecondScans) phase = Phase.StopSecond;
                return;
            }
            if (phase == Phase.StopSecond)
            {
                blade.Value = true;
                // Publish the stop before changing direction; ignore edges from forward travel.
                previousBaseAtPlace = baseAtPlace.Value;
                if (partLeaving != null)
                {
                    previousPartLeaving = partLeaving.Value;
                    partLeavingRiseObserved = false;
                }
                phase = Phase.Reverse;
                return;
            }
            if (phase == Phase.RaiseBlade)
            {
                blade.Value = true;
                phase = Phase.Complete;
                return;
            }
            blade.Value = false;
            // A base fall counts only after a leaving rise observed on an earlier scan.
            if (previousBaseAtPlace && !baseAtPlace.Value && (partLeaving == null || partLeavingRiseObserved))
                FallingEdgesObserved++;
            previousBaseAtPlace = baseAtPlace.Value;
            if (partLeaving != null)
            {
                if (!previousPartLeaving && partLeaving.Value) partLeavingRiseObserved = true;
                previousPartLeaving = partLeaving.Value;
            }
            if (FallingEdgesObserved >= requiredFallingEdges)
            {
                advanceScans = 0;
                phase = advanceSecondAfterReverseScans > 0 ? Phase.AdvanceSecondAfterReverse
                    : raiseBladeAfterReverse ? Phase.RaiseBlade : Phase.Complete;
            }
            else reverse1.Value = reverse2.Value = true;
        }

        void Stop()
        {
            forward1.Value = forward2.Value = false;
            reverse1.Value = reverse2.Value = false;
        }
        public void Dispose() => Stop();
        static MemoryBit Bit(string tag, MemoryType type) => MemoryMap.Instance.GetBit(tag, type)
            ?? throw new InvalidOperationException("Missing bit tag: " + tag);
    }

    public sealed class AssemblerAnalogRelocateBase : AssemblerAnalogReverseBaseConveyors
    {
        public AssemblerAnalogRelocateBase() : base(1, false) { }
    }

    public sealed class AssemblerAnalogRetrieveOne : AssemblerAnalogReverseBaseConveyors
    {
        public AssemblerAnalogRetrieveOne() : base(1, false, ForwardScans, true, ForwardScans) { }
        public const int ForwardScans = 50;
    }

    public sealed class AssemblerAnalogGrabLid : IAssemblerAnalogRecoveryBranch
    {
        enum Phase { Reverse, RaiseBlade, Align, MoveAboveLid, LowerToLid, Grip, Retract, Complete }
        readonly MemoryBit forward1, forward2, reverse1, reverse2, blade, baseAtPlace, grab, itemDetected;
        readonly MemoryFloat setX, setZ, x, z;
        readonly float initialX;
        bool previousBaseAtPlace;
        int gripElapsed;
        Phase phase;
        public bool Complete => phase == Phase.Complete;

        public AssemblerAnalogGrabLid(AssemblerAnalogGrabMode mode = AssemblerAnalogGrabMode.Direct)
        {
            if (!Enum.IsDefined(typeof(AssemblerAnalogGrabMode), mode)) throw new ArgumentOutOfRangeException(nameof(mode));
            phase = mode == AssemblerAnalogGrabMode.Reverse ? Phase.Reverse
                : mode == AssemblerAnalogGrabMode.Align ? Phase.RaiseBlade : Phase.MoveAboveLid;
            forward1 = Bit("Belt Conveyor (2m) 0 (+)", MemoryType.Output);
            forward2 = Bit("Belt Conveyor (6m) 0 (+)", MemoryType.Output);
            reverse1 = Bit("Belt Conveyor (2m) 0 (-)", MemoryType.Output);
            reverse2 = Bit("Belt Conveyor (6m) 0 (-)", MemoryType.Output);
            blade = Bit("Stop blade 2", MemoryType.Output);
            baseAtPlace = Bit("Base at place", MemoryType.Input);
            grab = Bit("Grab", MemoryType.Output);
            itemDetected = Bit("Item detected", MemoryType.Input);
            setX = Float("Set X", MemoryType.Output);
            setZ = Float("Set Z", MemoryType.Output);
            x = Float("X", MemoryType.Input);
            z = Float("Z", MemoryType.Input);
            initialX = x.Value;
            previousBaseAtPlace = baseAtPlace.Value;
            Stop();
        }

        public void Execute(int elapsedMilliseconds)
        {
            if (Complete) return;
            Stop();
            switch (phase)
            {
                case Phase.Reverse:
                    grab.Value = false;
                    blade.Value = false;
                    setX.Value = initialX;
                    setZ.Value = 0f;
                    bool falling = previousBaseAtPlace && !baseAtPlace.Value;
                    previousBaseAtPlace = baseAtPlace.Value;
                    if (falling) phase = Phase.RaiseBlade;
                    else reverse1.Value = reverse2.Value = true;
                    break;
                case Phase.RaiseBlade:
                    blade.Value = true;
                    grab.Value = false;
                    setX.Value = initialX;
                    setZ.Value = 0f;
                    phase = Phase.Align;
                    break;
                case Phase.Align:
                    blade.Value = true;
                    grab.Value = false;
                    setZ.Value = 0f;
                    if (baseAtPlace.Value) phase = Phase.MoveAboveLid;
                    else forward1.Value = true;
                    break;
                case Phase.MoveAboveLid:
                    grab.Value = false;
                    setZ.Value = 0f;
                    if (Near(z.Value, 0f))
                    {
                        setX.Value = 8.85f;
                        if (Near(x.Value, 8.85f)) phase = Phase.LowerToLid;
                    }
                    break;
                case Phase.LowerToLid:
                    grab.Value = false;
                    setX.Value = 8.85f;
                    setZ.Value = 9f;
                    if (Near(x.Value, 8.85f) && itemDetected.Value)
                    {
                        grab.Value = true;
                        gripElapsed = 0;
                        phase = Phase.Grip;
                    }
                    break;
                case Phase.Grip:
                    grab.Value = true;
                    setZ.Value = 9f;
                    gripElapsed += Math.Max(0, elapsedMilliseconds);
                    if (gripElapsed >= 1000)
                    {
                        setZ.Value = 0f;
                        phase = Phase.Retract;
                    }
                    break;
                case Phase.Retract:
                    grab.Value = true;
                    setZ.Value = 0f;
                    if (Near(z.Value, 0f)) phase = Phase.Complete;
                    break;
            }
        }

        void Stop()
        {
            forward1.Value = forward2.Value = reverse1.Value = reverse2.Value = false;
        }
        public void Dispose() => Stop();
        static bool Near(float actual, float target) => Math.Abs(actual - target) <= 0.05f;
        static MemoryBit Bit(string tag, MemoryType type) => MemoryMap.Instance.GetBit(tag, type)
            ?? throw new InvalidOperationException("Missing bit tag: " + tag);
        static MemoryFloat Float(string tag, MemoryType type) => MemoryMap.Instance.GetFloat(tag, type)
            ?? throw new InvalidOperationException("Missing float tag: " + tag);
    }

    public sealed class AssemblerAnalogAdjacentBases : IAssemblerAnalogRecoveryBranch
    {
        enum Phase
        {
            ReverseBases, RaiseBaseBlade, AlignBases, EnsureLid, MoveToLid, StartLidFeed, FeedLid, LowerToLid,
            Grip, LiftLid, MoveToBase, PlaceLid, ReleaseLid, Retract, AdvanceBases, DeliverPair, Complete
        }
        readonly MemoryBit forward1, forward2, reverse1, reverse2, blade, baseAtPlace, partLeaving;
        readonly MemoryBit lidForward1, lidForward2, lidReverse1, lidReverse2, lidBlade, lidAtPlace, grab, itemDetected;
        readonly MemoryFloat setX, setZ, x, z;
        readonly MemoryInt counter;
        bool holdingLid, shiftedBases, deliveryStarted, previousPartLeaving;
        bool advanceBeforePlacement;
        bool previousBaseAtPlace;
        int gripElapsed, placedLids, advanceScans;
        Phase phase;

        public const int AdvanceScans = 45;
        public bool Complete => phase == Phase.Complete;

        public AssemblerAnalogAdjacentBases(bool firstBaseAssembled = false,
            State lidState = State.State0, bool reverse = false)
        {
            forward1 = Bit("Belt Conveyor (2m) 0 (+)", MemoryType.Output);
            forward2 = Bit("Belt Conveyor (6m) 0 (+)", MemoryType.Output);
            reverse1 = Bit("Belt Conveyor (2m) 0 (-)", MemoryType.Output);
            reverse2 = Bit("Belt Conveyor (6m) 0 (-)", MemoryType.Output);
            blade = Bit("Stop blade 2", MemoryType.Output);
            baseAtPlace = Bit("Base at place", MemoryType.Input);
            partLeaving = Bit("Part leaving", MemoryType.Input);
            lidForward1 = Bit("Belt Conveyor (2m) 1 (+)", MemoryType.Output);
            lidForward2 = Bit("Belt Conveyor (2m) 2 (+)", MemoryType.Output);
            lidReverse1 = Bit("Belt Conveyor (2m) 1 (-)", MemoryType.Output);
            lidReverse2 = Bit("Belt Conveyor (2m) 2 (-)", MemoryType.Output);
            lidBlade = Bit("Stop blade 1", MemoryType.Output);
            lidAtPlace = Bit("Lid at place", MemoryType.Input);
            grab = Bit("Grab", MemoryType.Output);
            itemDetected = Bit("Item detected", MemoryType.Input);
            setX = Float("Set X", MemoryType.Output);
            setZ = Float("Set Z", MemoryType.Output);
            x = Float("X", MemoryType.Input);
            z = Float("Z", MemoryType.Input);
            counter = MemoryMap.Instance.GetInt("Counter", MemoryType.Output)
                ?? throw new InvalidOperationException("Missing integer tag: Counter");
            // Use the lid branch result before the base branch overrides the final state.
            holdingLid = lidState == State.State3;
            placedLids = firstBaseAssembled ? 1 : 0;
            advanceBeforePlacement = firstBaseAssembled;
            previousBaseAtPlace = baseAtPlace.Value;
            phase = reverse ? Phase.ReverseBases : Phase.EnsureLid;
            Stop();
        }

        public void Execute(int elapsedMilliseconds)
        {
            if (Complete) return;
            Stop();
            grab.Value = holdingLid;
            setZ.Value = 0f;
            blade.Value = !shiftedBases;
            lidBlade.Value = true;
            switch (phase)
            {
                case Phase.ReverseBases:
                    blade.Value = false;
                    bool falling = previousBaseAtPlace && !baseAtPlace.Value;
                    previousBaseAtPlace = baseAtPlace.Value;
                    if (falling) phase = Phase.RaiseBaseBlade;
                    else reverse1.Value = reverse2.Value = true;
                    break;
                case Phase.RaiseBaseBlade:
                    blade.Value = true;
                    phase = Phase.AlignBases;
                    break;
                case Phase.AlignBases:
                    blade.Value = true;
                    if (baseAtPlace.Value) phase = Phase.EnsureLid;
                    else forward1.Value = true;
                    break;
                case Phase.EnsureLid:
                    if (!Near(z.Value, 0f)) break;
                    phase = holdingLid
                        ? (advanceBeforePlacement ? Phase.AdvanceBases : Phase.MoveToBase)
                        : Phase.MoveToLid;
                    break;
                case Phase.MoveToLid:
                    if (Near(z.Value, 0f))
                    {
                        setX.Value = 1.1f;
                        if (Near(x.Value, 1.1f)) phase = Phase.StartLidFeed;
                    }
                    break;
                case Phase.StartLidFeed:
                    // Both pickups explicitly start the first lid conveyor against the raised blade.
                    setX.Value = 1.1f;
                    lidForward1.Value = true;
                    phase = Phase.FeedLid;
                    break;
                case Phase.FeedLid:
                    setX.Value = 1.1f;
                    if (lidAtPlace.Value) phase = Phase.LowerToLid;
                    else lidForward1.Value = true;
                    break;
                case Phase.LowerToLid:
                    setX.Value = 1.1f;
                    setZ.Value = 9f;
                    if (Near(x.Value, 1.1f) && itemDetected.Value)
                    {
                        holdingLid = grab.Value = true;
                        gripElapsed = 0;
                        phase = Phase.Grip;
                    }
                    break;
                case Phase.Grip:
                    setZ.Value = 9f;
                    gripElapsed += Math.Max(0, elapsedMilliseconds);
                    if (gripElapsed >= 1000)
                    {
                        setZ.Value = 0f;
                        phase = Phase.LiftLid;
                    }
                    break;
                case Phase.LiftLid:
                    if (Near(z.Value, 0f)) phase = advanceBeforePlacement ? Phase.AdvanceBases : Phase.MoveToBase;
                    break;
                case Phase.MoveToBase:
                    if (Near(z.Value, 0f))
                    {
                        setX.Value = 8.85f;
                        if (Near(x.Value, 8.85f)) phase = Phase.PlaceLid;
                    }
                    break;
                case Phase.PlaceLid:
                    setX.Value = 8.85f;
                    setZ.Value = 10f;
                    if (Near(x.Value, 8.85f) && z.Value > 8.4f)
                    {
                        counter.Value++;
                        placedLids++;
                        phase = Phase.ReleaseLid;
                    }
                    break;
                case Phase.ReleaseLid:
                    setZ.Value = 10f;
                    holdingLid = grab.Value = false;
                    phase = Phase.Retract;
                    break;
                case Phase.Retract:
                    if (Near(z.Value, 0f))
                        phase = placedLids == 1 ? Phase.AdvanceBases : Phase.DeliverPair;
                    break;
                case Phase.AdvanceBases:
                    advanceBeforePlacement = false;
                    shiftedBases = true;
                    blade.Value = false;
                    forward1.Value = forward2.Value = true;
                    advanceScans++;
                    if (advanceScans >= AdvanceScans) phase = holdingLid ? Phase.MoveToBase : Phase.MoveToLid;
                    break;
                case Phase.DeliverPair:
                    blade.Value = false;
                    setX.Value = 1.1f;
                    if (!deliveryStarted)
                    {
                        // Ignore leaving-sensor edges from reversal and the advance between placements.
                        previousPartLeaving = partLeaving.Value;
                        deliveryStarted = true;
                        forward1.Value = forward2.Value = true;
                    }
                    else
                    {
                        bool departed = previousPartLeaving && !partLeaving.Value;
                        previousPartLeaving = partLeaving.Value;
                        if (departed) phase = Phase.Complete;
                        else forward1.Value = forward2.Value = true;
                    }
                    break;
            }
        }

        void Stop()
        {
            forward1.Value = forward2.Value = reverse1.Value = reverse2.Value = false;
            lidForward1.Value = lidForward2.Value = lidReverse1.Value = lidReverse2.Value = false;
        }
        public void Dispose() => Stop();
        static bool Near(float actual, float target) => Math.Abs(actual - target) <= 0.05f;
        static MemoryBit Bit(string tag, MemoryType type) => MemoryMap.Instance.GetBit(tag, type)
            ?? throw new InvalidOperationException("Missing bit tag: " + tag);
        static MemoryFloat Float(string tag, MemoryType type) => MemoryMap.Instance.GetFloat(tag, type)
            ?? throw new InvalidOperationException("Missing float tag: " + tag);
    }

    public sealed class AssemblerAnalogPickupHistory
    {
        public string ManipulationName { get; set; }
        public float? PickupX { get; set; }
        public float? PickupZ { get; set; }
        public float? LastPlacementX { get; set; }
        public float? LastPlacementZ { get; set; }
        public float? LastPlacementPickupX { get; set; }
        public float? LastPlacementPickupZ { get; set; }

        public static AssemblerAnalogPickupHistory Read(string path)
        {
            var result = new AssemblerAnalogPickupHistory();
            if (string.IsNullOrWhiteSpace(path) || !File.Exists(path)) return result;
            using var reader = new StreamReader(path);
            string[] header = reader.ReadLine()?.Split(',');
            if (header == null) return result;
            int grab = Array.IndexOf(header, "grab"), x = Array.IndexOf(header, "positionX"), z = Array.IndexOf(header, "positionZ");
            if (grab < 0 || x < 0 || z < 0) return result;
            bool? previous = null;
            string line;
            while ((line = reader.ReadLine()) != null)
            {
                if (string.IsNullOrWhiteSpace(line)) continue;
                string[] row = line.Split(',');
                if (row.Length != header.Length || (row[grab] != "0" && row[grab] != "1"))
                    throw new InvalidDataException("Invalid AssemblerAnalog pickup log row.");
                bool held = row[grab] == "1";
                if (previous == false && held)
                {
                    if (!float.TryParse(row[x], NumberStyles.Float, CultureInfo.InvariantCulture, out float px)
                        || !float.TryParse(row[z], NumberStyles.Float, CultureInfo.InvariantCulture, out float pz)
                        || !float.IsFinite(px) || !float.IsFinite(pz))
                        throw new InvalidDataException("Invalid logged pickup coordinates.");
                    result.PickupX = px;
                    result.PickupZ = pz;
                }
                if (previous == true && !held)
                {
                    if (!float.TryParse(row[x], NumberStyles.Float, CultureInfo.InvariantCulture, out float px)
                        || !float.TryParse(row[z], NumberStyles.Float, CultureInfo.InvariantCulture, out float pz)
                        || !float.IsFinite(px) || !float.IsFinite(pz))
                        throw new InvalidDataException("Invalid logged placement coordinates.");
                    result.LastPlacementX = px;
                    result.LastPlacementZ = pz;
                    // Pair this release with its own pickup, never with a later grab.
                    result.LastPlacementPickupX = result.PickupX;
                    result.LastPlacementPickupZ = result.PickupZ;
                }
                if (!held) result.PickupX = result.PickupZ = null;
                previous = held;
            }
            return result;
        }
    }

    public sealed class AssemblerAnalogRepositionAnalysis
    {
        public const float NominalPickupX = 1.1f, NominalPickupZ = 9f;
        public const float NominalPlacementX = 8.85f, NominalPlacementZ = 10f;
        public float ActualPickupX { get; set; }
        public float ActualPickupZ { get; set; }
        public float ActualPlacementX { get; set; }
        public float ActualPlacementZ { get; set; }
        public float PickupOffsetX => ActualPickupX - NominalPickupX;
        public float PlacementOffsetX => ActualPlacementX - NominalPlacementX;
        public bool PickupXMisaligned => Math.Abs(PickupOffsetX) > 0.05f;
        public bool PlacementXMisaligned => Math.Abs(PlacementOffsetX) > 0.05f;
        // A rigid grip preserves the lid's offset relative to the gripper.
        public float EstimatedLidCenterX => ActualPlacementX + NominalPickupX - ActualPickupX;
        public float CorrectionX => NominalPlacementX - EstimatedLidCenterX;

        public static AssemblerAnalogRepositionAnalysis Read(AssemblerAnalogPickupHistory history)
        {
            if (history?.LastPlacementPickupX == null || history.LastPlacementPickupZ == null
                || history.LastPlacementX == null || history.LastPlacementZ == null)
                throw new InvalidOperationException("Reposition requires a paired pickup and release with actual X/Z coordinates in the manipulation log.");
            var result = new AssemblerAnalogRepositionAnalysis
            {
                ActualPickupX = history.LastPlacementPickupX.Value,
                ActualPickupZ = history.LastPlacementPickupZ.Value,
                ActualPlacementX = history.LastPlacementX.Value,
                ActualPlacementZ = history.LastPlacementZ.Value
            };
            if (!float.IsFinite(result.ActualPickupX) || !float.IsFinite(result.ActualPickupZ)
                || !float.IsFinite(result.ActualPlacementX) || !float.IsFinite(result.ActualPlacementZ)
                || !float.IsFinite(result.EstimatedLidCenterX))
                throw new InvalidOperationException("Reposition log coordinates must be finite.");
            return result;
        }
    }

    public sealed class AssemblerAnalogPlace : IAssemblerAnalogRecoveryBranch
    {
        enum Phase { InitialReverse, Lift, Move, Lower, Release, Retract, ReverseBase, Complete }
        Phase phase;
        int initialReverseScans;
        readonly float pickupX, pickupZ;
        readonly MemoryBit grab, blade;
        readonly MemoryBit baseAtPlace;
        bool previousBaseAtPlace;
        readonly MemoryBit[] belts;
        readonly MemoryFloat x, z, setX, setZ;
        public bool Complete => phase == Phase.Complete;
        public AssemblerAnalogPlace(float pickupX, float pickupZ, bool reverse = false)
        {
            phase = reverse ? Phase.InitialReverse : Phase.Lift;
            this.pickupX = pickupX; this.pickupZ = pickupZ;
            grab = Bit("Grab"); blade = Bit("Stop blade 2");
            baseAtPlace = MemoryMap.Instance.GetBit("Base at place", MemoryType.Input)
                ?? throw new InvalidOperationException("Missing bit tag: Base at place");
            belts = new[] { Bit("Belt Conveyor (2m) 0 (+)"), Bit("Belt Conveyor (2m) 0 (-)"),
                Bit("Belt Conveyor (6m) 0 (+)"), Bit("Belt Conveyor (6m) 0 (-)") };
            x = Float("X", MemoryType.Input); z = Float("Z", MemoryType.Input);
            setX = Float("Set X", MemoryType.Output); setZ = Float("Set Z", MemoryType.Output);
        }
        public void Execute(int elapsedMilliseconds)
        {
            if (Complete) return;
            foreach (var belt in belts) belt.Value = false;
            blade.Value = false;
            grab.Value = phase == Phase.InitialReverse || phase == Phase.Lift || phase == Phase.Move || phase == Phase.Lower;
            switch (phase)
            {
                case Phase.InitialReverse:
                    belts[1].Value = true;
                    belts[3].Value = true;
                    if (++initialReverseScans >= 150) phase = Phase.Lift;
                    break;
                case Phase.Lift:
                    setZ.Value = 0f;
                    if (Near(z.Value, 0f)) phase = Phase.Move;
                    break;
                case Phase.Move:
                    setZ.Value = 0f; setX.Value = pickupX;
                    if (Near(x.Value, pickupX) && Near(z.Value, 0f)) phase = Phase.Lower;
                    break;
                case Phase.Lower:
                    setX.Value = pickupX; setZ.Value = pickupZ;
                    if (Near(x.Value, pickupX) && Near(z.Value, pickupZ)) phase = Phase.Release;
                    break;
                case Phase.Release:
                    setX.Value = pickupX; setZ.Value = pickupZ; grab.Value = false;
                    phase = Phase.Retract;
                    break;
                case Phase.Retract:
                    setX.Value = pickupX; setZ.Value = 0f;
                    if (Near(z.Value, 0f))
                    {
                        previousBaseAtPlace = baseAtPlace.Value;
                        phase = Phase.ReverseBase;
                    }
                    break;
                case Phase.ReverseBase:
                    setX.Value = pickupX; setZ.Value = 0f;
                    bool falling = previousBaseAtPlace && !baseAtPlace.Value;
                    previousBaseAtPlace = baseAtPlace.Value;
                    if (falling) phase = Phase.Complete;
                    else belts[1].Value = true;
                    break;
            }
        }
        public void Dispose() { foreach (var belt in belts) belt.Value = false; }
        static bool Near(float actual, float target) => Math.Abs(actual - target) <= 0.05f;
        static MemoryBit Bit(string tag) => MemoryMap.Instance.GetBit(tag, MemoryType.Output)
            ?? throw new InvalidOperationException("Missing bit tag: " + tag);
        static MemoryFloat Float(string tag, MemoryType type) => MemoryMap.Instance.GetFloat(tag, type)
            ?? throw new InvalidOperationException("Missing float tag: " + tag);
    }

    public sealed class AssemblerAnalogReposition : IAssemblerAnalogRecoveryBranch
    {
        enum Phase { Reverse, RaiseBlade, AlignBase, MoveToLid, LowerToLid, Grip, Lift, MoveToNominal, Place, Release, Retract, Complete }
        Phase phase;
        readonly float pickupX;
        public const float PickupZ = AssemblerAnalogRepositionAnalysis.NominalPickupZ;
        readonly MemoryBit blade, sensor, grab, itemDetected;
        readonly MemoryBit[] belts;
        readonly MemoryFloat x, z, setX, setZ;
        bool previousBaseAtPlace, holding;
        int gripElapsed;
        public bool Complete => phase == Phase.Complete;
        public AssemblerAnalogReposition(float pickupX)
        {
            if (!float.IsFinite(pickupX)) throw new ArgumentOutOfRangeException(nameof(pickupX));
            this.pickupX = pickupX;
            blade = Bit("Stop blade 2", MemoryType.Output);
            sensor = Bit("Base at place", MemoryType.Input);
            grab = Bit("Grab", MemoryType.Output);
            itemDetected = Bit("Item detected", MemoryType.Input);
            belts = new[] { Bit("Belt Conveyor (2m) 0 (+)", MemoryType.Output), Bit("Belt Conveyor (2m) 0 (-)", MemoryType.Output),
                Bit("Belt Conveyor (6m) 0 (+)", MemoryType.Output), Bit("Belt Conveyor (6m) 0 (-)", MemoryType.Output) };
            x = Float("X", MemoryType.Input); z = Float("Z", MemoryType.Input);
            setX = Float("Set X", MemoryType.Output); setZ = Float("Set Z", MemoryType.Output);
            previousBaseAtPlace = sensor.Value;
        }
        public void Execute(int elapsedMilliseconds)
        {
            if (Complete) return;
            Stop(); blade.Value = phase != Phase.Reverse; grab.Value = holding; setZ.Value = 0f;
            switch (phase)
            {
                case Phase.Reverse:
                    bool falling = previousBaseAtPlace && !sensor.Value;
                    previousBaseAtPlace = sensor.Value;
                    if (falling) phase = Phase.RaiseBlade;
                    else belts[1].Value = belts[3].Value = true;
                    break;
                case Phase.RaiseBlade:
                    phase = Phase.AlignBase;
                    break;
                case Phase.AlignBase:
                    if (sensor.Value) phase = Phase.MoveToLid;
                    else belts[0].Value = true;
                    break;
                case Phase.MoveToLid:
                    if (Near(z.Value, 0f))
                    {
                        setX.Value = pickupX;
                        if (Near(x.Value, pickupX)) phase = Phase.LowerToLid;
                    }
                    break;
                case Phase.LowerToLid:
                    setX.Value = pickupX; setZ.Value = PickupZ;
                    if (Near(x.Value, pickupX) && itemDetected.Value)
                    { holding = grab.Value = true; gripElapsed = 0; phase = Phase.Grip; }
                    break;
                case Phase.Grip:
                    setX.Value = pickupX; setZ.Value = PickupZ;
                    gripElapsed += Math.Max(0, elapsedMilliseconds);
                    if (gripElapsed >= 1000) { setZ.Value = 0f; phase = Phase.Lift; }
                    break;
                case Phase.Lift:
                    if (Near(z.Value, 0f)) phase = Phase.MoveToNominal;
                    break;
                case Phase.MoveToNominal:
                    if (Near(z.Value, 0f))
                    {
                        setX.Value = AssemblerAnalogRepositionAnalysis.NominalPlacementX;
                        if (Near(x.Value, AssemblerAnalogRepositionAnalysis.NominalPlacementX)) phase = Phase.Place;
                    }
                    break;
                case Phase.Place:
                    setX.Value = AssemblerAnalogRepositionAnalysis.NominalPlacementX;
                    setZ.Value = AssemblerAnalogRepositionAnalysis.NominalPlacementZ;
                    if (Near(x.Value, AssemblerAnalogRepositionAnalysis.NominalPlacementX) && z.Value > 8.4f) phase = Phase.Release;
                    break;
                case Phase.Release:
                    setX.Value = AssemblerAnalogRepositionAnalysis.NominalPlacementX;
                    setZ.Value = AssemblerAnalogRepositionAnalysis.NominalPlacementZ;
                    holding = grab.Value = false; phase = Phase.Retract;
                    break;
                case Phase.Retract:
                    if (Near(z.Value, 0f)) phase = Phase.Complete;
                    break;
            }
        }
        void Stop() { foreach (var belt in belts) belt.Value = false; }
        public void Dispose() => Stop();
        static bool Near(float actual, float target) => Math.Abs(actual - target) <= 0.05f;
        static MemoryBit Bit(string tag, MemoryType type) => MemoryMap.Instance.GetBit(tag, type)
            ?? throw new InvalidOperationException("Missing bit tag: " + tag);
        static MemoryFloat Float(string tag, MemoryType type) => MemoryMap.Instance.GetFloat(tag, type)
            ?? throw new InvalidOperationException("Missing float tag: " + tag);
    }

    public sealed class AssemblerAnalogRecoverySceneModule : IRecoverySceneModule
    {
        public string SceneName => "AssemblerAnalog";
        public string DecisionCsvPath { get; set; }
        public bool RequiresManipulationLog => !string.IsNullOrWhiteSpace(DecisionCsvPath)
            || BaseRecoveryForTesting == AssemblerAnalogBaseRecoveryKind.Place
            || BaseRecoveryForTesting == AssemblerAnalogBaseRecoveryKind.Reposition;
        // null evaluates the placeholder predicates; an explicit value is for manual tests only.
        public AssemblerAnalogLidRecoveryKind? LidRecoveryForTesting { get; set; }
        public AssemblerAnalogGrabMode? GrabModeForTesting { get; set; }
        public bool? FirstBaseAssembledForTesting { get; set; }
        public bool? AdjacentBasesReverseForTesting { get; set; }
        public bool? PlaceReverseForTesting { get; set; }
        public AssemblerAnalogBaseRecoveryKind? BaseRecoveryForTesting { get; set; }

        public void ValidateDecisions(IEnumerable<string> manipulationNames)
        {
            if (string.IsNullOrWhiteSpace(DecisionCsvPath)) return;
            foreach (string name in manipulationNames) AssemblerAnalogCsvDecision.Read(DecisionCsvPath, name);
        }

        public RecoveryObservation Capture(Controller manipulated, string logPath)
        {
            var history = AssemblerAnalogPickupHistory.Read(logPath);
            history.ManipulationName = manipulated.GetType().Name;
            return new RecoveryObservation { Snapshot = AssemblerAnalogSnapshot.Read(manipulated), History = history };
        }

        public RecoverySelection Identify(RecoveryObservation observation)
        {
            var snapshot = (AssemblerAnalogSnapshot)observation.Snapshot;
            // Evaluate the two branches independently, then compose their plans.
            var plan = !string.IsNullOrWhiteSpace(DecisionCsvPath)
                ? AssemblerAnalogCsvDecision.Read(DecisionCsvPath,
                    (observation.History as AssemblerAnalogPickupHistory)?.ManipulationName).CreatePlan(snapshot)
                : new AssemblerAnalogBranchRecoveryPlan
            {
                Lid = AssemblerAnalogLidRecoveryDecider.Decide(snapshot, LidRecoveryForTesting, GrabModeForTesting),
                Base = AssemblerAnalogBaseRecoveryDecider.Decide(snapshot, BaseRecoveryForTesting,
                    FirstBaseAssembledForTesting, AdjacentBasesReverseForTesting, PlaceReverseForTesting)
            };
            if (plan.Base.Kind == AssemblerAnalogBaseRecoveryKind.Place)
            {
                var history = observation.History as AssemblerAnalogPickupHistory;
                if (!snapshot.Grab || history?.PickupX == null || history.PickupZ == null)
                    throw new InvalidOperationException("Place requires a held base and a logged Grab false-to-true transition with actual X/Z coordinates.");
                plan.Base.PickupX = history.PickupX;
                plan.Base.PickupZ = history.PickupZ;
            }
            if (plan.Base.Kind == AssemblerAnalogBaseRecoveryKind.Reposition)
            {
                var history = observation.History as AssemblerAnalogPickupHistory;
                plan.Base.RepositionAnalysis = AssemblerAnalogRepositionAnalysis.Read(history);
                plan.Base.PickupX = plan.Base.RepositionAnalysis.EstimatedLidCenterX;
                plan.Base.PickupZ = AssemblerAnalogReposition.PickupZ;
                plan.Base.Reason = "Reverse and align base, then recover lid at the center estimated from its paired actual pickup/release X coordinates; pick at Z=9, place at nominal X=8.85/Z=10, release and retract; resume base state 2. Assumes a centered lid at nominal pickup and no slipping during transfer.";
            }
            string module = plan.Matched ? "Lid." + plan.Lid.Kind + "+Base." + plan.Base.Kind : "no state match";
            return new RecoverySelection
            {
                Matched = plan.Matched, Module = module, Decision = plan,
                HasRecoveryOperations = plan.HasRecoveryOperations,
                Conditions = RecoveryConditions.Serialize(new RecoveryObservation { Snapshot = snapshot, History = plan }, module)
            };
        }

        public RecoveryScript Generate(string nominalPath, string outputFolder, string manipulationName,
            RecoveryObservation observation, RecoverySelection selection)
        {
            var plan = selection.Decision as AssemblerAnalogBranchRecoveryPlan;
            if (!selection.Matched || plan == null || !plan.Matched)
                throw new InvalidOperationException("No complete AssemblerAnalog branch plan matched.");
            if (manipulationName == null || !Regex.IsMatch(manipulationName, @"^AssemblerAnalog_\w+$"))
                throw new ArgumentException("Invalid AssemblerAnalog manipulation name.", nameof(manipulationName));
            if (plan.CsvDecision != null && !string.Equals(
                Path.GetFileNameWithoutExtension(plan.CsvDecision.ManipulationFile), manipulationName, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("The AssemblerAnalog CSV decision does not belong to this manipulation.");
            if (Array.IndexOf(new[] { State.State0, State.State1, State.State2, State.State3, State.State4, State.State5 }, plan.FinalLidState) < 0
                || Array.IndexOf(new[] { State.State0, State.State1, State.State2 }, plan.Base.BaseState) < 0)
                throw new InvalidOperationException("Branch plan contains an unsupported nominal state.");
            var snapshot = (AssemblerAnalogSnapshot)observation.Snapshot;
            string source = File.ReadAllText(nominalPath);
            var declaration = new Regex(@"\bclass\s+AssemblerAnalog\s*:\s*Controller");
            var constructor = new Regex(@"public\s+AssemblerAnalog\s*\(\s*\)\s*\{[^{}]*\}");
            var execute = new Regex(@"public\s+override\s+void\s+Execute\s*\(\s*int\s+elapsedMilliseconds\s*\)\s*\{");
            if (declaration.Matches(source).Count != 1 || constructor.Matches(source).Count != 1 || execute.Matches(source).Count != 1)
                throw new InvalidOperationException("Expected one nominal AssemblerAnalog class, constructor and Execute method.");
            Match executeMatch = execute.Match(source);
            int bodyStart = executeMatch.Index + executeMatch.Length, bodyEnd = bodyStart, depth = 1;
            while (bodyEnd < source.Length && depth > 0)
            {
                if (source[bodyEnd] == '{') depth++;
                else if (source[bodyEnd] == '}') depth--;
                bodyEnd++;
            }
            if (depth != 0) throw new InvalidOperationException("Unbalanced nominal Execute body.");
            string body = source.Substring(bodyStart, bodyEnd - bodyStart - 1);
            int baseStart = body.IndexOf("//Bases", StringComparison.Ordinal);
            if (baseStart < 0 || body.IndexOf("//Bases", baseStart + 1, StringComparison.Ordinal) >= 0)
                throw new InvalidOperationException("Expected one nominal base-control section.");
            string lidBody = body.Substring(0, baseStart), baseBody = body.Substring(baseStart);
            // A lid can already be waiting when recovery returns from placing a held lid.
            var lidArrival = new Regex(@"if\s*\(\s*rtLidAtPlace\.Q\s*\)");
            if (lidArrival.Matches(lidBody).Count != 1)
                throw new InvalidOperationException("Expected one nominal lid-arrival transition.");
            bool nominalLid = plan.Lid.Kind == AssemblerAnalogLidRecoveryKind.Nominal;
            string lidArrivalCondition = "if ((rtLidAtPlace.Q || lidAtPlace.Value) && System.Math.Abs(positionX.Value - 1.1f) <= 0.05f";
            if (nominalLid && plan.Lid.LidState == State.State0)
                lidArrivalCondition += " && System.Math.Abs(positionZ.Value) <= 0.05f";
            lidBody = lidArrival.Replace(lidBody, lidArrivalCondition + ")");
            if (nominalLid && plan.Lid.LidState == State.State1)
            {
                var itemDetection = new Regex(@"if\s*\(\s*itemDetected\.Value\s*\)");
                if (itemDetection.Matches(lidBody).Count != 1)
                    throw new InvalidOperationException("Expected one nominal lid pickup transition.");
                lidBody = itemDetection.Replace(lidBody,
                    "if (itemDetected.Value && System.Math.Abs(positionX.Value - 1.1f) <= 0.05f)");
            }
            string methods = @"IAssemblerAnalogRecoveryBranch lidRecovery;
        IAssemblerAnalogRecoveryBranch baseRecovery;
        bool lidReady, baseReady, recoveryComplete;
        State lidResumeState, baseResumeState;
        __TIMING_MEMBERS__

        public void Dispose()
        {
            lidRecovery?.Dispose();
            baseRecovery?.Dispose();
        }

        void InitializeLidNominal()
        {
            stateLids = lidResumeState;
            __LID_POSITION_INITIALIZATION__
            rtLidAtPlace.CLK(lidAtPlace.Value);
            grabTimer.PT = 1000;
            grabTimer.IN = stateLids == State.State2;
            watchDogTimer.PT = 3000;
            watchDogTimer.IN = stateLids == State.State4;
        }

        void InitializeBaseNominal()
        {
            stateBases = baseResumeState;
            rtBaseAtPlace.CLK(baseAtPlace.Value);
            ftPartLeaving.CLK(partLeaving.Value);
        }

        public override void Execute(int elapsedMilliseconds)
        {
            if (!recoveryComplete)
            {
                if (!lidReady)
                {
                    lidRecovery.Execute(elapsedMilliseconds);
                    if (!lidRecovery.Complete) return;
                    lidReady = true;
                    // Publish the completed lid operation before starting base recovery.
                    if (!baseReady) return;
                }
                if (!baseReady)
                {
                    // Seed base edge history when its phase starts, not before lid recovery.
                    if (baseRecovery == null) baseRecovery = __BASE_RECOVERY_FACTORY__;
                    baseRecovery.Execute(elapsedMilliseconds);
                    if (!baseRecovery.Complete) return;
                    baseReady = true;
                }
                InitializeLidNominal();
                InitializeBaseNominal();
                recoveryComplete = true;
                __TIMING_COMPLETE__
                return; // Resume both nominal state machines together on the next scan.
            }
            ExecuteNominalLids(elapsedMilliseconds);
            ExecuteNominalBases(elapsedMilliseconds);
        }

        void ExecuteNominalLids(int elapsedMilliseconds)
        {__LID_BODY__
        }

        void ExecuteNominalBases(int elapsedMilliseconds)
        {__BASE_BODY__
        }";
            string timingMembers = plan.HasRecoveryOperations ? @"public long? RecoveryStartTimestamp { get; private set; }
        public long? RecoveryEndTimestamp { get; private set; }
        public void StartRecoveryExecutionAfterDeployment()
        {
            if (!RecoveryStartTimestamp.HasValue)
                RecoveryStartTimestamp = System.Diagnostics.Stopwatch.GetTimestamp();
        }" : "";
            methods = methods.Replace("__TIMING_MEMBERS__", timingMembers)
                .Replace("__LID_POSITION_INITIALIZATION__", nominalLid && plan.Lid.LidState == State.State1
                    ? "setX.Value = 1.1f;"
                    : nominalLid && plan.Lid.LidState == State.State0 ? "setZ.Value = 0f;" : "")
                .Replace("__BASE_RECOVERY_FACTORY__", plan.Base.Kind == AssemblerAnalogBaseRecoveryKind.RetrieveTwo
                    ? "new AssemblerAnalogReverseBaseConveyors()"
                    : plan.Base.Kind == AssemblerAnalogBaseRecoveryKind.Relocate ? "new AssemblerAnalogRelocateBase()"
                    : plan.Base.Kind == AssemblerAnalogBaseRecoveryKind.RetrieveOne ? "new AssemblerAnalogRetrieveOne()"
                    : plan.Base.Kind == AssemblerAnalogBaseRecoveryKind.Reposition
                        ? "new AssemblerAnalogReposition(" + plan.Base.PickupX.Value.ToString("R", CultureInfo.InvariantCulture)
                            + "f)"
                    : plan.Base.Kind == AssemblerAnalogBaseRecoveryKind.Place
                        ? "new AssemblerAnalogPlace("
                            + plan.Base.PickupX.Value.ToString("R", CultureInfo.InvariantCulture) + "f, "
                            + plan.Base.PickupZ.Value.ToString("R", CultureInfo.InvariantCulture) + "f, " + (plan.Base.PlaceReverse ? "true" : "false") + ")"
                    : plan.Base.Kind == AssemblerAnalogBaseRecoveryKind.AdjacentBases
                        ? "new AssemblerAnalogAdjacentBases(" + (plan.Base.FirstBaseAssembled ? "true" : "false")
                            + ", State." + plan.Lid.LidState + ", " + (plan.Base.AdjacentBasesReverse ? "true" : "false") + ")" : "null")
                .Replace("__TIMING_COMPLETE__", plan.HasRecoveryOperations
                    ? "RecoveryEndTimestamp = System.Diagnostics.Stopwatch.GetTimestamp();" : "")
                .Replace("__LID_BODY__", lidBody).Replace("__BASE_BODY__", baseBody);
            source = source.Remove(executeMatch.Index, bodyEnd - executeMatch.Index).Insert(executeMatch.Index, methods);
            if (plan.FinalLidState == State.State3)
            {
                // The held lid must wait for the next base after the unified (3, 0) handoff.
                var placement = new Regex(@"if\s*\(\s*positionX\.Value\s*>\s*8\.84f\s*\)");
                if (placement.Matches(source).Count != 1)
                    throw new InvalidOperationException("Expected one nominal lid-delivery transition.");
                source = placement.Replace(source,
                    "if (positionX.Value > 8.84f && baseAtPlace.Value && stateBases == State.State1)");
            }
            string className = "Recovery_" + manipulationName;
            string Float(float value) => value.ToString("R", CultureInfo.InvariantCulture) + "f";
            source = constructor.Replace(source, _ => $@"public {className}()
        {{
            lidResumeState = State.{plan.FinalLidState};
            baseResumeState = State.{plan.Base.BaseState};
            counter.Value = {snapshot.Counter.ToString(CultureInfo.InvariantCulture)};
            grab.Value = {(snapshot.Grab ? "true" : "false")};
            setX.Value = {Float(plan.Lid.Kind == AssemblerAnalogLidRecoveryKind.Nominal && plan.Lid.LidState == State.State1 ? 1.1f : snapshot.SetX)};
            setZ.Value = {Float(plan.Lid.Kind == AssemblerAnalogLidRecoveryKind.Nominal && plan.Lid.LidState == State.State0 ? 0f : snapshot.SetZ)};
            lidsConveyor1.Value = lidsConveyor2.Value = false;
            lidRecovery = {(plan.Lid.HasRecoveryOperations ? "new AssemblerAnalogLidRecoverySequence(" + (plan.Lid.Relocate ? "true" : "false") + ", " + (plan.Lid.Grab ? "true" : "false") + ", AssemblerAnalogGrabMode." + plan.Lid.GrabMode + ")" : "null")};
            lidReady = {(plan.Lid.HasRecoveryOperations ? "false" : "true")};
            basesConveyor1.Value = basesConveyor2.Value = false;
            baseRecovery = null;
            baseReady = {(plan.Base.HasRecoveryOperations ? "false" : "true")};
            recoveryComplete = lidReady && baseReady;
            if (recoveryComplete)
            {{
                InitializeLidNominal();
                InitializeBaseNominal();
            }}
        }}");
            source = declaration.Replace(source, "class " + className + " : Controller, System.IDisposable"
                + (plan.HasRecoveryOperations ? ", IRecoveryExecutionTiming" : ""));
            source = source.Replace("GetBit(\"Bases conveyor 1\", MemoryType.Output)", "GetBit(\"Belt Conveyor (2m) 0 (+)\", MemoryType.Output)")
                .Replace("GetBit(\"Bases conveyor 2\", MemoryType.Output)", "GetBit(\"Belt Conveyor (6m) 0 (+)\", MemoryType.Output)")
                .Replace("GetBit(\"Lids conveyor 1\", MemoryType.Output)", "GetBit(\"Belt Conveyor (2m) 1 (+)\", MemoryType.Output)")
                .Replace("GetBit(\"Lids conveyor 2\", MemoryType.Output)", "GetBit(\"Belt Conveyor (2m) 2 (+)\", MemoryType.Output)");
            Directory.CreateDirectory(outputFolder);
            string path = Path.Combine(outputFolder, className + ".cs");
            File.WriteAllText(path, source);
            return new RecoveryScript(path, className);
        }
    }
}
