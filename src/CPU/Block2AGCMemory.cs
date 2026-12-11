//
// Block II Apollo Guidance Computer (AGC) Model for Renode
//
// This file is licensed under the MIT License.
//

using System;
using System.IO;

using Antmicro.Renode.Exceptions;
using Antmicro.Renode.Logging;
using Antmicro.Renode.Peripherals.Memory;
using Antmicro.Renode.Utilities;

namespace Antmicro.Renode.Peripherals.CPU
{
    public partial class Block2AGC
    {
        public void LoadCoreRope(ReadFilePath path)
        {
            string filePath = path.ToString();
            if(!File.Exists(filePath))
            {
                throw new RecoverableException($"Core rope binary not found: {filePath}");
            }

            byte[] data = File.ReadAllBytes(filePath);
            if((data.Length & 1) != 0)
            {
                throw new RecoverableException($"Core rope file has odd byte length ({data.Length}): {filePath}");
            }

            int wordCount = data.Length / 2;
            const int maxWords = 36 * 1024;
            if(wordCount > maxWords)
            {
                throw new RecoverableException($"Core rope file exceeds 36K words ({wordCount} words): {filePath}");
            }

            ClearFixedRom();
            Array.Clear(romParities, 0, romParities.Length);
            checkParity = false;

            // yaYUL .bin files store banks in hardware/rope order: 2, 3, 0, 1, 4, 5, ..., 35
            int bank = 2;
            int offset = 0;

            for(int i = 0; i < wordCount; i++)
            {
                if(bank >= 36)
                {
                    throw new RecoverableException($"Core rope overflows 36 banks at word {i}: {filePath}");
                }

                ushort raw = (ushort)((data[2 * i] << 8) | data[2 * i + 1]);
                uint parity = (uint)(raw & 1);
                ushort word15 = (ushort)(raw >> 1);

                WriteRomWordRaw(bank, offset, word15);

                int linearWord = bank * 1024 + offset;
                if(parity != 0)
                {
                    romParities[linearWord >> 5] |= (1u << (linearWord & 31));
                    checkParity = true;
                }

                offset++;
                if(offset == 1024)
                {
                    offset = 0;
                    if(bank == 2)
                    {
                        bank = 3;
                    }
                    else if(bank == 3)
                    {
                        bank = 0;
                    }
                    else if(bank == 0)
                    {
                        bank = 1;
                    }
                    else if(bank == 1)
                    {
                        bank = 4;
                    }
                    else
                    {
                        bank++;
                    }
                }
            }

            this.Log(LogLevel.Info, "Loaded {0} words from core rope '{1}' (parity checking: {2})", wordCount, filePath, checkParity);
        }

        private struct MemorySlot
        {
            public bool IsErasable;
            public int Bank;
            public int Offset;
        }

        private void EnsureMemoryReferences()
        {
            if(ramMemory == null)
            {
                ramMemory = machine.SystemBus.WhatIsAt(ramBase)?.Peripheral as MappedMemory;
            }
            if(romMemory == null)
            {
                romMemory = machine.SystemBus.WhatIsAt(romBase)?.Peripheral as MappedMemory;
            }
        }

        private void ClearErasableRam()
        {
            EnsureMemoryReferences();
            for(int i = 0; i < 2048; i++)
            {
                long byteOffset = i * 2L;
                if(ramMemory != null)
                {
                    ramMemory.WriteWord(byteOffset, 0);
                }
                else
                {
                    machine.SystemBus.WriteWord(ramBase + (ulong)byteOffset, 0, this);
                }
            }
        }

        private void ClearFixedRom()
        {
            EnsureMemoryReferences();
            for(int i = 0; i < 36 * 1024; i++)
            {
                long byteOffset = i * 2L;
                if(romMemory != null)
                {
                    romMemory.WriteWord(byteOffset, 0);
                }
                else
                {
                    machine.SystemBus.WriteWord(romBase + (ulong)byteOffset, 0, this);
                }
            }
        }

        private ushort ReadRamWordRaw(int bank, int offset)
        {
            EnsureMemoryReferences();
            long byteOffset = ((bank << 8) | (offset & 0xFF)) * 2L;
            if(ramMemory != null)
            {
                return ramMemory.ReadWord(byteOffset);
            }
            return machine.SystemBus.ReadWord(ramBase + (ulong)byteOffset, this);
        }

        private void WriteRamWordRaw(int bank, int offset, ushort value)
        {
            EnsureMemoryReferences();
            long byteOffset = ((bank << 8) | (offset & 0xFF)) * 2L;
            if(ramMemory != null)
            {
                ramMemory.WriteWord(byteOffset, value);
            }
            else
            {
                machine.SystemBus.WriteWord(ramBase + (ulong)byteOffset, value, this);
            }
        }

