//
// Block II Apollo Guidance Computer (AGC) Model for Renode
//
// This file is licensed under the MIT License.
//

using System;
using System.Collections.Generic;

using Antmicro.Renode.Core;
using Antmicro.Renode.Logging;
using Antmicro.Renode.Peripherals;

namespace Antmicro.Renode.Peripherals.Miscellaneous
{
    public interface IAGCChannelDevice
    {
        void OnChannelWrite(int channel, ushort value);
    }

    public class AGCChannelBus : IPeripheral
    {
        public AGCChannelBus(IMachine machine)
        {
            this.machine = machine;
            Reset();
        }

        public void Reset()
        {
            lock(sync)
            {
                Array.Clear(channels, 0, channels.Length);
                Array.Clear(channel10Latches, 0, channel10Latches.Length);

                // Channels 030-033 (octal) carry inverted (active-low) discrete inputs.
                channels[0x18] = 0x3FFF; // 030 octal (14 bits active-low)
                channels[0x19] = 0x7FFF; // 031 octal
                channels[0x1A] = 0x7FFF; // 032 octal (bit 14 = 020000 octal = PRO released)
                channels[0x1B] = 0x7FFF; // 033 octal
            }
        }

        public void AttachDevice(IAGCChannelDevice device)
        {
            if(device == null)
            {
                return;
            }
            lock(sync)
            {
                if(!devices.Contains(device))
                {
                    devices.Add(device);
                }
            }
        }

        public void DetachDevice(IAGCChannelDevice device)
        {
            if(device == null)
            {
                return;
            }
            lock(sync)
            {
                devices.Remove(device);
            }
        }

        public ushort ReadChannel(int channel)
        {
            if(channel < 0 || channel >= ChannelCount)
            {
                return 0;
            }
            lock(sync)
            {
                return (ushort)(channels[channel] & 0x7FFF);
            }
        }

        public void WriteChannelFromCpu(int channel, ushort value)
        {
            if(channel < 0 || channel >= ChannelCount)
            {
                return;
            }

            ushort masked = (ushort)(value & 0x7FFF);
            IAGCChannelDevice[] snapshot;
            lock(sync)
            {
                channels[channel] = masked;
                if(channel == 0x08) // 010 octal
                {
                    int row = (masked >> 11) & 0x0F;
                    channel10Latches[row] = masked;
                }
                snapshot = devices.ToArray();
            }

            for(int i = 0; i < snapshot.Length; i++)
            {
                snapshot[i].OnChannelWrite(channel, masked);
            }
        }

        public void WriteChannelFromPeripheral(int channel, ushort value)
        {
            if(channel < 0 || channel >= ChannelCount)
            {
                return;
            }

            ushort masked = (ushort)(value & 0x7FFF);
            bool triggerRset = false;
            lock(sync)
            {
                if((channel == 0x0D || channel == 0x0E) && masked == 0x12) // Ch 015 or 016, RSET (022 octal)
                {
                    triggerRset = true;
                }
                if(channel == 0x1B) // Ch 033: bits 11-15 (076000 octal) are internal latches
                {
                    masked = (ushort)((channels[0x1B] & 0x7C00) | (masked & 0x03FF));
                }
                channels[channel] = masked;
            }

            if(triggerRset)
            {
                OnRestartKeyPressed?.Invoke();
            }
        }

        public void WriteInternalChannel(int channel, ushort value)
        {
            if(channel < 0 || channel >= ChannelCount)
            {
                return;
            }
            lock(sync)
            {
                channels[channel] = (ushort)(value & 0x7FFF);
            }
        }

        public void SetInputChannelBit(int channel, int mask, bool high)
        {
            if(channel < 0 || channel >= ChannelCount)
            {
                return;
            }
            lock(sync)
            {
                if(high)
                {
                    channels[channel] = (ushort)((channels[channel] | mask) & 0x7FFF);
                }
                else
                {
                    channels[channel] = (ushort)((channels[channel] & ~mask) & 0x7FFF);
                }
            }
        }

        public void NotifyHardwareChannel(int channel, ushort value)
        {
            ushort masked = (ushort)(value & 0x7FFF);
            IAGCChannelDevice[] snapshot;
            lock(sync)
            {
                if(channel >= 0 && channel < ChannelCount)
                {
                    channels[channel] = masked;
                }
                snapshot = devices.ToArray();
            }

            for(int i = 0; i < snapshot.Length; i++)
            {
                snapshot[i].OnChannelWrite(channel, masked);
            }
        }

        public ushort GetChannel(int channel)
        {
            return ReadChannel(channel);
        }

        public void SetChannel(int channel, ushort value)
        {
            WriteChannelFromPeripheral(channel, value);
        }

        public ushort GetChannel10Latch(int row)
        {
            if(row < 0 || row >= 16)
            {
                return 0;
            }
            lock(sync)
            {
                return channel10Latches[row];
            }
        }

        public event Action OnRestartKeyPressed;

        public const int ChannelCount = 512;

        private readonly IMachine machine;
        private readonly object sync = new object();
        private readonly ushort[] channels = new ushort[ChannelCount];
        private readonly ushort[] channel10Latches = new ushort[16];
        private readonly List<IAGCChannelDevice> devices = new List<IAGCChannelDevice>();
    }
}
