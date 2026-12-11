//
// Block II Apollo Guidance Computer (AGC) Model for Renode
//
// This file is licensed under the MIT License.
//

using System;
using System.Threading;

using Antmicro.Renode.Logging;

namespace Antmicro.Renode.Peripherals.CPU
{
    public partial class Block2AGC
    {
        public string DisassembleAt(ushort address12, bool extended = false)
        {
            MemorySlot slot = ResolveAddress12(address12);
            ushort word = ReadSlotWord15(slot);
            return FormatInstruction(word, extended);
        }

        private int StepOneInstruction()
        {
            ushort currentEB = regEB;
            ushort currentFB = regFB;
            ushort currentBB = regBB;
            int accumulator = regA;
            bool overflow = ValueOverflowed(accumulator) != AgcP0;

            ushort pc = (ushort)(regZ & 0x0FFF);
            MemorySlot pcSlot = ResolveAddress12(pc);
            ushort memWord = ReadSlotWord15(pcSlot);

            ushort instruction;
            if(substituteInstruction)
            {
                instruction = (ushort)(ReadRamWordRaw(0, RegBruptAddr) & 0x7FFF);
            }
            else if(indexValue != 0)
            {
                instruction = OverflowCorrected(AddSP16(SignExtend(indexValue), SignExtend(memWord)));
            }
            else
            {
                instruction = memWord;
            }
            instruction &= 0x7FFF;

            bool sExtraCode = extraCode;
            int extendedOpcode = (instruction >> 9) | (sExtraCode ? 0x40 : 0);

            // Check interrupt trigger conditions (inhibited inside ISR, during INHINT, EXTEND, A overflow, or RELINT/INHINT/EXTEND opcodes)
            if((!inIsr && allowInterrupt && !sExtraCode && !overflow && instruction != 3 && instruction != 4 && instruction != 6)
                || extendedOpcode == 0x47) // 0107 octal (EDRUPT)
            {
                int ruptTaken = TakeLowestPendingInterrupt();
                if(ruptTaken > 0 || extendedOpcode == 0x47)
                {
                    ushort vector = ruptTaken > 0 ? (ushort)(0x0800 + 4 * ruptTaken) : (ushort)0;
                    nextZ = vector;

                    WriteRamWordRaw(0, RegZruptAddr, (ushort)((pc + 1) & 0x0FFF));
                    WriteRamWordRaw(0, RegBruptAddr, instruction);

                    extraCode = false;
                    indexValue = 0;
                    substituteInstruction = false;
                    inIsr = true;

                    regZ = nextZ;
                    SyncCentralRegistersToRam();
                    executedInstructions++;
                    return 2; // ZRUPT + BRUPT save cycles
                }
            }

            indexValue = 0;
            substituteInstruction = false;

            // Z pre-increments to PC + 1 before instruction execution
            ushort prevA = regA;
            ushort prevL = regL;
            ushort prevQ = regQ;
            nextZ = (ushort)((regZ + 1) & 0xFFFF);
            regZ = nextZ;
            WriteRamWordRaw(0, RegZAddr, regZ);

            int quarterIdx = (instruction >> 10) & 0x1F;
            int mct = 1 + (sExtraCode ? ExtracodeTiming[quarterIdx] : InstructionTiming[quarterIdx]);

            ushort addr12 = (ushort)(instruction & 0x0FFF);
            ushort addr10 = (ushort)(instruction & 0x03FF);
            ushort addr9 = (ushort)(instruction & 0x01FF);

            bool keepExtraCode = false;
            bool executedTc = false;
            bool tcTransient = false;
            bool justTookBzf = false;
            bool justTookBzmf = false;

            switch(extendedOpcode)
            {
            case 0x00: // 000-007 TC
            case 0x01:
            case 0x02:
            case 0x03:
            case 0x04:
            case 0x05:
            case 0x06:
            case 0x07:
                if(addr12 == 3) // RELINT
                {
                    allowInterrupt = true;
                    if(tookBzf || tookBzmf)
                    {
                        tcTransient = true;
                    }
                }
                else if(addr12 == 4) // INHINT
                {
                    allowInterrupt = false;
                    if(tookBzf || tookBzmf)
                    {
                        tcTransient = true;
                    }
                }
                else if(addr12 == 6) // EXTEND
                {
                    extraCode = true;
                    keepExtraCode = true;
                }
                else
                {
                    if(addr12 != RegQAddr) // RETURN is TC Q (does not overwrite Q)
                    {
                        WriteReg16(RegQAddr, nextZ);
                    }
                    nextZ = addr12;
                    executedTc = true;
                }
                break;

            case 0x08: // 010-011 CCS
            case 0x09:
            {
                ushort op15;
                int val16 = 0;
                if(addr10 < Reg16Count)
                {
                    val16 = ReadReg16(addr10);
                    op15 = OverflowCorrected(val16);
                    WriteReg16(RegAAddr, Odabs(val16));
                }
                else
                {
                    MemorySlot slot = ResolveAddress12(addr10);
                    op15 = ReadSlotWord15(slot);
                    WriteReg16(RegAAddr, Dabs(op15));
                    WriteSlotWord15(slot, op15);
                }

                if(addr10 < Reg16Count && ValueOverflowed(val16) == AgcP1)
                {
                    // +0 offset (NextZ unchanged)
                }
                else if(addr10 < Reg16Count && ValueOverflowed(val16) == AgcM1)
                {
                    nextZ = (ushort)((nextZ + 2) & 0xFFFF);
                }
                else if(op15 == AgcP0)
                {
                    nextZ = (ushort)((nextZ + 1) & 0xFFFF);
                }
                else if(op15 == AgcM0)
                {
                    nextZ = (ushort)((nextZ + 3) & 0xFFFF);
                }
                else if((op15 & 0x4000) != 0)
                {
                    nextZ = (ushort)((nextZ + 2) & 0xFFFF);
                }
                break;
            }

            case 0x0A: // 012-017 TCF
            case 0x0B:
            case 0x0C:
            case 0x0D:
            case 0x0E:
            case 0x0F:
                nextZ = addr12;
                executedTc = true;
                break;

            case 0x10: // 020-021 DAS
            case 0x11:
            {
                int lsw;
                int msw;
                if(addr10 == RegLAddr) // DDOUBL
                {
                    lsw = AddSP16(regL, regL);
                    msw = AddSP16(accumulator, accumulator);
                    if((lsw & 0xC000) == 0x4000)
                    {
                        msw = AddSP16(msw, AgcP1);
                    }
                    else if((lsw & 0xC000) == 0x8000)
                    {
                        msw = AddSP16(msw, SignExtend(AgcM1));
                    }
                    WriteReg16(RegAAddr, (ushort)(msw & 0xFFFF));
                    WriteReg16(RegLAddr, SignExtend(OverflowCorrected(lsw)));
                    break;
                }

                MemorySlot slot = ResolveAddress12(addr10);
                MemorySlot prevSlot = PreviousSlot(slot);

                lsw = AddSP16(regL, addr10 < Reg16Count ? ReadReg16(addr10) : SignExtend(ReadSlotWord15(slot)));
                msw = AddSP16(accumulator, addr10 < Reg16Count + 1 ? ReadReg16(addr10 - 1) : SignExtend(ReadSlotWord15(prevSlot)));

                if((lsw & 0xC000) == 0x4000)
                {
                    msw = AddSP16(msw, AgcP1);
                }
                else if((lsw & 0xC000) == 0x8000)
                {
                    msw = AddSP16(msw, SignExtend(AgcM1));
                }

                ushort lsw15 = OverflowCorrected(lsw);

                if((msw & 0xC000) == 0x8000)
                {
                    WriteReg16(RegAAddr, SignExtend(AgcM1));
                }
                else if((msw & 0xC000) == 0x4000)
                {
                    WriteReg16(RegAAddr, AgcP1);
                }
                else
                {
                    WriteReg16(RegAAddr, AgcP0);
                }
                WriteReg16(RegLAddr, AgcP0);

                if(addr10 < Reg16Count)
                {
                    WriteReg16(addr10, SignExtend(lsw15));
                }
                else
                {
                    WriteSlotWord15(slot, lsw15);
                }

                if(addr10 < Reg16Count + 1)
                {
                    WriteReg16(addr10 - 1, (ushort)(msw & 0xFFFF));
                }
                else
                {
                    WriteSlotWord15(prevSlot, OverflowCorrected(msw));
                }
                break;
            }

            case 0x12: // 022-023 LXCH
            case 0x13:
                if(addr10 == RegLAddr)
                {
                    break;
                }
                if(addr10 == RegZeroAddr) // ZL
                {
                    WriteReg16(RegLAddr, AgcP0);
                }
                else if(addr10 < Reg16Count)
                {
                    ushort tmp = regL;
                    WriteReg16(RegLAddr, ReadReg16(addr10));
                    WriteReg16(addr10, tmp);
                }
                else
                {
                    MemorySlot slot = ResolveAddress12(addr10);
                    ushort op15 = ReadSlotWord15(slot);
                    WriteSlotWord15(slot, OverflowCorrected(regL));
                    WriteReg16(RegLAddr, SignExtend(op15));
                }
                break;

            case 0x14: // 024-025 INCR
            case 0x15:
                if(addr10 < Reg16Count)
                {
                    WriteReg16(addr10, (ushort)AddSP16(AgcP1, ReadReg16(addr10)));
                }
                else
                {
                    MemorySlot slot = ResolveAddress12(addr10);
                    int sum = AddSP16(AgcP1, SignExtend(ReadSlotWord15(slot)));
                    WriteSlotWord15(slot, OverflowCorrected(sum));
                    CheckCounterOverflowInterrupt(addr10, sum);
                }
                break;

            case 0x16: // 026-027 ADS
            case 0x17:
            {
                MemorySlot slot = default(MemorySlot);
                if(addr10 == RegAAddr)
                {
                    accumulator = AddSP16(accumulator, accumulator);
                }
                else if(addr10 < Reg16Count)
                {
                    accumulator = AddSP16(accumulator, ReadReg16(addr10));
                }
                else
                {
                    slot = ResolveAddress12(addr10);
                    accumulator = AddSP16(accumulator, SignExtend(ReadSlotWord15(slot)));
                }

                WriteReg16(RegAAddr, (ushort)(accumulator & 0xFFFF));

                if(addr10 == RegAAddr)
                {
                    // Already stored in A
                }
                else if(addr10 < Reg16Count)
                {
                    WriteReg16(addr10, (ushort)(accumulator & 0xFFFF));
                }
                else
                {
                    WriteSlotWord15(slot, OverflowCorrected(accumulator));
                }
                break;
            }

            case 0x18: // 030-037 CA
            case 0x19:
            case 0x1A:
            case 0x1B:
            case 0x1C:
            case 0x1D:
            case 0x1E:
            case 0x1F:
                if(addr12 == RegAAddr) // NOOP
                {
                    break;
                }
                if(addr12 < Reg16Count)
                {
                    WriteReg16(RegAAddr, ReadReg16(addr12));
                    break;
                }
                else
                {
                    MemorySlot slot = ResolveAddress12(addr12);
                    ushort val15 = ReadSlotWord15(slot);
                    WriteReg16(RegAAddr, SignExtend(val15));
                    WriteSlotWord15(slot, val15);
                }
                break;

            case 0x20: // 040-047 CS
            case 0x21:
            case 0x22:
            case 0x23:
            case 0x24:
            case 0x25:
            case 0x26:
            case 0x27:
                tcTransient = true;
                if(addr12 == RegAAddr) // COM
                {
                    WriteReg16(RegAAddr, (ushort)(~accumulator & 0xFFFF));
                    break;
                }
                if(addr12 < Reg16Count)
                {
                    WriteReg16(RegAAddr, (ushort)(~ReadReg16(addr12) & 0xFFFF));
                    break;
                }
                else
                {
                    MemorySlot slot = ResolveAddress12(addr12);
                    ushort val15 = ReadSlotWord15(slot);
                    WriteReg16(RegAAddr, SignExtend(NegateSP(val15)));
                    WriteSlotWord15(slot, val15);
                }
                break;

            case 0x28: // 050-051 INDEX (basic)
            case 0x29:
                if(addr10 == 0x0F) // 017 octal = RESUME
                {
                    nextZ = (ushort)((ReadRamWordRaw(0, RegZruptAddr) - 1) & 0xFFFF);
                    inIsr = false;
                    substituteInstruction = true;
                }
                else if(addr10 < Reg16Count)
                {
                    indexValue = OverflowCorrected(ReadReg16(addr10));
                }
                else
                {
                    MemorySlot slot = ResolveAddress12(addr10);
                    indexValue = ReadSlotWord15(slot);
                }
                break;

            case 0x68: // 0150-0157 INDEX (extended)
            case 0x69:
            case 0x6A:
            case 0x6B:
            case 0x6C:
            case 0x6D:
            case 0x6E:
            case 0x6F:
                if(addr12 < Reg16Count)
                {
                    indexValue = OverflowCorrected(ReadReg16(addr12));
                }
                else
                {
                    MemorySlot slot = ResolveAddress12(addr12);
                    indexValue = ReadSlotWord15(slot);
                }
                keepExtraCode = true;
                break;

            case 0x2A: // 052-053 DXCH
            case 0x2B:
            {
                tcTransient = true;
                if(addr10 == RegLAddr)
                {
                    WriteReg16(RegLAddr, SignExtend(OverflowCorrected(regL)));
                    break;
                }

                MemorySlot slot = ResolveAddress12(addr10);
                MemorySlot prevSlot = PreviousSlot(slot);

                // Upper word (L <-> K)
                if(addr10 < Reg16Count)
                {
                    ushort tmp = ReadReg16(addr10);
                    WriteReg16(addr10, regL);
                    WriteReg16(RegLAddr, tmp);
                }
                else
                {
                    ushort op16 = SignExtend(ReadSlotWord15(slot));
                    WriteSlotWord15(slot, OverflowCorrected(regL));
                    WriteReg16(RegLAddr, op16);
                }
                WriteReg16(RegLAddr, SignExtend(OverflowCorrected(regL)));

                // Lower word (A <-> K - 1)
                if(addr10 < Reg16Count + 1)
                {
                    ushort tmp = ReadReg16(addr10 - 1);
                    WriteReg16(addr10 - 1, regA);
                    WriteReg16(RegAAddr, tmp);
                }
                else
                {
                    ushort op16 = SignExtend(ReadSlotWord15(prevSlot));
                    WriteSlotWord15(prevSlot, OverflowCorrected(regA));
                    WriteReg16(RegAAddr, op16);
                }
                break;
            }

            case 0x2C: // 054-055 TS
            case 0x2D:
                tcTransient = true;
                if(addr10 == RegAAddr) // OVSK
                {
                    if(overflow)
                    {
                        nextZ = (ushort)((nextZ + AgcP1) & 0xFFFF);
                    }
                }
                else if(addr10 == RegZAddr) // TCAA
                {
                    nextZ = (ushort)(accumulator & 0x7FFF);
                    if(overflow)
                    {
                        WriteReg16(RegAAddr, SignExtend(ValueOverflowed(accumulator)));
                    }
                }
                else
                {
                    if(addr10 < Reg16Count)
                    {
                        WriteReg16(addr10, (ushort)(accumulator & 0xFFFF));
                    }
                    else
                    {
                        MemorySlot slot = ResolveAddress12(addr10);
                        WriteSlotWord15(slot, OverflowCorrected(accumulator));
                    }
                    if(overflow)
                    {
                        WriteReg16(RegAAddr, SignExtend(ValueOverflowed(accumulator)));
                        nextZ = (ushort)((nextZ + AgcP1) & 0xFFFF);
                    }
                }
                break;

            case 0x2E: // 056-057 XCH
            case 0x2F:
                tcTransient = true;
                if(addr10 == RegAAddr)
                {
                    break;
                }
                if(addr10 < Reg16Count)
                {
                    WriteReg16(RegAAddr, ReadReg16(addr10));
                    WriteReg16(addr10, (ushort)(accumulator & 0xFFFF));
                    break;
                }
                else
                {
                    MemorySlot slot = ResolveAddress12(addr10);
                    ushort val15 = ReadSlotWord15(slot);
                    WriteReg16(RegAAddr, SignExtend(val15));
                    WriteSlotWord15(slot, OverflowCorrected(accumulator));
                }
                break;

            case 0x30: // 060-067 AD
            case 0x31:
            case 0x32:
            case 0x33:
            case 0x34:
            case 0x35:
            case 0x36:
            case 0x37:
                if(addr12 == RegAAddr) // DOUBLE
                {
                    accumulator = AddSP16(accumulator, accumulator);
                }
                else if(addr12 < Reg16Count)
                {
                    accumulator = AddSP16(accumulator, ReadReg16(addr12));
                }
                else
                {
                    MemorySlot slot = ResolveAddress12(addr12);
                    ushort val15 = ReadSlotWord15(slot);
                    accumulator = AddSP16(accumulator, SignExtend(val15));
                    WriteSlotWord15(slot, val15);
                }
                WriteReg16(RegAAddr, (ushort)(accumulator & 0xFFFF));
                break;

            case 0x38: // 070-077 MASK
            case 0x39:
            case 0x3A:
            case 0x3B:
            case 0x3C:
            case 0x3D:
            case 0x3E:
            case 0x3F:
                if(addr12 < Reg16Count)
                {
                    WriteReg16(RegAAddr, (ushort)(accumulator & ReadReg16(addr12)));
                }
                else
                {
                    ushort op15 = OverflowCorrected(accumulator);
                    MemorySlot slot = ResolveAddress12(addr12);
                    ushort val15 = ReadSlotWord15(slot);
                    WriteReg16(RegAAddr, SignExtend((ushort)(op15 & val15)));
                }
                break;

            case 0x40: // 0100 READ
                if(addr9 == RegLAddr || addr9 == RegQAddr)
                {
                    WriteReg16(RegAAddr, ReadReg16(addr9));
                }
                else
                {
                    WriteReg16(RegAAddr, SignExtend(CpuReadIO(addr9)));
                }
                break;

            case 0x41: // 0101 WRITE
                if(addr9 == RegLAddr || addr9 == RegQAddr)
                {
                    WriteReg16(addr9, (ushort)(accumulator & 0xFFFF));
                }
                else
                {
                    CpuWriteIO(addr9, OverflowCorrected(accumulator));
                }
                break;

            case 0x42: // 0102 RAND
                if(addr9 == RegLAddr || addr9 == RegQAddr)
                {
                    WriteReg16(RegAAddr, (ushort)(accumulator & ReadReg16(addr9)));
                }
                else
                {
                    ushort op15 = (ushort)(OverflowCorrected(accumulator) & CpuReadIO(addr9));
                    WriteReg16(RegAAddr, SignExtend(op15));
                }
                break;

            case 0x43: // 0103 WAND
                if(addr9 == RegLAddr || addr9 == RegQAddr)
                {
                    ushort res16 = (ushort)(accumulator & ReadReg16(addr9));
                    WriteReg16(addr9, res16);
                    WriteReg16(RegAAddr, res16);
                }
                else
                {
                    ushort op15 = (ushort)(OverflowCorrected(accumulator) & CpuReadIO(addr9));
                    CpuWriteIO(addr9, op15);
                    WriteReg16(RegAAddr, SignExtend(op15));
                }
                break;

            case 0x44: // 0104 ROR
                if(addr9 == RegLAddr || addr9 == RegQAddr)
                {
                    WriteReg16(RegAAddr, (ushort)(accumulator | ReadReg16(addr9)));
                }
                else
                {
                    ushort op15 = (ushort)(OverflowCorrected(accumulator) | CpuReadIO(addr9));
                    WriteReg16(RegAAddr, SignExtend(op15));
                }
                break;

            case 0x45: // 0105 WOR
                if(addr9 == RegLAddr || addr9 == RegQAddr)
                {
                    ushort res16 = (ushort)(accumulator | ReadReg16(addr9));
                    WriteReg16(addr9, res16);
                    WriteReg16(RegAAddr, res16);
                }
                else
                {
                    ushort op15 = (ushort)(OverflowCorrected(accumulator) | CpuReadIO(addr9));
                    CpuWriteIO(addr9, op15);
                    WriteReg16(RegAAddr, SignExtend(op15));
                }
                break;

            case 0x46: // 0106 RXOR
                if(addr9 == RegLAddr || addr9 == RegQAddr)
                {
                    WriteReg16(RegAAddr, (ushort)(accumulator ^ ReadReg16(addr9)));
                }
                else
                {
                    ushort op15 = (ushort)(OverflowCorrected(accumulator) ^ CpuReadIO(addr9));
                    WriteReg16(RegAAddr, SignExtend(op15));
                }
                break;

            case 0x47: // 0107 EDRUPT (handled at interrupt check above)
                break;

            case 0x48: // 0110-0111 DV
            case 0x49:
                ExecuteDV(addr10, accumulator);
                break;

            case 0x4A: // 0112-0117 BZF
            case 0x4B:
            case 0x4C:
            case 0x4D:
            case 0x4E:
            case 0x4F:
                if(accumulator == 0 || accumulator == 0xFFFF)
                {
                    nextZ = addr12;
                    justTookBzf = true;
                    mct = 2;
                }
                else
                {
                    mct = 1;
                }
                break;

            case 0x50: // 0120-0121 MSU
            case 0x51:
            {
                MemorySlot slot = ResolveAddress12(addr10);
                uint ui;
                uint uj;
                ushort raw15 = 0;

                if(addr10 < Reg16Count)
                {
                    ui = (uint)(accumulator & 0xFFFF);
                    uj = (uint)(~ReadReg16(addr10) & 0xFFFF);
                }
                else
                {
                    raw15 = ReadSlotWord15(slot);
                    ui = (uint)(OverflowCorrected(accumulator) & 0x7FFF);
                    uj = (uint)(~raw15 & 0x7FFF);
                }

                int diff = (int)(ui + uj + 1);
                if((diff & 0x4000) != 0)
                {
                    diff |= 0x8000;
                    diff--;
                }

                if(addr10 == RegQAddr)
                {
                    WriteReg16(RegAAddr, (ushort)(diff & 0xFFFF));
                }
                else
                {
                    WriteReg16(RegAAddr, SignExtend((ushort)(diff & 0x7FFF)));
                }

                if(addr10 >= 0x10 && addr10 <= 0x13) // 020..023 octal editing registers
                {
                    WriteSlotWord15(slot, raw15);
                }
                break;
            }

            case 0x52: // 0122-0123 QXCH
            case 0x53:
                if(addr10 == RegQAddr)
                {
                    break;
                }
                if(addr10 == RegZeroAddr) // ZQ
                {
                    WriteReg16(RegQAddr, AgcP0);
                }
                else if(addr10 < Reg16Count)
                {
                    ushort tmp = regQ;
                    WriteReg16(RegQAddr, ReadReg16(addr10));
                    WriteReg16(addr10, tmp);
                }
                else
                {
                    MemorySlot slot = ResolveAddress12(addr10);
                    ushort q15 = OverflowCorrected(regQ);
                    WriteReg16(RegQAddr, SignExtend(ReadSlotWord15(slot)));
                    WriteSlotWord15(slot, q15);
                }
                break;

            case 0x54: // 0124-0125 AUG
            case 0x55:
            {
                MemorySlot slot = default(MemorySlot);
                int op16;
                if(addr10 < Reg16Count)
                {
                    op16 = ReadReg16(addr10);
                }
                else
                {
                    slot = ResolveAddress12(addr10);
                    op16 = SignExtend(ReadSlotWord15(slot));
                }

                int inc = ((op16 & 0x8000) == 0) ? AgcP1 : SignExtend(AgcM1);
                int sum = AddSP16(inc, op16);

                if(addr10 < Reg16Count)
                {
                    WriteReg16(addr10, (ushort)(sum & 0xFFFF));
                }
                else
                {
                    WriteSlotWord15(slot, OverflowCorrected(sum));
                    CheckCounterOverflowInterrupt(addr10, sum);
                }
                break;
            }

            case 0x56: // 0126-0127 DIM
            case 0x57:
            {
                MemorySlot slot = default(MemorySlot);
                int op16;
                if(addr10 < Reg16Count)
                {
                    op16 = ReadReg16(addr10);
                }
                else
                {
                    slot = ResolveAddress12(addr10);
                    op16 = SignExtend(ReadSlotWord15(slot));
                }

                if(op16 == AgcP0 || op16 == SignExtend(AgcM0))
                {
                    break;
                }

                int inc = ((op16 & 0x8000) == 0) ? SignExtend(AgcM1) : AgcP1;
                int sum = AddSP16(inc, op16);

                if(addr10 < Reg16Count)
                {
                    WriteReg16(addr10, (ushort)(sum & 0xFFFF));
                }
                else
                {
                    WriteSlotWord15(slot, OverflowCorrected(sum));
                }
                break;
            }

            case 0x58: // 0130-0137 DCA
            case 0x59:
            case 0x5A:
            case 0x5B:
            case 0x5C:
            case 0x5D:
            case 0x5E:
            case 0x5F:
            {
                if(addr12 == RegLAddr)
                {
                    WriteReg16(RegLAddr, SignExtend(OverflowCorrected(regL)));
                    break;
                }

                MemorySlot slot = ResolveAddress12(addr12);
                MemorySlot prevSlot = PreviousSlot(slot);

                ushort valHigh = addr12 < Reg16Count ? ReadReg16(addr12) : SignExtend(ReadSlotWord15(slot));
                WriteReg16(RegLAddr, SignExtend(OverflowCorrected(valHigh)));

                ushort valLow = addr12 < Reg16Count + 1 ? ReadReg16(addr12 - 1) : SignExtend(ReadSlotWord15(prevSlot));
                WriteReg16(RegAAddr, valLow);

                if(addr12 >= 0x10 && addr12 <= 0x13) // 020..023 octal
                {
                    WriteSlotWord15(slot, ReadSlotWord15(slot));
                }
                if(addr12 >= 0x11 && addr12 <= 0x14) // 021..024 octal
                {
                    WriteSlotWord15(prevSlot, ReadSlotWord15(prevSlot));
                }
                break;
            }

            case 0x60: // 0140-0147 DCS
            case 0x61:
            case 0x62:
            case 0x63:
            case 0x64:
            case 0x65:
            case 0x66:
            case 0x67:
            {
                if(addr12 == RegLAddr) // DCOM
                {
                    WriteReg16(RegAAddr, (ushort)(~accumulator & 0xFFFF));
                    WriteReg16(RegLAddr, SignExtend(OverflowCorrected(~regL & 0xFFFF)));
                    break;
                }

                MemorySlot slot = ResolveAddress12(addr12);
                MemorySlot prevSlot = PreviousSlot(slot);

                ushort valHigh = addr12 < Reg16Count
                    ? (ushort)(~ReadReg16(addr12) & 0xFFFF)
                    : (ushort)(~SignExtend(ReadSlotWord15(slot)) & 0xFFFF);
                WriteReg16(RegLAddr, SignExtend(OverflowCorrected(valHigh)));

                ushort valLow = addr12 < Reg16Count + 1
                    ? (ushort)(~ReadReg16(addr12 - 1) & 0xFFFF)
                    : (ushort)(~SignExtend(ReadSlotWord15(prevSlot)) & 0xFFFF);
                WriteReg16(RegAAddr, valLow);

                if(addr12 >= 0x10 && addr12 <= 0x13)
                {
                    WriteSlotWord15(slot, ReadSlotWord15(slot));
                }
                if(addr12 >= 0x11 && addr12 <= 0x14)
                {
                    WriteSlotWord15(prevSlot, ReadSlotWord15(prevSlot));
                }
                break;
            }

            case 0x70: // 0160-0161 SU
            case 0x71:
                if(addr10 == RegAAddr)
                {
                    accumulator = SignExtend(AgcM0);
                }
                else if(addr10 < Reg16Count)
                {
                    accumulator = AddSP16(accumulator, ~ReadReg16(addr10) & 0xFFFF);
                }
                else
                {
                    MemorySlot slot = ResolveAddress12(addr10);
                    ushort val15 = ReadSlotWord15(slot);
                    accumulator = AddSP16(accumulator, SignExtend(NegateSP(val15)));
                    WriteSlotWord15(slot, val15);
                }
                WriteReg16(RegAAddr, (ushort)(accumulator & 0xFFFF));
                break;

            case 0x72: // 0162-0167 BZMF
            case 0x73:
            case 0x74:
            case 0x75:
            case 0x76:
            case 0x77:
                if(accumulator == 0 || (accumulator & 0x8000) != 0)
                {
                    nextZ = addr12;
                    justTookBzmf = true;
                    mct = 2;
                }
                else
                {
                    mct = 1;
                }
                break;

            case 0x78: // 0170-0177 MP
            case 0x79:
            case 0x7A:
            case 0x7B:
            case 0x7C:
            case 0x7D:
            case 0x7E:
            case 0x7F:
            {
                ushort opA15 = OverflowCorrected(accumulator);
                ushort opB15;
                if(addr12 < Reg16Count)
                {
                    opB15 = OverflowCorrected(ReadReg16(addr12));
                }
                else
                {
                    opB15 = ReadSlotWord15(ResolveAddress12(addr12));
                }

                ushort msWord;
                ushort lsWord;
                if(opB15 == AgcP0 || opB15 == AgcM0)
                {
                    msWord = AgcP0;
                    lsWord = AgcP0;
                }
                else if(opA15 == AgcP0 || opA15 == AgcM0)
                {
                    if((opA15 == AgcP0 && (opB15 & 0x4000) != 0) ||
                       (opA15 == AgcM0 && (opB15 & 0x4000) == 0))
                    {
                        msWord = AgcM0;
                        lsWord = AgcM0;
                    }
                    else
                    {
                        msWord = AgcP0;
                        lsWord = AgcP0;
                    }
                }
                else
                {
                    int prod = Agc2Cpu(SignExtend(opA15)) * Agc2Cpu(SignExtend(opB15));
                    int decent = Cpu2Agc2(prod);
                    if((decent & 0x10000000) != 0)
                    {
                        decent |= 0x20000000;
                    }
                    DecentToSp(decent, out msWord, out lsWord);
                }

                WriteReg16(RegAAddr, SignExtend(msWord));
                WriteReg16(RegLAddr, SignExtend(lsWord));
                break;
            }
            }

            // Post-instruction bookkeeping (mirrors yaAGC AllDone)
            WriteRamWordRaw(0, RegZeroAddr, 0);
            outputChannel7 &= 0x0070;
            channelBus?.WriteInternalChannel(7, outputChannel7);

            regZ = substituteInstruction ? nextZ : (ushort)(nextZ & 0x0FFF);
            if(!keepExtraCode)
            {
                extraCode = false;
            }

            if(currentBB != regBB)
            {
                regFB = (ushort)(regBB & 0x7C00);        // 076000
                regEB = (ushort)((regBB & 0x0007) << 8); // 07 << 8
            }
            else if(currentEB != regEB || currentFB != regFB)
            {
                regBB = (ushort)((regFB & 0x7C00) | ((regEB & 0x0700) >> 8));
            }

            regEB &= 0x0700; // 03400
            regFB &= 0x7C00; // 076000
            regBB &= 0x7C07; // 076007

            // Overflow-correct L between instructions
            regL = SignExtend(OverflowCorrected(regL));

            SyncCentralRegistersToRam();

            if(inIsr)
            {
                noRupt = false;
            }
            else
            {
                ruptLock = false;
            }

            if(executedTc || tcTransient)
            {
                noTc = false;
            }
            if(!executedTc)
            {
                tcTrap = false;
            }

            tookBzf = justTookBzf;
            tookBzmf = justTookBzmf;

            if(LogInstructions)
            {
                this.Log(
                    LogLevel.Info,
                    "{0}",
                    FormatTraceLine(pc, currentFB, currentEB, instruction, sExtraCode, prevA, prevL, prevQ));
            }
            else
            {
                this.Log(
                    LogLevel.Noisy,
                    "[Z={0} FB={1} EB={2}] {3} | A:{4}->{5} Z:{6}->{7}",
                    FormatOctal4(pc),
                    FormatOctal2((currentFB >> 10) & 0x1F),
                    FormatOctal2((currentEB >> 8) & 0x7),
                    FormatOctal5(instruction),
                    FormatOctal6(prevA),
                    FormatOctal6(regA),
                    FormatOctal4(pc),
                    FormatOctal4(regZ));
            }

            executedInstructions++;
            return mct;
        }

