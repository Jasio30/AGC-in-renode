*** Settings ***
Suite Setup                     Renode Suite Setup
Suite Teardown                  Renode Suite Teardown
Test Teardown                   Reset Emulation
Resource                        ${RENODEKEYWORDS}

*** Keywords ***
Load AGC Platform
    [Arguments]                 ${rom_path}
    Execute Command             emulation SetGlobalAdvanceImmediately true
    Execute Command             include @${CURDIR}/../src/Peripherals/AGCChannelBus.cs @${CURDIR}/../src/Peripherals/DSKY.cs @${CURDIR}/../src/CPU/Block2AGC.cs @${CURDIR}/../src/CPU/Block2AGCMemory.cs @${CURDIR}/../src/CPU/Block2AGCOpcodes.cs
    Execute Command             mach create "agc"
    Execute Command             machine LoadPlatformDescription @${CURDIR}/../platforms/agc_block2.repl
    Execute Command             sysbus.cpu LoadCoreRope @${rom_path}

*** Test Cases ***
Loop Smoke Should Step Z And Advance Virtual Time
    Load AGC Platform           ${CURDIR}/../tests/asm/loop_smoke.bin
    Execute Command             sysbus.cpu EnableHardwareAlarms false

    ${pc0_raw}=                 Execute Command    sysbus.cpu PC
    ${pc0}=                     Evaluate           int($pc0_raw.strip(), 16)
    Should Be Equal As Integers    ${pc0}          2048

    ${pc1_raw}=                 Execute Command    sysbus.cpu Step 1
    ${pc1}=                     Evaluate           int($pc1_raw.strip(), 16)
    Should Be Equal As Integers    ${pc1}          2049
    ${res1}=                    Execute Command    sysbus ReadWord 0x80
    Should Contain              ${res1}            0x0001

    ${pc2_raw}=                 Execute Command    sysbus.cpu Step 1
    ${pc2}=                     Evaluate           int($pc2_raw.strip(), 16)
    Should Be Equal As Integers    ${pc2}          2048
    ${exec_raw}=                Execute Command    sysbus.cpu ExecutedInstructions
    ${exec}=                    Evaluate           int($exec_raw.strip(), 16)
    Should Be Equal As Integers    ${exec}         2

Unit Assembly Should Verify Math Banking And ISA
    Load AGC Platform           ${CURDIR}/../tests/asm/math_and_banking.bin
    Execute Command             sysbus.cpu EnableHardwareAlarms false

    Execute Command             emulation RunFor "00:00:01"

    ${result}=                  Execute Command    sysbus ReadWord 0x80
    Should Contain              ${result}          0x0FFF
    ${stage}=                   Execute Command    sysbus ReadWord 0x82
    Should Contain              ${stage}           0x0007
    ${regs}=                    Execute Command    sysbus.cpu DumpRegisters
    Should Contain              ${regs}            EB=04 FB=04

Unit Assembly Should Verify Timers Interrupts And Keyrupt
    Load AGC Platform           ${CURDIR}/../tests/asm/timers_and_rupts.bin
    Execute Command             sysbus.cpu EnableHardwareAlarms false
    Execute Command             sysbus.dsky PressKey "5"

    Execute Command             emulation RunFor "00:00:01"

    ${result}=                  Execute Command    sysbus ReadWord 0x80
    Should Contain              ${result}          0x0FFF
    ${keyval}=                  Execute Command    sysbus ReadWord 0x84
    Should Contain              ${keyval}          0x0005
    ${t3raw}=                   Execute Command    sysbus ReadWord 0x82
    ${t3count}=                 Evaluate           int($t3raw.strip(), 16)
    Should Be True              ${t3count} >= 2