        private ushort ReadRomWordRaw(int bank, int offset)
        {
            if(bank < 0 || bank >= 36)
            {
                if(checkParity)
                {
                    parityFail = true;
                    channelBus?.WriteInternalChannel(0x3F, (ushort)(channelBus.ReadChannel(0x3F) | Ch77ParityFail));
                }
                return 0;
            }

            EnsureMemoryReferences();
            int off10 = offset & 0x3FF;
            long byteOffset = ((bank << 10) | off10) * 2L;
            ushort val = romMemory != null
                ? romMemory.ReadWord(byteOffset)
                : machine.SystemBus.ReadWord(romBase + (ulong)byteOffset, this);

            if(checkParity)
            {
                int linearWord = (bank << 10) | off10;
                uint expectedParity = (romParities[linearWord >> 5] >> (linearWord & 31)) & 1u;
                uint p = (uint)((val << 1) | (int)expectedParity);
                p ^= p >> 8;
                p ^= p >> 4;
                p ^= p >> 2;
                p ^= p >> 1;
                if((p & 1u) != 1u)
                {
                    parityFail = true;
                    channelBus?.WriteInternalChannel(0x3F, (ushort)(channelBus.ReadChannel(0x3F) | Ch77ParityFail));
                }
            }

            return (ushort)(val & 0x7FFF);
        }

        private void WriteRomWordRaw(int bank, int offset, ushort value)
        {
            EnsureMemoryReferences();
            long byteOffset = ((bank << 10) | (offset & 0x3FF)) * 2L;
            if(romMemory != null)
            {
                romMemory.WriteWord(byteOffset, (ushort)(value & 0x7FFF));
            }
            else
            {
                machine.SystemBus.WriteWord(romBase + (ulong)byteOffset, (ushort)(value & 0x7FFF), this);
            }
        }

        private MemorySlot ResolveAddress12(ushort address12)
        {
            int addr = address12 & 0x0FFF;

            // Night Watchman watches any access to NEWJOB (067 octal)
            if(addr == 0x37)
            {
                nightWatchman = false;
            }

            if(addr < 0x100) // 0000-0377 octal
            {
                return new MemorySlot { IsErasable = true, Bank = 0, Offset = addr };
            }
            if(addr < 0x200) // 0400-0777 octal
            {
                return new MemorySlot { IsErasable = true, Bank = 1, Offset = addr & 0xFF };
            }
            if(addr < 0x300) // 1000-1377 octal
            {
                return new MemorySlot { IsErasable = true, Bank = 2, Offset = addr & 0xFF };
            }
            if(addr < 0x400) // 1400-1777 octal (switched erasable)
            {
                int eb = (regEB >> 8) & 0x07;
                return new MemorySlot { IsErasable = true, Bank = eb, Offset = addr & 0xFF };
            }
            if(addr < 0x800) // 2000-3777 octal (switched fixed + superbank)
            {
                int fb = (regFB >> 10) & 0x1F;
                if((fb & 0x18) == 0x18 && (outputChannel7 & 0x0040) != 0) // 030 octal & Ch7 bit 7 (0100 octal)
                {
                    fb += 0x08; // +010 octal
                }
                return new MemorySlot { IsErasable = false, Bank = fb, Offset = addr & 0x3FF };
            }
            if(addr < 0xC00) // 4000-5777 octal (fixed-fixed bank 2)
            {
                return new MemorySlot { IsErasable = false, Bank = 2, Offset = addr & 0x3FF };
            }

            // 6000-7777 octal (fixed-fixed bank 3)
            return new MemorySlot { IsErasable = false, Bank = 3, Offset = addr & 0x3FF };
        }

        private static MemorySlot PreviousSlot(MemorySlot slot)
        {
            if(slot.Offset > 0)
            {
                return new MemorySlot
                {
                    IsErasable = slot.IsErasable,
                    Bank = slot.Bank,
                    Offset = slot.Offset - 1
                };
            }

            if(slot.IsErasable)
            {
                if(slot.Bank > 0)
                {
                    return new MemorySlot { IsErasable = true, Bank = slot.Bank - 1, Offset = 0xFF };
                }
                return new MemorySlot { IsErasable = true, Bank = 0, Offset = 0 };
            }

            if(slot.Bank > 0)
            {
                return new MemorySlot { IsErasable = false, Bank = slot.Bank - 1, Offset = 0x3FF };
            }
            return new MemorySlot { IsErasable = false, Bank = 0, Offset = 0 };
        }

        private ushort ReadReg16(int reg)
        {
            switch(reg)
            {
            case RegAAddr: return regA;
            case RegLAddr: return regL;
            case RegQAddr: return regQ;
            default: return 0;
            }
        }