        private string FormatTraceLine(ushort pc, ushort prevFB, ushort prevEB, ushort instruction, bool sExtraCode, ushort prevA, ushort prevL, ushort prevQ)
        {
            var deltas = new System.Collections.Generic.List<string>(5);
            if(regA != prevA) deltas.Add($"A:{FormatOctal6(prevA)}->{FormatOctal6(regA)}");
            if(regL != prevL) deltas.Add($"L:{FormatOctal6(prevL)}->{FormatOctal6(regL)}");
            if(regQ != prevQ) deltas.Add($"Q:{FormatOctal6(prevQ)}->{FormatOctal6(regQ)}");
            if(regEB != prevEB) deltas.Add($"EB:{FormatOctal2((prevEB >> 8) & 0x7)}->{FormatOctal2((regEB >> 8) & 0x7)}");
            if(regFB != prevFB) deltas.Add($"FB:{FormatOctal2((prevFB >> 10) & 0x1F)}->{FormatOctal2((regFB >> 10) & 0x1F)}");
            deltas.Add($"Z:{FormatOctal4(pc)}->{FormatOctal4(regZ)}");

            return string.Format(
                "[Z={0} FB={1} EB={2}] {3} ({4}) | {5}",
                FormatOctal4(pc),
                FormatOctal2((prevFB >> 10) & 0x1F),
                FormatOctal2((prevEB >> 8) & 0x7),
                FormatOctal5(instruction),
                FormatInstruction(instruction, sExtraCode),
                string.Join(" ", deltas));
        }

