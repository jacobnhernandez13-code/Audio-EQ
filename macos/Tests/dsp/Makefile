# Builds and runs the real-time mixer's tests. Works on macOS and Linux:
#     make -C macos/Tests/dsp

CC ?= cc
CFLAGS ?= -std=c11 -O2 -Wall -Wextra -Werror -fsanitize=address,undefined -g
SRC = ../../Sources/ABDSP

dsp_test: dsp_test.c $(SRC)/ab_dsp.c $(SRC)/ab_internal.h $(SRC)/include/ABDSP.h
	$(CC) $(CFLAGS) -I$(SRC)/include -o $@ dsp_test.c $(SRC)/ab_dsp.c -lm
	./$@

clean:
	rm -f dsp_test

.PHONY: clean
