//
// Block II Apollo Guidance Computer (AGC) Model for Renode
//
// This file is licensed under the MIT License.
//

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;

using Antmicro.Renode.Core;
using Antmicro.Renode.Exceptions;
using Antmicro.Renode.Logging;
using Antmicro.Renode.Peripherals;
using Antmicro.Renode.Peripherals.CPU;
using Antmicro.Renode.Peripherals.Timers;
using Antmicro.Renode.Time;
using Antmicro.Renode.Utilities;

namespace Antmicro.Renode.Peripherals.Miscellaneous
{
    public class DSKY : IPeripheral, IAGCChannelDevice, IDisposable
    {
        public DSKY(IMachine machine, AGCChannelBus channelBus)
        {
            this.machine = machine;
            this.channelBus = channelBus ?? throw new ConstructionException("channelBus cannot be null");

            KeyruptIRQ = new GPIO();

            keyTimer = new LimitTimer(
                machine.ClockSource,
                1000,
                this,
                "dskyKeyTimer",
                limit: (ulong)KeystrokeDelayMs,
                direction: Direction.Descending,
                enabled: false,
                workMode: WorkMode.OneShot,
                eventEnabled: true,
                autoUpdate: true);
            keyTimer.LimitReached += OnKeyTimerTick;

            this.channelBus.AttachDevice(this);
            ResetDisplayState();
        }

        public void Reset()
        {
            lock(sync)
            {
                keyQueue.Clear();
                keyBusy = false;
                proHeld = false;
                keyTimer.Enabled = false;
                keyTimer.ResetValue();
                ResetDisplayState();
            }
        }

        public void Dispose()
        {
            StopRemoteServer();
        }

        public void StartRemoteServer(int port = 19697)
        {
            lock(serverSync)
            {
                StopRemoteServerLocked();
                remotePort = port;
                remoteRunning = true;
                remoteListener = new TcpListener(IPAddress.Loopback, port);
                remoteListener.Start();

                remoteAcceptThread = new Thread(RemoteAcceptLoop)
                {
                    IsBackground = true,
                    Name = $"DSKY-RemoteServer-{port}"
                };
                remoteAcceptThread.Start();
                this.Log(LogLevel.Info, "DSKY remote server listening on 127.0.0.1:{0}", port);
            }
        }

        public void StopRemoteServer()
        {
            lock(serverSync)
            {
                StopRemoteServerLocked();
            }
        }

        public void OnChannelWrite(int channel, ushort value)
        {
            lock(sync)
            {
                switch(channel)
                {
                case 0x08: // Channel 010 (octal): 7-segment display + row 12 caution lamps
                    DecodeChannel10(value);
                    break;
                case 0x09: // Channel 011 (octal): DSKY indicator lamps
                    channel11 = value;
                    if((value & 0x0002) != 0)
                    {
                        compActyPulseLatch = true;
                    }
                    break;
                case 0x0B: // Channel 013 (octal): bit 10 = lamp test
                    channel13 = value;
                    break;
                case 0x73: // Virtual hardware channel 0163 (octal): RESTART, STBY, AGC WARN, TEMP, etc.
                    channel163 = value;
                    break;
                }
            }
        }

        public void PressKey(string key)
        {
            if(string.IsNullOrWhiteSpace(key))
            {
                throw new RecoverableException("Key name cannot be empty");
            }

            if(!TryParseKey(key, out bool isPro, out ushort keyCode))
            {
                throw new RecoverableException($"Unknown DSKY key '{key}'");
            }

            bool dispatchNow = false;
            lock(sync)
            {
                if(!keyBusy)
                {
                    keyBusy = true;
                    dispatchNow = true;
                }
                else
                {
                    keyQueue.Enqueue(new KeyEvent { IsPro = isPro, KeyCode = keyCode });
                }
            }

            if(dispatchNow)
            {
                DispatchKeyEvent(isPro, keyCode);
                ArmKeyTimer();
            }
        }

        public void PressKeys(string sequence)
        {
            if(string.IsNullOrEmpty(sequence))
            {
                return;
            }

            foreach(char ch in sequence)
            {
                if(char.IsWhiteSpace(ch))
                {
                    continue;
                }
                PressKey(ch.ToString());
            }
        }

