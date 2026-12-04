using System;
using System.IO;
using System.Reflection;
using System.Globalization;
using System.Text.RegularExpressions;
using Microsoft.VisualBasic.FileIO;
using EngineIO;

namespace Controllers
{
    public interface IAutomatedWarehouseTimedRecovery : IRecoveryExecutionTiming { }

    public sealed class AutomatedWarehouseFeedingHistory
    {
        public int SampleCount { get; set; }
        public bool EntryConveyorAlwaysFalse { get; set; }
        public bool EntryConveyorEverTrue { get; set; }
        public bool AtLoadFallingEdgeObserved { get; set; }
        public bool LoadConveyorAlwaysFalse { get; set; }
        public bool AtLoadAlwaysTrue { get; set; }
        public bool AtRightEverTrue { get; set; }
        public int? FinalTargetPosition { get; set; }
        public bool MovementEndedAfterTargetChange { get; set; }
        public bool PickupRetractionObserved { get; set; }
        public int TransportMovementsStarted { get; set; }
        public int TransportMovementsCompleted { get; set; }
        public bool StorageRetractionObserved { get; set; }
        public bool PostStorageTravelObserved { get; set; }
        public bool PostStorageLiftCompleted { get; set; }
        public int ReturnMovementsStarted { get; set; }
        public int ReturnMovementsCompleted { get; set; }
    }

    public sealed class AutomatedWarehouseSnapshot
    {
        public bool AtMiddle { get; set; }
        public bool AtLoad { get; set; }
        public bool AtLeft { get; set; }
        public bool AtRight { get; set; }
        public bool MovingX { get; set; }
        public bool MovingZ { get; set; }
        public bool Lift { get; set; }
        public bool ForksRight { get; set; }
        public int CurrentPos { get; set; }
        public int TargetPosition { get; set; }

        public static AutomatedWarehouseSnapshot Read(Controller controller)
        {
            if (controller == null) throw new ArgumentNullException(nameof(controller));
            FieldInfo field = controller.GetType().GetField("currentPos", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
            if (field == null || field.FieldType != typeof(int))
                throw new InvalidOperationException("Manipulated controller has no integer currentPos field.");
            bool Bit(string tag) => (MemoryMap.Instance.GetBit(tag, MemoryType.Input)
                ?? throw new InvalidOperationException("Missing input tag: " + tag)).Value;
            return new AutomatedWarehouseSnapshot
            {
                AtMiddle = Bit("At Middle"), AtLoad = Bit("At Load"),
                AtLeft = Bit("At Left"), AtRight = Bit("At Right"),
                MovingX = Bit("Moving X"), MovingZ = Bit("Moving Z"),
                Lift = (MemoryMap.Instance.GetBit("Lift", MemoryType.Output)
                    ?? throw new InvalidOperationException("Missing output tag: Lift")).Value,
                ForksRight = (MemoryMap.Instance.GetBit("Forks Right", MemoryType.Output)
                    ?? throw new InvalidOperationException("Missing output tag: Forks Right")).Value,
                CurrentPos = (int)field.GetValue(controller),
                TargetPosition = (MemoryMap.Instance.GetInt("Target Position", MemoryType.Output)
                    ?? throw new InvalidOperationException("Missing output tag: Target Position")).Value
            };
        }
    }

    public sealed class AutomatedWarehouseRecoveryDecision
    {
        public bool RestoreFeeding { get; set; }
        public bool RestoreLoading { get; set; }
        public bool RetrieveRightForLoading { get; set; }
        public bool RestoreLifting { get; set; }
        public bool RestoreRetracting { get; set; }
        public bool RestoreLoadFeeding { get; set; }
        public bool RestoreUnloading { get; set; }
        public bool LiftBeforeUnloading { get; set; }
        public bool RestoreStorage { get; set; }
        public bool RestoreMoving { get; set; }
        public bool RestoreLowering { get; set; }
        public bool RestoreReturning { get; set; }
        public bool RestoreReturnToLoading { get; set; }
        public bool LowerBeforeReturnToLoading { get; set; }
        public bool StateIdentificationSatisfied => RestoreFeeding || RestoreLoading || RestoreLifting || RestoreRetracting || RestoreLoadFeeding || RestoreUnloading || RestoreStorage || RestoreMoving || RestoreLowering || RestoreReturning || RestoreReturnToLoading;
        public string Reason { get; set; }
    }

