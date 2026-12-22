# Post-emission M68k Peephole Optimizer

This document describes optimization of encoded 68k instructions after register
allocation and emission. The SSA machine-IR optimizer is documented separately
in [MachineIrOptimizations.md](MachineIrOptimizations.md). This is not a
catalogue of possible 68000 peepholes. New rules should be driven by generated
code, apply generally, and preserve the compiler's calling convention and
managed-language semantics.

## Pipeline

Peephole optimization runs after machine-IR optimization, ABI lowering, register
allocation, and instruction emission, but before linking and assembly rendering:

- `M68kCodeGenerator` performs transformations that require CIL types, control
  flow, method metadata, or ABI knowledge.
- `M68kAssembler` owns encoded instructions and exposes the optimization entry
  point.
- `M68kAssemblyBuffer` owns bytes, labels, and fixups. Byte removal updates all
  affected offsets and removes fixups contained in deleted instructions.
- `M68kOptimizerPipeline` orders machine-level passes.
- `M68kPeepholeOptimizer` applies local rewrites repeatedly to a fixed point.

Keeping CIL-aware and machine-level optimization separate is intentional.
Machine rules must be provable from emitted instructions and their associated
dataflow facts.

## Analysis

`M68kInstructionDataflow` builds a control-flow graph from the emitted
instruction stream and computes conservative facts to a fixed point:

- data-register and address-register uses, definitions, and liveness;
- individual X, N, Z, V, and C condition-code uses, definitions, and liveness;
- exact stack-pointer deltas for understood instructions;
- coarse stack, known-address, indirect, and unknown memory effects;
- data-register value ranges;
- known stack-relative address aliases and stack-slot values.

Calls, undecoded instructions, and uncertain memory operations are barriers.
Uncertainty prevents optimization rather than permitting a speculative rewrite.

## Implemented Rules

The optimizer currently covers these rule families:

- dead register arithmetic, moves, tests, and discarded call results when all
  outputs, including condition codes, are dead;
- redundant stack spills, reloads, duplicates, argument shuffles, and temporary
  return-value round trips;
- direct source-to-destination fusion where the 68000 supports a memory or
  immediate operand without an intermediate register;
- zero materialization using `clr.l` where the destination is safe;
- zero comparisons using `tst`;
- removal of redundant tests after instructions that already establish the
  required condition codes;
- long-to-word arithmetic and logical-immediate narrowing when value-range and
  condition-code analysis prove equivalence;
- retargeting zero-extended absolute word loads from dead temporary registers,
  and removal of upper-word clears when every subsequent operation and store is
  word-sized;
- replacing a long register mask with `andi.w` when the destination upper word
  is known zero and the mask sign bit is clear, preserving both value and CCR;
- same-register address-adjustment canonicalization:
  - `addq.l` or `subq.l` for displacements from 1 through 8;
  - `lea d16(An),An` for larger signed 16-bit displacements;
  - merging or cancelling adjacent adjustments without crossing labels;
- removal of branches to the next instruction;
- `bsr` or internal `jsr` followed by `rts` converted to a tail branch or jump;
- compact register-set transfers using `movem` where the size policy selects it;
- canonical assembly notation such as `(An)` instead of `0(An)`.

The earlier machine-IR pipeline owns typed control flow, scalar and memory
optimization, closed-world call analysis, inlining, and reachability. The code
generator retains frame-layout optimization, reusable vararg scratch-frame
allocation, ABI-aware argument placement, and physical register allocation.

## Stack operands

A longword MOVE from (SP) or d16(SP) into a dead temporary can feed
an adjacent ADD, SUB, AND, OR or CMP directly from memory. The two
registers must be distinct. The rewrite preserves the displacement,
the one stack read and the final condition codes. EOR lacks this source
form. Labels, fixups and instruction effect overrides protect the pair.

`M68kSlotTests` compares original and optimized sequences including RTS.
Each d16(SP) case shrinks from eight bytes to six. These are Copper68k
cycle counts for the complete sequences.

| Operation | 68000 | 68020 | 68040 | 68060 |
| --- | --- | --- | --- | --- |
| ADD, SUB, AND, OR | 40 → 34 | 8 → 8 | 3 → 2 | 3 → 2 |
| CMP | 38 → 34 | 8 → 7 | 3 → 2 | 3 → 2 |

## Safety Requirements

Every new machine rewrite must account for:

- condition-code differences, including partial CCR preservation;
- full 32-bit value equivalence when changing operand width;
- address-register instructions, which have different CCR behavior from
  equivalent-looking data-register instructions;
- A7 movement and the resulting change to stack-relative operands;
- labels or fixups inside any replaced byte range;
- volatile memory and unknown aliases;
- 68000 memory behavior, notably the read-before-write behavior of `clr`;
- the selected CPU target when introducing post-68000 instructions.

Rules must use decoded instruction effects and dataflow where correctness
depends on liveness, aliases, ranges, or flags. Opcode adjacency alone is not
sufficient proof.

## Optimization boundaries

Global machine-IR register allocation is now the default backend path; its
architecture and acceptance measurements are documented in
[RegisterAllocation.md](RegisterAllocation.md). Generated real-program findings
and the generalized fixes derived from them are recorded in
[GeneratedAssemblyAudit.md](GeneratedAssemblyAudit.md).

Further high-value work such as branch threading, unreachable-block removal,
broader alias analysis, instruction scheduling, addressing-mode selection,
interprocedural inlining, and CPU cost modeling belongs in explicit optimizer
passes with control-flow and analysis support. It should not accumulate as
example-specific opcode patterns in `M68kPeepholeOptimizer`.

## 68000 loop-exit branch timing

After final branch relaxation, a 68000 loop exit or statically cold branch
whose continuation is the fallthrough can use an inverted short conditional
branch over a word `bra`.
This is only used when the original conditional branch remains word-sized:
continuing costs 10 instead of 12 cycles, while exiting costs 18 instead of 10
cycles and the sequence occupies two more bytes. Short conditional branches
already have an 8-cycle fallthrough and are left alone. This heuristic pays
off when continuations outnumber exits by more than four to one.

Expansion is skipped when it would violate an existing branch or PC-relative
range, or when requested alignment could be disturbed. The comparison in
`M68kBranchFallthroughTimingTests` compiles and executes the same generated
loop with the transformation enabled and disabled. The body uses the loop
index so that DBRA cannot replace the branch being timed. On the 68000
emulator, its 100 iterations took 93,468 versus 93,660 cycles, with code
growing from 218 to 220 bytes. This measurement applies to that fixture.

## Contiguous stores after grouped scalar loads

With `CompactGuestMemory`, adjacent groups of at least three longword loads
followed by their contiguous stores can use one MOVEM store. Only the original
temporaries are permuted into register-mask order, and all must be dead after
the stores. Address bases, stack pointer, live NZVC, interior entries, address
fixups and explicit instruction effects prevent the rewrite. X stays intact.

Loads remain scalar to avoid the additional source read made by MC68000 MOVEM
loads. Read/write widths and order stay the same, including overlapping ranges;
there is no overread or additional ABI clobber. `M68kLoadedCopyTests` compares
bytes, registers, CCR and the complete data-access trace on 68000, 68020 and
68040, and checks that observable values, flags and independent entries retain
their original sequences.

## Pointer advances and copies

The ordinary peephole pass on every CPU target folds a byte, word or longword
access followed by an address-register advance into MOVE postincrement when
the stride matches the access width. Consecutive postincrement loads and stores
of the same width can then become one memory-to-memory MOVE when the data
temporary is dead. Both rewrites preserve all CCR bits, data-access widths and
order, and the address updates. Stack pointers, base aliases, explicit effects,
fixups and independent interior entries are excluded. Tests compare execution
and data-access traces on three CPU models.

## MC68000 counted loops and address setup

For a longword counter incremented by one, the 68000 pass accepts nonnegative
constant starts and exclusive bounds with 1 through 65,536 trips. It seeds
the low word with `bound - start - 1` and branches back with `DBRA`. A live
counter on exit is restored to the original bound. Forward conditional
branches may skip work inside the body if their flags are produced there.
An inner DBRA may branch within the outer body using a distinct register.
The pass skips live exit flags, additional entry points, stack accesses and
instructions with explicit effects, except for verified internal calls.

A constant bound may also come from MOVEQ followed by CMP.L if the
temporary dies on both successors. A direct, returning JSR or BSR
inside a constant loop can stay in place when its annotated ABI neither
reads nor overwrites the counter. The call must have balanced stack
effects and no input flags. Unknown calls, external calls, unwind sites
and pointer induction across calls are excluded.

For zero-based loops with a register bound, the pass looks for an AND mask
or a byte or word load into a cleared register proving a range of 0–65,535.
SUBQ.W followed by BCS skips a zero count. DBRA reuses the bound register
if it is dead in the body and on exit. Otherwise the counter receives a
copy. The original index must be dead on exit and the bound must be stable.

The body normally cannot observe the counter. One exception is a leading
load using `base + index * width` in a zero-based counted loop. When the
stride matches the access width and the address and scratch values die,
the pass moves base setup outside the loop and uses postincrement. It also
handles an existing brief long index or a load folded into longword
ADD, SUB, AND or OR. All reads stay in their original order.

For several zero-based array streams, the compiler tracks which address
register belongs to each pending access. It can reuse a dead address base
or initialize a separate scratch register once. Each stream advances
by the operand width. Loads and stores retain their order even if the
arrays overlap. An address-register index can use its dead comparison
register for DBRA when both original values die on exit. A freestanding
68000 root can reuse unreserved A2–A5 under the frame planner's existing
save policy.

### Strided reads and descending loops

For a zero-based counted loop the MC68000 pass tracks the byte stride
and field offset through a chain of shifts, doubling and quick additions.
It also recognizes an unsigned word multiply by a positive MOVEQ constant
when the index stays in 0–65,535. The first read uses the original base
plus the field displacement. ADDQ advances the pointer by up to eight
bytes and LEA handles larger signed-word displacements. A dead longword
load can feed ADD, SUB, AND or OR directly.

Descending loops starting at a constant 0–65,535 and testing for a negative
index can keep the starting value as the DBRA seed. The index and flags
must be dead on exit. For a contiguous read or copy, LEA sets each pointer
one element past the last access and predecrement preserves descending
order, including when source and destination overlap. If the end offset
does not fit a signed word the pass can still shorten the countdown.

These are complete 64-iteration functions from `M68kStreamLoopTests` measured
on Copper68k's MC68000 model.