        public void SetProKey(bool pressed)
        {
            channelBus.SetInputChannelBit(0x1A, 0x2000, !pressed); // Ch 032 bit 14 (020000 octal), active low
        }

        public string GetProg()
        {
            lock(sync)
            {
                return new string(progDigits);
            }
        }

        public string GetVerb()
        {
            lock(sync)
            {
                return new string(verbDigits);
            }
        }

        public string GetNoun()
        {
            lock(sync)
            {
                return new string(nounDigits);
            }
        }

        public string GetRegister(int index)
        {
            lock(sync)
            {
                switch(index)
                {
                case 1: return FormatRegister(r1Plus, r1Minus, r1Digits);
                case 2: return FormatRegister(r2Plus, r2Minus, r2Digits);
                case 3: return FormatRegister(r3Plus, r3Minus, r3Digits);
                default:
                    throw new RecoverableException($"Invalid DSKY register index {index}; expected 1, 2, or 3");
                }
            }
        }

        public bool IsLampLit(string lampName)
        {
            if(string.IsNullOrWhiteSpace(lampName))
            {
                return false;
            }

            string normalized = lampName.Trim().ToUpperInvariant().Replace(" ", "_").Replace("-", "_");
            lock(sync)
            {
                switch(normalized)
                {
                case "COMP_ACTY":
                case "COMPACTY":
                    return (channel11 & 0x0002) != 0;
                case "UPLINK_ACTY":
                case "UPLINKACTY":
                    return (channel11 & 0x0004) != 0;
                case "TEMP":
                    return ((channel11 & 0x0008) != 0) || ((channel163 & 0x0008) != 0);
                case "KEY_REL":
                case "KEYREL":
                    // Report commanded state (ignoring flash-off blink phase) for deterministic assertions
                    return (channel11 & 0x0010) != 0;
                case "VN_FLASH":
                case "VNFLASH":
                    return (channel11 & 0x0020) != 0;
                case "OPR_ERR":
                case "OPER_ERR":
                case "OPRERR":
                    // Report commanded state (ignoring flash-off blink phase) for deterministic assertions
                    return (channel11 & 0x0040) != 0;
                case "RESTART":
                    return (channel163 & 0x0080) != 0;
                case "STBY":
                case "STANDBY":
                    return (channel163 & 0x0100) != 0;
                case "AGC_WARN":
                case "AGCWARN":
                    return (channel163 & 0x0001) != 0;
                case "PRIO_DISP":
                case "PRIODISP":
                    return (channel10Row12 & 0x0001) != 0;
                case "NO_DAP":
                case "NODAP":
                    return (channel10Row12 & 0x0002) != 0;
                case "VEL":
                    return (channel10Row12 & 0x0004) != 0;
                case "NO_ATT":
                case "NOATT":
                    return (channel10Row12 & 0x0008) != 0;
                case "ALT":
                    return (channel10Row12 & 0x0010) != 0;
                case "GIMBAL_LOCK":
                case "GIMBALLOCK":
                    return (channel10Row12 & 0x0020) != 0;
                case "TRACKER":
                    return (channel10Row12 & 0x0080) != 0;
                case "PROG":
                    return (channel10Row12 & 0x0100) != 0;
                default:
                    throw new RecoverableException($"Unknown DSKY lamp '{lampName}'");
                }
            }
        }

        public string GetDisplay()
        {
            lock(sync)
            {
                var sb = new StringBuilder();
                sb.AppendLine($"COMP ACTY : {(IsLampLit("COMP_ACTY") ? "ON " : "OFF")}   PROG : [{new string(progDigits)}]");
                sb.AppendLine($"VERB      : [{new string(verbDigits)}]    NOUN : [{new string(nounDigits)}]");
                sb.AppendLine($"R1        : [{FormatRegister(r1Plus, r1Minus, r1Digits)}]");
                sb.AppendLine($"R2        : [{FormatRegister(r2Plus, r2Minus, r2Digits)}]");
                sb.AppendLine($"R3        : [{FormatRegister(r3Plus, r3Minus, r3Digits)}]");

                var activeLamps = new List<string>();
                string[] lamps =
                {
                    "UPLINK_ACTY", "NO_ATT", "STBY", "KEY_REL", "OPR_ERR", "PRIO_DISP", "NO_DAP",
                    "TEMP", "GIMBAL_LOCK", "PROG", "RESTART", "TRACKER", "ALT", "VEL", "AGC_WARN"
                };
                foreach(string lamp in lamps)
                {
                    if(IsLampLit(lamp))
                    {
                        activeLamps.Add(lamp);
                    }
                }
                sb.Append($"LAMPS     : {(activeLamps.Count > 0 ? string.Join(" ", activeLamps) : "(none)")}");
                return sb.ToString();
            }
        }

