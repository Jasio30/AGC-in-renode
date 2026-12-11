//
// Block II Apollo Guidance Computer (AGC) Model for Renode
//
// This file is licensed under the MIT License.
//

using System;
using System.Text;
using System.Threading;

using Antmicro.Renode.Core;
using Antmicro.Renode.Logging;
using Antmicro.Renode.Peripherals;
using Antmicro.Renode.Peripherals.Bus;
using Antmicro.Renode.Peripherals.Memory;
using Antmicro.Renode.Peripherals.Miscellaneous;
using Antmicro.Renode.Peripherals.Timers;
using Antmicro.Renode.Time;

using ELFSharp.ELF;

namespace Antmicro.Renode.Peripherals.CPU
{
    public partial class Block2AGC : BaseCPU, IGPIOReceiver
    {
        public Block2AGC(
            IMachine machine,
            string cpuType = "agc-block2",
            AGCChannelBus channelBus = null,
            ulong ramBase = 0x00000,
            ulong romBase = 0x10000)
            : base(0, cpuType, machine, Endianess.LittleEndian, CpuBitness.Bits32)
        {
            this.channelBus = channelBus;
            this.ramBase = ramBase;
            this.romBase = romBase;

            // 1 CPU execution unit = 1 microsecond of virtual time.
            PerformanceInMips = 1;

            if(this.channelBus != null)
            {
                this.channelBus.OnRestartKeyPressed += HandleRestartKeyPressed;
            }

            // Block II AGC scaler clock runs at exactly 3200 Hz (312.5 us period).
            scalerTimer = new LimitTimer(
                machine.ClockSource,
                3200,
                this,
                "scalerTimer",
                limit: 1,
                direction: Direction.Descending,
                enabled: true,
                workMode: WorkMode.Periodic,
                eventEnabled: true);
            scalerTimer.LimitReached += OnScalerTick;

            InitializeRegistersAndState(syncToRam: false);
        }

        public override void Reset()
        {
            base.Reset();

            ClearErasableRam();
            channelBus?.Reset();
            scalerTimer?.Reset();
            InitializeRegistersAndState(syncToRam: true);
        }

        public void OnGPIO(int number, bool value)
        {
            if(value && number >= 1 && number <= NumInterruptTypes)
            {
                RaiseInterrupt(number);
            }
        }

        public void RaiseInterrupt(int interruptNumber)
        {
            if(interruptNumber >= 1 && interruptNumber <= NumInterruptTypes)
            {
                Interlocked.Or(ref pendingInterruptMask, 1 << interruptNumber);
            }
        }

        public override ExecutionResult ExecuteInstructions(ulong numberOfInstructionsToExecute, out ulong numberOfExecutedInstructions)
        {
            numberOfExecutedInstructions = 0;
            if(numberOfInstructionsToExecute == 0)
            {
                return ExecutionResult.Ok;
            }

            if(IsSingleStepMode)
            {
                if(!standby)
                {
                    int mct = StepOneInstruction();
                    totalMctCount += (ulong)mct;
                }
                numberOfExecutedInstructions = 1;
                return ExecutionResult.Ok;
            }

            ulong remaining = numberOfInstructionsToExecute;

            if(deferredUs > 0)
            {
                ulong burn = Math.Min(deferredUs, remaining);
                deferredUs -= burn;
                remaining -= burn;
                numberOfExecutedInstructions += burn;
            }

            while(remaining > 0)
            {
                if(standby)
                {
                    numberOfExecutedInstructions += remaining;
                    remaining = 0;
                    break;
                }

                int mct = StepOneInstruction();
                totalMctCount += (ulong)mct;

                // 1 MCT = 12 / 1,024,000 s = 375 / 32 us = 11.71875 us.
                pendingTime32 += (ulong)(mct * 375);
                ulong usCost = pendingTime32 >> 5;
                pendingTime32 &= 31;

                if(usCost <= remaining)
                {
                    remaining -= usCost;
                    numberOfExecutedInstructions += usCost;
                }
                else
                {
                    deferredUs = usCost - remaining;
                    numberOfExecutedInstructions += remaining;
                    remaining = 0;
                }
            }

            return ExecutionResult.Ok;
        }