| Fixture | Code bytes before → after | Cycles before → after |
| --- | ---: | ---: |
| Every second longword | 34 → 22 | 5,290 → 2,100 |
| Longword at offset 4 in a 12-byte record | 38 → 26 | 8,644 → 2,356 |
| Reverse longword sum | 30 → 24 | 4,666 → 1,724 |
| Backward longword copy | 40 → 30 | 7,106 → 2,128 |

### Runtime counts, dot products and interleaved records

The MC68000 pass also applies pointer induction to straight-line loops
with a proven unsigned word length. It accepts both an entry test and an
initial jump to the latch. A zero count skips the cursor setup and all
reads and writes. The pass checks the original body for writes to the
bound before removing any address computations. If the bound remains
live, a separate register supplies the countdown.

For two word inputs and a long accumulator, the pass keeps the first
load, folds the second into MULS.W or MULU.W and retains ADD.L or ADDA.L.
Copies and extensions disappear only when the two low words reach the
multiply unchanged and the temporary registers are dead on exit.
The signed dot product in `M68kStreamArithmeticTests` has a ten-byte loop.

```asm
.loop:
    move.w  (a2)+,d0
    muls.w  (a1)+,d0
    adda.l  d0,a0
    dbra    d2,.loop
```

Two longword sums or a pair of word factors can use one cursor if their
addresses have the same base and stride and select the first two adjacent
fields of each record. Both postincrements occur in the original read order.
ADDQ or LEA skips trailing padding. A live cursor, mismatched offsets or
interference between an accumulator and the address calculation blocks
the rewrite.

These are complete 64-element functions on Copper68k's MC68000 model.
The runtime cases also check zero with inaccessible pointers, one element,
13 elements and lengths 32,768 and 65,535. Dot product timings use the
fixture's input data because the multiply cost depends on the operand.

| Fixture | Code bytes before → after | Cycles before → after |
| --- | ---: | ---: |
| Runtime sum | 38 → 30 | 4,316 → 1,620 |
| Runtime sum of every second longword | 40 → 32 | 4,828 → 2,132 |
| Runtime sum of pairwise XORs | 58 → 42 | 8,176 → 3,308 |
| Runtime byte copy | 40 → 32 | 4,196 → 1,504 |
| Runtime byte fill | 32 → 28 | 3,156 → 1,232 |
| Runtime signed dot product | 62 → 40 | 10,554 → 5,420 |
| Runtime unsigned dot product | 60 → 40 | 10,350 → 5,482 |
| Fixed signed dot product | 60 → 30 | 11,296 → 5,388 |
| Runtime pair of longword sums | 58 → 36 | 8,680 → 2,532 |
| Fixed pair of longword sums | 50 → 26 | 8,630 → 2,496 |
| Two longword sums in a 12-byte record | 54 → 28 | 14,160 → 3,008 |
| Product sum of adjacent signed words | 58 → 26 | 12,548 → 5,496 |

### In-place updates, fixed-point scaling and reverse streams

On the MC68000, a load, register operation and store of the same array
element can keep a single cursor. The default sequence postincrements on
the store. For images that enable `FoldNativeRamUpdates`, the compiler can
combine the three instructions into a memory operation such as
`EOR.W D3,(A0)+`. Enable this option only for ordinary, unsynchronized RAM.
Both forms require matching access widths and dead exit flags.

Signed 32-bit shifts right by 16 can use SWAP and EXT.L when the shift
flags are unused. A scaling loop that stores just the high word of a
16 × 16 product needs only SWAP after MULS.W or MULU.W. For example,
the signed loop for `dst[i] = (short)((src[i] * gain) >> 16)` uses
the following instructions after the zero-length guard.

```asm
.loop:
    move.w  (a1)+,d0
    muls.w  d2,d0
    swap    d0
    move.w  d0,(a0)+
    dbra    d3,.loop
```

Reverse copies and single-source reductions can use a runtime count
proven to be in 0..65,535. The compiler saves the count, tests for borrow
after subtracting one from its low word, and computes one-past pointers
with longword arithmetic. Predecrement preserves the original descending
order even for overlapping copies.

`M68kStreamUpdateTests` measures complete 64-element routines on Copper68k's
MC68000 model. The first three rows show the default settings. Enabling
`FoldNativeRamUpdates` further reduces the word XOR to 30 bytes and 1,500
cycles, the longword add to 30 bytes and 2,012 cycles, and the byte subtract
to 30 bytes and 1,500 cycles. Multiply timings depend on the fixture data.

| Routine | Code bytes before → after | Cycles before → after |
| --- | ---: | ---: |
| Word XOR | 42 → 34 | 4,956 → 2,012 |
| Longword add | 42 → 34 | 5,476 → 2,780 |
| Byte subtract | 38 → 34 | 4,188 → 2,012 |
| Signed scaling | 62 → 38 | 12,528 → 4,840 |
| Unsigned scaling | 68 → 38 | 11,888 → 5,608 |
| Fixed-length signed scaling | 58 → 28 | 13,024 → 4,808 |
| Reverse byte copy | 42 → 38 | 4,834 → 1,652 |
| Reverse word copy | 48 → 40 | 6,110 → 1,660 |
| Reverse longword copy | 48 → 40 | 7,134 → 2,176 |
| Reverse longword sum | 38 → 36 | 4,694 → 1,772 |

### Direct cursor loads, nested rows and Q15

After pointer induction selects the cursor, a 68000 DBRA loop can load
its base directly into that address register. The read stays in its
original position. The data temporary and the flags written by MOVE.L
must be dead, and the cursor must be available all the way from the load
to the old MOVEA.L. For a zero-trip guard the exit must also discard both
registers. This saves two bytes and four cycles per eliminated transfer.

Fixed rectangular copies, constant fills and longword sums can carry
their pointers between rows. The compiler tracks the byte offset as a
function of the row and column indices, including explicit constant
pointer advances at the end of each row. Each column must advance by the
access width. ADDQ or LEA skips row padding without touching it. The two
counts must each be in 1..65,536. With no padding and at most 65,536
elements in total, one DBRA covers the entire rectangle. The original
read and write order is preserved for overlapping buffers.

For a signed Q15 scale such as `(short)((sample * gain) >> 15)`, doubling
the product and swapping its halves puts bits 15..30 in the low word.
The upper bits are immaterial for a word store or a subsequent EXT.L.
The full-width expression retains the arithmetic shifts because multiplying
two values of −32,768 gives +32,768 after shifting. The word result wraps
to −32,768 in this case.

```asm
.loop:
    move.w  (a1)+,d0
    muls.w  d2,d0
    add.l   d0,d0
    swap    d0
    move.w  d0,(a0)+
    dbra    d3,.loop
```

Complete functions measured on Copper68k's MC68000 model use 64 elements
or eight rows of eight elements. The first three cases use the existing
stream fixtures. The remaining cases use `M68kRowLoopTests`.

| Routine | Code bytes before → after | Cycles before → after |
| --- | ---: | ---: |
| Runtime byte copy | 32 → 28 | 1,504 → 1,496 |
| Runtime longword sum | 30 → 28 | 1,620 → 1,616 |
| Reverse word copy | 40 → 36 | 1,660 → 1,652 |
| Indexed byte rows | 72 → 28 | 10,474 → 1,736 |
| Indexed word rows | 78 → 30 | 12,204 → 1,736 |
| Longword row sum | 52 → 28 | 7,326 → 1,792 |
| Longword row fill | 50 → 26 | 7,446 → 1,660 |
| Byte rows with explicit pointer advances | 56 → 28 | 5,574 → 1,736 |
| Padded word rows with explicit pointer advances | 76 → 30 | 8,058 → 1,736 |
| Contiguous longword rows | 74 → 18 | 9,034 → 1,976 |
| Runtime Q15 scaling | 62 → 40 | 12,400 → 5,352 |
| Fixed Q15 scaling | 58 → 30 | 12,896 → 5,320 |

### Runtime rectangles and signed word sums

The MC68000 row planner also accepts runtime dimensions proven to be
unsigned 16-bit values. Each dimension has its own zero test. A nonempty
rectangle uses nested DBRA loops, so the total element count can exceed
65,536. The inner loop starts with a fresh copy of the column countdown.
The planner computes the signed byte distance from each row end to the
next row start once, using long arithmetic. This preserves the order of
overlapping rows and handles a pitch smaller than the width.

Supported forms include rectangular copies, constant fills and longword
sums. The planner also recognizes the compiler's full multiply for
`y * pitch + x` and the loop layout that saves the two bounds in private
stack slots. It checks the complete multiply, spill and reload sequences
before removing them. The optimization requires dead counters and enough
registers for the cursors and row advances.

For a 32-bit sum of signed words, a spare address register can hold the
accumulator. ADDA.W and SUBA.W sign-extend each sample directly from
memory. The loop copies the result back to its original register on the
nonempty path. Unsigned samples and live condition codes prevent this
rewrite.

```asm
.loop:
    adda.w  (a0)+,a1
    dbra    d5,.loop
```

`M68kRuntimeRowTests` measures complete Release functions on Copper68k's
MC68000 model using 8 × 8 rectangles or 64 signed words.

| Operation | Code bytes before → after | Emulated cycles before → after |
| --- | ---: | ---: |
| Byte copy, constant pitches | 88 → 60 | 11,026 → 1,832 |
| Word copy, constant pitches | 94 → 66 | 12,090 → 1,852 |
| Packed byte copy | 116 → 46 | 27,154 → 1,676 |
| Word copy, runtime pitches | 170 → 86 | 33,674 → 1,916 |
| Byte copy, explicit row advances | 94 → 74 | 5,906 → 1,876 |
| Longword row fill | 62 → 52 | 7,170 → 1,752 |
| Longword row sum | 64 → 56 | 6,770 → 1,892 |
| Signed word sum | 42 → 32 | 4,948 → 1,496 |
| Signed word subtraction | 46 → 36 | 4,956 → 1,504 |
| Fixed signed word sum | 38 → 22 | 5,444 → 1,464 |

### Row pointers and brief indexed operands across CPUs

The row planner accepts a bound compared against either the counter or
a copy of it. It tracks native `MULS.L D1,D0` for constant or stable
register pitches and includes the index scale in the byte stride.
A scaled longword sum can then use `ADD.L (An)+,Dn` inside the loop.

For contiguous, unwidened transfers with two runtime word bounds, the
68020 uses `MULU.W`, skips a zero product and counts down in 32 bits.
The 68040 and 68060 use the same product with a DBRA loop. When the low
word expires, clearing it and subtracting one from the full counter
either borrows from the high word or signals completion. The 68000
retains nested DBRA loops. Tests cover empty rectangles, overlapping
buffers and products of 65,536 and 65,792 elements.

Each cell gives Release code bytes and Copper68k cycles for 8 × 8 copies.

