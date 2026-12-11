<img src="assets/icon.svg" width="64" height="64" alt="">

# Block II Apollo Guidance Computer (AGC) in Renode

A standalone, pure-C# [Renode](https://renode.io/) platform model of the **Block II Apollo Guidance Computer (AGC)** and **Display & Keyboard (DSKY)** — dynamically compiled by Renode via `include` without forking Renode.

It passes the full **VirtualAGC Validation Suite** (Edwin D. Smally's Block II AGC Self-Check → `PROG 77`) and boots unmodified **Apollo 11 Lunar Module flight software (`Luminary 099`)**, including `V35E` (DSKY lamp test), `V16N36E` (live mission elapsed time), `V21N27E` / `V91E` (self-check & bank checksums), and a Renode-only **Single-Event Upset (SEU) fault-injection & `RESTART` recovery** test.

---

## Architecture

```mermaid
flowchart LR
    CPU["Block2AGC (BaseCPU, IGPIOReceiver)<br/>3200 Hz LimitTimer · 11.71875 µs/MCT<br/>Ones'-complement ALU · Banking · RUPTs"]
    RAM["MappedMemory: ram<br/>sysbus 0x00000 (4 KiB)<br/>2K 15-bit Erasable words"]
    ROM["MappedMemory: rom<br/>sysbus 0x10000 (72 KiB)<br/>36K 15-bit Fixed Core Rope words"]
    BUS["AGCChannelBus<br/>512 x 15-bit I/O channels<br/>Ch010 relay latches · Ch030-033 active-low"]
    DSKY["DSKY (IAGCChannelDevice)<br/>Ch010/011/013/0163 decoder<br/>50 ms virtual keystroke queue"]

    CPU <-->|"Word-to-byte (wordAddr * 2)"| RAM
    CPU -->|"Banked + Superbank reads"| ROM
    CPU <-->|"READ/WRITE/RAND/WAND/..."| BUS
    BUS <-->|"Relay & hardware channels"| DSKY
    DSKY -->|"KeyruptIRQ -> cpu@5"| CPU
```

### Repository Layout

| Path | Purpose |
| :--- | :--- |
| [Block2AGC.cs](src/CPU/Block2AGC.cs) | `BaseCPU` lifecycle, `ExecuteInstructions` virtual-time loop, `3200 Hz` `LimitTimer` scaler (`TIME1`–`TIME6`), hardware alarms (`TCTrap`, `RuptLock`, `NightWatchman`), `GOJAM` restart, octal register dump |
| [Block2AGCMemory.cs](src/CPU/Block2AGCMemory.cs) | `MappedMemory` bus bridge, `EB`/`FB`/Superbank translation, editing registers (`CYR`/`SR`/`CYL`/`EDOP`), `yaYUL` `.bin` core-rope loader, CPU I/O channel semantics |
| [Block2AGCOpcodes.cs](src/CPU/Block2AGCOpcodes.cs) | 15/16-bit ones'-complement math (`AddSP16`, `SimulateDV`), full Basic + `EXTEND` Block II ISA, `INDEX` extracode forwarding, interrupt arbitration & `RESUME`, octal disassembler + register-delta trace |
| [AGCChannelBus.cs](src/Peripherals/AGCChannelBus.cs) | Thread-safe 512-channel 15-bit I/O interconnect with active-low defaults (`030`–`033`) and `RSET` hardware latch callback |
| [DSKY.cs](src/Peripherals/DSKY.cs) | Standalone DSKY peripheral: Channel `010` 5-bit relay + sign decoding, `011`/`013`/`0163` lamps, 50 ms virtual-time keystroke queue, active-low `PRO` (`Ch032` bit 14), Monitor/Robot queries, loopback TCP telemetry & control server |
| [dsky_gui.py](gui/dsky_gui.py) | Zero-dependency Python 3 launcher & HTTP bridge for the interactive Apollo DSKY GUI, live telemetry, ROM switching, and fault injection |
| [index.html](gui/index.html) | Photorealistic Block II DSKY faceplate with EL 7-segment display, caution/warning annunciators, 19-key keypad, categorized Mission Guide, and interactive Component Test Lab |
| [agc_block2.repl](platforms/agc_block2.repl) | Renode platform description wiring `ram`, `rom`, `channels`, `cpu`, and `dsky` (`KeyruptIRQ -> cpu@5`) |
| [luminary099.resc](scripts/luminary099.resc) | Boots Apollo 11 `Luminary099.bin` on the Block II AGC platform |
| [validation.resc](scripts/validation.resc) | Boots VirtualAGC `Validation.bin` on the Block II AGC platform |
| [tests/](tests/) | Assembly unit tests (`tests/asm/`) and 4 Robot Framework test suites (`unit_isa.robot`, `validation.robot`, `luminary_dsky.robot`, `seu_restart.robot`) |
| [ci.yml](.github/workflows/ci.yml) | GitHub Actions workflow using `antmicro/renode-test-action@v4` |

---

## Memory Map & 15-Bit Bus Mapping

The Block II AGC addresses **15-bit words** (plus 1 odd-parity bit in hardware). Because Renode's `sysbus` is byte-addressed, each 15-bit AGC word occupies a 16-bit little-endian slot at `word_index * 2`:

| AGC 12-bit Address (Octal) | Region | Banking Rule | Renode `sysbus` Byte Range |
| :--- | :--- | :--- | :--- |
| `0000`–`0057` | Central registers, interrupt saves, editing, counters | Unswitched (`Erasable[0]`) — `A/L/Q` (16-bit), `EB/FB/Z/BB/ZERO`, `ARUPT..BRUPT`, `CYR/SR/CYL/EDOP`, `TIME1..6` | `0x00000`–`0x0005E` |
| `0060`–`1377` | Unswitched Erasable RAM | `Erasable[0..2]` | `0x00060`–`0x005FE` |
| `1400`–`1777` | Switched Erasable RAM | Bank `EB` (`(regEB >> 8) & 7`), `0..7` | `0x00000`–`0x00FFE` |
| `2000`–`3777` | Switched Fixed Core Rope | Bank `FB` (`(regFB >> 10) & 037`), `+010` if `FB >= 030` and Ch `07` bit `0100` (`Superbank`) | `0x10000`–`0x21FFE` |
| `4000`–`5777` | Fixed-Fixed Core Rope | Fixed bank `02` | `0x12000`–`0x127FE` |
| `6000`–`7777` | Fixed-Fixed Core Rope | Fixed bank `03` | `0x12800`–`0x12FFE` |

**Core Rope `.bin` Loader (`LoadCoreRope`)**:
`yaYUL` emits 16-bit big-endian words (`(word15 << 1) | odd_parity`) in physical rope bank order `02, 03, 00, 01, 04..43` (octal). `LoadCoreRope` unpacks each word (`raw >> 1`), reorders banks into linear `rom` offsets `0x10000 + (bank * 1024 + offset) * 2`, and automatically enables parity checking if any parity bit is populated.

Mapping `ram` and `rom` directly as `MappedMemory` peripherals allows standard Renode introspection and fault injection (e.g., `sysbus WriteWord 0x05E2 0x0000`) to interact directly with live AGC erasable memory.

---

## Virtual Time, Hardware Counters, and DSKY Timing

- **Cycle Accounting**: `PerformanceInMips` is set to `1` (1 reported execution unit = `1 µs`). Each AGC Memory Cycle Time (`MCT = 12 / 1,024,000 s = 375 / 32 µs = 11.71875 µs`) accumulates exact `1/32 µs` fractions without floating-point drift.
- **3200 Hz Scaler (`LimitTimer`)**: Drives `SCALER1` (Ch `004`), `SCALER2` (Ch `003`), `TIME1`/`TIME2`/`TIME3` (100 Hz), `TIME5` (+5 ms), `TIME4` (+7.5 ms), `TIME6` (1600 Hz when Ch `013` bit 15 is enabled), `DOWNRUPT` (20 ms), and hardware watchdog alarms (`TC Trap`, `Rupt Lock`, `Night Watchman`, `Standby`) that trigger `GOJAM` restarts and update `CH77` + `RESTART`.
- **DSKY Peripheral**:
  - **Outputs**: Decodes Channel `010` 5-bit relay patterns and `+`/`-` sign relays into `PROG`, `VERB`, `NOUN`, `R1`–`R3`, and row-12 warning lamps; maps Channel `011`, Channel `013`, and hardware Channel `0163` annunciators (`COMP_ACTY`, `OPR_ERR`, `KEY_REL`, `RESTART`, `STBY`, `AGC_WARN`, etc.).
  - **Inputs**: `PressKey` / `PressKeys` queue rapid keystrokes with a `50 ms` one-shot `LimitTimer` onto Channel `015` + `KeyruptIRQ -> cpu@5` (`KEYRUPT1`), while `PRO` drives Channel `032` bit 14 (`020000` octal) active-low for `50 ms`.

---

## Known Hardware Omissions

- **Spacecraft Sensors & Actuators**: No IMU/CDU/PIPA/gyro pulse dynamics, optics, rendezvous/landing radar, or RCS/DPS engine physics are attached; counter registers `CDUX..Z`, `PIPAX..Z`, `RNRAD`, and `OPTX/Y` remain idle unless driven externally.
- **Digital Downlink Telemetry**: Channel `034`/`035` writes schedule `DOWNRUPT` on the 20 ms downlink cadence, but telemetry words are not decoded into an external downlink stream.

---

## Quick Start & Reproduction

### 1. Launch the Interactive DSKY GUI

Operate Apollo 11 (`Luminary 099`) with your mouse or keyboard on an authentic Block II DSKY faceplate (powered by Renode in real-time mode):

```bash
python3 gui/dsky_gui.py
```

- Click the DSKY keys with your mouse (or hold `PRO`), or type on your keyboard (`V`=VERB, `N`=NOUN, `0`–`9`, `+`/`-`, `Enter`=ENTR, `C`/`Backspace`=CLR, `P`=PRO, `K`=KEY REL, `R`=RSET).
- Open **Mission Guide** for 28 categorized Apollo 11 (`Luminary 099`) commands and multi-step macros across *Display & Clocks* (`V35E`, `V16N36E`, `V25N36E`), *Self-Check & Memory* (`V91E`/`V33E`, `V21N27E`, `V05N09E`, `V15N02E`), *Programs & Spacecraft* (`V37E00E`, `V06N47E`, `V16N20E`, `V48E`), and *Hardware & Faults* (`P06` Standby + `PRO` hold, `V69E`, `V36E`, `RSET`).
- Open **Component Test Lab** to inspect live octal CPU registers (`Z`, `A`, `L`, `Q`, `EB`, `FB`, `BB`, `SB`), 3200 Hz hardware timers (`TIME1`–`TIME6`), and I/O channels (`010`–`077`), switch between core-rope ROMs (`Luminary099.bin` / `Validation.bin`), toggle `1x` vs `Max` speed, inject simulated SEU bit-flips, and run an automated 8-part hardware/software verification suite directly in the browser.
- Load another core rope at launch with `--rom`, e.g. `python3 gui/dsky_gui.py --rom roms/Validation.bin`.

### 2. Run Apollo 11 (`Luminary 099`) Headless in Renode

```bash
renode --disable-xwt --console -e "
  emulation SetGlobalAdvanceImmediately true
  i @scripts/luminary099.resc
  emulation RunFor '00:00:02'
  sysbus.dsky PressKeys 'V35E'
  emulation RunFor '00:00:01'
  sysbus.dsky GetDisplay
  q
"
```

Interactive execution tracing with octal disassembly and register deltas:

```text
(agc) sysbus.cpu LogInstructions true
(agc) sysbus.cpu Step 2
[INFO] cpu: [Z=4000 FB=00 EB=00] 24100 (INCR 0100) | Z:4000->4001
[INFO] cpu: [Z=4001 FB=00 EB=00] 14000 (TCF 4000) | Z:4001->4000
```

### 3. Run the Robot Framework Test Suites

```bash
renode-test tests/unit_isa.robot tests/validation.robot tests/luminary_dsky.robot tests/seu_restart.robot
```

| Suite | Coverage |
| :--- | :--- |
| [unit_isa.robot](tests/unit_isa.robot) | `cpu Step` Z-stepping, ones'-complement math, `EB`/`FB` banking, editing registers, `EXTEND`/`INDEX`, I/O ops, `TIME3`/`T3RUPT`, `INHINT`/`RELINT`, `KEYRUPT1` |
| [validation.robot](tests/validation.robot) | VirtualAGC `Validation.bin` (`00` + `OPR_ERR` → `PRO` → `PROG 77`, `0` restarts) |
| [luminary_dsky.robot](tests/luminary_dsky.robot) | Apollo 11 `Luminary099.bin`: `V35E` lamp test (`88`/`+88888` + annunciators + 5 s clear), `V16N36E` live mission elapsed time, `V21N27E` `+00005E` self-check & `V91E` bank checksum |
| [seu_restart.robot](tests/seu_restart.robot) | Erasable RAM SEU injection via `sysbus WriteWord` → `Hardware GOJAM (TCTrap)` → `RESTART` recovery → `V35E`; octal disassembly execution trace |

### 4. Reassemble Unit Tests (Optional, requires `yaYUL`)

```bash
make -C tests/asm
```