        public string GetStateJson()
        {
            string progStr;
            string verbStr;
            string nounStr;
            string r1Str;
            string r2Str;
            string r3Str;
            ushort ch10Row12Snap;
            ushort ch11Snap;
            ushort ch163Snap;
            bool compActy;

            lock(sync)
            {
                compActy = ((channel11 & 0x0002) != 0) || compActyPulseLatch;
                compActyPulseLatch = false;

                progStr = new string(progDigits);
                verbStr = new string(verbDigits);
                nounStr = new string(nounDigits);
                r1Str = FormatRegister(r1Plus, r1Minus, r1Digits);
                r2Str = FormatRegister(r2Plus, r2Minus, r2Digits);
                r3Str = FormatRegister(r3Plus, r3Minus, r3Digits);

                ch10Row12Snap = channel10Row12;
                ch11Snap = channel11;
                ch163Snap = channel163;
            }

            bool uplinkActy = (ch11Snap & 0x0004) != 0;
            bool noAtt = (ch10Row12Snap & 0x0008) != 0;
            bool stby = (ch163Snap & 0x0100) != 0;
            bool keyRel = (ch163Snap & 0x0010) != 0;
            bool oprErr = (ch163Snap & 0x0040) != 0;
            bool prioDisp = (ch10Row12Snap & 0x0001) != 0;
            bool noDap = (ch10Row12Snap & 0x0002) != 0;
            bool temp = ((ch11Snap & 0x0008) != 0) || ((ch163Snap & 0x0008) != 0);
            bool gimbalLock = (ch10Row12Snap & 0x0020) != 0;
            bool progLamp = (ch10Row12Snap & 0x0100) != 0;
            bool restart = (ch163Snap & 0x0080) != 0;
            bool tracker = (ch10Row12Snap & 0x0080) != 0;
            bool alt = (ch10Row12Snap & 0x0010) != 0;
            bool vel = (ch10Row12Snap & 0x0004) != 0;
            bool agcWarn = (ch163Snap & 0x0001) != 0;
            bool vnBlank = (ch163Snap & 0x0020) != 0;
            bool elOff = (ch163Snap & 0x0200) != 0;

            Block2AGC cpu = GetCpu();
            bool fastMode = false;
            try
            {
                fastMode = EmulationManager.Instance?.CurrentEmulation?.MasterTimeSource?.AdvanceImmediately ?? false;
            }
            catch
            {
                fastMode = false;
            }

            ushort t2 = ReadRamWordSafe(0x0028); // TIME2 (024 octal)
            ushort t1 = ReadRamWordSafe(0x002A); // TIME1 (025 octal)
            ushort t3 = ReadRamWordSafe(0x002C); // TIME3 (026 octal)
            ushort t4 = ReadRamWordSafe(0x002E); // TIME4 (027 octal)
            ushort t5 = ReadRamWordSafe(0x0030); // TIME5 (030 octal)
            ushort t6 = ReadRamWordSafe(0x0032); // TIME6 (031 octal)

            ushort busCh10 = channelBus.ReadChannel(0x08); // 010 octal
            ushort busCh11 = channelBus.ReadChannel(0x09); // 011 octal
            ushort busCh13 = channelBus.ReadChannel(0x0B); // 013 octal
            ushort busCh15 = channelBus.ReadChannel(0x0D); // 015 octal
            ushort busCh32 = channelBus.ReadChannel(0x1A); // 032 octal
            ushort busCh77 = channelBus.ReadChannel(0x3F); // 077 octal

            string BoolJson(bool v) => v ? "true" : "false";

            var sb = new StringBuilder(1024);
            sb.Append("{");
            sb.Append($"\"prog\":\"{EscapeJson(progStr)}\",");
            sb.Append($"\"verb\":\"{EscapeJson(verbStr)}\",");
            sb.Append($"\"noun\":\"{EscapeJson(nounStr)}\",");
            sb.Append($"\"r1\":\"{EscapeJson(r1Str)}\",");
            sb.Append($"\"r2\":\"{EscapeJson(r2Str)}\",");
            sb.Append($"\"r3\":\"{EscapeJson(r3Str)}\",");
            sb.Append($"\"vnBlank\":{BoolJson(vnBlank)},");
            sb.Append($"\"elOff\":{BoolJson(elOff)},");
            sb.Append("\"lamps\":{");
            sb.Append($"\"COMP_ACTY\":{BoolJson(compActy)},");
            sb.Append($"\"UPLINK_ACTY\":{BoolJson(uplinkActy)},");
            sb.Append($"\"NO_ATT\":{BoolJson(noAtt)},");
            sb.Append($"\"STBY\":{BoolJson(stby)},");
            sb.Append($"\"KEY_REL\":{BoolJson(keyRel)},");
            sb.Append($"\"OPR_ERR\":{BoolJson(oprErr)},");
            sb.Append($"\"PRIO_DISP\":{BoolJson(prioDisp)},");
            sb.Append($"\"NO_DAP\":{BoolJson(noDap)},");
            sb.Append($"\"TEMP\":{BoolJson(temp)},");
            sb.Append($"\"GIMBAL_LOCK\":{BoolJson(gimbalLock)},");
            sb.Append($"\"PROG\":{BoolJson(progLamp)},");
            sb.Append($"\"RESTART\":{BoolJson(restart)},");
            sb.Append($"\"TRACKER\":{BoolJson(tracker)},");
            sb.Append($"\"ALT\":{BoolJson(alt)},");
            sb.Append($"\"VEL\":{BoolJson(vel)},");
            sb.Append($"\"AGC_WARN\":{BoolJson(agcWarn)}");
            sb.Append("},");
            sb.Append("\"telemetry\":{");
            sb.Append($"\"z\":\"{(cpu != null ? FormatOctal4(cpu.RegZ) : "0000")}\",");
            sb.Append($"\"a\":\"{(cpu != null ? FormatOctal6(cpu.RegA) : "000000")}\",");
            sb.Append($"\"l\":\"{(cpu != null ? FormatOctal6(cpu.RegL) : "000000")}\",");
            sb.Append($"\"q\":\"{(cpu != null ? FormatOctal6(cpu.RegQ) : "000000")}\",");
            sb.Append($"\"eb\":\"{(cpu != null ? FormatOctal2(cpu.RegEB) : "00")}\",");
            sb.Append($"\"fb\":\"{(cpu != null ? FormatOctal2(cpu.RegFB) : "00")}\",");
            sb.Append($"\"bb\":\"{(cpu != null ? FormatOctal5(cpu.RegBB) : "00000")}\",");
            sb.Append($"\"sb\":{(cpu != null ? cpu.Superbank : 0)},");
            sb.Append($"\"intEnabled\":{BoolJson(cpu != null && cpu.AllowInterrupt)},");
            sb.Append($"\"inIsr\":{BoolJson(cpu != null && cpu.InIsr)},");
            sb.Append($"\"extraCode\":{BoolJson(cpu != null && cpu.ExtraCode)},");
            sb.Append($"\"standby\":{BoolJson(cpu != null && cpu.Standby)},");
            sb.Append($"\"fastMode\":{BoolJson(fastMode)},");
            sb.Append($"\"mct\":{(cpu != null ? cpu.CycleCount : 0)},");
            sb.Append($"\"instructions\":{(cpu != null ? cpu.ExecutedInstructions : 0)},");
            sb.Append($"\"restarts\":{(cpu != null ? cpu.RestartCount : 0)},");
            sb.Append($"\"time1\":\"{FormatOctal5(t1)}\",");
            sb.Append($"\"time2\":\"{FormatOctal5(t2)}\",");
            sb.Append($"\"time3\":\"{FormatOctal5(t3)}\",");
            sb.Append($"\"time4\":\"{FormatOctal5(t4)}\",");
            sb.Append($"\"time5\":\"{FormatOctal5(t5)}\",");
            sb.Append($"\"time6\":\"{FormatOctal5(t6)}\",");
            sb.Append($"\"time1Dec\":{t1},");
            sb.Append($"\"time2Dec\":{t2},");
            sb.Append($"\"time3Dec\":{t3},");
            sb.Append($"\"time4Dec\":{t4},");
            sb.Append($"\"ch10\":\"{FormatOctal5(busCh10)}\",");
            sb.Append($"\"ch11\":\"{FormatOctal5(busCh11)}\",");
            sb.Append($"\"ch13\":\"{FormatOctal5(busCh13)}\",");
            sb.Append($"\"ch15\":\"{FormatOctal5(busCh15)}\",");
            sb.Append($"\"ch32\":\"{FormatOctal5(busCh32)}\",");
            sb.Append($"\"ch77\":\"{FormatOctal5(busCh77)}\",");
            sb.Append($"\"ch163\":\"{FormatOctal5(ch163Snap)}\",");
            sb.Append($"\"ch32Val\":{busCh32},");
            sb.Append($"\"ch77Val\":{busCh77}");
            sb.Append("}}");
            return sb.ToString();
        }