| Fixture | 68000 | 68020 | 68040 | 68060 |
| --- | ---: | ---: | ---: | ---: |
| Fixed packed longwords | 18 / 1976 | 20 / 590 | 18 / 132 | 18 / 132 |
| Runtime packed bytes | 44 / 1672 | 36 / 557 | 42 / 142 | 42 / 142 |
| Runtime words with constant pitches | 64 / 1848 | 72 / 703 | 64 / 180 | 64 / 180 |

Outside loops, all four CPUs can sign-extend a word index in the
address calculation. Inside loops the optimizer keeps the explicit
arithmetic available for sliding windows and pointer induction.
The 68020, 68040 and 68060 can also
absorb a shift or doubling into the brief extension word up to scale 8.
A live index, a store of the computed index itself, or a live X flag
from the shift prevents removal of the corresponding operation.

### Aligned rectangles, unsigned sums and DBRA setup

With `WidenAlignedRamTransfers` enabled, the MC68000 row planner can
copy four bytes or two words per MOVE.L and replicate a fill constant
once per rectangle. The caller must guarantee even base addresses,
nonoverlapping copies and ordinary RAM where access width is unobservable.
The compiler checks that both row strides preserve alignment. A byte
stride of unknown parity keeps byte transfers.

The planner computes row advances from the original width. Fixed widths
use a longword loop followed by any remaining word and byte. A single
longword needs no inner counter. For runtime widths the planner rotates
the remainder into the high bits of the count once per rectangle. Each
row can consume a leading word, enter at DBRA to skip zero complete
groups, and finish with a byte. A width mask such as `n & 0xFFFC` can
eliminate both remainder tests. Short rows may cost more with these
tests, particularly when the width is smaller than one longword.

Unsigned byte and word sums and differences use a zeroed data register.
Each load replaces just the low byte or word. The upper bits stay clear
and arithmetic uses the full 32-bit accumulator, including on overflow.

```asm
    moveq   #0,d0
.loop:
    move.w  (a0)+,d0
    add.l   d0,d3
    dbra    d5,.loop
```

After transfer widening, a guarded DBRA loop can discard a redundant
zero extension if only SUBQ.W and DBRA consume the counter and it is dead
on both exits. The pass reuses the original register when available.
If the body needs that register as scratch, an adjacent MOVE.L can load
the counter directly while preserving the original memory access.

`M68kWideRowTests` measures complete Release functions on Copper68k's
MC68000 model. Rectangles are 8 × 8 unless indicated. One-dimensional
loops process 64 elements with widening disabled.

| Operation | Code bytes before → after | Emulated cycles before → after |
| --- | ---: | ---: |
| Fixed byte copy | 28 → 28 | 1,736 → 808 |
| Fixed word copy | 30 → 30 | 1,736 → 1,288 |
| Fixed byte copy, 7 columns | 30 → 28 | 1,560 → 616 |
| Fixed byte fill | 24 → 28 | 1,404 → 612 |
| Runtime byte copy | 60 → 68 | 1,832 → 1,208 |
| Runtime byte copy, width divisible by four | 64 → 64 | 1,844 → 922 |
| Runtime word copy | 66 → 68 | 1,852 → 1,562 |
| Runtime word copy, variable pitches | 86 → 88 | 1,916 → 1,626 |
| Runtime byte fill | 50 → 62 | 1,484 → 996 |
| Runtime word fill | 52 → 58 | 1,492 → 1,210 |
| Runtime unsigned byte sum | 38 → 28 | 3,676 → 1,740 |
| Runtime unsigned word sum | 42 → 28 | 4,444 → 1,740 |
| Fixed unsigned word sum | 34 → 22 | 4,522 → 1,716 |
| One-dimensional byte copy | 28 → 24 | 1,496 → 1,488 |
| Signed word sum | 32 → 28 | 1,496 → 1,488 |

### Min/max, bitwise reductions and conditional counts

On the MC68000, a forward scan with a conditional update can share
one DBRA between the update and skip paths. The pass replaces the
index with a postincrementing pointer when the inputs are stable,
scratch registers and exit flags are dead, and the replacement fits
in the original space. A runtime unsigned word count of zero skips
all sample reads and preserves the initial result.

* Minimum and maximum scans compare at the sample width when the initial
  result fits that range. Signed results then need just one extension
  sequence on exit. A wider seed keeps the long comparison. If the
  source reads the winning element again, the update reads it at a
  negative displacement from the advanced pointer.
* Unsigned byte and word OR and AND use the memory operand directly.
  AND clears the upper accumulator bits once on the nonempty path.
  XOR uses a narrow load and register EOR. Both OR and XOR preserve
  the initial upper bits.
* Threshold counts reverse the comparison to use `CMP.x (An)+,Dn`.
  Zero tests use `TST.x (An)+`, and unsigned byte values above 127
  can be detected by the sign bit. A zero-based count uses ADDQ.W
  through 65,535 iterations. A fixed 65,536-element scan keeps ADDQ.L
  so that every element can match.

`M68kReductionTests` measures complete Release functions on Copper68k's
MC68000 model with 64 mixed samples. Counts are runtime values unless
marked fixed. Branch costs vary with the sample sequence.

| Operation | Code bytes before → after | Emulated cycles before → after |
| --- | ---: | ---: |
| Unsigned byte maximum | 48 → 30 | 4,366 → 2,126 |
| Signed word minimum | 58 → 36 | 5,274 → 2,138 |
| Fixed unsigned word minimum | 52 → 28 | 5,622 → 2,108 |
| Unsigned word OR | 42 → 24 | 4,444 → 1,224 |
| Unsigned byte AND | 38 → 30 | 3,676 → 1,240 |
| Unsigned word XOR | 42 → 28 | 4,444 → 1,484 |
| Count bytes above a threshold | 48 → 32 | 4,210 → 1,944 |
| Count signed words above a threshold | 54 → 32 | 5,494 → 2,076 |
| Count nonzero bytes | 42 → 28 | 4,686 → 1,990 |
| Count bytes above 127 | 44 → 28 | 4,446 → 1,928 |

### Combined extrema, masked tests and single-buffer searches

The MC68000 pass recognizes a single sample feeding two independent
minimum and maximum updates in either order. Both comparisons run even
when the first update succeeds, since the first element may set both
results. The loop uses one postincrementing load and one DBRA. If both
seeds fit the sample type, the comparisons can stay narrow. A word
accumulator allocated to an address register can use a private data
register during the scan and move back on the nonempty exit.

Counts and searches share the same sample tests. A single bit in a
byte can use `BTST #bit,(An)+`. Testing the sign bit can use TST and a
sign condition. Word inputs retain word reads even when testing a low
bit. Small multi-bit masks and equality checks can use narrow logical
operations on a temporary.

For runtime single-buffer searches, SUBQ.W checks the unsigned word
length before the first read. TST, BTST or CMP supplies the flags for
DBcc. When CMP reads the sample directly from memory, the condition
is reversed to account for the operand order. Only an index-returning
hit needs to convert the remaining counter back to an ascending index.
The optimizer can put a private `return -1` between DBcc and index
recovery so the latter falls through to the existing success block.

`M68kScanTests` measures complete Release functions on Copper68k's
MC68000 model. The extrema and counting cases use 64 mixed samples.
Searches hit at index 63. Lengths are runtime values unless marked fixed.

| Operation | Code bytes before → after | Emulated cycles before → after |
| --- | ---: | ---: |
| Unsigned byte min/max | 68 → 44 | 5,934 → 3,046 |
| Unsigned word min/max | 84 → 50 | 7,852 → 3,062 |
| Signed word min/max | 80 → 52 | 7,814 → 3,066 |
| Signed long min/max | 72 → 50 | 6,996 → 3,578 |
| Count bytes with bit 3 set | 46 → 30 | 4,830 → 2,184 |
| Count words with bit 9 set | 54 → 32 | 6,206 → 2,564 |
| Find byte with bit 3 set | 44 → 40 | 4,292 → 1,504 |
| Fixed search for bit 3 | 40 → 30 | 4,780 → 1,472 |
| Find byte with low nibble equal to 5 | 46 → 44 | 4,932 → 2,016 |
| Find zero byte | 40 → 40 | 3,652 → 1,252 |
| Find matching byte | 46 → 44 | 3,672 → 1,268 |
| Find signed word below threshold | 48 → 44 | 4,436 → 1,268 |
| Any nonzero byte | 40 → 34 | 3,652 → 1,240 |

### Winning indices, shared accumulators and conditional stores

The MC68000 pass recognizes min/max loops that also save the winning
index. It keeps the original strict or inclusive comparison so that
ties select the same element. For an index seeded with -1, the runtime
loop starts with the saved countdown equal to the length. A win copies
the current DBRA counter. On exit, `length - 1 - saved` gives the index
or -1 when no sample won. A zero length skips the scan and recovery.
Fixed power-of-two scans with a data-register result can instead use XOR
with `length - 1`. A full-width counter seed distinguishes the final
index 65,535 from -1 in a 65,536-element scan.

Two accumulators can share one postincrementing load when the original
loop reads the sample once. Examples include sum and XOR, AND and OR,
sum and sum of squares, sum and maximum, and sum and nonzero count.
Unsigned samples can share a single clear before the loop unless the
multiply overwrites the sample's upper bits. Signed word updates share
one sign extension. A transfer scratch may hold an address-register
accumulator across iterations when its old value is dead on exit.

For `dst[written++] = x`, the destination cursor advances only on a
match. The final byte distance divided by the element width gives the
number written. For `dst[i] = x`, both paths advance the destination
cursor and unmatched locations remain untouched. The pass verifies
the stored sample, address, increment and restored registers before
replacing the loop. Each iteration still reads before it writes, even
when the buffers overlap.

`M68kFilterTests` measures complete Release functions with 64 mixed
samples on Copper68k's MC68000 model. The table uses separate input
and output buffers. Additional tests cover exact overlap and an offset
of one element in either direction.

| Operation | Code bytes before → after | Emulated cycles before → after |
| --- | ---: | ---: |
| First unsigned byte maximum index | 52 → 50 | 4,382 → 2,308 |
| Last unsigned word minimum index | 66 → 56 | 5,898 → 2,260 |
| First signed word minimum index | 66 → 56 | 5,678 → 2,194 |
| Fixed byte maximum index | 48 → 34 | 4,878 → 2,258 |
| Unsigned word sum and XOR | 54 → 38 | 5,748 → 2,024 |
| Unsigned word AND and OR | 60 → 46 | 6,260 → 2,036 |
| Signed word sum and sum of squares | 56 → 42 | 8,444 → 5,232 |
| Byte sum and nonzero count | 52 → 38 | 5,282 → 2,398 |
| Unsigned word sum and maximum | 68 → 42 | 6,446 → 2,670 |
| Compact nonzero bytes | 58 → 40 | 6,194 → 2,206 |
| Compact nonzero words | 64 → 44 | 7,182 → 2,224 |
| Compact bytes with bit 3 set | 60 → 44 | 5,742 → 2,732 |
| Compact signed words below threshold | 78 → 52 | 5,974 → 2,302 |
| Copy nonzero bytes at their original indices | 50 → 40 | 5,122 → 2,710 |