        private int TakeLowestPendingInterrupt()
        {
            while(true)
            {
                int mask = Volatile.Read(ref pendingInterruptMask);
                if(mask == 0)
                {
                    return 0;
                }
                for(int i = 1; i <= NumInterruptTypes; i++)
                {
                    int bit = 1 << i;
                    if((mask & bit) != 0)
                    {
                        if(Interlocked.CompareExchange(ref pendingInterruptMask, mask & ~bit, mask) == mask)
                        {
                            return i;
                        }
                        break;
                    }
                }
            }
        }

        private void ExecuteDV(ushort addr10, int accumulator)
        {
            ushort accMsb = OverflowCorrected(accumulator);
            ushort accLsb = (ushort)(regL & 0x7FFF);
            int dividend = SpToDecent(accMsb, accLsb);
            DecentToSp(dividend, out accMsb, out accLsb);

            ushort absA = AbsSP(accMsb);
            ushort absL = AbsSP(accLsb);

            ushort div16;
            if(addr10 == RegAAddr)
            {
                div16 = regA;
                if((regA & 0x8000) == 0)
                {
                    div16 = (ushort)(~div16 & 0xFFFF);
                }
            }
            else if(addr10 == RegLAddr)
            {
                div16 = regL;
                if(((absA == 0) && ((regL & 0x8000) != 0)) || ((absA != 0) && ((regA & 0x8000) != 0)))
                {
                    div16 = (ushort)(~div16 & 0xFFFF);
                }
                div16 = SignExtend(OverflowCorrected(AddSP16(div16, 0x4000)));
            }
            else if(addr10 == RegZAddr)
            {
                div16 = regZ;
                if(((absA == 0) && ((regL & 0x8000) != 0)) || ((absA != 0) && ((regA & 0x8000) != 0)))
                {
                    div16 |= 0x8000;
                }
            }
            else if(addr10 < Reg16Count)
            {
                div16 = ReadReg16(addr10);
            }
            else
            {
                div16 = SignExtend(ReadSlotWord15(ResolveAddress12(addr10)));
            }

            ushort absK = AbsSP(OverflowCorrected(div16));
            if(absA > absK || (absA == absK && absL != AgcP0) || ValueOverflowed(div16) != AgcP0)
            {
                SimulateDV(div16);
                return;
            }

            if(absA == 0 && absL == 0)
            {
                ushort q15;
                if((0x4000 & regL) == (0x4000 & OverflowCorrected(div16)))
                {
                    q15 = (absK == 0) ? (ushort)0x3FFF : AgcP0;
                }
                else
                {
                    q15 = (absK == 0) ? (ushort)0x4000 : AgcM0;
                }
                WriteReg16(RegAAddr, SignExtend(q15));
                return;
            }

            if(absA == absK && absL == AgcP0)
            {
                ushort q15 = (accMsb == OverflowCorrected(div16)) ? (ushort)0x3FFF : (ushort)0x4000;
                WriteReg16(RegLAddr, SignExtend(accMsb));
                WriteReg16(RegAAddr, SignExtend(q15));
                return;
            }

            int cpuDividend = Agc2Cpu2(dividend);
            int cpuDivisor = Agc2Cpu(OverflowCorrected(div16));
            int quotient = cpuDividend / cpuDivisor;
            int remainder = cpuDividend % cpuDivisor;

            WriteReg16(RegAAddr, SignExtend(Cpu2Agc(quotient)));
            if(remainder == 0)
            {
                WriteReg16(RegLAddr, (cpuDividend >= 0) ? AgcP0 : SignExtend(AgcM0));
            }
            else
            {
                WriteReg16(RegLAddr, SignExtend(Cpu2Agc(remainder)));
            }
        }