        public GPIO KeyruptIRQ { get; }

        public int KeystrokeDelayMs { get; set; } = 50;

        private struct KeyEvent
        {
            public bool IsPro;
            public ushort KeyCode;
        }

        private void ResetDisplayState()
        {
            progDigits[0] = ' ';
            progDigits[1] = ' ';
            verbDigits[0] = ' ';
            verbDigits[1] = ' ';
            nounDigits[0] = ' ';
            nounDigits[1] = ' ';

            for(int i = 0; i < 5; i++)
            {
                r1Digits[i] = ' ';
                r2Digits[i] = ' ';
                r3Digits[i] = ' ';
            }

            r1Plus = false;
            r1Minus = false;
            r2Plus = false;
            r2Minus = false;
            r3Plus = false;
            r3Minus = false;

            channel10Row12 = 0;
            channel11 = 0;
            channel13 = 0;
            channel163 = 0;
            compActyPulseLatch = false;
        }

        private void DispatchKeyEvent(bool isPro, ushort keyCode)
        {
            if(isPro)
            {
                lock(sync)
                {
                    proHeld = true;
                }
                SetProKey(true);
                this.Log(LogLevel.Noisy, "DSKY key PRO pressed");
            }
            else
            {
                channelBus.WriteChannelFromPeripheral(0x0D, keyCode); // Channel 015 octal
                KeyruptIRQ.Set(true);
                KeyruptIRQ.Set(false);
                this.Log(LogLevel.Noisy, "DSKY keycode {0} (octal {1}) sent via KEYRUPT1", keyCode, Convert.ToString(keyCode, 8));
            }
        }

