# Block II AGC Core Rope ROMs

These binary core-rope images are assembled from public-domain NASA / VirtualAGC Block II AGC assembly sources using `yaYUL` (big-endian 16-bit words: 15 data bits shifted left by 1 bit, odd parity bit in bit 0, fixed banks ordered `02, 03, 00, 01, 04..43` octal).

- `Validation.bin` (72 KiB): VirtualAGC Block II instruction & hardware validation suite (includes Edwin D. Smally's Block II Self-Check routines), sourced from `virtualagc/Validation`. Displays `00` in `PROG` with `OPR ERR` lit on boot; pressing `PRO` executes all tests and outputs `77` in `PROG` on pass.
- `Luminary099.bin` (72 KiB): Apollo 11 Lunar Module flight software (`Luminary 1A`, build 099, NASA 2021112-61), sourced from `virtualagc/Luminary099` (`MAIN.agc`, verified bit-identical to `Luminary099.binsource`).

## Rebuilding from VirtualAGC sources

```bash
cd /path/to/virtualagc/Validation
yaYUL --unpound-page Validation.agc > Validation.lst
mv Validation.agc.bin /path/to/renode-agc/roms/Validation.bin

cd /path/to/virtualagc/Luminary099
yaYUL --unpound-page MAIN.agc > Luminary099.lst
mv MAIN.agc.bin /path/to/renode-agc/roms/Luminary099.bin
```