        private void SimulateDV(ushort divisor)
        {
            ushort a = regA;
            ushort l = regL;
            ushort dividendSign = (ushort)(a & 0x8000);

            if(dividendSign == 0)
            {
                a = (ushort)(~a & 0xFFFF);
            }
            if(a == 0xFFFF)
            {
                dividendSign = (ushort)(l & 0x8000);
            }
            if(dividendSign != 0)
            {
                l = (ushort)(~l & 0xFFFF);
            }

            l = (ushort)AddSP16(l, 0x4000);
            if(ValueOverflowed(l) != AgcP1)
            {
                a = (ushort)AddSP16(a, 1);
            }
            ushort remainder = a;

            ushort divisorSign = (ushort)(divisor & 0x8000);
            if(divisorSign != 0)
            {
                divisor = (ushort)(~divisor & 0xFFFF);
            }

            ushort quotientSign = (ushort)(l & 0x8000);
            ushort quotient = (ushort)(quotientSign | ((l & 0x3FFF) << 1) | (quotientSign >> 15));

            for(int i = 0; i < 14; i++)
            {
                quotient = (ushort)((quotient << 1) & 0xFFFF);
                ushort remainderSign = (ushort)(remainder & 0x8000);
                remainder = (ushort)(remainderSign | ((remainder & 0x3FFF) << 1));
                if((quotient & 0x8000) == 0)
                {
                    remainder |= (ushort)(remainderSign >> 15);
                }

                ushort sum = (ushort)AddSP16(remainder, divisor);
                if((sum & 0x8000) != 0)
                {
                    quotient |= 1;
                    remainder = sum;
                }
            }

            a = (ushort)(quotientSign | (quotient & 0x7FFF));
            WriteReg16(RegAAddr, (dividendSign != divisorSign) ? (ushort)(~a & 0xFFFF) : a);
            WriteReg16(RegLAddr, (dividendSign != 0) ? remainder : (ushort)(~remainder & 0xFFFF));
        }