        private void ArmKeyTimer()
        {
            keyTimer.Enabled = false;
            keyTimer.Limit = (ulong)Math.Max(1, KeystrokeDelayMs);
            keyTimer.ResetValue();
            keyTimer.Enabled = true;
        }

        private void OnKeyTimerTick()
        {
            bool wasProHeld;
            KeyEvent nextEvent = default(KeyEvent);
            bool hasNext = false;

            lock(sync)
            {
                wasProHeld = proHeld;
                if(wasProHeld)
                {
                    proHeld = false;
                    // Release PRO and keep busy one extra delay interval before any queued key
                    hasNext = keyQueue.Count > 0;
                    if(!hasNext)
                    {
                        keyBusy = false;
                    }
                }
                else if(keyQueue.Count > 0)
                {
                    nextEvent = keyQueue.Dequeue();
                    hasNext = true;
                }
                else
                {
                    keyBusy = false;
                }
            }

            if(wasProHeld)
            {
                SetProKey(false);
                this.Log(LogLevel.Noisy, "DSKY key PRO released");
                if(hasNext)
                {
                    ArmKeyTimer();
                }
                return;
            }

            if(hasNext)
            {
                DispatchKeyEvent(nextEvent.IsPro, nextEvent.KeyCode);
                ArmKeyTimer();
            }
        }