        public string DumpRegisters()
        {
            return string.Format(
                "A={0} L={1} Q={2} Z={3} EB={4} FB={5} BB={6} SB={7} INT={8} ISR={9} EXT={10} MCT={11}",
                FormatOctal6(regA),
                FormatOctal6(regL),
                FormatOctal6(regQ),
                FormatOctal4(regZ),
                FormatOctal2((regEB >> 8) & 0x7),
                FormatOctal2((regFB >> 10) & 0x1F),
                FormatOctal5(regBB),
                ((outputChannel7 & 0x40) != 0) ? 1 : 0,
                allowInterrupt ? 1 : 0,
                inIsr ? 1 : 0,
                extraCode ? 1 : 0,
                totalMctCount);
        }

        public override string Architecture => "agc-block2";

        public override ulong ExecutedInstructions => executedInstructions;

        public override RegisterValue PC
        {
            get => RegisterValue.Create((ulong)(regZ & 0x0FFF), 16);
            set => regZ = (ushort)(value.RawValue & 0x0FFF);
        }

        public bool EnableHardwareAlarms { get; set; } = true;

        public bool LogInstructions { get; set; } = false;

        public ulong RestartCount => restartCount;

        public ulong CycleCount => totalMctCount;

        public ushort RegA => regA;

        public ushort RegL => regL;

        public ushort RegQ => regQ;

        public ushort RegEB => (ushort)((regEB >> 8) & 0x7);

        public ushort RegFB => (ushort)((regFB >> 10) & 0x1F);

        public ushort RegZ => (ushort)(regZ & 0x0FFF);

        public ushort RegBB => regBB;

        public int Superbank => ((outputChannel7 & 0x40) != 0) ? 1 : 0;

        public bool AllowInterrupt => allowInterrupt;

        public bool InIsr => inIsr;

        public bool ExtraCode => extraCode;

        public bool Standby => standby;

        private void HandleRestartKeyPressed()
        {
            restartLight = false;
        }

        private void InitializeRegistersAndState(bool syncToRam = true)
        {
            regA = 0;
            regL = 0;
            regQ = 0;
            regEB = 0;
            regFB = 0;
            regZ = 0x0800; // 04000 octal
            regBB = 0;
            nextZ = 0x0800;

            outputChannel7 = 0;
            indexValue = 0;
            extraCode = false;
            allowInterrupt = true;
            inIsr = false;
            substituteInstruction = false;

            pendingInterruptMask = 0;
            downruptCountdown = 1; // Trigger initial DOWNRUPT on startup
            downlinkPairMask = 0;

            nightWatchman = false;
            nightWatchmanTripped = false;
            ruptLock = false;
            noRupt = false;
            tcTrap = false;
            noTc = false;
            parityFail = false;

            warningFilter = 0;
            generatedWarning = false;
            restartLight = true; // Initial power-on GOJAM lights RESTART until RSET or Ch11 bit 10
            standby = false;
            sbyPressed = false;
            sbyStillPressed = false;

            tookBzf = false;
            tookBzmf = false;
            trap31A = false;
            trap31B = false;
            trap32 = false;
            radarGateCounter = 0;

            dskyTimerTicks = 0;
            dskyFlashPhase = 0;
            lastChannel163 = 0;

            executedInstructions = 0;
            totalMctCount = 0;
            pendingTime32 = 0;
            deferredUs = 0;
            restartCount = 0;

            if(syncToRam)
            {
                SyncCentralRegistersToRam();
            }
        }