        private static ushort OverflowCorrected(int value16)
        {
            return (ushort)((value16 & 0x3FFF) | ((value16 >> 1) & 0x4000));
        }

        private static ushort SignExtend(ushort word15)
        {
            return (ushort)((word15 & 0x7FFF) | ((word15 << 1) & 0x8000));
        }

        private static ushort ValueOverflowed(int value16)
        {
            switch(value16 & 0xC000)
            {
            case 0x4000: return AgcP1;
            case 0x8000: return AgcM1;
            default: return AgcP0;
            }
        }

        private static int AddSP16(int addend1, int addend2)
        {
            int sum = (addend1 & 0xFFFF) + (addend2 & 0xFFFF);
            if((sum & 0x10000) != 0)
            {
                sum = (sum + 1) & 0xFFFF;
            }
            return sum;
        }

        private static ushort AbsSP(ushort word15)
        {
            return (word15 & 0x4000) != 0 ? (ushort)(~word15 & 0x7FFF) : (ushort)(word15 & 0x7FFF);
        }

        private static ushort NegateSP(ushort word15)
        {
            return (ushort)(~word15 & 0x7FFF);
        }

        private static ushort Dabs(ushort input15)
        {
            int val = input15 & 0x7FFF;
            if((val & 0x4000) != 0)
            {
                val = 0x3FFF & ~val;
            }
            return val > 1 ? (ushort)(val - 1) : AgcP0;
        }