        private void DecodeChannel10(ushort value)
        {
            int row = (value >> 11) & 0x0F;
            char left = Decode5BitDigit((value >> 5) & 0x1F);
            char right = Decode5BitDigit(value & 0x1F);
            bool signBit = (value & 0x0400) != 0;

            switch(row)
            {
            case 12:
                channel10Row12 = value;
                break;
            case 11:
                progDigits[0] = left;
                progDigits[1] = right;
                break;
            case 10:
                verbDigits[0] = left;
                verbDigits[1] = right;
                break;
            case 9:
                nounDigits[0] = left;
                nounDigits[1] = right;
                break;
            case 8:
                r1Digits[0] = right;
                break;
            case 7:
                r1Plus = signBit;
                r1Digits[1] = left;
                r1Digits[2] = right;
                break;
            case 6:
                r1Minus = signBit;
                r1Digits[3] = left;
                r1Digits[4] = right;
                break;
            case 5:
                r2Plus = signBit;
                r2Digits[0] = left;
                r2Digits[1] = right;
                break;
            case 4:
                r2Minus = signBit;
                r2Digits[2] = left;
                r2Digits[3] = right;
                break;
            case 3:
                r2Digits[4] = left;
                r3Digits[0] = right;
                break;
            case 2:
                r3Plus = signBit;
                r3Digits[1] = left;
                r3Digits[2] = right;
                break;
            case 1:
                r3Minus = signBit;
                r3Digits[3] = left;
                r3Digits[4] = right;
                break;
            }
        }

        private static string FormatRegister(bool plus, bool minus, char[] digits)
        {
            char sign = plus ? '+' : (minus ? '-' : ' ');
            return sign + new string(digits);
        }

        private static char Decode5BitDigit(int code)
        {
            switch(code & 0x1F)
            {
            case 0: return ' ';
            case 21: return '0';
            case 3: return '1';
            case 25: return '2';
            case 27: return '3';
            case 15: return '4';
            case 30: return '5';
            case 28: return '6';
            case 19: return '7';
            case 29: return '8';
            case 31: return '9';
            default: return '?';
            }
        }

        private static bool TryParseKey(string key, out bool isPro, out ushort keyCode)
        {
            isPro = false;
            keyCode = 0;
            switch(key.Trim().ToUpperInvariant())
            {
            case "V":
            case "VERB":
                keyCode = 17;
                return true;
            case "N":
            case "NOUN":
                keyCode = 31;
                return true;
            case "+":
            case "PLUS":
                keyCode = 26;
                return true;
            case "-":
            case "MINUS":
                keyCode = 27;
                return true;
            case "0":
                keyCode = 16;
                return true;
            case "1":
                keyCode = 1;
                return true;
            case "2":
                keyCode = 2;
                return true;
            case "3":
                keyCode = 3;
                return true;
            case "4":
                keyCode = 4;
                return true;
            case "5":
                keyCode = 5;
                return true;
            case "6":
                keyCode = 6;
                return true;
            case "7":
                keyCode = 7;
                return true;
            case "8":
                keyCode = 8;
                return true;
            case "9":
                keyCode = 9;
                return true;
            case "C":
            case "CLR":
            case "CLEAR":
                keyCode = 30;
                return true;
            case "K":
            case "KEYREL":
            case "KEY_REL":
                keyCode = 25;
                return true;
            case "E":
            case "ENTR":
            case "ENTER":
                keyCode = 28;
                return true;
            case "R":
            case "RSET":
            case "RESET":
                keyCode = 18;
                return true;
            case "P":
            case "PRO":
            case "PROCEED":
                isPro = true;
                return true;
            default:
                return false;
            }
        }

        private void StopRemoteServerLocked()
        {
            remoteRunning = false;
            try
            {
                remoteListener?.Stop();
            }
            catch
            {
                // Ignore listener shutdown errors
            }
            remoteListener = null;
            remoteAcceptThread = null;
        }

        private void RemoteAcceptLoop()
        {
            while(remoteRunning)
            {
                TcpListener listener;
                lock(serverSync)
                {
                    listener = remoteListener;
                }
                if(listener == null)
                {
                    break;
                }

                try
                {
                    TcpClient client = listener.AcceptTcpClient();
                    var clientThread = new Thread(() => HandleRemoteClient(client))
                    {
                        IsBackground = true,
                        Name = $"DSKY-Client-{remotePort}"
                    };
                    clientThread.Start();
                }
                catch(SocketException)
                {
                    if(!remoteRunning)
                    {
                        break;
                    }
                }
                catch(ObjectDisposedException)
                {
                    break;
                }
            }
        }