### Conditional updates, saturation and distances

On the MC68000, a conditional update can read through `(An)+` and
store back at a negative displacement. The pointer advances once on
either path. A skipped update performs no write. A compound assignment
such as `if (p[i] != 0) p[i]--` keeps the second read on the taken path.

For clamps to an unsigned byte or word, one unsigned comparison
detects both negative inputs and values above the upper limit.
On the out-of-range path, `SPL` selects zero or all ones. Signed
word clamps can test whether sign extension reproduces the input.
Saturating byte addition and subtraction use carry and borrow to
select the replacement byte. Both inputs are read before the store,
including when the output overlaps an input.

Absolute differences use a short branch around `NEG`. Byte differences
fit a signed word. Word differences need a longword subtraction, but
their magnitudes fit an unsigned word. This lets a squared distance
use one `MULU.W` even for 32,767 minus −32,768. The sum retains the
original 32-bit wraparound. Longword differences test the sign of
the wrapped subtraction result.

The pass checks loop entries, register and flag liveness, and the
original access widths. Runtime counts must fit an unsigned word.
The zero-count branch precedes all buffer accesses. The replacement
must fit in the original loop. `M68kClampTests` measures complete
Release functions on Copper68k's MC68000 model using 64 mixed samples.
The tests also exercise empty buffers, overlapping arrays, extrema
and counts through 65,535.

| Operation | Code bytes before → after | Emulated cycles before → after |
| --- | ---: | ---: |
| Decrement nonzero bytes | 46 → 36 | 5,530 → 2,684 |
| Decrement nonzero bytes with a second read | 48 → 40 | 5,994 → 3,380 |
| Decrement positive signed words | 56 → 36 | 6,194 → 2,348 |
| Clear bit 3 when set | 52 → 42 | 5,466 → 2,964 |
| Clamp signed words to unsigned bytes | 78 → 46 | 9,056 → 3,254 |
| Clamp signed longwords to signed words | 84 → 52 | 10,118 → 4,372 |
| Clamp words in place to −100…100 | 72 → 48 | 9,570 → 4,406 |
| Saturating addition of two byte streams | 78 → 44 | 8,726 → 2,982 |
| Saturating subtraction of two byte streams | 70 → 44 | 8,174 → 2,990 |
| Store absolute differences of unsigned words | 82 → 54 | 10,508 → 3,600 |
| Sum absolute differences of unsigned bytes | 60 → 46 | 7,066 → 3,238 |
| Sum absolute differences of signed words | 70 → 48 | 8,540 → 4,080 |
| Sum absolute differences of signed longwords | 64 → 40 | 8,668 → 3,692 |
| Sum squared differences of unsigned bytes | 54 → 40 | 9,082 → 5,618 |
| Sum squared differences of signed words | 90 → 46 | 21,218 → 7,198 |

### Running sums, interpolation and threshold masks

The MC68000 can keep a running sum in a register while storing each
partial result through a postincrement cursor. Narrow stores use only
the low byte or word. The full 32-bit accumulator survives for the
next iteration and the return value. Signed word deltas can use
`ADDA.W` or `SUBA.W` directly from memory. For an in-place update
with identical input and output strides, the store advances the
shared pointer after the read.

An unsigned average can add at the original width. `ADD` sets X to
the carry and `ROXR` shifts it into the top bit, preserving the extra
bit of the sum. Rounding up uses `ADDX` with a zero register to add
the low bit discarded by the rotate. Signed inputs use a wider sum
and arithmetic right shift. A three-to-one blend computes
`(3 * x + y) >> 2` with three additions and a shift. A midpoint
written as `x + ((y - x) >> 1)` retains both reads of x when they
occur in the original loop.

For a byte mask, a comparison or bit test feeds `Scc` in a data
register. A Boolean output adds `NEG.B` to map 255 to 1. Both forms
perform one store per iteration. A branch to a separate literal
can disappear only if that code has no other entry and rejoins at
the same store.

`M68kPrefixTests` measures complete Release functions with 64 mixed
samples on Copper68k's MC68000 model. Further tests cover lengths
through 65,535, empty inputs, overlapping buffers, wraparound and
all byte pairs for the runtime averages and blends.

| Operation | Code bytes before → after | Emulated cycles before → after |
| --- | ---: | ---: |
| Longword running sum | 56 → 30 | 8,044 → 2,396 |
| In-place longword running sum | 54 → 28 | 8,036 → 2,388 |
| Unsigned bytes to longword sums | 54 → 34 | 7,020 → 2,528 |
| Signed word deltas to longword sums | 56 → 32 | 7,284 → 2,276 |
| Unsigned word deltas to low words | 36 → 36 | 2,532 → 2,280 |
| In-place byte delta decoding | 48 → 34 | 5,224 → 2,520 |
| Unsigned byte average | 60 → 42 | 7,408 → 2,800 |
| Unsigned word average | 76 → 42 | 10,236 → 2,800 |
| Unsigned word average rounded up | 78 → 46 | 10,748 → 3,060 |
| Signed word average | 74 → 50 | 9,852 → 3,956 |
| In-place byte average | 56 → 38 | 7,392 → 2,784 |
| Three-to-one byte blend | 74 → 52 | 12,292 → 3,704 |
| Three-to-one word blend | 80 → 52 | 14,038 → 4,600 |
| Byte midpoint with two reads of the first input | 76 → 52 | 10,228 → 4,084 |
| Unsigned byte threshold to byte mask | 62 → 46 | 5,864 → 2,106 |
| Signed word threshold to byte mask | 68 → 44 | 7,204 → 2,108 |
| In-place byte threshold mask | 58 → 40 | 5,848 → 2,086 |
| Bit 3 to byte mask | 60 → 44 | 6,584 → 2,356 |
| Unsigned word threshold to 0 or 1 | 62 → 44 | 7,266 → 2,402 |

### Zero-terminated scans, histograms and early-exit distances

A zero-terminated scan can use a four-byte loop on the MC68000.
The memory test advances the cursor by exactly one element, including
the final zero. The exit code subtracts the original base, divides the
byte distance by the element width and discounts the terminator.
A pointer loop instead backs up one element. These scans keep 32-bit
lengths and never read beyond the terminator.

```asm
.loop:
    tst.b   (a0)+
    bne.s   .loop
```

For a histogram indexed by unsigned bytes, the largest offset into
256 longword bins is 1,020. The pass uses a word index with an
unscaled 68000 addressing mode and explicitly scales the key.
`ADDQ` or `SUBQ` updates the bin at its original width. A byte bin
needs one initial clear of the index register. Wider bins require
clearing the upper byte on every trip because scaling can set it.
A key mask can do that clearing as part of `AND.W`. Each sample
is read before its bin is updated, even if the buffers overlap.

```asm
.loop:
    moveq   #0,d0
    move.b  (a0)+,d0
    add.w   d0,d0
    addq.w  #1,(a1,d0.w)
    dbra    d2,.loop
```

When a loop already exits on a sum of absolute or squared differences,
`DBcc` combines the threshold branch and the countdown. The comparison
uses the updated 32-bit sum. The condition preserves signedness and
the distinction between passing a limit and reaching it. The threshold
and count exits must share a destination, with the index and flags
dead there. A zero runtime count still skips both reads.

`M68kSentinelTests` measures complete Release functions with 64 samples
on Copper68k's MC68000 model. Distance measurements use the full loop
with a limit of `int.MaxValue`. Additional tests place terminators and
the last permitted distance sample at the end of RAM so an extra read
fails. They also cover scans longer than 65,535 elements, empty inputs,
overlapping histogram buffers and wrapping counters.

| Operation | Code bytes before → after | Emulated cycles before → after |
| --- | ---: | ---: |
| Byte string length | 26 → 18 | 3,278 → 1,224 |
| Character string length | 28 → 20 | 4,054 → 1,234 |
| Longword scan | 26 → 20 | 4,314 → 1,496 |
| Address of the terminating byte | 28 → 16 | 3,286 → 1,216 |
| Pointer-based word length | 34 → 28 | 2,534 → 1,252 |
| Byte histogram bins | 48 → 38 | 5,728 → 2,404 |
| Word histogram bins | 52 → 40 | 6,244 → 2,912 |
| Longword histogram bins | 52 → 40 | 7,524 → 3,808 |
| Low-nibble word histogram | 56 → 44 | 7,012 → 3,172 |
| Decrement word bins | 52 → 40 | 6,244 → 2,912 |
| Fixed-length longword histogram | 42 → 28 | 6,838 → 3,772 |
| Byte absolute differences with a signed limit | 82 → 56 | 9,666 → 3,666 |
| Unsigned word absolute differences | 88 → 56 | 10,788 → 4,020 |
| Byte absolute differences with an unsigned limit | 82 → 56 | 9,666 → 3,666 |
| Byte squared differences | 74 → 54 | 10,850 → 5,854 |
| Signed word squared differences | 100 → 60 | 22,524 → 7,588 |

### Rolling sums, multi-tap filters and packed bits

The MC68000 backend recognizes a running sum updated by the difference
between an incoming and an outgoing sample. Two cursors advance together.
The output cursor starts at the original index, and a runtime bound at
or below that index skips all sample loads. A moving average shifts a
copy of the wrapping 32-bit sum. For signed words, address arithmetic
sign-extends both operands directly from memory. An eight-sample average
can use this loop after setup.

```asm
.loop:
    adda.w  (a3)+,a1
    suba.w  (a2)+,a1
    move.l  a1,d0
    asr.l   #3,d0
    move.l  d0,(a0)+
    dbra    d5,.loop
```

For adjacent byte or word samples the compiler also recognizes wrapping
three-tap sums, weighted averages with coefficients 1, 2, 1 and a shift
of two, and four-tap means. The default loop keeps the original read order
even when the destination overlaps the source. With
`M68kCodeSizeOptions.ReuseSlidingWindowLoads` enabled and enough registers,
the loop preloads the first two or three samples after the length check
and reads one new sample per output. Enable this only for stable ordinary
RAM where stores cannot affect future samples and reads are unobservable.

