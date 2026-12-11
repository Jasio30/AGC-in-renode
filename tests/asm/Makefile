YAYUL ?= yaYUL

SOURCES := loop_smoke.agc math_and_banking.agc timers_and_rupts.agc
BINS := $(SOURCES:.agc=.bin)

.PHONY: all clean
all: $(BINS)

%.bin: %.agc
	$(YAYUL) --unpound-page $< > $*.lst
	mv $<.bin $@
	rm -f $*.lst $<.symtab

clean:
	rm -f $(BINS) *.lst *.symtab