        private void WriteReg16(int reg, ushort value)
        {
            switch(reg)
            {
            case RegAAddr:
                regA = value;
                WriteRamWordRaw(0, RegAAddr, value);
                break;
            case RegLAddr:
                regL = value;
                WriteRamWordRaw(0, RegLAddr, value);
                break;
            case RegQAddr:
                regQ = value;
                WriteRamWordRaw(0, RegQAddr, value);
                break;
            }
        }

        private ushort ReadSlotWord15(MemorySlot slot)
        {
            if(!slot.IsErasable)
            {
                return ReadRomWordRaw(slot.Bank, slot.Offset);
            }

            if(slot.Bank == 0)
            {
                switch(slot.Offset)
                {
                case RegAAddr: return (ushort)(regA & 0x7FFF);
                case RegLAddr: return (ushort)(regL & 0x7FFF);
                case RegQAddr: return (ushort)(regQ & 0x7FFF);
                case RegEBAddr: return (ushort)(regEB & 0x7FFF);
                case RegFBAddr: return (ushort)(regFB & 0x7FFF);
                case RegZAddr: return (ushort)(regZ & 0x7FFF);
                case RegBBAddr: return (ushort)(regBB & 0x7FFF);
                case RegZeroAddr: return 0;
                }
            }

            return (ushort)(ReadRamWordRaw(slot.Bank, slot.Offset) & 0x7FFF);
        }

        private void WriteSlotWord15(MemorySlot slot, ushort value15)
        {
            if(!slot.IsErasable)
            {
                return;
            }

            int v = value15 & 0x7FFF;
            if(slot.Bank == 0)
            {
                switch(slot.Offset)
                {
                case RegAAddr:
                    regA = (ushort)v;
                    WriteRamWordRaw(0, RegAAddr, regA);
                    return;
                case RegLAddr:
                    regL = (ushort)v;
                    WriteRamWordRaw(0, RegLAddr, regL);
                    return;
                case RegQAddr:
                    regQ = (ushort)v;
                    WriteRamWordRaw(0, RegQAddr, regQ);
                    return;
                case RegEBAddr:
                    regEB = (ushort)v;
                    WriteRamWordRaw(0, RegEBAddr, regEB);
                    return;
                case RegFBAddr:
                    regFB = (ushort)v;
                    WriteRamWordRaw(0, RegFBAddr, regFB);
                    return;
                case RegZAddr:
                    nextZ = (ushort)v;
                    regZ = (ushort)v;
                    WriteRamWordRaw(0, RegZAddr, regZ);
                    return;
                case RegBBAddr:
                    regBB = (ushort)v;
                    WriteRamWordRaw(0, RegBBAddr, regBB);
                    return;
                case RegZeroAddr:
                    WriteRamWordRaw(0, RegZeroAddr, 0);
                    return;
                case RegCyrAddr: // 020 octal: rotate right 15-bit
                    v = ((v >> 1) | (((v & 1) != 0) ? 0x4000 : 0)) & 0x7FFF;
                    break;
                case RegSrAddr:  // 021 octal: arithmetic shift right 15-bit
                    v = ((v >> 1) | (v & 0x4000)) & 0x7FFF;
                    break;
                case RegCylAddr: // 022 octal: rotate left 15-bit
                    v = ((v << 1) | (((v & 0x4000) != 0) ? 1 : 0)) & 0x7FFF;
                    break;
                case RegEdopAddr: // 023 octal: extract 7-bit opcode bits 14..8
                    v = (v >> 7) & 0x007F;
                    break;
                }
            }

            WriteRamWordRaw(slot.Bank, slot.Offset, (ushort)v);
        }

        private void SyncCentralRegistersToRam()
        {
            WriteRamWordRaw(0, RegAAddr, regA);
            WriteRamWordRaw(0, RegLAddr, regL);
            WriteRamWordRaw(0, RegQAddr, regQ);
            WriteRamWordRaw(0, RegEBAddr, regEB);
            WriteRamWordRaw(0, RegFBAddr, regFB);
            WriteRamWordRaw(0, RegZAddr, regZ);
            WriteRamWordRaw(0, RegBBAddr, regBB);
            WriteRamWordRaw(0, RegZeroAddr, 0);
        }

        private bool CounterPinc(int regOffset)
        {
            ushort val = (ushort)(ReadRamWordRaw(0, regOffset) & 0x7FFF);
            bool overflow = false;
            if(val == 0x3FFF) // 037777 octal
            {
                overflow = true;
                val = 0;
            }
            else
            {
                val = (ushort)((val + 1) & 0x7FFF);
                if(val == 0) // -0 -> +1
                {
                    val = 1;
                }
            }
            WriteRamWordRaw(0, regOffset, val);
            return overflow;
        }