        private void HandleRemoteClient(TcpClient client)
        {
            try
            {
                using(client)
                using(NetworkStream stream = client.GetStream())
                using(var reader = new StreamReader(stream, Encoding.UTF8))
                using(var writer = new StreamWriter(stream, new UTF8Encoding(false)) { AutoFlush = true })
                {
                    string line;
                    while(remoteRunning && (line = reader.ReadLine()) != null)
                    {
                        string cmd = line.Trim();
                        if(cmd.Length == 0)
                        {
                            continue;
                        }

                        if(cmd.Equals("STATE", StringComparison.OrdinalIgnoreCase))
                        {
                            writer.WriteLine(GetStateJson());
                        }
                        else if(cmd.StartsWith("KEY ", StringComparison.OrdinalIgnoreCase))
                        {
                            string keyName = cmd.Substring(4).Trim();
                            try
                            {
                                PressKey(keyName);
                                writer.WriteLine("OK");
                            }
                            catch(Exception ex)
                            {
                                writer.WriteLine($"ERR {ex.Message}");
                            }
                        }
                        else if(cmd.StartsWith("KEYS ", StringComparison.OrdinalIgnoreCase))
                        {
                            string seq = cmd.Substring(5).Trim();
                            try
                            {
                                PressKeys(seq);
                                writer.WriteLine("OK");
                            }
                            catch(Exception ex)
                            {
                                writer.WriteLine($"ERR {ex.Message}");
                            }
                        }
                        else if(cmd.Equals("SEU", StringComparison.OrdinalIgnoreCase))
                        {
                            try
                            {
                                bool wasRunning = !machine.IsPaused;
                                if(wasRunning)
                                {
                                    machine.Pause();
                                }
                                try
                                {
                                    // Inject TC 0001 (0x0001) into both Executive return paths so TCTrap fires whether idle or mid-job:
                                    // - Idle path (ADVAN -> NUDIRECT -> DXCH 0165 -> SUPDXCHZ): LOC (0164 = 0x00E8) = 0x0001, LOC+1 (0165 = 0x00EA) = 0x0000, NEWJOB (0067 = 0x006E) = 0x0000
                                    // - Mid-job path (ENDOFJOB -> DUMMYJOB -> CA SELFRET -> SUPDXCHZ+1): SELFRET (1361 = 0x05E2) = 0x0001
                                    machine.SystemBus.WriteWord(0x00E8, 0x0001);
                                    machine.SystemBus.WriteWord(0x00EA, 0x0000);
                                    machine.SystemBus.WriteWord(0x05E2, 0x0001);
                                    machine.SystemBus.WriteWord(0x006E, 0x0000);
                                }
                                finally
                                {
                                    if(wasRunning)
                                    {
                                        machine.Start();
                                    }
                                }
                                this.Log(LogLevel.Info, "Injected simulated SEU bit-flip into Executive NEWJOB/LOC/SELFRET");
                                writer.WriteLine("OK");
                            }
                            catch(Exception ex)
                            {
                                writer.WriteLine($"ERR {ex.Message}");
                            }
                        }
                        else if(cmd.StartsWith("SPEED ", StringComparison.OrdinalIgnoreCase))
                        {
                            string arg = cmd.Substring(6).Trim().ToLowerInvariant();
                            bool fast;
                            if(arg == "fast" || arg == "max" || arg == "1" || arg == "true")
                            {
                                fast = true;
                            }
                            else if(arg == "realtime" || arg == "1x" || arg == "normal" || arg == "0" || arg == "false")
                            {
                                fast = false;
                            }
                            else
                            {
                                writer.WriteLine($"ERR Invalid speed mode '{arg}'");
                                continue;
                            }

                            try
                            {
                                EmulationManager.Instance.CurrentEmulation.MasterTimeSource.AdvanceImmediately = fast;
                                writer.WriteLine("OK");
                            }
                            catch(Exception ex)
                            {
                                writer.WriteLine($"ERR {ex.Message}");
                            }
                        }
                        else if(cmd.StartsWith("LOADROM ", StringComparison.OrdinalIgnoreCase))
                        {
                            string path = cmd.Substring(8).Trim();
                            Block2AGC cpu = GetCpu();
                            if(cpu == null)
                            {
                                writer.WriteLine("ERR CPU not found");
                                continue;
                            }
                            if(string.IsNullOrEmpty(path) || !File.Exists(path))
                            {
                                writer.WriteLine($"ERR ROM file not found: {path}");
                                continue;
                            }

                            try
                            {
                                bool wasRunning = !machine.IsPaused;
                                if(wasRunning)
                                {
                                    machine.Pause();
                                }
                                try
                                {
                                    cpu.LoadCoreRope(new ReadFilePath(path));
                                    machine.Reset();
                                }
                                finally
                                {
                                    if(wasRunning)
                                    {
                                        machine.Start();
                                    }
                                }
                                writer.WriteLine("OK");
                            }
                            catch(Exception ex)
                            {
                                writer.WriteLine($"ERR {ex.Message}");
                            }
                        }
                        else if(cmd.Equals("PRO DOWN", StringComparison.OrdinalIgnoreCase))
                        {
                            SetProKey(true);
                            writer.WriteLine("OK");
                        }
                        else if(cmd.Equals("PRO UP", StringComparison.OrdinalIgnoreCase))
                        {
                            SetProKey(false);
                            writer.WriteLine("OK");
                        }
                        else if(cmd.Equals("RESET", StringComparison.OrdinalIgnoreCase))
                        {
                            try
                            {
                                machine.Reset();
                                writer.WriteLine("OK");
                            }
                            catch(Exception ex)
                            {
                                writer.WriteLine($"ERR {ex.Message}");
                            }
                        }
                        else
                        {
                            writer.WriteLine($"ERR Unknown command '{cmd}'");
                        }
                    }
                }
            }
            catch(IOException)
            {
                // Client disconnected
            }
            catch(SocketException)
            {
                // Client disconnected
            }
        }