        private void OnScalerTick()
        {
            if(channelBus == null)
            {
                return;
            }

            // Release standby hold tracking when PRO (Ch 032 bit 14, 020000 octal) goes HIGH
            ushort ch32 = channelBus.ReadChannel(0x1A); // 032 octal
            if((ch32 & 0x2000) != 0)
            {
                sbyPressed = false;
                sbyStillPressed = false;
            }

            // Advance 14-bit SCALER1 (Ch 004) and SCALER2 (Ch 003)
            ushort scaler1 = (ushort)(channelBus.ReadChannel(0x04) + 1);
            if(scaler1 == 0x4000)
            {
                scaler1 = 0;
                ushort scaler2 = (ushort)((channelBus.ReadChannel(0x03) + 1) & 0x3FFF);
                channelBus.WriteInternalChannel(0x03, scaler2);
            }
            channelBus.WriteInternalChannel(0x04, scaler1);

            // DOWNRUPT timer (64 ticks = 20 ms)
            if(downruptCountdown > 0)
            {
                downruptCountdown--;
                if(downruptCountdown == 0)
                {
                    RaiseInterrupt(8); // DOWNRUPT
                }
            }

            bool triggeredAlarm = false;
            string alarmReason = null;
            ushort ch13 = channelBus.ReadChannel(0x0B); // 013 octal
            ushort ch77 = channelBus.ReadChannel(0x3F); // 077 octal

            if((scaler1 & 0x0FFF) == 0x0800) // 04000 octal
            {
                if(!standby)
                {
                    nightWatchman = true;
                }

                if(sbyPressed && (((ch13 & 0x0400) != 0) || standby)) // Ch 13 bit 11 (002000 octal)
                {
                    if(!standby)
                    {
                        standby = true;
                        sbyStillPressed = true;
                        triggeredAlarm = true;
                        alarmReason = "Standby";
                    }
                    else if(!sbyStillPressed)
                    {
                        standby = false;
                    }
                }
            }
            else if((scaler1 & 0x0FFF) == 0x0000)
            {
                if((ch32 & 0x2000) == 0)
                {
                    sbyPressed = true;
                }

                if(!standby && nightWatchman)
                {
                    triggeredAlarm = true;
                    alarmReason = "NightWatchman";
                    ch77 |= Ch77NightWatchman;
                    channelBus.WriteInternalChannel(0x3F, ch77);
                    nightWatchmanTripped = true;
                }
                else
                {
                    nightWatchmanTripped = false;
                }
            }
            else if((scaler1 & 0x0007) == 0)
            {
                if(((scaler1 & 0x01FF) == 0x0100) && (generatedWarning || ((ch13 & 0x0200) != 0)))
                {
                    generatedWarning = false;
                    warningFilter += WarningFilterIncrement;
                    if(warningFilter > WarningFilterMax)
                    {
                        warningFilter = WarningFilterMax;
                    }
                }
                else
                {
                    warningFilter = (warningFilter >= WarningFilterDecrement) ? (warningFilter - WarningFilterDecrement) : 0;
                }
            }

            if(!standby)
            {
                if((scaler1 & 0x01FF) == 0x0100) // 0400 octal (160 ms)
                {
                    ruptLock = true;
                    noRupt = true;
                }
                else if((ruptLock || noRupt) && ((scaler1 & 0x01FF) == 0x00C0)) // 0300 octal (140 ms)
                {
                    if(EnableHardwareAlarms)
                    {
                        triggeredAlarm = true;
                        alarmReason = ruptLock ? "RuptLock" : "NoRupt";
                        ch77 |= Ch77RuptLock;
                        channelBus.WriteInternalChannel(0x3F, ch77);
                    }
                }

                if((scaler1 & 0x001F) == 0x0010) // 020 octal (5 ms)
                {
                    tcTrap = true;
                    noTc = true;
                }
                else if((tcTrap || noTc) && ((scaler1 & 0x001F) == 0x0000))
                {
                    if(EnableHardwareAlarms)
                    {
                        triggeredAlarm = true;
                        alarmReason = tcTrap ? "TCTrap" : "NoTC";
                        ch77 |= Ch77TcTrap;
                        channelBus.WriteInternalChannel(0x3F, ch77);
                    }
                }

                int stolenMcts = 0;

                // TIME1 & TIME3 (100 Hz = every 10 ms at SCALER1 & 037 == 020)
                if((scaler1 & 0x001F) == 0x0010)
                {
                    stolenMcts++;
                    if(CounterPinc(RegTime1))
                    {
                        stolenMcts++;
                        CounterPinc(RegTime2);
                    }
                    stolenMcts++;
                    if(CounterPinc(RegTime3))
                    {
                        RaiseInterrupt(3); // T3RUPT
                    }
                }

                // TIME5 (100 Hz, 5 ms out of phase)
                if((scaler1 & 0x001F) == 0x0000)
                {
                    stolenMcts++;
                    if(CounterPinc(RegTime5))
                    {
                        RaiseInterrupt(2); // T5RUPT
                    }
                    if((ch13 & 0x0008) != 0) // Radar activity bit 4 (010 octal)
                    {
                        radarGateCounter = (radarGateCounter + 1) & 0xF;
                    }
                }

                // TIME4 (100 Hz, 7.5 ms out of phase)
                if((scaler1 & 0x001F) == 0x0008)
                {
                    stolenMcts++;
                    if(CounterPinc(RegTime4))
                    {
                        RaiseInterrupt(4); // T4RUPT
                    }
                }

                // TIME6 (1600 Hz when Ch 13 bit 15 = 040000 octal is enabled)
                if(((ch13 & 0x4000) != 0) && ((scaler1 & 0x0001) == 0x0001))
                {
                    stolenMcts++;
                    if(CounterDinc(RegTime6))
                    {
                        RaiseInterrupt(1); // T6RUPT
                        CpuWriteIO(0x0B, (ushort)(ch13 & 0x3FFF));
                    }
                }

                // HANDRUPT traps (Ch 031 / Ch 032)
                ushort ch31 = channelBus.ReadChannel(0x19); // 031 octal
                if(trap31A && ((ch31 & 0x003F) != 0x003F))
                {
                    trap31A = false;
                    RaiseInterrupt(10);
                }
                if(trap31B && ((ch31 & 0x0FC0) != 0x0FC0))
                {
                    trap31B = false;
                    RaiseInterrupt(10);
                }
                if(trap32 && ((ch32 & 0x03FF) != 0x03FF))
                {
                    trap32 = false;
                    RaiseInterrupt(10);
                }

                // Radar gate completion
                if(radarGateCounter == 9 && ((scaler1 & 0x001F) == 0x001E))
                {
                    radarGateCounter = 0;
                    channelBus.WriteInternalChannel(0x0B, (ushort)(channelBus.ReadChannel(0x0B) & ~0x0008));
                    RaiseInterrupt(9); // RADARUPT
                }

                if(stolenMcts > 0)
                {
                    pendingTime32 += (ulong)(stolenMcts * 375);
                }
            }

            if((triggeredAlarm || parityFail) && EnableHardwareAlarms)
            {
                string cause = parityFail ? "ParityFail" : (alarmReason ?? "Alarm");
                this.Log(LogLevel.Warning, "Hardware GOJAM ({0}) at Z={1}, CH77={2}", cause, FormatOctal4(regZ), FormatOctal5(channelBus.ReadChannel(0x3F)));
                TriggerGojam();
                channelBus.NotifyHardwareChannel(0x3F, channelBus.ReadChannel(0x3F));
                pendingTime32 += 2 * 375;
            }

            UpdateHardwareDskyChannel();
        }

