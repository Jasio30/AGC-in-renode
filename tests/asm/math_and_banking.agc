# Unit assembly test for Block II AGC memory banking, editing registers,
# ones'-complement arithmetic, EXTEND/INDEX forwarding, and I/O channels.
# Writes 07777 to erasable 0100 on success, or failing test ID (1..N) on error.

A		EQUALS	0
L		EQUALS	1
Q		EQUALS	2
EB		EQUALS	3
FB		EQUALS	4
Z		EQUALS	5
ZEROES		EQUALS	7
CYR		EQUALS	20
SR		EQUALS	21
CYL		EQUALS	22
EDOP		EQUALS	23

CH12		EQUALS	12
RESULT		EQUALS	100
STAGE		EQUALS	101
TEMPA		EQUALS	102
FIVE_ERA	EQUALS	TEMPA
TEMPB		EQUALS	103
DPVAL		EQUALS	104	# Uses 104 (MSW) and 105 (LSW)

		SETLOC	4000
		INHINT
		TCF	START

		# Constants in fixed-fixed bank 2
PASSCODE	OCT	7777
ZERO_P		OCT	00000
ZERO_M		OCT	77777
ONE_P		OCT	00001
ONE_M		OCT	77776
TWO_P		OCT	00002
THREE_P		OCT	00003
FIVE_P		OCT	00005
TEN_P		DEC	10
DEC15		DEC	15
DEC40		DEC	40
PAT_CY		OCT	25252
EXP_CYL		OCT	52524
EXP_EDOP	OCT	00125
MAX_P		OCT	37777
EB_BANK3	OCT	01400
EB_BANK4	OCT	02000
FB_BANK4	OCT	10000	# Fixed bank 4 in bits 15..11
VAL_B3		OCT	01234
VAL_B4		OCT	05670
CH_PAT1		OCT	05252
CH_PAT2		OCT	03333
CH_AND		OCT	01212
CH_OR		OCT	07373
CH_XOR		OCT	06161
BANK4_VAL	OCT	13571

START		CA	ZERO_P
		TS	RESULT
		TS	STAGE

		# ---------------------------------------------------------
		# Test 1: Editing registers (CYL, EDOP)
		INCR	STAGE
		CA	PAT_CY		# 25252
		TS	CYL		# 25252 << 1 = 52524
		CS	EXP_CYL
		AD	CYL		# reads 52524, rotates CYL again
		EXTEND
		BZF	TST1_EDOP
		TCF	FAIL
TST1_EDOP	CA	PAT_CY
		TS	EDOP		# (25252 >> 7) & 0177 = 00125
		CS	EXP_EDOP
		AD	EDOP
		EXTEND
		BZF	TST2
		TCF	FAIL

		# ---------------------------------------------------------
		# Test 2: Ones'-complement +0 / -0 and end-around carry (AD, TS, CCS)
TST2		INCR	STAGE
		CA	MAX_P		# +37777
		AD	TWO_P		# Overflow -> +40001
		EXTEND
		BZF	FAIL
		TS	TEMPA		# Stores +1 in A and TEMPA, skips next!
		TCF	FAIL
		CS	ONE_P
		AD	TEMPA
		EXTEND
		BZF	TST2_M0
		TCF	FAIL
TST2_M0		CA	ZERO_M		# -0
		CCS	A
		TCF	FAIL		# > +0
		TCF	FAIL		# == +0
		TCF	FAIL		# < -0
		TCF	TST3		# == -0 (4th branch)

		# ---------------------------------------------------------
		# Test 3: MP, DV, SU, DAS
TST3		INCR	STAGE
		CS	FIVE_P
		TS	TEMPA
		CA	TEN_P
		TS	TEMPB
		CA	THREE_P
		EXTEND
		MP	FIVE_P		# A,L = +15 decimal
		LXCH	A		# A = 15
		AD	TEMPA		# 15 - 5 = 10
		EXTEND
		SU	TEMPB		# 10 - 10 = 0
		EXTEND
		BZF	TST3_DV
		TCF	FAIL

TST3_DV		CA	FIVE_P
		TS	FIVE_ERA	# Divisor in erasable RAM
		CA	THREE_P
		TS	TEMPB
		CA	DEC15
		TS	L
		CA	ZERO_P		# Dividend = +15 in A,L
		EXTEND
		DV	FIVE_ERA	# 15 / 5 -> A=3, L=+0
		EXTEND
		SU	TEMPB		# 3 - 3 = 0
		EXTEND
		BZF	TST3_DAS
		TCF	FAIL