        private static ushort Odabs(int input16)
        {
            int val = input16 & 0xFFFF;
            if((val & 0x8000) != 0)
            {
                val = 0xFFFF & ~val;
            }
            return val > 1 ? (ushort)(val - 1) : AgcP0;
        }

        private static int Agc2Cpu(int input15)
        {
            if((input15 & 0x4000) != 0)
            {
                return -(0x3FFF & ~input15);
            }
            return 0x3FFF & input15;
        }

        private static ushort Cpu2Agc(int input)
        {
            if(input < 0)
            {
                return (ushort)(0x7FFF & ~(-input));
            }
            return (ushort)(0x7FFF & input);
        }

        private static int Agc2Cpu2(int input30)
        {
            if((input30 & 0x10000000) != 0)
            {
                return -(0x0FFFFFFF & ~input30);
            }
            return 0x0FFFFFFF & input30;
        }

        private static int Cpu2Agc2(int input)
        {
            if(input < 0)
            {
                return 0x1FFFFFFF & ~(0x0FFFFFFF & (-input));
            }
            return 0x0FFFFFFF & input;
        }

        private static int SpToDecent(ushort msb15, ushort lsb15)
        {
            int msb = msb15 & 0x7FFF;
            int lsb = lsb15 & 0x7FFF;

            if(msb == AgcP0 || msb == AgcM0)
            {
                int v = SignExtend((ushort)lsb);
                if((v & 0x8000) != 0)
                {
                    v |= unchecked((int)0xFFFF0000);
                }
                return v & 0x3FFFFFFF;
            }

            if((0x4000 & lsb) != (0x4000 & msb))
            {
                if(lsb == AgcP0 || lsb == AgcM0)
                {
                    lsb = ((msb & 0x4000) == 0) ? AgcP0 : AgcM0;
                }
                else
                {
                    bool comp = (msb & 0x4000) != 0;
                    if(comp)
                    {
                        msb = ~msb & 0x7FFF;
                        lsb = ~lsb & 0x7FFF;
                    }
                    msb--;
                    lsb = (lsb + 0x4000 + AgcP1) & 0x7FFF;
                    if(comp)
                    {
                        msb = ~msb & 0x7FFF;
                        lsb = ~lsb & 0x7FFF;
                    }
                }
            }

            int decent = (0x1FFFC000 & (msb << 14)) | (0x3FFF & lsb);
            if((decent & 0x10000000) != 0)
            {
                decent |= 0x20000000;
            }
            return decent;
        }