        private Block2AGC GetCpu()
        {
            return machine.SystemBus.GetCPUs().OfType<Block2AGC>().FirstOrDefault();
        }

        private ushort ReadRamWordSafe(ulong byteOffset)
        {
            try
            {
                return (ushort)(machine.SystemBus.ReadWord(byteOffset) & 0x7FFF);
            }
            catch
            {
                return 0;
            }
        }

        private static string FormatOctal2(int value) => Convert.ToString(value & 0x3F, 8).PadLeft(2, '0');
        private static string FormatOctal4(int value) => Convert.ToString(value & 0xFFF, 8).PadLeft(4, '0');
        private static string FormatOctal5(int value) => Convert.ToString(value & 0x7FFF, 8).PadLeft(5, '0');
        private static string FormatOctal6(int value) => Convert.ToString(value & 0xFFFF, 8).PadLeft(6, '0');

        private static string EscapeJson(string s)
        {
            if(string.IsNullOrEmpty(s))
            {
                return "";
            }
            return s.Replace("\\", "\\\\").Replace("\"", "\\\"");
        }

        private readonly IMachine machine;
        private readonly AGCChannelBus channelBus;
        private readonly LimitTimer keyTimer;
        private readonly object sync = new object();
        private readonly object serverSync = new object();
        private readonly Queue<KeyEvent> keyQueue = new Queue<KeyEvent>();

        private readonly char[] progDigits = new char[2];
        private readonly char[] verbDigits = new char[2];
        private readonly char[] nounDigits = new char[2];
        private readonly char[] r1Digits = new char[5];
        private readonly char[] r2Digits = new char[5];
        private readonly char[] r3Digits = new char[5];

        private bool r1Plus;
        private bool r1Minus;
        private bool r2Plus;
        private bool r2Minus;
        private bool r3Plus;
        private bool r3Minus;

        private ushort channel10Row12;
        private ushort channel11;
        private ushort channel13;
        private ushort channel163;
        private bool compActyPulseLatch;

        private bool keyBusy;
        private bool proHeld;

        private volatile bool remoteRunning;
        private int remotePort;
        private TcpListener remoteListener;
        private Thread remoteAcceptThread;
    }
}