TST3_DAS	CA	ONE_P
		TS	DPVAL
		CA	MAX_P
		TS	DPVAL +1
		CA	ONE_P
		TS	L		# L = 1
		CA	ZERO_P		# A = 0
		DAS	DPVAL		# (1, 37777) + (0, 1) -> (2, 0)
		CA	TWO_P
		TS	TEMPB
		CA	DPVAL
		EXTEND
		SU	TEMPB
		EXTEND
		BZF	TST4
		TCF	FAIL

		# ---------------------------------------------------------
		# Test 4: Switched Erasable Banking (EB)
TST4		INCR	STAGE
		CA	EB_BANK3
		TS	EB
		CA	VAL_B3
		TS	1400		# Bank 3 offset 0
		CA	EB_BANK4
		TS	EB
		CA	VAL_B4
		TS	1400		# Bank 4 offset 0
		CA	EB_BANK3
		TS	EB
		CS	1400
		AD	VAL_B3
		EXTEND
		BZF	TST4_B4
		TCF	FAIL
TST4_B4		CA	EB_BANK4
		TS	EB
		CS	1400
		AD	VAL_B4
		EXTEND
		BZF	TST5
		TCF	FAIL

		# ---------------------------------------------------------
		# Test 5: Switched Fixed Banking (FB)
TST5		INCR	STAGE
		CA	FB_BANK4
		TS	FB
		CS	BANK4_VAL
		AD	B4_CONST
		EXTEND
		BZF	TST6
		TCF	FAIL

		# ---------------------------------------------------------
		# Test 6: INDEX basic + EXTEND forwarding
TST6		INCR	STAGE
		TCF	AFTER_TBL
		DEC	-20
		DEC	-20
TBL_BASE	DEC	0
		DEC	20
AFTER_TBL	CA	ONE_P
		TS	TEMPA		# index = +1
		INDEX	TEMPA
		CA	TBL_BASE	# reads +20
		TS	TEMPB
		CS	ONE_P
		TS	TEMPA		# index = -1
		EXTEND
		INDEX	TEMPA
		DCA	TBL_BASE	# EXTEND forwarded to DCA -> A = -20
		AD	TEMPB		# -20 + 20 = 0
		EXTEND
		BZF	TST7
		TCF	FAIL

		# ---------------------------------------------------------
		# Test 7: I/O channel instructions (WRITE, READ, WOR, WAND, RAND, ROR, RXOR)
TST7		INCR	STAGE
		CA	CH_PAT1
		EXTEND
		WRITE	CH12
		EXTEND
		READ	CH12
		CS	CH_PAT1
		TS	TEMPA
		EXTEND
		READ	CH12
		AD	TEMPA
		EXTEND
		BZF	TST7_WAND
		TCF	FAIL

TST7_WAND	CA	CH_AND
		TS	TEMPA
		CA	CH_PAT2
		EXTEND
		WAND	CH12		# CH12 = 05252 & 03333 = 01212
		EXTEND
		SU	TEMPA
		EXTEND
		BZF	TST7_WOR
		TCF	FAIL

TST7_WOR	CA	CH_OR
		TS	TEMPA
		CA	CH_PAT1
		EXTEND
		WOR	CH12		# CH12 = 01212 | 05252 = 05252
		CA	CH_PAT2
		EXTEND
		ROR	CH12		# A = 03333 | 05252 = 07373
		EXTEND
		SU	TEMPA
		EXTEND
		BZF	TST7_RXOR
		TCF	FAIL

TST7_RXOR	CA	CH_XOR
		TS	TEMPA
		CA	CH_PAT2
		EXTEND
		RXOR	CH12		# A = 03333 ^ 05252 = 06161
		EXTEND
		SU	TEMPA
		EXTEND
		BZF	PASS
		TCF	FAIL

PASS		CA	PASSCODE
		TS	RESULT
DONE		TCF	DONE

FAIL		CA	STAGE
		TS	RESULT
FAILLOOP	TCF	FAILLOOP

		# Fixed bank 4 test constant (BANK 4 starts at 04,2000)
		BANK	4
B4_CONST	OCT	13571
