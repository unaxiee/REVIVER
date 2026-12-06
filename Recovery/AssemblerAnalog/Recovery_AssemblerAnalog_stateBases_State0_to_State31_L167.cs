//-----------------------------------------------------------------------------
// FACTORY I/O (SDK)
//
// Copyright (C) Real Games. All rights reserved.
//-----------------------------------------------------------------------------

using EngineIO;

namespace Controllers
{
    public class Recovery_AssemblerAnalog_stateBases_State0_to_State31_L167 : Controller, System.IDisposable, IRecoveryExecutionTiming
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

        public Recovery_AssemblerAnalog_stateBases_State0_to_State31_L167()
        {
            lidResumeState = State.State3;
            baseResumeState = State.State0;
            counter.Value = 2;
            grab.Value = false;
            setX.Value = 1.1f;
            setZ.Value = 0f;
            lidsConveyor1.Value = lidsConveyor2.Value = false;
            lidRecovery = new AssemblerAnalogLidRecoverySequence(false, true, AssemblerAnalogGrabMode.Reverse);
            lidReady = false;
            basesConveyor1.Value = basesConveyor2.Value = false;
            baseRecovery = null;
            baseReady = false;
            recoveryComplete = lidReady && baseReady;
            if (recoveryComplete)
            {
                InitializeLidNominal();
                InitializeBaseNominal();
            }
        }

        IAssemblerAnalogRecoveryBranch lidRecovery;
        IAssemblerAnalogRecoveryBranch baseRecovery;
        bool lidReady, baseReady, recoveryComplete;
        State lidResumeState, baseResumeState;
        public long? RecoveryStartTimestamp { get; private set; }
        public long? RecoveryEndTimestamp { get; private set; }
        public void StartRecoveryExecutionAfterDeployment()
        {
            if (!RecoveryStartTimestamp.HasValue)
                RecoveryStartTimestamp = System.Diagnostics.Stopwatch.GetTimestamp();
        }

        public void Dispose()
        {
            lidRecovery?.Dispose();
            baseRecovery?.Dispose();
        }

        void InitializeLidNominal()
        {
            stateLids = lidResumeState;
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
                    if (baseRecovery == null) baseRecovery = new AssemblerAnalogRetrieveOne();
                    baseRecovery.Execute(elapsedMilliseconds);
                    if (!baseRecovery.Complete) return;
                    baseReady = true;
                }
                InitializeLidNominal();
                InitializeBaseNominal();
                recoveryComplete = true;
                RecoveryEndTimestamp = System.Diagnostics.Stopwatch.GetTimestamp();
                return; // Resume both nominal state machines together on the next scan.
            }
            ExecuteNominalLids(elapsedMilliseconds);
            ExecuteNominalBases(elapsedMilliseconds);
        }

        void ExecuteNominalLids(int elapsedMilliseconds)
        {
            rtLidAtPlace.CLK(lidAtPlace.Value);

            if (stateLids == State.State0)
            {
                lidsConveyor1.Value = true;
                stopBlade1.Value = true;

                setX.Value = 1.1f;

                if ((rtLidAtPlace.Q || lidAtPlace.Value) && System.Math.Abs(positionX.Value - 1.1f) <= 0.05f)
                    stateLids = State.State1;
            }
            else if (stateLids == State.State1)
            {
                lidsConveyor1.Value = false;
                setZ.Value = 9;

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
                setZ.Value = 0;
                setX.Value = 8.85f;

                if (positionX.Value > 8.84f && baseAtPlace.Value && stateBases == State.State1)
                {
                    watchDogTimer.PT = 3000;
                    watchDogTimer.IN = true;

                    stateLids = State.State4;
                }
            }
            else if (stateLids == State.State4)
            {
                setZ.Value = 10;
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
                setZ.Value = 0;
                setX.Value = 0;
                grab.Value = false;

                if (stateBases != State.State0)
                    stateBases = State.State2;

                if (positionX.Value < 0.1f && positionZ.Value < 0.1f)
                    stateLids = State.State0;
            }

            
        }

        void ExecuteNominalBases(int elapsedMilliseconds)
        {//Bases
            rtBaseAtPlace.CLK(baseAtPlace.Value);
            ftPartLeaving.CLK(partLeaving.Value);

            if (stateBases == State.State0)
            {
                basesConveyor1.Value = true;
                basesConveyor2.Value = false;
                stopBlade2.Value = true;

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

                basesConveyor1.Value = true;
                basesConveyor2.Value = true;

                if (ftPartLeaving.Q)
                    stateBases = State.State0;
            }
        
        }
    }
}