Packing a selected bit from each byte uses an add or a shift to put
the bit in X, followed immediately by `ADDX` to append it. A known zero
seed allows byte or word arithmetic for short fixed counts. A supplied
prefix keeps the full 32-bit update. Expansion produces bytes containing
0 or 1 with `ADDX.B`, or 0 or 255 with `SUBX.B`. The latter subtracts a
register from itself with the input bit as the borrow.

`M68kWindowTests` compares complete Release functions on Copper68k's
MC68000 model. Runtime bounds are 64, so an eight-sample rolling loop
starting at index 8 writes 56 outputs. Fixed bit counts appear in the
table. The tests also exercise empty and short inputs, bounds up to
65,535, wraparound, overlapping buffers, the last readable sample in RAM
and all 256 byte patterns for eight-bit packing and expansion.

| Operation | Code bytes before → after | Emulated cycles before → after |
| --- | ---: | ---: |
| Rolling byte sum, 8 samples | 72 → 54 | 8,852 → 3,156 |
| Rolling signed word sum, 8 samples | 78 → 48 | 9,752 → 2,704 |
| Signed word moving average, 8 samples | 82 → 52 | 10,760 → 3,712 |
| Same average with a word store | 82 → 52 | 10,312 → 3,488 |
| Three-word wrapping sum | 72 → 40 | 10,476 → 3,040 |
| Weighted byte filter | 82 → 52 | 11,876 → 4,456 |
| Weighted byte filter with reuse | 82 → 56 | 11,876 → 3,708 |
| Four signed words averaged | 100 → 62 | 16,236 → 7,140 |
| Four signed words averaged with reuse | 100 → 64 | 16,236 → 5,128 |
| Pack 8 high bits | 34 → 24 | 746 → 260 |
| Append 8 bits to an existing value | 36 → 26 | 758 → 304 |
| Pack 64 high bits into a rolling longword | 42 → 30 | 5,596 → 1,996 |
| Expand 32 bits, high bit first | 50 → 28 | 4,528 → 1,152 |
| Expand 8 bits to byte masks, low bit first | 46 → 26 | 832 → 304 |

### Run-length coding, carry chains and conditional selection

The MC68000 run-length pass recognizes indexed and pointer loops over
byte pairs in count/value order. The encoder takes a byte count and
starts a new pair after 255 equal samples. It checks the remaining length
and run limit before reading ahead. The decoder takes a pair count and
reads both bytes even when the count is zero. Two `DBRA` loops handle
the pairs and repeated stores. Both transformations require a proven
unsigned word bound and keep the original output length in bytes.

```asm
    subq.w  #1,d4
    bcs.s   .done
.pair:
    moveq   #0,d2
    move.b  (a2)+,d2
    move.b  (a2)+,d1
    subq.w  #1,d2
    bcs.s   .next
.repeat:
    move.b  d1,(a0)+
    dbra    d2,.repeat
.next:
    dbra    d4,.pair
.done:
```

For arithmetic expressed as two unsigned 32-bit limbs, the backend
matches an explicit carry test against an addend or a borrow test
against the original minuend. The low operation sets X. The high
operation consumes it with `ADDX.L` or `SUBX.L`. If only a conditional
increment or decrement is needed, `SUBX.L Dn,Dn` converts X to zero or
minus one. Rewrites require dead condition codes at the join.

Short returns that select between constants can use `Scc` to produce
a byte mask. A byte add selects adjacent constants with identical high
bytes. A byte AND selects zero or a small positive constant. When an
unsigned comparison can overwrite its left operand, `SUB.L` followed
by `SUBX.L` produces a full 32-bit mask. Register-valued alternatives
and constants that need longer sequences keep their branches.

`M68kRunTests` measures complete Release functions using Copper68k's
MC68000 model. RLE measurements use 64 uncompressed bytes in 16 runs
of four. Scalar measurements report the largest cycle count across
512 input combinations per function. Additional cases exercise empty
inputs, zero-count pairs, 255-byte boundaries, runs split across pairs,
65,535 input elements and buffers ending at the last byte of RAM.

| Operation | Code bytes before → after | Emulated cycles before → after |
| --- | ---: | ---: |
| Indexed RLE encode | 100 → 64 | 7,954 → 4,650 |
| Pointer RLE encode | 86 → 62 | 6,668 → 4,646 |
| Indexed RLE decode | 90 → 46 | 7,318 → 1,988 |
| Pointer RLE decode | 76 → 48 | 5,506 → 1,992 |
| Two-limb addition | 42 → 34 | 154 → 128 |
| Two-limb subtraction | 44 → 36 | 158 → 132 |
| Increment high limb on carry | 32 → 30 | 122 → 116 |
| Decrement high limb on borrow | 34 → 32 | 126 → 120 |
| Unsigned less-than mask | 18 → 12 | 64 → 58 |
| Signed less-than mask | 18 → 16 | 64 → 64 |
| Choose 255 or 0 | 22 → 14 | 72 → 60 |
| Nonzero comparison flag | 20 → 16 | 74 → 64 |
| Choose 57 or 0 | 18 → 16 | 64 → 64 |
| Choose 9 or 8 | 18 → 16 | 64 → 64 |

### Masked blending, multiword streams and nibble expansion

The MC68000 blend matcher checks the bitwise result for every combination
of input bits. Each load gets a separate bit in the input, even when two
loads read the same address. This lets the compiler simplify a blend
with a cached mask to `old ^ ((old ^ source) & mask)` while preserving
both reads in a loop that loads the mask twice. An invariant mask can
stay in a data register. Byte, word and longword loops retain the order
and width of the original memory accesses.

For multiword operations the compiler recognizes a zero initial carry
and a runtime length bounded by an unsigned word. The entry subtraction
sets X to zero for every nonempty input. The original zero result handles
empty inputs. The following loop adds 32-bit limbs in increasing address
order with the least significant limb first. Neither the transfers nor
`DBRA` change X, so the final `ADDX.B` collects the carry in D2.

```asm
    moveq   #0,d2
    subq.w  #1,d4
    bcs.s   .done
.loop:
    move.l  (a1),d0
    move.l  (a2)+,d1
    addx.l  d1,d0
    move.l  d0,(a1)+
    dbra    d4,.loop
    addx.b  d2,d2
.done:
```

Subtraction uses `SUBX`. A one-bit left shift doubles each limb with
`ADDX`. A right shift uses `ROXR` with the most significant limb first
and returns the outgoing bit in the original high-bit position. Both
16-bit and 32-bit limbs are supported.

Nibble expansion reads each packed byte once and emits two consecutive
outputs in either nibble order. An optional 16-entry palette uses a
word index, with a maximum byte displacement of 60. For longword entries
the high nibble's scaled offset is `(v >> 2) & 60`. Each lookup precedes
its own store, so overlapping palette and output ranges retain the source
program's behavior.

`M68kBlendTests` measures complete Release functions on Copper68k's
MC68000 model with 64 input elements. Expansion produces 128 outputs.
Additional cases exercise empty and overlapping buffers, all 256 packed
byte values, long carry and borrow chains, input buffers ending at the
last byte of RAM and lengths up to 65,535.

| Operation | Code bytes before → after | Emulated cycles before → after |
| --- | ---: | ---: |
| Byte blend with two mask reads | 76 → 52 | 9,972 → 4,084 |
| Word blend with one mask read | 84 → 50 | 11,260 → 3,572 |
| Longword blend with an invariant mask | 80 → 48 | 12,540 → 4,596 |
| Byte XOR merge | 74 → 48 | 9,204 → 3,316 |
| 16-bit limb addition | 84 → 40 | 11,130 → 2,532 |
| 32-bit limb addition | 92 → 38 | 14,210 → 3,552 |
| 16-bit limb subtraction | 88 → 40 | 11,898 → 2,532 |
| 32-bit limb subtraction | 94 → 38 | 14,560 → 3,552 |
| 16-bit limb left shift | 78 → 38 | 9,978 → 2,020 |
| 32-bit limb right shift | 74 → 34 | 13,042 → 2,914 |
| Unpack high nibble first | 64 → 42 | 9,312 → 3,680 |
| Unpack low nibble first | 66 → 42 | 9,568 → 3,680 |
| Byte palette | 82 → 52 | 12,404 → 4,980 |
| Word palette | 94 → 56 | 14,460 → 5,492 |
| Longword palette | 94 → 58 | 16,764 → 6,768 |

### Overlapping transfers, channel layouts and bit counts

The MC68000 copy kernel checks the unsigned distance from source to
destination. Identical addresses require no moves. When the destination
starts inside the source, both pointers start at the end and each MOVE
predecrements them. Forward moves use postincrement and retain the aligned
byte block path. After DBRA exhausts the low word of the decremented count,
the high word controls any remaining groups of 65,536 transfers.

Three- and four-channel loops use one postincrement MOVE per field and a
single DBRA per record. The matcher follows register copies and exchanges
through one iteration, checking each plane stride, record offset and base
at the next loop test. It requires a proven unsigned word bound and keeps
the original order of reads and writes even when buffers overlap.

For 32-bit population counts, LSR feeds each bit into ADDX with a zero
operand. Sparse counts retain the clear-lowest-bit algorithm and branch
on the AND result. Leading and trailing scans branch on carry after a
left or right shift. They preserve the original zero return and require
the shifted value to be dead at exit. Highest-bit and bit-length loops
branch directly on the shift result.

`M68kBlockTests` compares complete Release functions with the previous
compiler on Copper68k's MC68000 model. Copy timings use the slowest tested
placement for 64 elements. Channel timings use 64 disjoint records. Bit
timings use the maximum over 330 inputs per function. Additional correctness
cases cover overlapping channels, empty buffers, 65,535 records and copies
through 131,073 elements.

| Operation | Code bytes before → after | Emulated cycles before → after |
| --- | ---: | ---: |
| Byte copy | 362 → 356 | 4,424 → 2,268 |
| Word copy | 282 → 276 | 4,428 → 2,272 |
| Longword copy | 278 → 276 | 4,688 → 2,788 |
| Join three byte channels | 106 → 44 | 15,872 → 3,072 |
| Join four byte channels | 114 → 54 | 17,692 → 3,868 |
| Split three byte channels | 108 → 50 | 15,116 → 3,084 |
| Split four byte channels | 108 → 54 | 16,536 → 3,864 |
| Join three word channels | 136 → 52 | 21,130 → 3,088 |
| Join four word channels | 150 → 60 | 24,986 → 3,876 |
| Split three word channels | 136 → 52 | 21,130 → 3,088 |
| Split four word channels | 150 → 60 | 24,986 → 3,876 |
| Join three longword channels | 136 → 52 | 24,202 → 4,624 |
| Join four longword channels | 150 → 60 | 29,082 → 5,924 |
| Split three longword channels | 136 → 52 | 24,202 → 4,624 |
| Split four longword channels | 150 → 60 | 29,082 → 5,924 |
| Clear lowest set bit and count | 24 → 24 | 1,654 → 1,138 |
| Shift and add low bits | 24 → 20 | 1,718 → 938 |
| Count over 32 shifts | 24 → 22 | 1,328 → 820 |
| Test and count set bits | 28 → 20 | 1,920 → 938 |
| Leading zeros | 34 → 24 | 1,758 → 752 |
| Trailing zeros | 30 → 24 | 1,500 → 816 |
| Lowest set bit index | 30 → 24 | 1,500 → 816 |
| Highest set bit index | 18 → 18 | 1,330 → 942 |
| Bit length | 18 → 18 | 1,330 → 814 |