        private void TriggerGojam()
        {
            regQ = (ushort)(regZ & 0x7FFF);
            regZ = 0x0800; // 04000 octal
            nextZ = 0x0800;
            inIsr = false;
            allowInterrupt = true;
            parityFail = false;

            trap31A = false;
            trap31B = false;
            trap32 = false;
            pendingInterruptMask = 0;

            CpuWriteIO(0x05, 0);
            CpuWriteIO(0x06, 0);
            CpuWriteIO(0x08, 0); // 010
            CpuWriteIO(0x09, 0); // 011
            CpuWriteIO(0x0A, 0); // 012
            CpuWriteIO(0x0B, 0); // 013
            CpuWriteIO(0x0C, 0); // 014

            // Clear UPLINK TOO FAST bit 11 (002000 octal) in Ch 033
            channelBus.SetInputChannelBit(0x1B, 0x0400, true);

            CpuWriteIO(0x1C, 0); // 034
            CpuWriteIO(0x1D, 0); // 035
            downruptCountdown = 0;
            downlinkPairMask = 0;

            indexValue = 0;
            extraCode = false;
            substituteInstruction = false;
            tookBzf = false;
            tookBzmf = false;

            if(!standby)
            {
                restartLight = true;
                generatedWarning = true;
                restartCount++;
            }

            SyncCentralRegistersToRam();
        }

        private void UpdateHardwareDskyChannel()
        {
            ushort ch11 = channelBus.ReadChannel(0x09); // 011 octal
            ushort ch13 = channelBus.ReadChannel(0x0B); // 013 octal
            ushort ch30 = channelBus.ReadChannel(0x18); // 030 octal

            ushort dsky163 = (ushort)(lastChannel163 & ~(DskyKeyRel | DskyVnFlash | DskyOperErr | DskyRestart | DskyStby | DskyAgcWarn | DskyTemp));

            if((ch13 & 0x0200) != 0) // 01000 octal: lamp test
            {
                dsky163 |= DskyRestart | DskyStby;
            }
            if(standby)
            {
                dsky163 |= DskyStby | DskyElOff;
            }
            else
            {
                dsky163 &= unchecked((ushort)~DskyElOff);
            }
            if(restartLight)
            {
                dsky163 |= DskyRestart;
            }
            if(((ch11 & 0x0008) != 0) || ((ch30 & 0x4000) != 0))
            {
                dsky163 |= DskyTemp;
            }
            if((ch11 & DskyKeyRel) != 0)
            {
                dsky163 |= DskyKeyRel;
            }
            if((ch11 & DskyOperErr) != 0)
            {
                dsky163 |= DskyOperErr;
            }
            if(warningFilter > WarningFilterThreshold)
            {
                dsky163 |= DskyAgcWarn;
                channelBus.SetInputChannelBit(0x1B, 0x2000, false); // Ch 033 &= 057777 octal
            }

            // 1.28s flash period (4 phases x 320 ms = 4 x 1024 scaler ticks)
            dskyTimerTicks++;
            if(dskyTimerTicks >= 1024)
            {
                dskyTimerTicks = 0;
                dskyFlashPhase = (dskyFlashPhase + 1) & 3;
            }

            if(!standby && dskyFlashPhase == 0)
            {
                if((ch11 & DskyVnFlash) != 0)
                {
                    dsky163 |= DskyVnFlash;
                }
                dsky163 &= unchecked((ushort)~(DskyKeyRel | DskyOperErr));
            }

            if(dsky163 != lastChannel163)
            {
                lastChannel163 = dsky163;
                channelBus.NotifyHardwareChannel(0x73, dsky163); // 0163 octal
            }
        }

