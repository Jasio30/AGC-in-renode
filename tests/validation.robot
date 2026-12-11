*** Settings ***
Suite Setup                     Renode Suite Setup
Suite Teardown                  Renode Suite Teardown
Test Teardown                   Reset Emulation
Resource                        ${RENODEKEYWORDS}

*** Test Cases ***
VirtualAGC Validation Suite Should Pass With PROG 77
    Execute Command             emulation SetGlobalAdvanceImmediately true
    Execute Command             include @${CURDIR}/../src/Peripherals/AGCChannelBus.cs @${CURDIR}/../src/Peripherals/DSKY.cs @${CURDIR}/../src/CPU/Block2AGC.cs @${CURDIR}/../src/CPU/Block2AGCMemory.cs @${CURDIR}/../src/CPU/Block2AGCOpcodes.cs
    Execute Command             mach create "agc"
    Execute Command             machine LoadPlatformDescription @${CURDIR}/../platforms/agc_block2.repl
    Execute Command             sysbus.cpu LoadCoreRope @${CURDIR}/../roms/Validation.bin

    # On boot Validation displays 00 in PROG with OPR_ERR lit and waits for PRO
    Execute Command             emulation RunFor "00:00:01"
    ${prog_init}=               Execute Command    sysbus.dsky GetProg
    Should Contain              ${prog_init}       00
    ${noun_init}=               Execute Command    sysbus.dsky GetNoun
    Should Contain              ${noun_init}       00
    ${err_init}=                Execute Command    sysbus.dsky IsLampLit "OPR_ERR"
    Should Contain              ${err_init}        True

    # Press PRO to execute all instruction, arithmetic, banking, and Smally self-checks
    Execute Command             sysbus.dsky PressKey "PRO"
    Execute Command             emulation RunFor "00:01:30"

    ${prog_done}=               Execute Command    sysbus.dsky GetProg
    Should Contain              ${prog_done}       77
    ${noun_done}=               Execute Command    sysbus.dsky GetNoun
    Should Contain              ${noun_done}       00
    ${restarts_raw}=            Execute Command    sysbus.cpu RestartCount
    ${restarts}=                Evaluate           int($restarts_raw.strip(), 16)
    Should Be Equal As Integers    ${restarts}     0
