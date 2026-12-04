//-----------------------------------------------------------------------------
// FACTORY I/O (SDK)
//
// Copyright (C) Real Games. All rights reserved.
//-----------------------------------------------------------------------------

using EngineIO;

namespace Controllers
{
    public class Recovery_AutomatedWarehouse_state_State6_to_State0_L101 : Controller, IAutomatedWarehouseTimedRecovery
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

        MemoryBit entryConveyorForward = MemoryMap.Instance.GetBit("Roller Conveyor (2m) 1 (+)", MemoryType.Output);
        MemoryBit entryConveyorBackward = MemoryMap.Instance.GetBit("Roller Conveyor (2m) 1 (-)", MemoryType.Output);
        MemoryBit LoadConveyorForward = MemoryMap.Instance.GetBit("Loading Conveyor 2 (+)", MemoryType.Output);
        MemoryBit lodaConveyorBackward = MemoryMap.Instance.GetBit("Loading Conveyor 2 (-)", MemoryType.Output);
        MemoryInt targetPosition = MemoryMap.Instance.GetInt("Target Position", MemoryType.Output);
        MemoryBit forksLeft = MemoryMap.Instance.GetBit("Forks Left", MemoryType.Output);
        MemoryBit lift = MemoryMap.Instance.GetBit("Lift", MemoryType.Output);
        MemoryBit forksRight = MemoryMap.Instance.GetBit("Forks Right", MemoryType.Output);

        MemoryBit movingX = MemoryMap.Instance.GetBit("Moving X", MemoryType.Input);
        MemoryBit movingZ = MemoryMap.Instance.GetBit("Moving Z", MemoryType.Input);
        MemoryBit atLoad = MemoryMap.Instance.GetBit("At Load", MemoryType.Input);
        MemoryBit atLeft = MemoryMap.Instance.GetBit("At Left", MemoryType.Input);
        MemoryBit atMiddle = MemoryMap.Instance.GetBit("At Middle", MemoryType.Input);
        MemoryBit atRight = MemoryMap.Instance.GetBit("At Right", MemoryType.Input);

        FTRIG ftMovXZ = new FTRIG();
        RTRIG rtAtLoad = new RTRIG();
        RTRIG rtAtLeft = new RTRIG();
        FTRIG ftMovZ = new FTRIG();
        RTRIG rtAtMiddle = new RTRIG();
        RTRIG rtAtRight = new RTRIG();

        int currentPos = 0;

        State state = State.State0;

        public Recovery_AutomatedWarehouse_state_State6_to_State0_L101()
        {
            state = State.State7;
            currentPos = 1;
            targetPosition.Value = 55;
            entryConveyorBackward.Value = false;
            lodaConveyorBackward.Value = false;
            entryConveyorForward.Value = false;
            LoadConveyorForward.Value = false;
            forksLeft.Value = false;
            forksRight.Value = false;
            lift.Value = true;
            ftMovXZ.CLK(false);
            rtAtLoad.CLK(false);
            rtAtLeft.CLK(false);
            ftMovZ.CLK(false);
            rtAtMiddle.CLK(true);
            rtAtRight.CLK(false);
        }

        int storageRecoveryPhase;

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
            }
            ftMovXZ.CLK(movingX.Value || movingZ.Value);
            rtAtLoad.CLK(!atLoad.Value);
            rtAtLeft.CLK(atLeft.Value);
            ftMovZ.CLK(movingZ.Value);
            rtAtMiddle.CLK(atMiddle.Value);
            rtAtRight.CLK(atRight.Value);

            if (state == State.State0)
            {
                targetPosition.Value = 55;

                if (ftMovXZ.Q)
                    state = State.State1;
            }
            else if (state == State.State1)
            {
                //Waiting for load...

                if (!atLoad.Value)
                    state = State.State2;
            }
            else if (state == State.State2)
            {
                forksLeft.Value = true;

                if (rtAtLeft.Q)
                    state = State.State3;
            }
            else if (state == State.State3)
            {
                lift.Value = true;

                if (ftMovZ.Q)
                    state = State.State4;
            }
            else if (state == State.State4)
            {
                forksLeft.Value = false;

                if (rtAtMiddle.Q)
                    state = State.State5;
            }
            else if (state == State.State5)
            {
                targetPosition.Value = ++currentPos;

                state = State.State6;
            }
            else if (state == State.State6)
            {
                //Moving to destination...

                if (ftMovXZ.Q)
                    state = State.State7;
            }
            else if (state == State.State7)
            {
                forksRight.Value = true;

                if (rtAtRight.Q)
                    state = State.State8;
            }
            else if (state == State.State8)
            {
                lift.Value = false;

                if (ftMovZ.Q)
                    state = State.State9;
            }
            else if (state == State.State9)
            {
                forksRight.Value = false;

                if (rtAtMiddle.Q)
                    state = State.State0;
            }

            entryConveyorForward.Value = LoadConveyorForward.Value = atLoad.Value;
        }
    }
}
