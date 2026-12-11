*** Settings ***
Suite Setup                     Renode Suite Setup
Suite Teardown                  Renode Suite Teardown
Test Teardown                   Reset Emulation
Resource                        ${RENODEKEYWORDS}

*** Keywords ***
Boot Luminary 099
    Execute Command             emulation SetGlobalAdvanceImmediately true
    Execute Command             include @${CURDIR}/../src/Peripherals/AGCChannelBus.cs @${CURDIR}/../src/Peripherals/DSKY.cs @${CURDIR}/../src/CPU/Block2AGC.cs @${CURDIR}/../src/CPU/Block2AGCMemory.cs @${CURDIR}/../src/CPU/Block2AGCOpcodes.cs
    Execute Command             mach create "agc"
    Execute Command             machine LoadPlatformDescription @${CURDIR}/../platforms/agc_block2.repl
    Execute Command             sysbus.cpu LoadCoreRope @${CURDIR}/../roms/Luminary099.bin

*** Test Cases ***
Luminary 099 Should Execute DSKY Lamp Test V35E
    Boot Luminary 099
    Execute Command             emulation RunFor "00:00:05"

    # Issue V35E (queued back-to-back in 50ms virtual-time intervals)
    Execute Command             sysbus.dsky PressKey "VERB"
    Execute Command             sysbus.dsky PressKey "3"
    Execute Command             sysbus.dsky PressKey "5"
    Execute Command             sysbus.dsky PressKey "ENTR"
    Execute Command             emulation RunFor "00:00:01"

    ${prog}=                    Execute Command    sysbus.dsky GetProg
    Should Contain              ${prog}            88
    ${verb}=                    Execute Command    sysbus.dsky GetVerb
    Should Contain              ${verb}            88
    ${noun}=                    Execute Command    sysbus.dsky GetNoun
    Should Contain              ${noun}            88
    ${r1}=                      Execute Command    sysbus.dsky GetRegister 1
    Should Contain              ${r1}              +88888
    ${r2}=                      Execute Command    sysbus.dsky GetRegister 2
    Should Contain              ${r2}              +88888
    ${r3}=                      Execute Command    sysbus.dsky GetRegister 3
    Should Contain              ${r3}              +88888

    FOR    ${lamp}    IN    OPR_ERR    KEY_REL    RESTART    STBY    NO_ATT    GIMBAL_LOCK    PROG    TRACKER    ALT    VEL    TEMP    UPLINK_ACTY
        ${lit}=                 Execute Command    sysbus.dsky IsLampLit "${lamp}"
        Should Contain          ${lit}             True
    END

    # Lamp test runs ~5s and then extinguishes test patterns
    Execute Command             emulation RunFor "00:00:06"
    ${err_after}=               Execute Command    sysbus.dsky IsLampLit "OPR_ERR"
    Should Contain              ${err_after}       False
    ${stby_after}=              Execute Command    sysbus.dsky IsLampLit "STBY"
    Should Contain              ${stby_after}      False

Luminary 099 Should Display Live Mission Elapsed Time V16N36E
    Boot Luminary 099
    Execute Command             emulation RunFor "00:00:02"

    Execute Command             sysbus.dsky PressKeys "V16N36E"
    Execute Command             emulation RunFor "00:00:01"

    ${verb}=                    Execute Command    sysbus.dsky GetVerb
    Should Contain              ${verb}            16
    ${noun}=                    Execute Command    sysbus.dsky GetNoun
    Should Contain              ${noun}            36
    ${r3_before_str}=           Execute Command    sysbus.dsky GetRegister 3
    ${r3_before}=               Evaluate           int($r3_before_str.strip())

    Execute Command             emulation RunFor "00:00:03"
    ${r3_after_str}=            Execute Command    sysbus.dsky GetRegister 3
    ${r3_after}=                Evaluate           int($r3_after_str.strip())
    ${delta}=                   Evaluate           ${r3_after} - ${r3_before}
    Should Be True              ${delta} >= 280 and ${delta} <= 320

Luminary 099 Should Run Background Self-Check And Show Banksum
    Boot Luminary 099
    Execute Command             emulation RunFor "00:00:02"
    Execute Command             sysbus.dsky PressKey "RSET"
    Execute Command             emulation RunFor "00:00:01"

    # Enable Block II background self-check option +00005 (ROPECHK) via V21N27E
    Execute Command             sysbus.dsky PressKeys "V21N27E"
    Execute Command             emulation RunFor "00:00:01"
    Execute Command             sysbus.dsky PressKeys "+00005E"
    Execute Command             emulation RunFor "00:00:10"

    ${smode}=                   Execute Command    sysbus ReadWord 0x05E4
    Should Contain              ${smode}           0x0005
    ${scount_raw}=              Execute Command    sysbus ReadWord 0x05EC
    ${scount}=                  Evaluate           int($scount_raw.strip(), 16)
    Should Be True              ${scount} >= 1
    ${failreg}=                 Execute Command    sysbus ReadWord 0x01FA
    Should Contain              ${failreg}         0x0000

    # Verify V91E (Show Banksum) reports Bank 00 checksum (-0 = 77777) and bugger word 77716
    Execute Command             sysbus.dsky PressKeys "V91E"
    Execute Command             emulation RunFor "00:00:03"

    ${verb}=                    Execute Command    sysbus.dsky GetVerb
    Should Contain              ${verb}            05
    ${noun}=                    Execute Command    sysbus.dsky GetNoun
    Should Contain              ${noun}            01
    ${r1}=                      Execute Command    sysbus.dsky GetRegister 1
    Should Contain              ${r1}              77777
    ${r2}=                      Execute Command    sysbus.dsky GetRegister 2
    Should Contain              ${r2}              00000
    ${r3}=                      Execute Command    sysbus.dsky GetRegister 3
    Should Contain              ${r3}              77716
