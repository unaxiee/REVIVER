//-----------------------------------------------------------------------------
// FACTORY I/O (SDK)
//
// Copyright (C) Real Games. All rights reserved.
//-----------------------------------------------------------------------------

using EngineIO;

namespace Controllers
{
    public class Recovery_SortingStation_sorterState_State0_to_State31_L141 : Controller
    {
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

        public Recovery_SortingStation_sorterState_State0_to_State31_L141()
        {
            feederState = State.State1;
            sorterState = State.State3;
            sorter1Belt.Value = false;
            sorter1Turn.Value = false;
            sorter2Belt.Value = false;
            sorter2Turn.Value = false;
            sorter3Belt.Value = true;
            sorter3Turn.Value = true;
            exitConveyorForward.Value = true;
            exitConveyorBackward.Value = false;
            ftAtExit.CLK(false);
            entryConveyorBackward.Value = false;
            entryConveyorForward.Value = true;
        }

        public override void Execute(int elapsedMilliseconds)
        {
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

                if (ftAtExit.Q)
                    sorterState = State.State0;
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

                if (ftAtExit.Q)
                    sorterState = State.State0;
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

                if (ftAtExit.Q)
                    sorterState = State.State0;
            }
        }
    }
}