        private static string FormatOctal2(int value) => Convert.ToString(value & 0x3F, 8).PadLeft(2, '0');
        private static string FormatOctal4(int value) => Convert.ToString(value & 0xFFF, 8).PadLeft(4, '0');
        private static string FormatOctal5(int value) => Convert.ToString(value & 0x7FFF, 8).PadLeft(5, '0');
        private static string FormatOctal6(int value) => Convert.ToString(value & 0xFFFF, 8).PadLeft(6, '0');

        private const int NumInterruptTypes = 10;

        // Octal hardware constants (converted to hex for C#)
        private const int RegTime2 = 0x14; // 024
        private const int RegTime1 = 0x15; // 025
        private const int RegTime3 = 0x16; // 026
        private const int RegTime4 = 0x17; // 027
        private const int RegTime5 = 0x18; // 030
        private const int RegTime6 = 0x19; // 031

        private const ushort Ch77ParityFail = 0x0001;     // 000001
        private const ushort Ch77TcTrap = 0x0004;         // 000004
        private const ushort Ch77RuptLock = 0x0008;       // 000010
        private const ushort Ch77NightWatchman = 0x0010;  // 000020

        private const ushort DskyAgcWarn = 0x0001; // 000001
        private const ushort DskyTemp = 0x0008;    // 000010
        private const ushort DskyKeyRel = 0x0010;  // 000020
        private const ushort DskyVnFlash = 0x0020; // 000040
        private const ushort DskyOperErr = 0x0040; // 000100
        private const ushort DskyRestart = 0x0080; // 000200
        private const ushort DskyStby = 0x0100;    // 000400
        private const ushort DskyElOff = 0x0200;   // 001000

        private const uint WarningFilterIncrement = 15000;
        private const uint WarningFilterDecrement = 15;
        private const uint WarningFilterMax = 140000;
        private const uint WarningFilterThreshold = 20000;

        private readonly AGCChannelBus channelBus;
        private readonly ulong ramBase;
        private readonly ulong romBase;
        private readonly LimitTimer scalerTimer;

        private ushort regA;
        private ushort regL;
        private ushort regQ;
        private ushort regEB;
        private ushort regFB;
        private ushort regZ;
        private ushort regBB;
        private ushort nextZ;

        private ushort outputChannel7;
        private ushort indexValue;
        private bool extraCode;
        private bool allowInterrupt;
        private bool inIsr;
        private bool substituteInstruction;

        private int pendingInterruptMask;
        private int downruptCountdown;
        private int downlinkPairMask;

        private bool nightWatchman;
        private bool nightWatchmanTripped;
        private bool ruptLock;
        private bool noRupt;
        private bool tcTrap;
        private bool noTc;
        private bool parityFail;
        private bool checkParity;

        private uint warningFilter;
        private bool generatedWarning;
        private bool restartLight;
        private bool standby;
        private bool sbyPressed;
        private bool sbyStillPressed;

        private bool tookBzf;
        private bool tookBzmf;
        private bool trap31A;
        private bool trap31B;
        private bool trap32;
        private int radarGateCounter;

        private int dskyTimerTicks;
        private int dskyFlashPhase;
        private ushort lastChannel163;

        private ulong executedInstructions;
        private ulong totalMctCount;
        private ulong pendingTime32;
        private ulong deferredUs;
        private ulong restartCount;
    }
}
