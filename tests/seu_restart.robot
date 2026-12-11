*** Settings ***
Suite Setup                     Renode Suite Setup
Suite Teardown                  Renode Suite Teardown
Test Teardown                   Reset Emulation
Resource                        ${RENODEKEYWORDS}

*** Test Cases ***
Luminary 099 Should Recover From Erasable Memory SEU Via Hardware RESTART
    Execute Command             emulation SetGlobalAdvanceImmediately true
    Execute Command             include @${CURDIR}/../src/Peripherals/AGCChannelBus.cs @${CURDIR}/../src/Peripherals/DSKY.cs @${CURDIR}/../src/CPU/Block2AGC.cs @${CURDIR}/../src/CPU/Block2AGCMemory.cs @${CURDIR}/../src/CPU/Block2AGCOpcodes.cs
    Execute Command             mach create "agc"
    Execute Command             machine LoadPlatformDescription @${CURDIR}/../platforms/agc_block2.repl
    Execute Command             sysbus.cpu LoadCoreRope @${CURDIR}/../roms/Luminary099.bin

    # Boot and clear the initial power-on RESTART annunciator via RSET
    Execute Command             emulation RunFor "00:00:02"
    Execute Command             sysbus.dsky PressKey "RSET"
    Execute Command             emulation RunFor "00:00:01"

    ${rest_before}=             Execute Command    sysbus.dsky IsLampLit "RESTART"
    Should Contain              ${rest_before}     False
    ${cnt_before_raw}=          Execute Command    sysbus.cpu RestartCount
    ${cnt_before}=              Evaluate           int($cnt_before_raw.strip(), 16)
    Should Be Equal As Integers    ${cnt_before}   0

    Create Log Tester           0

    # Inject a simulated Single-Event Upset into SELFRET (1361 octal = 0x05E2 byte offset)
    Execute Command             sysbus WriteWord 0x05E2 0x0000
    Execute Command             emulation RunFor "00:00:02"

    Wait For Log Entry          Hardware GOJAM (TCTrap)

    ${cnt_after_raw}=           Execute Command    sysbus.cpu RestartCount
    ${cnt_after}=               Evaluate           int($cnt_after_raw.strip(), 16)
    Should Be True              ${cnt_after} >= 1
    ${rest_after}=              Execute Command    sysbus.dsky IsLampLit "RESTART"
    Should Contain              ${rest_after}      True

    # Clear RESTART lamp and verify full flight software recovery with V35E
    Execute Command             sysbus.dsky PressKey "RSET"
    Execute Command             emulation RunFor "00:00:01"
    ${rest_cleared}=            Execute Command    sysbus.dsky IsLampLit "RESTART"
    Should Contain              ${rest_cleared}    False

    Execute Command             sysbus.dsky PressKeys "V35E"
    Execute Command             emulation RunFor "00:00:01"
    ${prog}=                    Execute Command    sysbus.dsky GetProg
    Should Contain              ${prog}            88
    ${r1}=                      Execute Command    sysbus.dsky GetRegister 1
    Should Contain              ${r1}              +88888

Block2AGC Should Emit Octal Disassembly Execution Trace
    Execute Command             emulation SetGlobalAdvanceImmediately true
    Execute Command             include @${CURDIR}/../src/Peripherals/AGCChannelBus.cs @${CURDIR}/../src/Peripherals/DSKY.cs @${CURDIR}/../src/CPU/Block2AGC.cs @${CURDIR}/../src/CPU/Block2AGCMemory.cs @${CURDIR}/../src/CPU/Block2AGCOpcodes.cs
    Execute Command             mach create "agc"
    Execute Command             machine LoadPlatformDescription @${CURDIR}/../platforms/agc_block2.repl
    Execute Command             sysbus.cpu LoadCoreRope @${CURDIR}/../tests/asm/loop_smoke.bin
    Execute Command             sysbus.cpu EnableHardwareAlarms false
    Execute Command             sysbus.cpu LogInstructions true

    Create Log Tester           0
    Execute Command             sysbus.cpu Step 2

    Wait For Log Entry          [Z=4000 FB=00 EB=00] 24100 (INCR 0100) | Z:4000->4001    keep=true
    Wait For Log Entry          [Z=4001 FB=00 EB=00] 14000 (TCF 4000) | Z:4001->4000     keep=true