### Shared loop recognition and target selection

The counted-loop and conditional-countdown matchers run for all four
targets. They keep the same checks for independent entries, memory order,
exit values, condition codes and bounded trip counts. The channel matcher
also follows address-register indices and the single-result
`MULS.L D1,D0` emitted for scaled indices on later targets. The bit
matchers accept shifts through dead temporaries and unannotated alignment
padding. Moving a block label invalidates ownership of its old padding so
that a later alignment pass cannot delete the preceding instruction.

The 68020 uses `SUBQ.L` and a short `BNE` for scalar overlap copies and
channel loops. A channel loop branches on the bound copy's zero flag
before accessing memory. The 68000, 68040 and 68060 paths use `DBRA`
for these loops. On a 64-longword copy the 68020 model took 732 cycles
with the long decrement and 803 with grouped DBRA. The 68040 model took
251 and 191 respectively. Conditional and unconditional DBcc loops can
load their bases directly into address registers when the original data
registers and condition codes are dead.

`M68kBlockTests` compiles the same 24 functions separately for each
target and checks individual byte and cycle limits. The table sums the
measurements described above against commit `27ab7915e`. Each target
uses the same inputs before and after. The totals weight each fixture
once and do not predict whole-application performance.

| Target | Copper68k model | Code bytes before → after | Emulated cycles before → after |
| --- | --- | ---: | ---: |
| 68000 | 68000 | 1,752 → 1,752 | 64,214 → 64,214 |
| 68020 | 68020 | 3,194 → 1,808 | 191,606 → 18,603 |
| 68040 | 68040 | 3,154 → 1,788 | 44,340 → 5,260 |
| 68060 | 68060 | 3,154 → 1,788 | 44,340 → 5,260 |

Each binary runs on the corresponding Copper68k 1.5.4 interpreter. The
68040 and 68060 results coincide for these cases. The emulated cycle
budgets catch regressions in these models. Hardware timing remains
unverified.

### Four-CPU regression matrix

The original matrix covered 576 configurations per CPU across 26
`CpuBudget` suites and `M68kBlockTests`. All current benchmark rows
compile for 68000, 68020, 68040 and 68060 and execute on the matching
Copper68k interpreter. Each row lists four pairs of maximum code bytes
and emulated cycles in that order, followed by the fixture arguments.
The tests retain their reference results and checks for memory effects.
To add a case, measure all four outputs and supply all four pairs.

The shared passes cover arithmetic scheduling, reassociation, common
subexpressions, loop-invariant loads and addresses, range proofs, loop
rotation, condition reuse, frame loads, register transfers, bounded
unrolling, carry chains, conditional selection and Q15 result narrowing.
The 68020 applies alignment after loop matching so padding cannot hide
an induction step. A rotated bit scan aligns its repeated increment.

Instruction selection still varies by CPU. Later targets retain native
paired division with its D2 result convention, signed division by powers
of two and native long multiplication in place of large synthesized
products. The explicit RAM widening and sliding-window options require
the same eligible method ranges and caller guarantees on every target.
The 68040 and 68060 reload simple byte sums when register rotation would
cost more. These changes do not enable unrelated ROM size policies.

The comparison below uses Release builds against `3832ce182`. It counts
only cases with successful execution and recorded measurements in both
runs of the original 539 instrumented cases. The original run missed
one measurement per CPU and failed 31 later-target cases involving
comparison loops and sliding-window reads. The totals exclude those
cases, the additional 13 arithmetic and Q15 cases and the separate block
suite. Long-running cases have a large influence on summed cycles.

| Target | Comparable cases | Code bytes before → after | Emulated cycles before → after | Faster / slower | Larger |
| --- | ---: | ---: | ---: | ---: | ---: |
| 68000 | 538 | 20,470 → 20,470 | 5,596,192 → 5,596,192 | 0 / 0 | 0 |
| 68020 | 527 | 34,298 → 23,458 | 3,817,508 → 1,997,074 | 448 / 2 | 12 |
| 68040 | 528 | 31,876 → 21,940 | 989,748 → 700,512 | 399 / 9 | 8 |
| 68060 | 528 | 31,864 → 22,058 | 990,152 → 703,207 | 399 / 9 | 8 |

The slower cases cost one extra cycle on the 68020 and one to eight
on the 68040 and 68060. Some shorter conditional selections and row
loops account for this tradeoff. The measured limits apply per case,
so improvements elsewhere cannot compensate for a regression.

### Shared traversals, indexed fields and range predicates

Set `M68kCodeSizeOptions.FuseReadOnlyLoops` to `true` for stable ordinary
RAM where repeated reads have no observable effects. The option defaults
to `false`. Keep it off for memory-mapped devices, shared data and buffers
that can change asynchronously. It uses the same eligible method ranges
and runtime profiles as sliding-window load reuse.

The loop matcher combines two adjacent reductions with the same base,
index, element width and positive small constant or unsigned word bound.
The accumulators must be independent. Each iteration reads one byte, word
or longword and updates both accumulators. A zero runtime count skips
the load. Stores, unrecognized operations, other entry points and live
scratch registers prevent fusion. The 68020 uses a full-width countdown
for runtime lengths. The other targets use DBRA.

The following two transformations do not require the RAM option.

- Indexed field access combines register copies, small offsets, shifts and
  additions into a base, a long index and a signed byte displacement.
  The 68000 scales in a data register. Later targets encode factors of
  2, 4 and 8 in the index extension word. Three-field records can compute
  three times the index with two adds before scaling. The original memory
  access width and the live register and flag values must be preserved.
- Range checks such as `x >= 10 && x < 100` become a single unsigned
  comparison of `x - 10` with 90. The subtraction wraps modulo 2³².
  A runtime upper bound requires a zero lower bound and proof that the
  upper bound fits an unsigned word. The matcher checks both exits for
  live flags and registers before removing the first branch.

`M68kTraversalTests` compares Release Hunk code with commit `736150171`.
Each row totals five complete functions. Traversal timings use 64 elements.
Address and range timings sum each function's maximum over the tested
inputs. Correctness tests include 0 and 65,535 elements, negative indices,
signed integer extremes, boundary values and indexed stores. Cycle counts
come from the corresponding Copper68k interpreters.

| Target | Operation | Code bytes before → after | Emulated cycles before → after |
| --- | --- | ---: | ---: |
| 68000 | Traversals | 314 → 178 | 42,310 → 12,092 |
| 68000 | Addresses | 130 → 100 | 530 → 436 |
| 68000 | Predicates | 128 → 108 | 386 → 328 |
| 68020 | Traversals | 324 → 196 | 10,124 → 3,118 |
| 68020 | Addresses | 132 → 92 | 137 → 82 |
| 68020 | Predicates | 122 → 104 | 87 → 73 |
| 68040 | Traversals | 314 → 180 | 5,325 → 1,337 |
| 68040 | Addresses | 132 → 92 | 55 → 31 |
| 68040 | Predicates | 128 → 108 | 40 → 30 |
| 68060 | Traversals | 314 → 180 | 5,325 → 1,337 |
| 68060 | Addresses | 132 → 92 | 55 → 31 |
| 68060 | Predicates | 128 → 108 | 40 → 30 |

### Conditional countdowns

A forward Bcc followed by a backward DBRA can use DBcc and move the
exit branch after the loop. A true condition leaves the counter alone.
If the branches have the same exit the extra Bcc disappears. A
zero-based bounded search can combine a postincrement load with this
form when both exits discard the index, address scratch and flags.
The branch after DBcc distinguishes a final-element match from exhaustion.

These are complete 68000 functions measured with Copper68k in
`M68kLoopAndCallTests`. The first three loops run 64 times. FindZero
finds a match at index 42 in a 64-element array.

| Fixture | Code bytes before → after | Cycles before → after |
| --- | ---: | ---: |
| CallLoop | 40 → 32 | 6,608 → 4,924 |
| DotSum (sum of pairwise XORs) | 56 → 32 | 9,056 → 3,276 |
| Combine (two inputs and one output) | 72 → 40 | 10,806 → 3,230 |
| FindZero | 38 → 24 | 3,484 → 1,002 |

### Memory-to-memory comparisons

On the MC68000, two indexed byte, word or longword loads with a common
zero-based index and a constant trip count of 1–65,536 can use CMPM
with DBEQ or DBNE. The loop initializes A0 and A1 once. CMPM advances
both streams, reading the left operand first. This reverses the subtraction
order, so only equality and inequality qualify. Both exits must discard
the flags, the counter, temporary results and both address registers.
An extra loop entry or a modified base register also prevents the fold.

The `M68kThroughputTests` equality fixtures compare 64 equal elements
on Copper68k's MC68000 model. The tests also check early exits, a mismatch
on the final element and aliased inputs.

| Element | Code bytes before → after | Cycles before → after |
| --- | ---: | ---: |
| Byte | 42 → 30 | 4,948 → 1,484 |
| Word | 52 → 30 | 6,744 → 1,484 |
| Longword | 52 → 30 | 7,896 → 1,996 |

For a runtime length, the compiler requires a stable unsigned word bound.
SUBQ.W followed by BCS skips both reads for zero. If the bound remains
live, a copy supplies the countdown. When an unused zero extension came
from a dead register, DBcc can consume that register's low word directly.
The comparison can use two explicit loads or a memory source, including
a brief long index on the second pointer.

The runtime cases in `M68kStreamLoopTests` measure 64 equal elements on
the same model. They also exercise zero with inaccessible buffers, lengths
1, 32,768 and 65,535, and mismatches at both ends.

| Runtime comparison | Code bytes before → after | Cycles before → after |
| --- | ---: | ---: |
| Byte | 50 → 40 | 4,968 → 1,516 |
| Word | 56 → 34 | 6,124 → 1,504 |
| Longword | 56 → 34 | 7,276 → 2,016 |

