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

The 68000 pass recognizes a zero-based longword counter with a constant
exclusive bound from 1 through 65,536, a signed or unsigned greater-or-equal
exit, a straight-line body, and an increment by one. It loads
the low word with the bound minus one and branches back with `DBRA`. The
body must neither read nor write the counter. If the full counter is live
on exit, the pass restores the original final value once after the loop.
The pass skips live exit flags, additional entry points, stack accesses,
indexed operands and instructions with explicit effects. Supported bodies
include moves, longword addition, subtraction and logical operations, and
immediate long shifts and rotates. Operations that consume an incoming flag,
including ADDX and rotate through extend, stay in the original loop form.

The original control instructions occupy at least 14 bytes with short
branches. Replacement setup costs two or four bytes, DBRA costs four and
restoring the final value costs zero, two or six. No case increases code
size. A zero bound stays in the original loop form because entering the
body with a DBRA counter of $FFFF would run it 65,536 times.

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