        private bool CounterDinc(int regOffset)
        {
            ushort val = (ushort)(ReadRamWordRaw(0, regOffset) & 0x7FFF);
            if(val == 0 || val == 0x7FFF)
            {
                return true;
            }

            if((val & 0x4000) != 0)
            {
                val = (ushort)(AddSP16(SignExtend(val), SignExtend(1)) & 0x7FFF);
            }
            else
            {
                val = (ushort)(AddSP16(SignExtend(val), SignExtend(0x7FFE)) & 0x7FFF);
            }
            WriteRamWordRaw(0, regOffset, val);
            return false;
        }

        private void CheckCounterOverflowInterrupt(ushort addr10, int sum16)
        {
            if(ValueOverflowed(sum16) == AgcP0)
            {
                return;
            }
            switch(addr10)
            {
            case RegTime1:
                CounterPinc(RegTime2);
                break;
            case RegTime5:
                RaiseInterrupt(2);
                break;
            case RegTime3:
                RaiseInterrupt(3);
                break;
            case RegTime4:
                RaiseInterrupt(4);
                break;
            }
        }

        private ushort CpuReadIO(int channel)
        {
            if(channel == RegLAddr)
            {
                return (ushort)(regL & 0x7FFF);
            }
            if(channel == RegQAddr)
            {
                return (ushort)(regQ & 0x7FFF);
            }
            if(channel == 7)
            {
                return (ushort)(outputChannel7 & 0x0070);
            }
            return channelBus != null ? channelBus.ReadChannel(channel) : (ushort)0;
        }

        private void CpuWriteIO(int channel, ushort value)
        {
            ushort v = (ushort)(value & 0x7FFF);

            if(channel == RegLAddr)
            {
                WriteReg16(RegLAddr, v);
                return;
            }
            if(channel == RegQAddr)
            {
                WriteReg16(RegQAddr, v);
                return;
            }
            if(channel == 7)
            {
                outputChannel7 = (ushort)(v & 0x0070); // 0160 octal
                channelBus?.WriteChannelFromCpu(7, outputChannel7);
                return;
            }

            if(channel == 0x0B) // 013 octal
            {
                if((v & 0x0800) != 0) trap31A = true; // 004000
                if((v & 0x1000) != 0) trap31B = true; // 010000
                if((v & 0x2000) != 0) trap32 = true;  // 020000
                v &= 0x47FF;                           // 043777
            }
            else if(channel == 0x1B && channelBus != null) // 033 octal
            {
                ushort ch33 = (ushort)(channelBus.ReadChannel(0x1B) | 0x7C00); // | 076000
                if(warningFilter > WarningFilterThreshold)
                {
                    ch33 &= 0x5FFF; // 057777
                }
                v = ch33;
            }
            else if(channel == 0x3F) // 077 octal
            {
                v = nightWatchmanTripped ? Ch77NightWatchman : (ushort)0;
            }
            else if(channel == 0x09 && ((v & 0x0200) != 0)) // 011 octal bit 10 (01000) clears RESTART
            {
                restartLight = false;
            }

            channelBus?.WriteChannelFromCpu(channel, v);

            if(channel == 0x1C) // 034 octal
            {
                downlinkPairMask |= 1;
            }
            else if(channel == 0x1D) // 035 octal
            {
                downlinkPairMask |= 2;
            }

            if(downlinkPairMask == 3)
            {
                downruptCountdown = 64; // 20 ms at 3200 Hz
                downlinkPairMask = 0;
            }
        }

        private const int RegAAddr = 0;
        private const int RegLAddr = 1;
        private const int RegQAddr = 2;
        private const int RegEBAddr = 3;
        private const int RegFBAddr = 4;
        private const int RegZAddr = 5;
        private const int RegBBAddr = 6;
        private const int RegZeroAddr = 7;

        private const int RegAruptAddr = 0x08; // 010
        private const int RegLruptAddr = 0x09; // 011
        private const int RegQruptAddr = 0x0A; // 012
        private const int RegZruptAddr = 0x0D; // 015
        private const int RegBbruptAddr = 0x0E; // 016
        private const int RegBruptAddr = 0x0F; // 017

        private const int RegCyrAddr = 0x10;   // 020
        private const int RegSrAddr = 0x11;    // 021
        private const int RegCylAddr = 0x12;   // 022
        private const int RegEdopAddr = 0x13;  // 023

        private const int Reg16Count = 3;

        private readonly uint[] romParities = new uint[40 * (1024 / 32)];
        private MappedMemory ramMemory;
        private MappedMemory romMemory;
    }
}