### Byte lookups and two-channel streams

The MC68000 planner recognizes `dst[i] = table[keys[i]]` for unsigned
byte keys and byte, word or longword entries. It advances the key and
output pointers with postincrement and reads the table through a word
index. Even the largest longword offset fits in 1,020 bytes. Byte tables
need just one zero extension before the loop.

For two-channel splits and joins, the planner checks for adjacent fields
at offsets zero and one element, a two-element stride on the interleaved
side, and unit strides on both channels. The loop becomes two ordered
`MOVE.x (An)+,(Am)+` instructions and DBRA. The first store still precedes
the second read, including when buffers overlap. Both optimizations require
available address registers and leave unmatched loops alone.

### Adjacent samples, lookup transforms and byte reversal

The MC68000 planner recognizes sums and differences of two neighboring
elements in the same byte, word or longword stream. A loop starting at
index one skips counts zero and one before reading either sample. The
default form keeps both reads in their original order, so overlapping
stores can affect subsequent iterations.

Enable `M68kCodeSizeOptions.ReuseSlidingWindowLoads` only for stable ordinary
RAM where stores cannot change samples that the loop will read again.
This option changes the number and order of reads and is unsuitable for
MMIO or shared data. It seeds the previous sample once on the nonempty
path. For a difference, adding the stored delta back to the previous
sample recovers the current sample modulo the element width.

```asm
    move.w  (a2)+,d0
.loop:
    move.w  (a2)+,d2
    sub.w   d0,d2
    move.w  d2,(a1)+
    add.w   d2,d0
    dbra    d4,.loop
```

Lookup loops can keep a constant key mask in a register, apply an XOR
before the store, or accumulate a signed word or longword directly from
the table with indexed ADDA. The planner checks that the scale matches
the table element width and that the mask or accumulator remains available.

For byte-order conversion, the planner tracks the source of each byte
through register moves, shifts, whole-byte masks, SWAP and OR. Only a
complete reversal qualifies. A word needs one `ROL.W #8`. A longword
uses two such rotations with SWAP between them. An in-place conversion
advances the shared cursor only after the write.

`M68kStreamFusionTests` measures whole Release functions with a count of
64 on Copper68k's MC68000 model. The first three rows enable sample
reuse. The forward difference and adjacent sum each read 65 input
elements instead of 128. Without reuse the new forward word difference
takes 34 bytes and 2,520 cycles. The adjacent word sum takes 32 bytes
and 2,264 cycles, making the default preferable for that case on this model.

| Runtime loop | Code bytes before → after | Emulated cycles before → after |
| --- | ---: | ---: |
| Word difference starting at index one | 64 → 38 | 8,920 → 2,246 |
| Forward word difference | 64 → 36 | 9,064 → 2,272 |
| Adjacent word sum | 64 → 36 | 9,064 → 2,272 |
| Masked byte lookup | 56 → 40 | 6,516 → 2,668 |
| Word lookup with XOR | 70 → 48 | 8,072 → 3,448 |
| Signed word table sum | 50 → 40 | 5,740 → 2,916 |
| Word reversal | 64 → 32 | 10,344 → 3,160 |
| In-place word reversal | 56 → 28 | 10,060 → 3,144 |
| Longword reversal | 94 → 36 | 19,424 → 5,336 |

### Forward copies and fills

On the MC68000, zero-based loops with a positive constant bound up to
65,536 or a proven runtime word length can use a single postincrementing
MOVE and DBRA. The transfer
planner handles an entry comparison or an initial branch to the latch.
It places cursor setup and constant fill values before the loop. Each
address calculation must match the transfer width, and every replaced
scratch register must be dead on exit. Stack cursors, other entries,
instruction effects and address fixups prevent the rewrite.

By default, pointer copies preserve the element width and interleave each read
with its write in forward order. This matters for overlapping ranges
and byte buffers with odd addresses.

Enable `M68kCodeSizeOptions.WidenAlignedRamTransfers` only if all matching
buffers are even-aligned ordinary RAM, copies never overlap, and changing
access width is safe. The compiler cannot infer those properties from raw
pointers. This option is separate from `FoldNativeRamUpdates`. The MC68000
planner groups four bytes or two words per MOVE.L for constant counts
divisible by the group size. It replicates literal fills before the loop.
Register-supplied fills replicate the low byte or word into a longword
once before the loop. A word pattern needs one free data register. A byte
pattern can also use its original register if dead on exit, or a second
free data register if the original value remains live. Fixed register
fills require eight or more complete longword stores. One-dimensional
fixed counts with partial groups retain their original width.

For a proven unsigned 16-bit runtime count, a leading word and a trailing
byte handle remainders without crossing the end of the buffer. Entry at
DBRA skips the longword move when there are no whole groups. A byte count
rotated right by two keeps its low bit above the DBRA counter for the final
byte test. Count masks such as `n & 0xFFFC` for bytes remove unnecessary
remainder handling. For small buffers the extra instructions can outweigh
the savings.

`M68kStreamLayoutTests` compares memory against sequential reference loops.
The table gives whole-function Release code sizes and Copper68k MC68000
cycles at 64 elements, with widening enabled for copies and fills. The
baseline uses the same options.

| Runtime loop | Code bytes before → after | Emulated cycles before → after |
| --- | ---: | ---: |
| Byte lookup | 52 → 38 | 5,748 → 2,412 |
| Word palette | 60 → 40 | 7,536 → 2,920 |
| Longword palette | 60 → 40 | 8,816 → 3,816 |
| Split word pairs | 78 → 34 | 11,384 → 2,280 |
| Join word pairs | 82 → 34 | 12,152 → 2,280 |
| Byte copy | 28 → 38 | 1,496 → 606 |
| Word copy | 50 → 32 | 6,496 → 1,064 |
| Byte fill with 45 | 26 → 40 | 1,228 → 474 |
| Word fill with 0x1234 | 30 → 34 | 1,236 → 804 |
| Byte copy, count multiple of four | 44 → 32 | 4,208 → 598 |
| Word fill, even count | 44 → 30 | 4,952 → 808 |

The following `M68kRuntimeRowTests` cases supply the fill value at runtime.
They use the same emulator and 64 elements, with widening enabled on both
builds. Replicating a byte costs more setup code than replicating a word.

| Register fill | Code bytes before → after | Emulated cycles before → after |
| --- | ---: | ---: |
| Byte, runtime count | 28 → 50 | 1,240 → 520 |
| Word, runtime count | 28 → 38 | 1,240 → 820 |
| Byte, fixed count | 18 → 30 | 1,208 → 450 |
| Word, fixed count | 18 → 24 | 1,208 → 772 |

### In-place updates and three-buffer transforms

When the load and store calculate the same element twice, both can use
one cursor. NEG and NOT can update memory directly with
`FoldNativeRamUpdates`. Otherwise the load and store remain separate
and only the store advances the pointer.

When the index lives in an address register, the loop can count down
in a dead unsigned word bound. A store advancing its original base can
release its address scratch for a second input. The planner uses only
registers already overwritten by the loop and preserves read/write order
even when an output overlaps an input.

Release fixtures in `M68kLoopKernelTests` and `M68kTransformTests` measure
whole functions on the MC68000 emulator with 64 elements.

| Operation | Bytes before → after | Cycles before → after |
|---|---:|---:|
| Aligned byte copy | 22 → 22 | 1,472 → 544 |
| Aligned word copy | 22 → 22 | 1,472 → 1,024 |
| Aligned byte fill with 0x55 | 18 → 22 | 1,200 → 408 |
| Aligned word fill with 0x1234 | 22 → 22 | 1,208 → 760 |
| Longword negation in RAM | 46 → 26 | 7,628 → 1,996 |
| Three-buffer longword addition or subtraction | 66 → 40 | 10,232 → 3,184 |
| Three-buffer longword XOR | 68 → 42 | 10,616 → 3,568 |

### Returning a search index

The index may now be live on the successful exit of an indexed search.
The unsuccessful exit must still discard it. MOVE or CMPM supplies the
flags to DBcc. On a hit, the remaining counter is `length - 1 - index`.
For a power-of-two length, XOR with `length - 1` recovers the index.
Other lengths use a word complement and addition. The high word is
zero, including when a 65,536-element scan hits its final element.
Variable-length comparisons retain the original unsigned word bound
and skip both loads when it is zero.

`M68kLoopKernelTests` measures complete code images and entry-to-return
cycles on Copper68k's MC68000 model. These cases process 64 elements
with no early match in the searches.

| Fixture | Code bytes before → after | Cycles before → after |
| --- | ---: | ---: |
| Forward byte copy | 34 → 22 | 4,432 → 1,472 |
| Byte fill | 24 → 18 | 3,234 → 1,200 |
| Word fill | 36 → 22 | 5,436 → 1,208 |
| Find zero byte | 34 → 34 | 3,908 → 1,214 |
| First mismatch | 44 → 38 | 5,208 → 1,486 |
| First mismatch with runtime length | 50 → 50 | 4,968 → 1,522 |

### Counted loop size

The original constant loop control instructions occupy at least 14 bytes with short
branches. Replacement setup costs two or four bytes, DBRA costs four and
restoring the final value costs zero, two or six. No case increases code
size. A zero bound stays in the original loop form because entering the
body with a DBRA counter of $FFFF would run it 65,536 times.

### Size-neutral unrolling, width conversions and register fills

The MC68000 pass recognizes constants loaded for a CMP.L at either the
top or bottom of a loop. After cursor allocation and transfer widening,
it checks whether a fixed DBRA body can be repeated without increasing
the code size. A two-byte body can run straight through for up to four
iterations with the usual MOVEQ seed. For even counts from 130 through
256, halving the count replaces a four-byte MOVE.W seed with a two-byte
MOVEQ. The saved word pays for a second copy of the body.

```asm
    moveq   #127,d2
.loop:
    move.l  (a0)+,(a1)+
    move.l  (a0)+,(a1)+
    dbra    d2,.loop
```

This 256-element copy uses ten bytes including the seed. The pass
requires a dead counter on exit, independent straight-line instructions
and no observable flags from the seed. It preserves the sequence of
reads and writes, including for overlapping copies.

Mixed-width conversions use separate postincrement cursors. The input
and output strides must match their respective access widths. Unsigned
expansion clears a scratch register once. Signed byte expansion uses
EXT.W and adds EXT.L only for a longword destination. For a signed
word-to-long conversion, a spare address register can sign-extend the
sample with MOVEA.W. Narrowing still reads the full source element.

