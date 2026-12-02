//-----------------------------------------------------------------------------
// FACTORY I/O (SDK)
//
// Copyright (C) Real Games. All rights reserved.
//-----------------------------------------------------------------------------

using EngineIO;

namespace Controllers
{
    public class Recovery_SortingStation_Compound_K10_3b1bc970e95b : Controller, ISortingStationTimedRecovery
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

        MemoryBit entryConveyorForward = MemoryMap.Instance.GetBit("Belt Conveyor (4m) 1 (+)", MemoryType.Output);
        MemoryBit entryConveyorBackward = MemoryMap.Instance.GetBit("Belt Conveyor (4m) 1 (-)", MemoryType.Output);
        MemoryBit sorter1Turn = MemoryMap.Instance.GetBit("Sorter 1 turn", MemoryType.Output);
        MemoryBit sorter1Belt = MemoryMap.Instance.GetBit("Sorter 1 belt", MemoryType.Output);
        MemoryBit sorter2Turn = MemoryMap.Instance.GetBit("Sorter 2 turn", MemoryType.Output);
        MemoryBit sorter2Belt = MemoryMap.Instance.GetBit("Sorter 2 belt", MemoryType.Output);
        MemoryBit sorter3Turn = MemoryMap.Instance.GetBit("Sorter 3 turn", MemoryType.Output);
        MemoryBit sorter3Belt = MemoryMap.Instance.GetBit("Sorter 3 belt", MemoryType.Output);
        MemoryBit exitConveyorForward = MemoryMap.Instance.GetBit("Belt Conveyor (4m) 2 (+)", MemoryType.Output);
        MemoryBit exitConveyorBackward = MemoryMap.Instance.GetBit("Belt Conveyor (4m) 2 (-)", MemoryType.Output);

        MemoryInt visionSensor = MemoryMap.Instance.GetInt("Vision sensor", MemoryType.Input);
        MemoryBit atExit = MemoryMap.Instance.GetBit("At exit", MemoryType.Input);

        FTRIG ftAtExit = new FTRIG();

        State feederState = State.State0;
        State sorterState = State.State0;

        public Recovery_SortingStation_Compound_K10_3b1bc970e95b()
        {
            feederState = State.State0;
            sorterState = State.State0;
            sorter1Belt.Value = false;
            sorter1Turn.Value = false;
            sorter2Belt.Value = false;
            sorter2Turn.Value = false;
            sorter3Belt.Value = false;
            sorter3Turn.Value = false;
            exitConveyorForward.Value = false;
            exitConveyorBackward.Value = false;
            ftAtExit.CLK(false);
            entryConveyorBackward.Value = false;
            entryConveyorForward.Value = false;
        }

        int redetectedExitCount;
        bool retrievingForRedetection = true;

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
            }
            ftAtExit.CLK(!atExit.Value);

            //Feeder
            if (feederState == State.State0)
            {
                entryConveyorForward.Value = true;

                if (visionSensor.Value != 0)
                {
                    if (sorterState == State.State0)
                    {
                        //Set sorter state
                        if (visionSensor.Value == 1)
                        {
                            //Blue raw material
                            sorterState = State.State1;
                        }
                        else if (visionSensor.Value == 4)
                        {
                            //Green raw material
                            sorterState = State.State2;
                        }
                        else
                        {
                            //Other
                            sorterState = State.State3;
                        }

                        feederState = State.State1;
                    }
                    else
                    {
                        entryConveyorForward.Value = false;
                    }
                }
            }
            else if (feederState == State.State1)
            {
                entryConveyorForward.Value = true;

                if (visionSensor.Value == 0)
                {
                    feederState = State.State0;
                }
            }

            //Sorters
            if (sorterState == State.State0)
            {
                sorter1Belt.Value = false;
                sorter1Turn.Value = false;
                sorter2Belt.Value = false;
                sorter2Turn.Value = false;
                sorter3Belt.Value = false;
                sorter3Turn.Value = false;
                exitConveyorForward.Value = false;
            }
            else if (sorterState == State.State1) //First sorter
            {
                exitConveyorForward.Value = true;

                sorter1Belt.Value = true;
                sorter1Turn.Value = true;
                sorter2Belt.Value = false;
                sorter2Turn.Value = false;
                sorter3Belt.Value = false;
                sorter3Turn.Value = false;

                if (ftAtExit.Q && (redetectedExitCount >= 2 || ++redetectedExitCount >= 2))
                {
                    sorterState = State.State0;
                    MarkRecoveryExecutionComplete();
                }
            }
            else if (sorterState == State.State2) //Second sorter
            {
                exitConveyorForward.Value = true;

                sorter1Belt.Value = false;
                sorter1Turn.Value = false;
                sorter2Belt.Value = true;
                sorter2Turn.Value = true;
                sorter3Belt.Value = false;
                sorter3Turn.Value = false;

                if (ftAtExit.Q && (redetectedExitCount >= 2 || ++redetectedExitCount >= 2))
                {
                    sorterState = State.State0;
                    MarkRecoveryExecutionComplete();
                }
            }
            else if (sorterState == State.State3) //Third sorter
            {
                exitConveyorForward.Value = true;

                sorter1Belt.Value = false;
                sorter1Turn.Value = false;
                sorter2Belt.Value = false;
                sorter2Turn.Value = false;
                sorter3Belt.Value = true;
                sorter3Turn.Value = true;

                if (ftAtExit.Q && (redetectedExitCount >= 2 || ++redetectedExitCount >= 2))
                {
                    sorterState = State.State0;
                    MarkRecoveryExecutionComplete();
                }
            }
        }
    }
}