        private static void DecentToSp(int decent, out ushort msb15, out ushort lsb15)
        {
            bool neg = (decent & 0x20000000) != 0;
            int lsb = decent & 0x3FFF;
            if(neg)
            {
                lsb |= 0x4000;
            }
            lsb15 = (ushort)lsb;
            msb15 = OverflowCorrected(0xFFFF & (decent >> 14));
        }

        private static string FormatInstruction(ushort word, bool extended)
        {
            int extOp = (word >> 9) | (extended ? 0x40 : 0);
            int k12 = word & 0x0FFF;
            int k10 = word & 0x03FF;
            int k9 = word & 0x01FF;

            switch(extOp)
            {
            case 0x00:
            case 0x01:
            case 0x02:
            case 0x03:
            case 0x04:
            case 0x05:
            case 0x06:
            case 0x07:
                if(k12 == 3) return "RELINT";
                if(k12 == 4) return "INHINT";
                if(k12 == 6) return "EXTEND";
                if(k12 == 2) return "RETURN";
                return $"TC {FormatOctal4(k12)}";
            case 0x08: case 0x09: return $"CCS {FormatOctal4(k10)}";
            case 0x0A: case 0x0B: case 0x0C: case 0x0D: case 0x0E: case 0x0F: return $"TCF {FormatOctal4(k12)}";
            case 0x10: case 0x11: return k10 == 1 ? "DDOUBL" : $"DAS {FormatOctal4(k10)}";
            case 0x12: case 0x13: return k10 == 7 ? "ZL" : $"LXCH {FormatOctal4(k10)}";
            case 0x14: case 0x15: return $"INCR {FormatOctal4(k10)}";
            case 0x16: case 0x17: return $"ADS {FormatOctal4(k10)}";
            case 0x18: case 0x19: case 0x1A: case 0x1B: case 0x1C: case 0x1D: case 0x1E: case 0x1F:
                return k12 == 0 ? "NOOP" : $"CA {FormatOctal4(k12)}";
            case 0x20: case 0x21: case 0x22: case 0x23: case 0x24: case 0x25: case 0x26: case 0x27:
                return k12 == 0 ? "COM" : $"CS {FormatOctal4(k12)}";
            case 0x28: case 0x29: return k10 == 0x0F ? "RESUME" : $"INDEX {FormatOctal4(k10)}";
            case 0x2A: case 0x2B: return $"DXCH {FormatOctal4(k10)}";
            case 0x2C: case 0x2D: return k10 == 0 ? "OVSK" : (k10 == 5 ? "TCAA" : $"TS {FormatOctal4(k10)}");
            case 0x2E: case 0x2F: return $"XCH {FormatOctal4(k10)}";
            case 0x30: case 0x31: case 0x32: case 0x33: case 0x34: case 0x35: case 0x36: case 0x37:
                return k12 == 0 ? "DOUBLE" : $"AD {FormatOctal4(k12)}";
            case 0x38: case 0x39: case 0x3A: case 0x3B: case 0x3C: case 0x3D: case 0x3E: case 0x3F:
                return $"MASK {FormatOctal4(k12)}";
            case 0x40: return $"READ {Convert.ToString(k9, 8).PadLeft(3, '0')}";
            case 0x41: return $"WRITE {Convert.ToString(k9, 8).PadLeft(3, '0')}";
            case 0x42: return $"RAND {Convert.ToString(k9, 8).PadLeft(3, '0')}";
            case 0x43: return $"WAND {Convert.ToString(k9, 8).PadLeft(3, '0')}";
            case 0x44: return $"ROR {Convert.ToString(k9, 8).PadLeft(3, '0')}";
            case 0x45: return $"WOR {Convert.ToString(k9, 8).PadLeft(3, '0')}";
            case 0x46: return $"RXOR {Convert.ToString(k9, 8).PadLeft(3, '0')}";
            case 0x47: return "EDRUPT";
            case 0x48: case 0x49: return $"DV {FormatOctal4(k10)}";
            case 0x4A: case 0x4B: case 0x4C: case 0x4D: case 0x4E: case 0x4F: return $"BZF {FormatOctal4(k12)}";
            case 0x50: case 0x51: return $"MSU {FormatOctal4(k10)}";
            case 0x52: case 0x53: return k10 == 7 ? "ZQ" : $"QXCH {FormatOctal4(k10)}";
            case 0x54: case 0x55: return $"AUG {FormatOctal4(k10)}";
            case 0x56: case 0x57: return $"DIM {FormatOctal4(k10)}";
            case 0x58: case 0x59: case 0x5A: case 0x5B: case 0x5C: case 0x5D: case 0x5E: case 0x5F:
                return $"DCA {FormatOctal4(k12)}";
            case 0x60: case 0x61: case 0x62: case 0x63: case 0x64: case 0x65: case 0x66: case 0x67:
                return k12 == 1 ? "DCOM" : $"DCS {FormatOctal4(k12)}";
            case 0x68: case 0x69: case 0x6A: case 0x6B: case 0x6C: case 0x6D: case 0x6E: case 0x6F:
                return $"INDEX* {FormatOctal4(k12)}";
            case 0x70: case 0x71: return $"SU {FormatOctal4(k10)}";
            case 0x72: case 0x73: case 0x74: case 0x75: case 0x76: case 0x77: return $"BZMF {FormatOctal4(k12)}";
            case 0x78: case 0x79: case 0x7A: case 0x7B: case 0x7C: case 0x7D: case 0x7E: case 0x7F:
                return k12 == 0 ? "SQUARE" : $"MP {FormatOctal4(k12)}";
            default:
                return $"WORD {FormatOctal5(word)}";
            }
        }

