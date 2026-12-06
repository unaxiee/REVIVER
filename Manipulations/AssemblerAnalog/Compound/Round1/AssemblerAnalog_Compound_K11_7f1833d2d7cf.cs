//-----------------------------------------------------------------------------
// FACTORY I/O (SDK)
//
// Copyright (C) Real Games. All rights reserved.
//-----------------------------------------------------------------------------

using EngineIO;

namespace Controllers
{
    public class AssemblerAnalog_Compound_K11_7f1833d2d7cf : Controller
    {
        MemoryBit lidsConveyor1 = MemoryMap.Instance.GetBit("Belt Conveyor (2m) 1 (+)", MemoryType.Output);
        MemoryBit lidsConveyor2 = MemoryMap.Instance.GetBit("Belt Conveyor (2m) 2 (+)", MemoryType.Output);
        MemoryBit stopBlade1 = MemoryMap.Instance.GetBit("Stop blade 1", MemoryType.Output);

        MemoryBit basesConveyor1 = MemoryMap.Instance.GetBit("Belt Conveyor (2m) 0 (+)", MemoryType.Output);
        MemoryBit basesConveyor2 = MemoryMap.Instance.GetBit("Belt Conveyor (6m) 0 (+)", MemoryType.Output);
        MemoryBit stopBlade2 = MemoryMap.Instance.GetBit("Stop blade 2", MemoryType.Output);

        MemoryFloat setX = MemoryMap.Instance.GetFloat("Set X", MemoryType.Output);
        MemoryFloat setZ = MemoryMap.Instance.GetFloat("Set Z", MemoryType.Output);
        MemoryBit grab = MemoryMap.Instance.GetBit("Grab", MemoryType.Output);
        MemoryInt counter = MemoryMap.Instance.GetInt("Counter", MemoryType.Output);

        MemoryBit lidAtPlace = MemoryMap.Instance.GetBit("Lid at place", MemoryType.Input);
        MemoryBit baseAtPlace = MemoryMap.Instance.GetBit("Base at place", MemoryType.Input);
        MemoryBit partLeaving = MemoryMap.Instance.GetBit("Part leaving", MemoryType.Input);
        MemoryBit itemDetected = MemoryMap.Instance.GetBit("Item detected", MemoryType.Input);
        MemoryFloat positionX = MemoryMap.Instance.GetFloat("X", MemoryType.Input);
        MemoryFloat positionZ = MemoryMap.Instance.GetFloat("Z", MemoryType.Input);

        RTRIG rtLidAtPlace = new RTRIG();
        RTRIG rtBaseAtPlace = new RTRIG();
        FTRIG ftPartLeaving = new FTRIG();

        State stateLids = State.State0;
        State stateBases = State.State0;

        TON grabTimer = new TON();
        TON watchDogTimer = new TON();

        public AssemblerAnalog_Compound_K11_7f1833d2d7cf()
        {
            lidsConveyor1.Value = false;
            lidsConveyor2.Value = false;

            stopBlade1.Value = false;
            stopBlade2.Value = false;

            basesConveyor1.Value = true;
            basesConveyor2.Value = true;

            setX.Value = 0;
            setZ.Value = 0;
            grab.Value = false;

            counter.Value = 0;
        }

        public override void Execute(int elapsedMilliseconds)
        {
            rtLidAtPlace.CLK(lidAtPlace.Value);

            if (stateLids == State.State0)
            {
                lidsConveyor1.Value = true;
                stopBlade1.Value = true;

                setX.Value = 6.3f;

                if (rtLidAtPlace.Q)
                    stateLids = State.State1;
            }
            else if (stateLids == State.State1)
            {
                lidsConveyor1.Value = true;
                setZ.Value = 2.6f;

                if (itemDetected.Value)
                {
                    grabTimer.PT = 1000;
                    grabTimer.IN = true;

                    stateLids = State.State2;
                }
            }
            else if (stateLids == State.State2)
            {
                grab.Value = true;

                if (grabTimer.Q)
                {
                    grabTimer.IN = false;

                    stateLids = State.State3;
                }
            }
            else if (stateLids == State.State3)
            {
                setZ.Value = 7.2f;
                setX.Value = 8.85f;

                if (positionX.Value > 8.84f)
                {
                    watchDogTimer.PT = 3000;
                    watchDogTimer.IN = true;

                    stateLids = State.State4;
                }
            }
            else if (stateLids == State.State4)
            {
                setZ.Value = 4.5f;
                stopBlade2.Value = false;

                watchDogTimer.IN = true;

                if (watchDogTimer.Q || positionZ.Value > 8.4f)
                {
                    if (!watchDogTimer.Q)
                        counter.Value++;

                    watchDogTimer.IN = false;

                    stateLids = State.State5;
                }
            }
            else if (stateLids == State.State5)
            {
                setZ.Value = 1.2f;
                setX.Value = 8.1f;
                grab.Value = false;

                if (stateBases != State.State0)
                    stateBases = State.State2;

                if (positionX.Value < 0.1f && positionZ.Value < 0.1f)
                    stateLids = State.State0;
            }

            //Bases
            rtBaseAtPlace.CLK(baseAtPlace.Value);
            ftPartLeaving.CLK(partLeaving.Value);

            if (stateBases == State.State0)
            {
                basesConveyor1.Value = true;
                basesConveyor2.Value = true;
                stopBlade2.Value = false;

                if (rtBaseAtPlace.Q)
                    stateBases = State.State1;
            }
            else if (stateBases == State.State1)
            {
                basesConveyor1.Value = false;
            }
            else if (stateBases == State.State2)
            {
                stopBlade2.Value = false;

                basesConveyor1.Value = false;
                basesConveyor2.Value = false;

                if (ftPartLeaving.Q)
                    stateBases = State.State0;
            }
        }
    }
}