Rectangular fills accept a stable register value. With
`WidenAlignedRamTransfers` enabled, the planner replicates its low byte
or word once before the outer loop. It protects the row advances, both
counters and live values. Fixed rectangles need at least eight complete
longword stores to justify replication. When alignment or scratch
registers are insufficient, the planner keeps the original store width.

`M68kCompactLoopTests` measures complete Release functions on Copper68k's
MC68000 model. The larger copies also benefit from recognizing the
constant bound. Conversion cases use 64 elements and fills use 8 × 8
rectangles. The last two rows keep widening disabled.

| Operation | Code bytes before → after | Emulated cycles before → after |
| --- | ---: | ---: |
| Copy 4 longwords | 18 → 18 | 176 → 128 |
| Copy 256 longwords | 46 → 20 | 31,824 → 6,456 |
| Copy 192 bytes | 38 → 20 | 16,208 → 3,320 |
| Unsigned byte to word | 46 → 28 | 5,220 → 1,748 |
| Unsigned byte to long | 46 → 28 | 5,732 → 2,004 |
| Signed byte to word | 48 → 30 | 5,980 → 2,004 |
| Signed byte to long | 48 → 32 | 6,492 → 2,516 |
| Unsigned word to long | 28 → 28 | 2,256 → 2,004 |
| Signed word to long | 52 → 26 | 7,264 → 2,000 |
| Word to byte | 44 → 28 | 4,964 → 1,748 |
| Long to byte | 44 → 26 | 5,476 → 2,000 |
| Fixed byte fill | 50 → 34 | 6,182 → 434 |
| Fixed word fill | 52 → 34 | 6,694 → 596 |
| Runtime byte fill | 68 → 72 | 6,674 → 1,042 |
| Runtime word fill | 68 → 62 | 6,582 → 1,226 |
| Runtime byte fill, original width | 68 → 50 | 6,674 → 1,492 |
| Runtime word fill, original width | 68 → 52 | 6,582 → 1,500 |

### Rotation of ascending index loops

After countdown selection, the MC68000 pass can move the test of a short,
single-entry loop below its increment. This keeps the ascending index
available to the body and replaces the exit branch and unconditional back
edge with a single conditional back edge. A runtime bound keeps an initial
branch to the test, so zero iterations still skip the body. That branch
costs time on very short runs. A proven positive bound allows direct entry
when the body needs neither the first comparison flags nor a temporary
produced by the test. Independent entries and address references into the
loop prevent rotation.

For a known positive limit up to 32,767, the rotated comparison can
use CMPI.W if the body leaves the zero-based counter unchanged until
the unit increment. Every tested value and its difference from the
limit fit a signed word. This preserves NZVC and saves two bytes
without reserving a data register for the limit.

### Narrow arithmetic

The MC68000 pass visits consumers before producers to retain the range
information from full-width sums. With dead condition codes, a word add or
subtract can replace a long operation if every possible carry or borrow
leaves the upper word unchanged. An immediate used by one word operation
can fold through unreferenced IL markers. A mask alone gives no guarantee
against carry. For example, adding one to a masked $FFFF must still yield
$10000 when the caller uses the full result.

`M68kValueFlowTests` checks compiled results against a reference and caps
code bytes and emulated MC68000 cycles at input 64.

| Fixture | Code bytes | Cycles |
|---|---:|---:|
| Dynamic (64 iterations) | 30 → 30 | 3,404 → 2,900 |
| Index (64 iterations) | 28 → 26 | 3,392 → 2,862 |
| Truncated (add, XOR, subtract) | 30 → 26 | 88 → 80 |
| Bounded (two masked operands) | 26 → 26 | 92 → 88 |

### Constant integer arithmetic

The machine arithmetic pass selects shifts for unchecked products by signed
powers of two and a shift and subtraction for small factors of the form
`1 - 2^k`. Signed division by a power of two can bypass software division
when the existing word division rule does not apply. A bias before ASR
preserves truncation toward zero for negative dividends. When both quotient
and remainder are needed, the emitter corrects the two results together
for negative dividends with a nonzero residue. The divisor −1 remains on
the existing path to preserve overflow handling.

`M68kArithmeticLoopTests` compares generated code with C# results. The
following Copper68k measurements use input 64. The nonzero loop starts
at 7 and runs 57 trips. The other loops run 64 trips.

| MC68000 fixture | Code bytes before → after | Cycles before → after |
| --- | ---: | ---: |
| Indexed sum | 40 → 20 | 6,220 → 1,588 |
| Nonzero start | 26 → 18 | 3,138 → 1,408 |
| Runtime byte count | 30 → 28 | 3,020 → 1,608 |
| Multiply by −7 | 30 → 12 | 244 → 58 |
| Signed division by 8 | 100 → 12 | 318 → 56 |
| Signed remainder by 8 | 102 → 24 | 322 → 58 |
| Quotient minus remainder by 8 | 112 → 36 | 346 → 100 |

### Address setup

For literal addresses representable as signed words, a 68000 longword
pointer load can read absolute short memory directly. The temporary address
register must be dead after the load or overwritten by the load itself.
The destination stays an address register so the load preserves CCR.

The two 64-element C# loops in `M68kLoadedCopyTests` produced the same
measurements for bytes and words. Each row includes the preceding changes.
Cycles are emulator measurements from entry through return.

| 68000 code | Method bytes | Cycles |
| --- | ---: | ---: |
| Separate loads, stores and increments | 38 | 4,948 |
| One postincrement MOVE per element | 30 | 3,412 |
| DBRA with final counter restoration | 24 | 1,476 |
| Absolute short pointer loads | 20 | 1,468 |
| Omit the unused final count at a root-only return | 18 | 1,464 |

The return instruction uses the same data-register preservation policy as
the frame planner. At a root-only entry without dynamic stack allocation,
D2–D7 need no caller-owned values on return. A loop using D2 can therefore
end with DBRA followed directly by RTS. Callable methods still preserve the
incoming registers. A counter read after the loop still requires its final
value, even at a root-only entry. With [loop constant prioritization](RegisterAllocation.md),
the allocator selects D1 for these copies, so the callable byte copy also
uses 18 bytes and 1,464 cycles without touching D2.

A postincrement longword load feeding ADDA.L or SUBA.L can supply the memory
operand directly if the data temporary is dead and the two address registers
are distinct. Only X may remain live because the removed MOVE sets NZVC.
The read stays in place and the source address still advances by four.

The 64-iteration C# cases in `M68kArithmeticLoopTests` compare the combined
changes against the compiler with the copy-loop improvements above. The
shift/XOR mix also benefits from [in-place shifts](RegisterAllocation.md).
The tests execute four input seeds and check the returned 32-bit value.

| MC68000 loop | Code bytes before → after | Emulator cycles before → after |
| --- | ---: | ---: |
| Shift/XOR mix | 36 → 24 | 6,464 → 4,012 |
| Sum of longwords | 30 → 20 | 3,912 → 1,588 |
| XOR and shift checksum | 32 → 24 | 4,552 → 2,484 |

## MC68000 register transfers and addressing modes

When a commutative longword operation feeds a copy back to its other
operand, the pass exchanges the operands and removes the copy. It can
retarget one intervening ADDQ.L or SUBQ.L as well. The temporary must be
dead. For arithmetic results C and V must also be dead because MOVE clears
them. The shift/XOR mix saves one two-byte copy and four clocks per trip.

MOVEA.W, ADDA.W and SUBA.W sign-extend their sources. If the extended
temporary and NZVC are dead, these operations can replace EXT.L followed
by the longword form. An adjacent MOVE.W can supply the operand directly
from Dn, (An), (An)+ or a signed displacement off An. The postincrement
case requires different source and destination address registers.

A matching pointer advance can also fold into a load across a single
register-only ADD, SUB, AND, OR or EOR. This lets a checksum load use
(An)+ even when the arithmetic precedes the pointer update in the source.

## MC68000 shift and constant costs

The allocated emitter uses loop depth and the block layout's cold set.
For value-only logical shifts in hot loops, it compares two immediate
shifts against SWAP, an opposite rotate and an immediate mask. The cost
model charges two clocks per extra byte. A strict win selects left shifts
by 12–15 or unsigned right shifts by 15. The left mask needs only a word.
An independent left shift by one uses ADD.L Dn,Dn at the same size.

Cold blocks and `SizeFirstCosts` keep the shorter shift sequence. They can
also materialize a constant with MOVEQ followed by SWAP or a rotate when
that saves two bytes and the flags are unused. The table shows 64 trips
of each shift/XOR loop in Copper68k. The original loop had separate
pointer and counter updates. Both new versions use postincrement and DBRA.

| Shift before XOR | Original bytes / cycles | Size-first bytes / cycles | Default bytes / cycles |
| --- | ---: | ---: | ---: |
| Unsigned right by 15 | 36 / 7,368 | 26 / 4,916 | 32 / 3,892 |
| Left by 15 | 36 / 7,368 | 26 / 4,916 | 30 / 3,380 |

## MC68000 invariant addresses and comparison flags

For constant field indices, the optimizer can encode the product of two
nonnegative MOVEQ literals as a displacement on the memory operand.
The multiply temporaries and scratch address must be dead after use.
In straight-line counted loops the DBRA target can skip a leading
register MOVEA or displacement LEA when the base and destination remain
unchanged. Duplicate setups disappear. A zero-trip guard still precedes
the setup, and every memory read stays in its original iteration.

A second register CMP or immediate CMPI can reuse the flags from a
previous comparison across local branches. A bounded walk checks all
incoming paths for identical operands and width, preserved operand
registers and unchanged live flags. Reversed register operands qualify
only when equality is the sole flag required. Independent entries,
unresolved paths and backward edges stop the proof.

The following Copper68k measurements cover complete MC68000 functions
in `M68kLoopAndCallTests`. The two loops run 64 iterations, and the
comparison takes the equality path with input 42.

| Fixture | Original bytes | New bytes | Original cycles | New cycles |
| --- | ---: | ---: | ---: | ---: |
| FixedField | 36 | 22 | 7,492 | 1,844 |
| TwoFields | 50 | 28 | 12,612 | 3,380 |
| Compare | 32 | 26 | 84 | 70 |

## MC68000 repeated frame loads

The pass checks up to eight following instructions for a second longword
load from the same nonnegative, even displacement off A7. The stack alias
must be known. An intervening memory access, control transfer, change to A7,
partial or full write to the saved value, independent entry, fixup or
explicit effect blocks reuse. Ordinary indirect guest reads remain intact.
For a different destination, the second load becomes a register move.
For the same destination, it disappears or becomes TST.L when NZVC is live.
The execution tests in `M68kFrameLoadReuseTests` save 2–4 bytes and 12–16
emulated cycles per eliminated read.