    public static class AutomatedWarehouseRecoveryStateDecider
    {
        // Only the completed log from the current manipulation run may be used.
        public static AutomatedWarehouseFeedingHistory ReadFeedingHistory(string logPath)
        {
            if (string.IsNullOrWhiteSpace(logPath) || !File.Exists(logPath))
                throw new InvalidOperationException("AutomatedWarehouse recovery requires the current manipulation CSV log.");

            using var parser = new TextFieldParser(logPath);
            parser.SetDelimiters(",");
            parser.HasFieldsEnclosedInQuotes = true;
            string[] header = parser.EndOfData ? null : parser.ReadFields();
            int entryIndex = header == null ? -1 : Array.FindIndex(header,
                name => string.Equals(name.Trim(), "entryConveyor", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(name.Trim(), "entryConveyorForward", StringComparison.OrdinalIgnoreCase));
            if (entryIndex < 0)
                throw new InvalidDataException("Manipulation log has no entryConveyor column.");
            int atLoadIndex = Array.FindIndex(header,
                name => string.Equals(name.Trim(), "atLoad", StringComparison.OrdinalIgnoreCase));
            if (atLoadIndex < 0)
                throw new InvalidDataException("Manipulation log has no atLoad column.");
            int loadIndex = Array.FindIndex(header,
                name => string.Equals(name.Trim(), "loadConveyor", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(name.Trim(), "LoadConveyorForward", StringComparison.OrdinalIgnoreCase));
            if (loadIndex < 0)
                throw new InvalidDataException("Manipulation log has no loadConveyor column.");
            int Column(string name)
            {
                int index = Array.FindIndex(header, item => string.Equals(item.Trim(), name, StringComparison.OrdinalIgnoreCase));
                if (index < 0) throw new InvalidDataException("Manipulation log has no " + name + " column.");
                return index;
            }
            int targetIndex = Column("targetPosition"), movingXIndex = Column("movingX"), movingZIndex = Column("movingZ");
            int leftIndex = Column("atLeft"), middleIndex = Column("atMiddle"), rightIndex = Column("atRight"), liftIndex = Column("lift");
            bool ReadBit(string[] row, int index)
            {
                if (index >= row.Length) throw new InvalidDataException("Incomplete movement sample.");
                string value = row[index].Trim();
                if (value == "0") return false;
                if (value == "1") return true;
                if (bool.TryParse(value, out bool bit)) return bit;
                throw new InvalidDataException("Invalid movement sample.");
            }

            int samples = 0;
            bool alwaysFalse = true;
            bool? previousAtLoad = null;
            bool fallingEdge = false;
            bool loadAlwaysFalse = true, atLoadAlwaysTrue = true;
            int? previousTarget = null;
            bool? previousMoving = null;
            bool targetChanged = false, movementEnded = false;
            // Follow pickup -> lift -> retract. Only then count centered, raised travel.
            int pickupPhase = 0, transportStarted = 0, transportCompleted = 0;
            bool? previousLeft = null, previousMiddle = null, previousPickupZ = null;
            bool previousTransportMoving = false, pickupRetraction = false;
            bool storageRightSeen = false, storageLoweringStarted = false, storageLoweringCompleted = false;
            bool storageRetraction = false, previousReturnMoving = false;
            int returnStarted = 0, returnCompleted = 0;
            bool atRightEverTrue = false;
            bool postStorageTravel = false, postStorageLiftStarted = false, postStorageLiftCompleted = false;
            int? storageRetractionTarget = null;
            while (!parser.EndOfData)
            {
                string[] row = parser.ReadFields();
                if (row == null || entryIndex >= row.Length)
                    throw new InvalidDataException("Incomplete entryConveyor sample in manipulation log.");
                string value = row[entryIndex].Trim();
                bool enabled;
                if (value == "0") enabled = false;
                else if (value == "1") enabled = true;
                else if (!bool.TryParse(value, out enabled))
                    throw new InvalidDataException("Invalid entryConveyor sample in manipulation log.");
                if (atLoadIndex >= row.Length)
                    throw new InvalidDataException("Incomplete atLoad sample in manipulation log.");
                string atLoadValue = row[atLoadIndex].Trim();
                bool atLoad;
                if (atLoadValue == "0") atLoad = false;
                else if (atLoadValue == "1") atLoad = true;
                else if (!bool.TryParse(atLoadValue, out atLoad))
                    throw new InvalidDataException("Invalid atLoad sample in manipulation log.");
                fallingEdge |= previousAtLoad == true && !atLoad;
                previousAtLoad = atLoad;
                if (loadIndex >= row.Length)
                    throw new InvalidDataException("Incomplete loadConveyor sample in manipulation log.");
                string loadValue = row[loadIndex].Trim();
                bool loadEnabled;
                if (loadValue == "0") loadEnabled = false;
                else if (loadValue == "1") loadEnabled = true;
                else if (!bool.TryParse(loadValue, out loadEnabled))
                    throw new InvalidDataException("Invalid loadConveyor sample in manipulation log.");
                loadAlwaysFalse &= !loadEnabled;
                atLoadAlwaysTrue &= atLoad;
                if (targetIndex >= row.Length || !int.TryParse(row[targetIndex], NumberStyles.Integer,
                    CultureInfo.InvariantCulture, out int target))
                    throw new InvalidDataException("Invalid targetPosition sample.");
                bool movingX = ReadBit(row, movingXIndex), movingZ = ReadBit(row, movingZIndex);
                bool moving = movingX || movingZ;
                bool atLeft = ReadBit(row, leftIndex), atMiddle = ReadBit(row, middleIndex);
                bool atRight = ReadBit(row, rightIndex), lift = ReadBit(row, liftIndex);
                atRightEverTrue |= atRight;
                if (fallingEdge && atLeft && (previousLeft != true || pickupPhase == 0))
                {
                    pickupPhase = 1;
                    pickupRetraction = false;
                    transportStarted = transportCompleted = 0;
                    previousPickupZ = null;
                    storageRightSeen = storageLoweringStarted = storageLoweringCompleted = false;
                    storageRetraction = previousReturnMoving = false;
                    returnStarted = returnCompleted = 0;
                    postStorageTravel = postStorageLiftStarted = postStorageLiftCompleted = false;
                    storageRetractionTarget = null;
                }
                if (pickupPhase == 1 && lift && movingZ) pickupPhase = 2;
                if (pickupPhase == 2 && lift && previousPickupZ == true && !movingZ) pickupPhase = 3;
                if (pickupPhase == 3 && lift && previousMiddle == false && atMiddle && !atLeft && !atRight)
                {
                    pickupPhase = 4;
                    pickupRetraction = true;
                    previousTransportMoving = false;
                }
                if (pickupPhase == 4)
                {
                    // Stop counting once placement starts: lowering Z and the return trip
                    // must not be mistaken for another outbound transport movement.
                    if (!lift || !atMiddle || atLeft || atRight) pickupPhase = 5;
                    else
                    {
                        if (!previousTransportMoving && moving) transportStarted++;
                        if (previousTransportMoving && !moving) transportCompleted++;
                        previousTransportMoving = moving;
                    }
                }
                if (pickupPhase == 5 && transportCompleted == 1)
                {
                    if (atRight) storageRightSeen = true;
                    if (storageRightSeen && !lift && movingZ) storageLoweringStarted = true;
                    if (storageLoweringStarted && !lift && previousPickupZ == true && !movingZ)
                        storageLoweringCompleted = true;
                    if (storageLoweringCompleted && !lift && previousMiddle == false
                        && atMiddle && !atLeft && !atRight)
                    {
                        storageRetraction = true;
                        previousReturnMoving = false;
                        storageRetractionTarget = target;
                    }
                    if (storageRetraction)
                    {
                        // Distinguish an empty-fork lift in place from travel back to loading.
                        postStorageTravel |= movingX || target != storageRetractionTarget;
                        if (!postStorageTravel && lift && movingZ) postStorageLiftStarted = true;
                        if (postStorageLiftStarted && lift && previousPickupZ == true && !movingZ)
                            postStorageLiftCompleted = true;
                        if (!previousReturnMoving && moving) returnStarted++;
                        if (previousReturnMoving && !moving) returnCompleted++;
                        previousReturnMoving = moving;
                    }
                }
                previousLeft = atLeft;
                previousMiddle = atMiddle;
                previousPickupZ = movingZ;
                if (previousTarget.HasValue && previousTarget.Value != target)
                {
                    targetChanged = true;
                    movementEnded = false;
                    previousMoving = null; // Do not reuse an edge from the preceding destination.
                }
                if (targetChanged && previousMoving == true && !moving) movementEnded = true;
                previousTarget = target;
                previousMoving = moving;
                samples++;
                alwaysFalse &= !enabled;
            }
            return new AutomatedWarehouseFeedingHistory
            {
                SampleCount = samples,
                EntryConveyorAlwaysFalse = samples > 0 && alwaysFalse,
                EntryConveyorEverTrue = samples > 0 && !alwaysFalse,
                AtLoadFallingEdgeObserved = fallingEdge,
                LoadConveyorAlwaysFalse = samples > 0 && loadAlwaysFalse,
                AtLoadAlwaysTrue = samples > 0 && atLoadAlwaysTrue,
                AtRightEverTrue = atRightEverTrue,
                FinalTargetPosition = previousTarget,
                MovementEndedAfterTargetChange = movementEnded,
                PickupRetractionObserved = pickupRetraction,
                TransportMovementsStarted = transportStarted,
                TransportMovementsCompleted = transportCompleted,
                StorageRetractionObserved = storageRetraction,
                PostStorageTravelObserved = postStorageTravel,
                PostStorageLiftCompleted = postStorageLiftCompleted,
                ReturnMovementsStarted = returnStarted,
                ReturnMovementsCompleted = returnCompleted
            };
        }

        public static AutomatedWarehouseRecoveryDecision Decide(AutomatedWarehouseFeedingHistory history,
            AutomatedWarehouseSnapshot snapshot = null)
        {
            if (history == null) throw new ArgumentNullException(nameof(history));
            bool restore = history.SampleCount > 0 && history.EntryConveyorAlwaysFalse;
            bool loadFeeding = history.SampleCount > 0 && history.EntryConveyorEverTrue
                && history.LoadConveyorAlwaysFalse && history.AtLoadAlwaysTrue;
            bool loading = history.SampleCount > 0 && history.EntryConveyorEverTrue
                && history.AtLoadFallingEdgeObserved && snapshot != null
                && snapshot.CurrentPos == 0 && !snapshot.AtLeft
                && ((snapshot.AtMiddle && !snapshot.AtRight)
                    || (!snapshot.Lift && snapshot.AtRight && !snapshot.AtMiddle));
            bool unloading = history.SampleCount > 0 && history.EntryConveyorEverTrue
                && history.AtLoadFallingEdgeObserved && snapshot != null
                && snapshot.AtMiddle && !snapshot.AtLeft && !snapshot.AtRight
                && snapshot.CurrentPos == 1 && snapshot.TargetPosition == snapshot.CurrentPos
                && history.PickupRetractionObserved && !history.StorageRetractionObserved
                && ((snapshot.Lift && history.TransportMovementsStarted == 1 && history.TransportMovementsCompleted == 1)
                    || (!snapshot.Lift && !snapshot.MovingX && !snapshot.MovingZ
                        && !history.AtRightEverTrue && history.MovementEndedAfterTargetChange
                        && ((history.TransportMovementsStarted == 0 && history.TransportMovementsCompleted == 0)
                            || (history.TransportMovementsStarted == 1 && history.TransportMovementsCompleted == 1))));
            bool storage = history.SampleCount > 0 && history.EntryConveyorEverTrue
                && history.AtLoadFallingEdgeObserved && snapshot != null
                && snapshot.CurrentPos == 1 && snapshot.TargetPosition != snapshot.CurrentPos
                && history.PickupRetractionObserved && history.TransportMovementsStarted == 1
                && history.TransportMovementsCompleted == 1
                && history.ReturnMovementsCompleted == 0;
            bool moving = history.SampleCount > 0 && history.EntryConveyorEverTrue
                && history.AtLoadFallingEdgeObserved && snapshot != null
                && snapshot.AtMiddle && !snapshot.AtLeft && !snapshot.AtRight && snapshot.Lift
                && (snapshot.CurrentPos == 0 || snapshot.CurrentPos == 1) && history.PickupRetractionObserved
                && (history.TransportMovementsStarted == 0
                    || (snapshot.CurrentPos == 1 && snapshot.TargetPosition == 55
                        && !snapshot.MovingX && !snapshot.MovingZ
                        && history.TransportMovementsStarted == 2 && history.TransportMovementsCompleted == 2
                        && !history.AtRightEverTrue && !history.StorageRetractionObserved
                        && history.MovementEndedAfterTargetChange));
            bool lifting = history.SampleCount > 0 && history.EntryConveyorEverTrue
                && history.AtLoadFallingEdgeObserved && snapshot != null
                && snapshot.AtLeft && !snapshot.AtMiddle && !snapshot.AtRight
                && !snapshot.Lift && snapshot.CurrentPos == 0;
            bool retracting = history.SampleCount > 0 && history.EntryConveyorEverTrue
                && history.AtLoadFallingEdgeObserved && snapshot != null
                && snapshot.AtLeft && !snapshot.AtMiddle && !snapshot.AtRight
                && snapshot.Lift && snapshot.CurrentPos == 0;
            bool lowering = history.SampleCount > 0 && history.EntryConveyorEverTrue
                && history.AtLoadFallingEdgeObserved && snapshot != null
                && snapshot.CurrentPos == 1 && snapshot.TargetPosition == snapshot.CurrentPos
                && history.PickupRetractionObserved && history.TransportMovementsStarted == 1
                && history.TransportMovementsCompleted == 1
                && snapshot.AtRight && !snapshot.AtMiddle && !snapshot.AtLeft && snapshot.Lift;
            bool returning = history.SampleCount > 0 && history.EntryConveyorEverTrue
                && history.AtLoadFallingEdgeObserved && snapshot != null
                && snapshot.CurrentPos == 1 && snapshot.TargetPosition == snapshot.CurrentPos
                && history.PickupRetractionObserved
                && history.TransportMovementsStarted == 1 && history.TransportMovementsCompleted == 1
                && snapshot.AtRight && !snapshot.AtMiddle && !snapshot.AtLeft && !snapshot.Lift;
            bool returnToLoading = history.SampleCount > 0 && history.EntryConveyorEverTrue
                && history.AtLoadFallingEdgeObserved && snapshot != null
                && snapshot.CurrentPos == 1 && snapshot.TargetPosition == snapshot.CurrentPos
                && history.PickupRetractionObserved && history.TransportMovementsStarted == 1
                && history.TransportMovementsCompleted == 1 && history.StorageRetractionObserved
                && ((!snapshot.Lift && history.ReturnMovementsStarted == 0)
                    || (snapshot.Lift && history.PostStorageLiftCompleted && !history.PostStorageTravelObserved))
                && snapshot.AtMiddle && !snapshot.AtLeft && !snapshot.AtRight
                && !snapshot.MovingX && !snapshot.MovingZ;
            return new AutomatedWarehouseRecoveryDecision
            {
                RestoreFeeding = restore,
                RestoreLoading = loading,
                RetrieveRightForLoading = loading && snapshot.AtMiddle && !snapshot.Lift
                    && history.AtRightEverTrue,
                RestoreLifting = lifting,
                RestoreRetracting = retracting,
                RestoreLoadFeeding = loadFeeding,
                RestoreUnloading = unloading,
                LiftBeforeUnloading = unloading && !snapshot.Lift,
                RestoreStorage = storage,
                RestoreMoving = moving,
                RestoreLowering = lowering,
                RestoreReturning = returning,
                RestoreReturnToLoading = returnToLoading,
                LowerBeforeReturnToLoading = returnToLoading && snapshot.Lift,
                Reason = returnToLoading
                    ? (snapshot.Lift
                        ? "Storage lowering and retraction completed, followed only by an empty-fork lift in place; lower the centered fork before resuming nominal State0 to return to loading."
                        : "Correct storage target, CurrentPos=1, placement lowering and right-fork retraction completed, fork centered and lowered, no return movement started; resume nominal State0 to return to loading.")
                    : lowering
                    ? "Entry ran, AtLoad fell, CurrentPos=1, one transport completed after pickup retraction, right fork extended, Lift=true and target equals currentPos; resume nominal State8 to lower the load."
                    : returning
                    ? "Entry ran, AtLoad fell, CurrentPos=1, target equals currentPos, one transport completed after pickup retraction, right fork extended and Lift=false; resume nominal State9 to retract and return."
                    : moving
                    ? (history.TransportMovementsStarted == 2
                        ? "Two transports completed after pickup retraction without right-fork arrival or unloading; fork centered, raised and stationary at loading target 55, CurrentPos=1; keep Lift=true, set target to currentPos and resume nominal State6."
                        : "Entry ran, AtLoad fell, fork centered, Lift=true, CurrentPos=0 or 1; pickup retraction observed with no transport start; resume State5 when unassigned, otherwise set target to currentPos and resume State6.")
                    : storage
                    ? "Entry ran, AtLoad fell, CurrentPos=1, one transport completed after pickup retraction and target differs from currentPos; retrieve the load as needed, move to currentPos and resume State7."
                    : unloading
                    ? (!snapshot.Lift
                        ? "Pickup retraction observed, fork centered and lowered, CurrentPos=1 equals target, target movement ended and right fork was never at its destination; lift in place, then resume nominal State7."
                        : "Entry ran, AtLoad fell, fork centered, Lift=true, CurrentPos=1, target equals currentPos; exactly one transport started and completed after pickup retraction; resume State7.")
                    : restore
                    ? "Entry conveyor was false in every manipulation log sample; resume nominal from its initial state."
                    : loadFeeding ? "Entry conveyor was true, load conveyor was always false and AtLoad was always true in the log; reverse both conveyors for 50 scans, then resume nominal at State1."
                    : retracting ? "Entry conveyor was true and AtLoad transitioned true to false in the log; AtLeft=true, AtMiddle=false, AtRight=false, Lift=true and CurrentPos=0; resume nominal at State4 to retract."
                    : lifting ? "Entry conveyor was true and AtLoad transitioned true to false in the log; AtLeft=true, AtMiddle=false, AtRight=false, Lift=false and CurrentPos=0; resume nominal at State3 to lift."
                    : loading && snapshot.AtMiddle && !snapshot.Lift && history.AtRightEverTrue
                    ? "Entry ran, AtLoad fell, CurrentPos=0, fork centered and lowered, AtRight was true in the log; retrieve the load from the right, lift and retract, then resume nominal State5 to allocate a storage target."
                    : loading ? "Entry ran, AtLoad fell and CurrentPos=0; empty fork is centered (raised or lowered), or right and lowered; lower or retract as needed, then resume nominal State2."
                    : "No AutomatedWarehouse recovery condition matched."
            };
        }
    }

    public static class AutomatedWarehouseRestoreFeedingRecoveryModule
    {
        public static (string Path, string ClassName) Write(string nominalSourcePath,
            string outputFolder, string manipulationName, AutomatedWarehouseRecoveryDecision decision)
        {
            if (decision == null || !decision.RestoreFeeding)
                throw new InvalidOperationException("RestoreFeeding condition was not satisfied.");
            if (manipulationName == null || !Regex.IsMatch(manipulationName, @"^AutomatedWarehouse_\w+$"))
                throw new ArgumentException("Invalid AutomatedWarehouse manipulation name.", nameof(manipulationName));

            // Use the unmodified nominal constructor and Execute: State1, currentPos=0,
            // targetPosition=55, conveyors/forks/lift off. No manipulated assignment survives.
            string source = File.ReadAllText(nominalSourcePath);
            var declaration = new Regex(@"\bclass\s+AutomatedWarehouse\b");
            var constructor = new Regex(@"\bpublic\s+AutomatedWarehouse\s*\(\s*\)");
            if (declaration.Matches(source).Count != 1 || constructor.Matches(source).Count != 1)
                throw new InvalidOperationException("Expected exactly one nominal AutomatedWarehouse class and constructor.");
            string className = "Recovery_" + manipulationName;
            source = declaration.Replace(source, "class " + className);
            source = constructor.Replace(source, "public " + className + "()");
            Directory.CreateDirectory(outputFolder);
            string path = System.IO.Path.Combine(outputFolder, className + ".cs");
            File.WriteAllText(path, source);
            return (path, className);
        }
    }

    public static class AutomatedWarehouseRestoreLoadingRecoveryModule
    {
        public static (string Path, string ClassName) Write(string nominalSourcePath,
            string outputFolder, string manipulationName, AutomatedWarehouseSnapshot snapshot,
            AutomatedWarehouseRecoveryDecision decision)
        {
            if (snapshot == null) throw new ArgumentNullException(nameof(snapshot));
            if (decision == null || !decision.RestoreLoading)
                throw new InvalidOperationException("RestoreLoading condition was not satisfied.");
            return WriteResume(nominalSourcePath, outputFolder, manipulationName, snapshot, 2,
                prepareLoading: !decision.RetrieveRightForLoading && (snapshot.Lift || snapshot.AtRight),
                retrieveRightForLoading: decision.RetrieveRightForLoading);
        }

        internal static (string Path, string ClassName) WriteResume(string nominalSourcePath,
            string outputFolder, string manipulationName, AutomatedWarehouseSnapshot snapshot, int resumeState,
            bool restoreStorage = false, bool reverseFeeding = false, bool prepareLoading = false,
            bool retrieveRightForLoading = false, bool prepareReturnToLoading = false,
            bool prepareUnloading = false)
        {
            if (snapshot == null) throw new ArgumentNullException(nameof(snapshot));
            if (manipulationName == null || !Regex.IsMatch(manipulationName, @"^AutomatedWarehouse_\w+$"))
                throw new ArgumentException("Invalid AutomatedWarehouse manipulation name.", nameof(manipulationName));

            string source = File.ReadAllText(nominalSourcePath);
            string className = "Recovery_" + manipulationName;
            var declaration = new Regex(@"\bclass\s+AutomatedWarehouse\b");
            var constructor = new Regex(@"public\s+AutomatedWarehouse\s*\(\s*\)\s*\{[^{}]*\}");
            if (declaration.Matches(source).Count != 1 || constructor.Matches(source).Count != 1)
                throw new InvalidOperationException("Expected exactly one nominal AutomatedWarehouse class and constructor.");
            string Bool(bool value) => value ? "true" : "false";
            source = constructor.Replace(source, _ => $@"public {className}()
        {{
            state = State.State{resumeState};
            currentPos = {snapshot.CurrentPos.ToString(CultureInfo.InvariantCulture)};
            targetPosition.Value = {(prepareReturnToLoading ? snapshot.TargetPosition : resumeState == 6 ? snapshot.CurrentPos : resumeState >= 7 && resumeState <= 9 ? snapshot.TargetPosition : 55).ToString(CultureInfo.InvariantCulture)};
            entryConveyorBackward.Value = false;
            lodaConveyorBackward.Value = false;
            entryConveyorForward.Value = {Bool(!reverseFeeding && resumeState == 1 && snapshot.AtLoad)};
            LoadConveyorForward.Value = {Bool(!reverseFeeding && resumeState == 1 && snapshot.AtLoad)};
            forksLeft.Value = {Bool(resumeState == 3)};
            forksRight.Value = {Bool(restoreStorage ? snapshot.ForksRight : resumeState == 8)};
            lift.Value = {Bool(restoreStorage || prepareLoading || prepareReturnToLoading || prepareUnloading ? snapshot.Lift : resumeState == 4 || resumeState == 5 || resumeState == 6 || resumeState == 7 || resumeState == 8)};
            ftMovXZ.CLK({Bool(snapshot.MovingX || snapshot.MovingZ)});
            rtAtLoad.CLK({Bool(!snapshot.AtLoad)});
            rtAtLeft.CLK({Bool(snapshot.AtLeft)});
            ftMovZ.CLK({Bool(snapshot.MovingZ)});
            rtAtMiddle.CLK({Bool(snapshot.AtMiddle)});
            rtAtRight.CLK({Bool(snapshot.AtRight)});
        }}");
            source = declaration.Replace(source, "class " + className);
            if (prepareUnloading)
            {
                var execute = new Regex(@"public\s+override\s+void\s+Execute\s*\(\s*int\s+elapsedMilliseconds\s*\)\s*\{");
                if (execute.Matches(source).Count != 1)
                    throw new InvalidOperationException("Expected exactly one nominal Execute method.");
                source = execute.Replace(source, _ => @"int unloadingPreparationPhase;

        public override void Execute(int elapsedMilliseconds)
        {
            if (unloadingPreparationPhase < 2)
            {
                entryConveyorForward.Value = false;
                LoadConveyorForward.Value = false;
                forksLeft.Value = false;
                forksRight.Value = false;
                lift.Value = true;
                if (unloadingPreparationPhase == 0)
                {
                    if (movingZ.Value) unloadingPreparationPhase = 1;
                }
                else if (atMiddle.Value && !atLeft.Value && !atRight.Value
                    && !movingX.Value && !movingZ.Value)
                {
                    state = State.State7;
                    ftMovXZ.CLK(movingX.Value || movingZ.Value);
                    rtAtLoad.CLK(!atLoad.Value);
                    rtAtLeft.CLK(atLeft.Value);
                    ftMovZ.CLK(movingZ.Value);
                    rtAtMiddle.CLK(atMiddle.Value);
                    rtAtRight.CLK(atRight.Value);
                    unloadingPreparationPhase = 2;
                    MarkRecoveryExecutionComplete();
                }
                return;
            }");
            }
            if (retrieveRightForLoading)
            {
                var execute = new Regex(@"public\s+override\s+void\s+Execute\s*\(\s*int\s+elapsedMilliseconds\s*\)\s*\{");
                if (execute.Matches(source).Count != 1)
                    throw new InvalidOperationException("Expected exactly one nominal Execute method.");
                source = execute.Replace(source, _ => @"int loadingRetrievalPhase;

        public override void Execute(int elapsedMilliseconds)
        {
            if (loadingRetrievalPhase < 4)
            {
                entryConveyorForward.Value = false;
                LoadConveyorForward.Value = false;
                forksLeft.Value = false;
                switch (loadingRetrievalPhase)
                {
                    case 0:
                        lift.Value = false;
                        forksRight.Value = true;
                        if (atRight.Value) loadingRetrievalPhase = 1;
                        break;
                    case 1:
                        forksRight.Value = true;
                        lift.Value = true;
                        if (movingZ.Value) loadingRetrievalPhase = 2;
                        break;
                    case 2:
                        forksRight.Value = true;
                        lift.Value = true;
                        if (!movingZ.Value) loadingRetrievalPhase = 3;
                        break;
                    case 3:
                        lift.Value = true;
                        forksRight.Value = false;
                        if (atMiddle.Value && !atLeft.Value && !atRight.Value
                            && !movingX.Value && !movingZ.Value)
                        {
                            state = State.State5;
                            ftMovXZ.CLK(movingX.Value || movingZ.Value);
                            rtAtLoad.CLK(!atLoad.Value);
                            rtAtLeft.CLK(atLeft.Value);
                            ftMovZ.CLK(movingZ.Value);
                            rtAtMiddle.CLK(atMiddle.Value);
                            rtAtRight.CLK(atRight.Value);
                            loadingRetrievalPhase = 4;
                            MarkRecoveryExecutionComplete();
                        }
                        break;
                }
                return;
            }");
            }
            if (prepareLoading || prepareReturnToLoading)
            {
                var execute = new Regex(@"public\s+override\s+void\s+Execute\s*\(\s*int\s+elapsedMilliseconds\s*\)\s*\{");
                if (execute.Matches(source).Count != 1)
                    throw new InvalidOperationException("Expected exactly one nominal Execute method.");
                source = execute.Replace(source, _ => @"int loadingPreparationPhase = __INITIAL_PHASE__;

        public override void Execute(int elapsedMilliseconds)
        {
            if (loadingPreparationPhase < 2)
            {
                entryConveyorForward.Value = false;
                LoadConveyorForward.Value = false;
                forksLeft.Value = false;
                forksRight.Value = false;
                lift.Value = false;
                if (loadingPreparationPhase == 0)
                {
                    // Observe lowering start before accepting its completion.
                    if (movingZ.Value) loadingPreparationPhase = 1;
                }
                else if (atMiddle.Value && !atLeft.Value && !atRight.Value
                    && !movingX.Value && !movingZ.Value)
                {
                    state = State.State__PREPARED_STATE__;
                    ftMovXZ.CLK(movingX.Value || movingZ.Value);
                    rtAtLoad.CLK(!atLoad.Value);
                    rtAtLeft.CLK(atLeft.Value);
                    ftMovZ.CLK(movingZ.Value);
                    rtAtMiddle.CLK(atMiddle.Value);
                    rtAtRight.CLK(atRight.Value);
                    loadingPreparationPhase = 2;
                    MarkRecoveryExecutionComplete();
                }
                return;
            }".Replace("__INITIAL_PHASE__", snapshot.Lift ? "0" : "1")
                .Replace("__PREPARED_STATE__", prepareReturnToLoading ? "0" : "2"));
            }
            if (restoreStorage)
            {
                var execute = new Regex(@"public\s+override\s+void\s+Execute\s*\(\s*int\s+elapsedMilliseconds\s*\)\s*\{");
                if (execute.Matches(source).Count != 1)
                    throw new InvalidOperationException("Expected exactly one nominal Execute method.");
                source = execute.Replace(source, _ => @"int storageRecoveryPhase;

        public override void Execute(int elapsedMilliseconds)
        {
            if (storageRecoveryPhase < 9)
            {
                entryConveyorForward.Value = false;
                LoadConveyorForward.Value = false;
                forksLeft.Value = false;
                bool moving = movingX.Value || movingZ.Value;
                switch (storageRecoveryPhase)
                {
                    case 0:
                        // Preserve lift and fork commands until an ongoing vertical move ends.
                        if (!moving) storageRecoveryPhase = 1;
                        break;
                    case 1:
                        // Raised: carry the load back. Lowered: retract before repicking.
                        forksRight.Value = false;
                        if (atMiddle.Value)
                            storageRecoveryPhase = lift.Value ? 6 : 2;
                        break;
                    case 2:
                        lift.Value = false;
                        forksRight.Value = true;
                        if (atRight.Value) storageRecoveryPhase = 3;
                        break;
                    case 3:
                        forksRight.Value = true;
                        lift.Value = true;
                        // Require movement start before accepting completion.
                        if (movingZ.Value) storageRecoveryPhase = 4;
                        break;
                    case 4:
                        forksRight.Value = true;
                        lift.Value = true;
                        if (!movingZ.Value) storageRecoveryPhase = 5;
                        break;
                    case 5:
                        forksRight.Value = false;
                        lift.Value = true;
                        if (atMiddle.Value) storageRecoveryPhase = 6;
                        break;
                    case 6:
                        forksRight.Value = false;
                        lift.Value = true;
                        targetPosition.Value = currentPos;
                        storageRecoveryPhase = 7;
                        break;
                    case 7:
                        if (moving) storageRecoveryPhase = 8;
                        break;
                    case 8:
                        if (!moving)
                        {
                            state = State.State7;
                            ftMovXZ.CLK(moving);
                            rtAtLoad.CLK(!atLoad.Value);
                            rtAtLeft.CLK(atLeft.Value);
                            ftMovZ.CLK(movingZ.Value);
                            rtAtMiddle.CLK(atMiddle.Value);
                            rtAtRight.CLK(atRight.Value);
                            storageRecoveryPhase = 9;
                            MarkRecoveryExecutionComplete();
                        }
                        break;
                }
                return;
            }");
            }
            if (reverseFeeding)
            {
                source = source.Replace("public " + className + "()", @"int feedingReverseScans;

        public " + className + "()");
                var execute = new Regex(@"public\s+override\s+void\s+Execute\s*\(\s*int\s+elapsedMilliseconds\s*\)\s*\{");
                if (execute.Matches(source).Count != 1)
                    throw new InvalidOperationException("Expected exactly one nominal Execute method.");
                source = execute.Replace(source, _ => @"public override void Execute(int elapsedMilliseconds)
        {
            if (feedingReverseScans < __REVERSE_SCANS__)
            {
                entryConveyorForward.Value = false;
                LoadConveyorForward.Value = false;
                entryConveyorBackward.Value = true;
                lodaConveyorBackward.Value = true;
                feedingReverseScans++;
                return;
            }
            entryConveyorBackward.Value = false;
            lodaConveyorBackward.Value = false;
            if (feedingReverseScans == __REVERSE_SCANS__)
            {
                entryConveyorForward.Value = false;
                LoadConveyorForward.Value = false;
                state = State.State1;
                ftMovXZ.CLK(movingX.Value || movingZ.Value);
                rtAtLoad.CLK(!atLoad.Value);
                rtAtLeft.CLK(atLeft.Value);
                ftMovZ.CLK(movingZ.Value);
                rtAtMiddle.CLK(atMiddle.Value);
                rtAtRight.CLK(atRight.Value);
                feedingReverseScans++;
                MarkRecoveryExecutionComplete();
                return;
            }".Replace("__REVERSE_SCANS__", AutomatedWarehouseRestoreLoadFeedingRecoveryModule.ReverseScanCount.ToString(CultureInfo.InvariantCulture)));
            }
            if (restoreStorage || reverseFeeding || prepareLoading || retrieveRightForLoading || prepareReturnToLoading || prepareUnloading)
            {
                var classBody = new Regex(@"(class\s+" + Regex.Escape(className) + @"\s*:\s*Controller)\s*\{");
                if (classBody.Matches(source).Count != 1)
                    throw new InvalidOperationException("Expected exactly one generated controller declaration.");
                source = classBody.Replace(source, match => match.Groups[1].Value + @", IAutomatedWarehouseTimedRecovery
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

    public static class AutomatedWarehouseRestoreLiftingRecoveryModule
    {
        public static (string Path, string ClassName) Write(string nominalSourcePath,
            string outputFolder, string manipulationName, AutomatedWarehouseSnapshot snapshot,
            AutomatedWarehouseRecoveryDecision decision)
        {
            if (decision == null || !decision.RestoreLifting)
                throw new InvalidOperationException("RestoreLifting condition was not satisfied.");
            return AutomatedWarehouseRestoreLoadingRecoveryModule.WriteResume(
                nominalSourcePath, outputFolder, manipulationName, snapshot, 3);
        }
    }

    public static class AutomatedWarehouseRestoreRetractingRecoveryModule
    {
        public static (string Path, string ClassName) Write(string nominalSourcePath,
            string outputFolder, string manipulationName, AutomatedWarehouseSnapshot snapshot,
            AutomatedWarehouseRecoveryDecision decision)
        {
            if (decision == null || !decision.RestoreRetracting)
                throw new InvalidOperationException("RestoreRetracting condition was not satisfied.");
            return AutomatedWarehouseRestoreLoadingRecoveryModule.WriteResume(
                nominalSourcePath, outputFolder, manipulationName, snapshot, 4);
        }
    }

    public static class AutomatedWarehouseRestoreLoadFeedingRecoveryModule
    {
        public const int ReverseScanCount = 50;
        public static (string Path, string ClassName) Write(string nominalSourcePath,
            string outputFolder, string manipulationName, AutomatedWarehouseSnapshot snapshot,
            AutomatedWarehouseRecoveryDecision decision)
        {
            if (decision == null || !decision.RestoreLoadFeeding)
                throw new InvalidOperationException("RestoreLoadFeeding condition was not satisfied.");
            return AutomatedWarehouseRestoreLoadingRecoveryModule.WriteResume(
                nominalSourcePath, outputFolder, manipulationName, snapshot, 1, reverseFeeding: true);
        }
    }

    public static class AutomatedWarehouseRestoreUnloadingRecoveryModule
    {
        public static (string Path, string ClassName) Write(string nominalSourcePath,
            string outputFolder, string manipulationName, AutomatedWarehouseSnapshot snapshot,
            AutomatedWarehouseRecoveryDecision decision)
        {
            if (decision == null || !decision.RestoreUnloading)
                throw new InvalidOperationException("RestoreUnloading condition was not satisfied.");
            return AutomatedWarehouseRestoreLoadingRecoveryModule.WriteResume(
                nominalSourcePath, outputFolder, manipulationName, snapshot, 7,
                prepareUnloading: decision.LiftBeforeUnloading);
        }
    }

    public static class AutomatedWarehouseRestoreStorageRecoveryModule
    {
        public static (string Path, string ClassName) Write(string nominalSourcePath,
            string outputFolder, string manipulationName, AutomatedWarehouseSnapshot snapshot,
            AutomatedWarehouseRecoveryDecision decision)
        {
            if (decision == null || !decision.RestoreStorage)
                throw new InvalidOperationException("RestoreStorage condition was not satisfied.");
            return AutomatedWarehouseRestoreLoadingRecoveryModule.WriteResume(
                nominalSourcePath, outputFolder, manipulationName, snapshot, 7, true);
        }
    }

    public static class AutomatedWarehouseRestoreMovingRecoveryModule
    {
        public static (string Path, string ClassName) Write(string nominalSourcePath,
            string outputFolder, string manipulationName, AutomatedWarehouseSnapshot snapshot,
            AutomatedWarehouseRecoveryDecision decision)
        {
            if (decision == null || !decision.RestoreMoving)
                throw new InvalidOperationException("RestoreMoving condition was not satisfied.");
            if (snapshot == null) throw new ArgumentNullException(nameof(snapshot));
            return AutomatedWarehouseRestoreLoadingRecoveryModule.WriteResume(
                nominalSourcePath, outputFolder, manipulationName, snapshot, snapshot.CurrentPos == 0 ? 5 : 6);
        }
    }

    public static class AutomatedWarehouseRestoreLoweringRecoveryModule
    {
        public static (string Path, string ClassName) Write(string nominalSourcePath,
            string outputFolder, string manipulationName, AutomatedWarehouseSnapshot snapshot,
            AutomatedWarehouseRecoveryDecision decision)
        {
            if (decision == null || !decision.RestoreLowering)
                throw new InvalidOperationException("RestoreLowering condition was not satisfied.");
            return AutomatedWarehouseRestoreLoadingRecoveryModule.WriteResume(
                nominalSourcePath, outputFolder, manipulationName, snapshot, 8);
        }
    }

    public static class AutomatedWarehouseRestoreReturningRecoveryModule
    {
        public static (string Path, string ClassName) Write(string nominalSourcePath,
            string outputFolder, string manipulationName, AutomatedWarehouseSnapshot snapshot,
            AutomatedWarehouseRecoveryDecision decision)
        {
            if (decision == null || !decision.RestoreReturning)
                throw new InvalidOperationException("RestoreReturning condition was not satisfied.");
            return AutomatedWarehouseRestoreLoadingRecoveryModule.WriteResume(
                nominalSourcePath, outputFolder, manipulationName, snapshot, 9);
        }
    }

    public static class AutomatedWarehouseRestoreReturnToLoadingRecoveryModule
    {
        public static (string Path, string ClassName) Write(string nominalSourcePath,
            string outputFolder, string manipulationName, AutomatedWarehouseSnapshot snapshot,
            AutomatedWarehouseRecoveryDecision decision)
        {
            if (decision == null || !decision.RestoreReturnToLoading)
                throw new InvalidOperationException("RestoreReturnToLoading condition was not satisfied.");
            return AutomatedWarehouseRestoreLoadingRecoveryModule.WriteResume(
                nominalSourcePath, outputFolder, manipulationName, snapshot, 0,
                prepareReturnToLoading: decision.LowerBeforeReturnToLoading);
        }
    }


    public sealed class AutomatedWarehouseRecoverySceneModule : IRecoverySceneModule
    {
        public string SceneName => "AutomatedWarehouse";
        public bool RequiresManipulationLog => true;

        public RecoveryObservation Capture(Controller manipulated, string logPath) => new RecoveryObservation
        {
            History = AutomatedWarehouseRecoveryStateDecider.ReadFeedingHistory(logPath),
            Snapshot = AutomatedWarehouseSnapshot.Read(manipulated)
        };

        public RecoverySelection Identify(RecoveryObservation observation)
        {
            var decision = AutomatedWarehouseRecoveryStateDecider.Decide(
                (AutomatedWarehouseFeedingHistory)observation.History, (AutomatedWarehouseSnapshot)observation.Snapshot);
            string module = decision.RestoreReturnToLoading ? "RestoreReturnToLoading"
                : decision.RestoreLowering ? "RestoreLowering"
                : decision.RestoreReturning ? "RestoreReturning"
                : decision.RestoreMoving ? "RestoreMoving"
                : decision.RestoreStorage ? "RestoreStorage"
                : decision.RestoreUnloading ? "RestoreUnloading"
                : decision.RestoreLoadFeeding ? "RestoreLoadFeeding"
                : decision.RestoreRetracting ? "RestoreRetracting"
                : decision.RestoreLifting ? "RestoreLifting"
                : decision.RestoreLoading ? "RestoreLoading"
                : decision.RestoreFeeding ? "RestoreFeeding" : "no state match";
            return new RecoverySelection
            {
                Matched = decision.StateIdentificationSatisfied, Module = module, Decision = decision,
                HasRecoveryOperations = decision.RestoreLoadFeeding || decision.RestoreStorage
                    || (module == "RestoreUnloading" && decision.LiftBeforeUnloading)
                    || (module == "RestoreReturnToLoading" && decision.LowerBeforeReturnToLoading)
                    || (module == "RestoreLoading"
                        && (decision.RetrieveRightForLoading || ((AutomatedWarehouseSnapshot)observation.Snapshot).Lift
                            || ((AutomatedWarehouseSnapshot)observation.Snapshot).AtRight)),
                Conditions = RecoveryConditions.Serialize(observation, module)
            };
        }

        public RecoveryScript Generate(string nominalPath, string outputFolder, string manipulationName,
            RecoveryObservation observation, RecoverySelection selection)
        {
            var snapshot = (AutomatedWarehouseSnapshot)observation.Snapshot;
            var decision = (AutomatedWarehouseRecoveryDecision)selection.Decision;
            var script = selection.Module switch
            {
                "RestoreReturnToLoading" => AutomatedWarehouseRestoreReturnToLoadingRecoveryModule.Write(nominalPath, outputFolder, manipulationName, snapshot, decision),
                "RestoreLowering" => AutomatedWarehouseRestoreLoweringRecoveryModule.Write(nominalPath, outputFolder, manipulationName, snapshot, decision),
                "RestoreReturning" => AutomatedWarehouseRestoreReturningRecoveryModule.Write(nominalPath, outputFolder, manipulationName, snapshot, decision),
                "RestoreMoving" => AutomatedWarehouseRestoreMovingRecoveryModule.Write(nominalPath, outputFolder, manipulationName, snapshot, decision),
                "RestoreStorage" => AutomatedWarehouseRestoreStorageRecoveryModule.Write(nominalPath, outputFolder, manipulationName, snapshot, decision),
                "RestoreUnloading" => AutomatedWarehouseRestoreUnloadingRecoveryModule.Write(nominalPath, outputFolder, manipulationName, snapshot, decision),
                "RestoreLoadFeeding" => AutomatedWarehouseRestoreLoadFeedingRecoveryModule.Write(nominalPath, outputFolder, manipulationName, snapshot, decision),
                "RestoreRetracting" => AutomatedWarehouseRestoreRetractingRecoveryModule.Write(nominalPath, outputFolder, manipulationName, snapshot, decision),
                "RestoreLifting" => AutomatedWarehouseRestoreLiftingRecoveryModule.Write(nominalPath, outputFolder, manipulationName, snapshot, decision),
                "RestoreLoading" => AutomatedWarehouseRestoreLoadingRecoveryModule.Write(nominalPath, outputFolder, manipulationName, snapshot, decision),
                "RestoreFeeding" => AutomatedWarehouseRestoreFeedingRecoveryModule.Write(nominalPath, outputFolder, manipulationName, decision),
                _ => throw new InvalidOperationException("No AutomatedWarehouse recovery module selected.")
            };
            return new RecoveryScript(script.Path, script.ClassName);
        }
    }

}