        private const ushort AgcP0 = 0x0000;
        private const ushort AgcM0 = 0x7FFF; // 077777
        private const ushort AgcP1 = 0x0001;
        private const ushort AgcM1 = 0x7FFE; // 077776

        private static readonly int[] InstructionTiming =
        {
            0, 0, 0, 0, // 00 TC
            1, 0, 0, 0, // 01 CCS / TCF
            2, 1, 1, 1, // 02 DAS / LXCH / INCR / ADS
            1, 1, 1, 1, // 03 CA
            1, 1, 1, 1, // 04 CS
            1, 2, 1, 1, // 05 INDEX / DXCH / TS / XCH
            1, 1, 1, 1, // 06 AD
            1, 1, 1, 1  // 07 MASK
        };

        private static readonly int[] ExtracodeTiming =
        {
            1, 1, 1, 1, // 010 I/O
            5, 0, 0, 0, // 011 DV / BZF
            1, 1, 1, 1, // 012 MSU / QXCH / AUG / DIM
            2, 2, 2, 2, // 013 DCA
            2, 2, 2, 2, // 014 DCS
            1, 1, 1, 1, // 015 INDEX
            1, 0, 0, 0, // 016 SU / BZMF
            2, 2, 2, 2  // 017 MP
        };
    }
}
