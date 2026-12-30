# SSA Machine-IR Optimization

Private frame initialization uses a backward must analysis over local bytes.
Its fixed point starts at the top: an unrelated, unobserved loop must not pin
entry clearing of a home that is completely overwritten before observation.
An execution path that reads or exposes the old bytes still retains their
initialization. GC homes, exception handlers and dynamic stack allocation keep
their existing conservative handling. The analysis does not remove volatile
effects or change their ordering. CILica inlining makes this distinction visible
when cold work records share a dispatcher with frequently executed packets.

The always-on machine-IR optimizer runs on typed SSA values before physical
register allocation. It is separate from the encoded-instruction peephole
optimizer described in [PeepholeOptimizations.md](PeepholeOptimizations.md).

## Pipeline

The implemented pipeline is:

```text
CIL lowering and local CIL canonicalization
→ raw machine-IR verification
→ condition-flow canonicalization
→ scalar, memory, CFG, and conservative loop optimization
→ build every reachable raw machine function
→ closed-world target discovery, SCC analysis, and transactional scalar inlining
→ whole-program reachability pruning
→ logical-call finalization / ABI boundary
→ arithmetic selection and MC68000 register-pressure scheduling
→ byref, GC-root, register-allocation, and spill verification
→ instruction emission and post-emission peepholes
```

`M68kCompilationRequest` and the public optimization surface are unchanged.
Machine optimization is always enabled.

## IR contracts

Every instruction lowered from a managed method carries an origin containing
the source `CilMethod`, source instruction, and an inline-site chain. Metadata
tokens are therefore resolved in their defining module after cross-method
cloning. The verifier rejects missing or malformed origins for lowered
functions.

Constants use a typed, bit-preserving representation for `int32`, `int64`,
Boolean, null, and 32/64-bit floating bit patterns. Folding is currently limited
to integral, Boolean, and null facts.

CFG edges are typed as normal, exception dispatch, leave-to-finally, or finally
continuation. Catch/finally regions own their try and handler blocks, active
scopes are attached to blocks, and catch values are explicit definitions.
Dominance, liveness, root planning, byref-owner dominance, reachability, and
terminal memory liveness include exceptional edges. Phi inputs remain attached
only to normal incoming edges.

Logical calls record dispatch kind, closed-world target identities, logical
arguments and results, null-check requirements, and source origin. Descriptors
exist only through whole-program optimization and are removed at the ABI
boundary before spill rewriting changes SSA identities.

## Local fixed point

The deterministic scalar fixed point is capped at 16 rounds. Reaching the cap
is recorded in internal statistics and valid IR continues through the backend.
Implemented transformations include:

- explicit constant discovery and integral folding with divide-by-zero and
  signed-overflow preservation;
- copy-chain and trivial-phi elimination with register/GC/byref compatibility;
- commutative canonicalization and algebraic identities;
- constant conditional-branch and switch folding, empty-block threading,
  single-predecessor merging, redundant-branch removal, phi repair, and
  unreachable normal-block cleanup;
- dominator-based GVN for pure, non-throwing expressions;
- generalized dead instruction elimination with memory, volatile, safepoint,
  exception, condition-code, caller-frame, and managed-owner barriers;
- exact local/argument-home load forwarding and overwritten-store removal in
  loop-free functions, plus exact store-to-load forwarding within iterations;
- conservative LICM for pure, non-throwing 32-bit data-register arithmetic in
  call-free loops without fixed-register values. Copies, conversions, address
  values, narrow values, and condition-dependent operations remain in place.

Exact frame homes, argument homes, static fields, library bases, runtime slots,
managed roots, and unknown heap memory have distinct memory-object identities.
Unknown calls, safepoints, volatile operations, throwing operations, and escaped
frame addresses invalidate applicable facts.

## MC68000 reassociation and scheduling

The scalar fixed point combines constant offsets and repeated AND, OR or
XOR masks on a single-use intermediate. For example, `(x + 12345) - 12341`
becomes `x + 4`. Small negative offsets use subtraction so the emitter can
select SUBQ. Add/subtract pairs and repeated XORs with the same operand
cancel. These changes use 32-bit wrapping arithmetic.

Before allocation, the scheduler visits each expression's dependencies
in operand order and emits each shared producer once. It considers runs
of 8–96 instructions with at least seven simultaneously live values that
can use data registers. It keeps an order only when the peak and sum of
live counts both fall and the peak for data-only values does not rise.
Liveness includes values needed after the region and on successor edges.

Both passes stay within straight-line, unchecked 32-bit integer expressions.
Calls, memory accesses, condition-code dependencies, fixed registers and
potentially throwing instructions break a run. Scheduling also skips
functions with exception handlers or dynamic stack allocation.

Complete functions in `M68kThroughputTests` at input 64 on Copper68k's
MC68000 model measured as follows.

| Fixture | Code bytes before → after | Cycles before → after |
| --- | ---: | ---: |
| Offsets | 20 → 10 | 68 → 44 |
| Masks | 22 → 14 | 72 → 52 |
| Cancel | 16 → 12 | 68 → 52 |
| Pressure | 78 → 64 | 252 → 216 |

## MC68000 invariant loads, products and switch tables

After memory promotion and before allocation, a loop with one preheader
can move a stable 32-bit integer read into that preheader. Candidates are
direct frame and argument homes, fields of local structs and ordinary
compiler-owned static fields without triggered type initialization. The
pass checks storage identity and byte ranges, including writes through a
local field address. Updating one field can leave a neighboring field
invariant. Calls, safepoints, volatile operations and unknown writes
prevent the move. An arbitrary pointer or heap read stays inside the loop
so a zero-trip path cannot gain a fault.

The constant multiplier compares its direct shift/add or shift/subtract
sequence with two successive products. A first factor of the form
`2^k ± 1` can leave the partial product in D2 for the second stage to
consume directly into D0. For example, 45 becomes 3 × 15. A short
negative product can use the positive sequence followed by NEG.L.
Checked multiplies are excluded from this selection.

A terminal integer switch with 8–8,192 entries can use a table of
results if every arm returns a literal or supplies the sole return phi.
One unsigned bounds check selects the default for negative and oversized
indices. The table stores bytes when the values fit and the index fits
in a byte, otherwise words when possible. Signed results use EXT.
The output includes aligned data and avoids a code address per case.
An arm with an observable operation keeps normal dispatch.

`M68kSelectionTests` measures complete code images including table data
and entry-to-return cycles on Copper68k's MC68000 model. The loops run
64 iterations. The input and switch selector are 6.

| Fixture | Code bytes before → after | Cycles before → after |
| --- | ---: | ---: |
| Static configuration field | 50 → 50 | 4,980 → 2,822 |
| Local struct with a changing neighboring field | 60 → 58 | 6,812 → 6,056 |
| Multiply by 45 | 20 → 18 | 94 → 80 |
| Multiply by 85 | 20 → 18 | 96 → 84 |
| Multiply by −45 | 30 → 20 | 242 → 86 |
| Byte results | 116 → 40 | 132 → 80 |
| Word results | 128 → 46 | 132 → 84 |

### Local struct field promotion

On all four CPUs the local view pass follows a field address through copies used
by compound assignments such as `state.Total += item`. A 32-bit integer
field in a reference-free local struct can become an exact frame slot
when every derived pointer use is a matching, nonvolatile 32-bit load or
store. Field offsets must be four-byte aligned and within the frame home.
An address passed to a call, written to memory, merged at a control-flow
join or used at another width keeps the struct in memory.

The existing memory SSA pass supplies the initial value and loop-header
phi. This also covers zero-trip loops and two fields updated in sequence.
Compound assignments can appear before, inside and after the loop.
`KernelFixture.Compound` exercises all three positions with wrapping
arithmetic. The `Totals` fixture uses 32 bytes on the 68000, 68040 and
68060 and 36 bytes on the 68020.
The 64-iteration `M68kSelectionTests.Frame` case above fell further from
58 to 26 code bytes and from 6,056 to 2,862 emulated MC68000 cycles.

## Loop forwarding and spill live ranges

On all four CPUs, loop forwarding tracks full-width integer stores to
non-GC local and argument homes. A load can reuse a matching value in
the same block or along a chain of single-successor, single-predecessor
edges dominated by the store. A join or backedge starts with no facts.
Address exposure disqualifies the home throughout the function. Overlapping
writes kill affected facts, and calls, volatile accesses and unknown writes
clear them. Forwarding itself retains the stores.

A separate backward analysis removes an integer store only when every
successor path overwrites the same four bytes before any observation.
It intersects successor facts, beginning with no known overwrites, and
revisits predecessors as facts grow. A cycle without an overwrite cannot
establish one. Overlapping reads invalidate the affected ranges. Calls,
unknown memory effects, volatile operations and safepoints clear the
facts. Address-taken homes, GC slots and exception handlers are excluded.

The spill rewriter splits data-register integers into short register
segments around calls and register pressure peaks. A new definition can
feed the immediately following arithmetic operation after its spill store.
For reloads, a block can keep one scalar in a register across nearby
integer operations when at most five values are live and none needs a
register pair. The next allocation round colors the resulting temporaries.

Before assigning slots, the allocator checks whether a spilled 32-bit
integer can be recomputed at one or two uses in its defining block.
Eligible expressions include unchecked addition and subtraction, AND,
OR, XOR, negation and complement. A constant shift of one to eight bits
is eligible for a single use. All inputs must already be live at each use
and must survive the current spill batch. Phi inputs, fixed registers,
GC references and operations with side effects or explicit condition-code
dependencies stay out of this transformation. The rewriter replaces the
original definition with fresh temporaries at the uses. This avoids the
slot, store and reloads. See `M68kSlotTests` for pressure and safety cases.

## Arithmetic reuse across blocks

After dead code removal, the shared pass looks for an existing 32-bit
add, subtract, multiply, AND, OR or XOR on every incoming path. It treats
coalescible scalar copies and equal integer constants as equivalent during
lookup, preserving the original operands and their register constraints.
One available result replaces the repeated expression directly. If two
single-successor predecessors supply different results for the same
expression, a phi selects the corresponding result at the join.

The search follows at most eight blocks on each incoming path and stops
at calls, memory effects, clobbers, throwing operations and backedges.
It skips exception-handling functions and loop blocks. When just one arm
of a short diamond computes the expression and the join repeats it,
partial redundancy elimination moves one calculation before the branch.
Both arms must lead directly to the join, and the operands must already
be available at the fork. Keeping the condition setup next to the branch
preserves opportunities to emit a bit test.

The following results are code bytes and peak Copper68k cycles over the
inputs in `M68kFlowTests`, before and after the changes.

| Fixture | 68000 | 68020 | 68040 | 68060 |
| --- | --- | --- | --- | --- |
| Pressure | 128/524 → 126/520 | 128/94 → 126/93 | 128/46 → 126/45 | 128/46 → 126/45 |
| Diamond | 32/114 → 30/110 | 32/23 → 30/23 | 32/11 → 30/11 | 32/11 → 30/11 |

The scalar loop fixture already uses registers and stays unchanged.
`FrameSliceForwardingTests` checks exact frame accesses directly in machine IR.

At input 64, the `M68kValueFlowTests` fixture `Repeated` reuses the value
tested by a branch and goes from 30 to 24 code bytes and 110 to 98 emulated
MC68000 cycles. `Join` merges the two arms' sums and goes from 36 to 30
code bytes and 110 to 94 cycles.

## MC68000 array guards and integer ranges

Array and string index checks use one unsigned comparison with the
nonnegative length. A negative index fails that comparison. The null
check still precedes the length read. The allocated emitter can omit a
check for a repeated array and index in a block, a proven constant index
into a known allocation, or a unit-stride loop guarded by the length of
that same array. Reference store type checks remain independent.

The range analyzer recognizes a two-block loop with a strict comparison,
a nonnegative constant start and a positive constant increment or decrement.
For constant limits it computes separate ranges for the header and the
body, including the final update at the header. It rejects possible wraparound.
Unchanged loop inputs retain their original bounds. These loop and array
proofs skip methods with exception handlers.

The arithmetic selector uses these facts to choose word multiplies.
Power-of-two index scales stay eligible for shifts and pointer induction.
For a runtime divisor, the selector requires a nonzero signed or unsigned
word and a quotient that fits the corresponding word for every input.
It checks the divisor nearest zero against both signed dividend endpoints.
This also applies to remainder-only uses, since quotient overflow invalidates
the packed result. A quotient and remainder can share one DIVS.W or DIVU.W.

`M68kRangeSelectionTests` measures full generated code bytes and emulated
MC68000 cycles. The array fixture includes allocation and exception support.
The first two cases run 64 iterations. The arithmetic fixtures use input 64.

| Fixture | Code bytes | Cycles |
|---|---:|---:|
| Array store and load | 1,028 → 846 | 13,192 → 8,328 |
| Loop index times masked scale | 70 → 38 | 14,706 → 5,976 |
| Signed quotient and remainder | 138 → 40 | 418 → 266 |
| Unsigned 17-bit dividend | 92 → 38 | 322 → 252 |
| Negative divisor, remainder first | 146 → 42 | 486 → 274 |

## Path-sensitive branches and register saves

For 32-bit integer tests against constants, the optimizer compares the
possible outcomes along a short chain of single-predecessor blocks. It
checks both sides of each comparison threshold and the signed wrap point.
A known outcome replaces the branch. At a shared test with no phis or
other instructions, only a proven incoming taken edge bypasses the test.
The other predecessors still execute it. Loops and exception handlers
stay outside this analysis.

After allocation, a frameless function can save its entire set of one to
three callee-saved registers at the start of a single work region. The
region must contain all uses of the registers, have no outgoing edges to
unsaved blocks, and leave an early return outside. No additional branch
stubs are allowed. The previous single-register policy remains available
for explicit register ABIs. Stack arguments, GC, exception handling and
parallel copies involving saved registers prevent the group transformation.

`M68kPathTests` measures generated bytes and Copper68k cycles. The guard
row measures the early return. The other rows use the maximum over the
fixture inputs. The guard's work path retains its original cycle count.

| Fixture | 68000 | 68020 | 68040 | 68060 |
| --- | --- | --- | --- | --- |
| Thread | 52/182 → 42/168 | 50/40 → 40/36 | 52/16 → 42/14 | 52/16 → 42/14 |
| Guard | 66/130 → 62/82 | 66/29 → 62/19 | 66/11 → 62/7 | 66/11 → 62/7 |
| Uniform | 52/260 → 34/228 | 52/60 → 34/50 | 52/25 → 34/19 | 52/25 → 34/19 |

## Register preservation, common instructions and self-calls

Freestanding builds without managed memory or exception handling can keep
D1 live across direct calls to a small integer leaf. The leaf may take
one D0 argument and use copies, integer constants, negation and complement.
The allocator reserves D1 in the leaf. The call's clobber set and the
return's live registers communicate the same guarantee to late optimizers.
External calls and indirect dispatch keep their existing contracts.

At a two-way join outside loops, the optimizer can move matching final
integer operations out of both predecessor blocks. A phi selects the
varying input and a single operation consumes it. Binary operations must
share the second operand or use equal single-use literals. Both arms must
lead directly to the join. Throwing instructions, live condition codes
and extra uses of the original results prevent the transformation.

For a freestanding integer helper with one direct self-call returning
its result unchanged, the compiler can separate argument setup from the
loop header. Header phis select initial or updated arguments, including
swaps resolved by parallel copies. This requires register arguments,
no local or argument homes, no existing loops or phis, and no other calls.
The new backedge keeps the original self-jump's size budget by omitting
optional 68020 loop alignment. Ordinary tail calls keep the existing
epilogue and jump path.

`M68kCallFlowTests` compares generated bytes and peak Copper68k cycles.
The recursive fixtures run up to 32 updates. A non-tail control returns
the recursive result plus one and still uses the call stack.

| Fixture | 68000 | 68020 | 68040 | 68060 |
| --- | --- | --- | --- | --- |
| Keep | 42/214 → 36/186 | 42/48 → 36/42 | 42/18 → 36/15 | 42/18 → 36/15 |
| Sink | 40/174 → 38/174 | 40/39 → 38/39 | 40/15 → 38/15 | 40/15 → 38/15 |
| Sum | 50/2292 → 50/1656 | 50/490 → 50/363 | 50/272 → 50/241 | 50/272 → 50/241 |
| Swap | 64/2492 → 64/1620 | 64/570 → 64/383 | 64/344 → 64/250 | 64/344 → 64/250 |

## Loop guards, argument registers and arithmetic factoring

A conditional outside a loop can prove an integer test inside it. The
selected edge must dominate the test, and every copy and phi feeding the
tested value must trace back to the original input, including backedges.
The comparison accounts for signed and unsigned boundaries. No loop body
is duplicated and no input evaluation moves ahead of a zero-trip loop.

Freestanding builds without managed memory or exception handling can swap
D0 and D1 for a private static integer leaf when every direct caller
forwards its two inputs in reverse register order. Caller staging copies,
callee inputs and the internal calling convention change together.
Explicit register assignments, address-taken methods, exported roots,
method aliases and conflicting call sites keep the original convention.

Within one block the optimizer factors a shared multiplier or identical
left shift out of a sum or difference. It also factors a shared AND mask
out of OR and XOR. These rewrites require unchecked 32-bit operations
with single-use intermediate results. They retain the second operation's
register constraints and preserve the order of calls and memory reads.

`M68kFactorTests` records code bytes and peak Copper68k cycles as
`bytes/cycles`. Loop lengths range from zero to 32. Controls cover a
changing loop input, mixed argument orders and different shift counts.

| Fixture | 68000 | 68020 | 68040 | 68060 |
| --- | --- | --- | --- | --- |
| Guard | 66/2444 → 50/1586 | 78/590 → 62/363 | 66/340 → 50/209 | 66/340 → 50/209 |
| Reverse | 42/186 → 30/146 | 42/42 → 30/33 | 42/18 → 30/12 | 42/18 → 30/12 |
| Products | 84/556 → 50/342 | 48/81 → 34/54 | 48/20 → 34/14 | 48/20 → 34/14 |
| Scale | 28/168 → 26/150 | 28/37 → 26/33 | 28/12 → 26/11 | 28/12 → 26/11 |
| Masks | 42/176 → 32/152 | 42/38 → 32/33 | 42/15 → 32/12 | 42/15 → 32/12 |

## Demanded bits, adjacent fields and discarded results

A backward worklist combines the bits observed by all users of an integer,
including phi inputs on loop backedges. Byte and word conversions demand
the low 8 or 16 bits. AND and OR with a constant mask can reduce demand
further. Addition and subtraction require every bit through the highest
observed bit to account for carries and borrows. The optimizer replaces
AND, OR and XOR with copies when all affected bits are unobserved.
Checked arithmetic and unknown consumers conservatively require all bits.

After method selection, two unsigned 16-bit fields in an aligned local
frame slot can use one longword transfer. Constant stores pack the first
word into the high half. Loads must feed a single-use reconstruction
`(high << 16) | low`. The compiler checks the actual layout, frame bounds
and intervening operations. Padding, volatile accesses and unknown
pointer bases prevent merging. This pass runs without managed memory
or exception handling.

For private static helpers returning a 32-bit integer in freestanding
builds, every surviving call must discard the result before the compiler
can remove the return operand. SSA dead-code elimination then removes
unneeded producers while preserving calls, writes and throwing operations.
Exports, address-taken methods, aliases and explicit ABIs are excluded.

`M68kBitsTests` compares generated code bytes and peak Copper68k cycles
as `bytes/cycles`. Controls cover a shared full-width value, padded fields,
a consumed return and callers that both discard and use a helper's result.

| Fixture | 68000 | 68020 | 68040 | 68060 |
| --- | --- | --- | --- | --- |
| Narrow | 42/164 → 26/132 | 42/38 → 26/30 | 42/15 → 26/11 | 42/15 → 26/11 |
| Pack | 46/172 → 38/142 | 46/45 → 38/38 | 46/18 → 38/16 | 46/18 → 38/16 |
| Unpack | 66/240 → 46/196 | 64/62 → 44/45 | 64/29 → 44/20 | 64/29 → 44/20 |
| Discard | 50/232 → 30/150 | 42/60 → 30/34 | 42/15 → 30/10 | 42/15 → 30/10 |

## Guarded loops, pointer alignment and register coalescing

The loop pass moves the guard of a single conditional body to the entry
of a counted loop. It reuses the initial jump and the original test,
without cloning the loop. It accepts a zero start, unit increment and
exclusive upper bound with an invariant flag. For the disabled path it
proves that the loop would terminate and that the sole live result, if any,
retains its initial value. A changing flag or observable final counter
keeps the original loop.

For private static helpers in freestanding code, the compiler follows
copies of local addresses passed by reference. Every direct caller must
supply an even-aligned, reference-free stack slot. The smallest proven
extent bounds a merged access in the callee. This extends adjacent word
field loads and constant stores to qualifying ref parameters. Unknown
origins, indirect targets, exports, aliases and address-taken methods
prevent this inference. The pass makes no alignment assumption for
arbitrary pointers.

After spill-free scalar allocation, a value that flows from D0 through
a phi to the integer return can stay in D0 when a conflicting literal
can move to D1 or the previously assigned register. The allocator checks
interference, fixed registers and existing coalesced copies before
changing either assignment.

`M68kUnswitchTests` checks generated bytes and peak modeled Copper68k
cycles as `bytes/cycles`. Disabled-loop timing is checked separately
for counts of 0, 1, 2, 7 and 32.

| Fixture | 68000 | 68020 | 68040 | 68060 |
| --- | --- | --- | --- | --- |
| Guard | 64/2312 → 62/1914 | 72/579 → 66/387 | 64/308 → 62/245 | 64/308 → 62/245 |
| ReadPair | 58/230 → 42/194 | 58/59 → 42/44 | 58/26 → 42/19 | 58/26 → 42/19 |
| WritePair | 34/138 → 26/122 | 34/32 → 26/27 | 34/13 → 26/11 | 34/13 → 26/11 |
| Select | 46/208 → 38/176 | 46/48 → 38/41 | 46/20 → 38/16 | 46/20 → 38/16 |

## Integer ranges, helper initialization and sparse constants

For private static helpers with register arguments, the compiler takes the
smallest interval covering all known incoming values for each 32-bit integer
parameter. An unknown caller value cancels the fact for that parameter.
It also combines the ranges of all normal integer returns and supplies
the result to direct callers. Comparisons fold only if the entire interval
has one outcome, including at the boundary between negative and nonnegative
values. Exported roots, address-taken methods, explicit register ABIs and
indirect targets are excluded.

The initialization pass tracks up to 64 bytes written through a helper's
first by-reference parameter. It intersects coverage at joins and across
returns. If the helper overwrites a whole reference-free stack local before
any observation, its caller can omit both the entry clear and an explicit
`initobj` in the entry prefix. A partial write, an unproved predecessor,
a read or a nested call in the helper prevents the optimization. Both
interprocedural passes target freestanding builds without managed memory
or exception handling.

Sparse conditional constant propagation revisits executable users when an
SSA value changes from unknown to constant or varying. A phi considers
only executable incoming edges. The analysis tracks integer copies and
ordinary arithmetic and follows proven zero and nonzero branches. For
a repeated entry test, the compiler analyzes its two outcomes separately
and uses a constant only where every reaching analysis agrees. This keeps
the analysis bounded without duplicating generated code.

`M68kRangeFlowTests` checks code bytes and peak modeled Copper68k cycles as
`bytes/cycles`. Controls include mixed caller ranges, a signed range
crossing zero, partial writes on one path, independent conditions and
a loop whose backedge changes a value.

| Fixture | 68000 | 68020 | 68040 | 68060 |
| --- | --- | --- | --- | --- |
| Argument | 50/146 → 32/120 | 50/33 → 32/27 | 50/15 → 32/12 | 50/15 → 32/12 |
| Result | 44/158 → 22/100 | 44/35 → 22/22 | 44/15 → 22/9 | 44/15 → 22/9 |
| Clear | 26/122 → 22/106 | 26/27 → 22/23 | 26/11 → 22/9 | 26/11 → 22/9 |
| Correlated | 42/172 → 34/150 | 42/40 → 34/34 | 42/16 → 34/13 | 42/16 → 34/13 |

## Memory effects, shared constants and paired division

The memory promotion pass uses method summaries and direct call targets
to identify read-only helpers. A repeated 32-bit field load from a local
struct can reuse a value that already lives across the call and past the
second load. Writes, volatile accesses and unresolved calls stop reuse.
Recursive or unproven callees stay conservative.

After a spill-free allocation, the allocator can share a large integer
constant used by arithmetic before a branch and in a single-predecessor
successor. It keeps the trial allocation only if it introduces no spills,
no new saved registers and no increase in unsatisfied copy preferences.

A quotient and remainder can share one division across a single incoming
edge outside loops. This requires identical operands and signedness,
range proof for word division and no intervening calls. The original
division stays in place. Cleanup also removes dead fixed-register operand
copies from pairs within a block. On the 68000, functions with a paired
register divisor keep the previous operand staging to avoid extra moves.

`M68kEffectFlowTests` compares results across 65 input combinations per
case and CPU. The figures show code bytes and peak modeled Copper68k cycles
before and after optimization. Controls cover a mutating helper, repeated
masks within a block and different divisors.

| Fixture | 68000 | 68020 | 68040 | 68060 |
| --- | --- | --- | --- | --- |
| ReadOnly | 72/346 → 68/332 | 70/75 → 66/71 | 70/30 → 66/28 | 70/30 → 66/28 |
| SplitMask | 52/190 → 46/178 | 52/42 → 46/39 | 52/17 → 46/16 | 52/17 → 46/16 |
| Across | 64/482 → 60/342 | 64/92 → 46/76 | 64/22 → 46/18 | 64/22 → 46/18 |
| Signed | 52/490 → 52/338 | 52/99 → 48/82 | 52/20 → 48/19 | 52/20 → 48/19 |
| Direct | 46/282 → 42/278 | 32/62 → 28/60 | 32/14 → 28/10 | 32/14 → 28/10 |

## Field writes, repeated calls and conditional helpers

For single-block helpers with known 32-bit field stores, the memory pass
records the argument number, field offset and size. At a direct call it
maps each store to a frame range and invalidates overlapping loads, even
when different arguments alias. An unknown address clears all candidates.
This covers direct stores and compound assignments through field addresses.

The same pass reuses the result of a repeated call to a deterministic
integer helper. Both calls must use the same register arguments after
tracing copies, and the earlier result must already be live past the second
call. The accepted operations exclude memory reads, exceptions and nested
calls. The device test changes the input between reads to check that both
reads execute.

A private static comparison helper with one call site and two short return
paths can be inlined into a single-block caller. The two paths either
return directly or feed a shared continuation through a phi. The compiler
requires an estimated byte count no larger than the original caller and
callee combined, applies the CPU cost model and verifies the new control
flow before accepting it. Single-use counting excludes roots and counts
address references. The pass honors `NoInlining`.

`M68kEffectFlowTests` records code bytes and peak modeled Copper68k cycles
before and after each change. The different-argument, changing-device and
overlapping-write controls keep their original budgets.

| Fixture | 68000 | 68020 | 68040 | 68060 |
| --- | --- | --- | --- | --- |
| Disjoint | 84/390 → 80/376 | 82/84 → 78/80 | 82/35 → 78/33 | 82/35 → 78/33 |
| Repeat | 32/202 → 24/132 | 32/43 → 24/28 | 32/20 → 24/11 | 32/20 → 24/11 |
| Minimum | 42/198 → 32/162 | 42/45 → 32/37 | 42/18 → 32/14 | 42/18 → 32/14 |
| Limit | 30/112 → 26/102 | 30/27 → 26/24 | 30/10 → 26/9 | 30/10 → 26/9 |

## Joined field stores and loop invariants

Two paths that end in a store to the same four-byte local struct field
can pass the values to a phi and share one address calculation and store
at the join. The pass requires identical frame ranges, a private address
on each path and no intervening access. Volatile stores, loop edges and
exception handlers are excluded.

After a spill-free allocation, a repeated large XOR mask in a two-block
loop can be materialized once in its preheader. The allocator recognizes
split phi edges and tries coloring the extended live range. It rejects
spills, new register saves and extra unsatisfied copy preferences.
A root function that does not save registers can use another free data
register. Mixed XOR/AND uses stay local because keeping the mask alive
can force a move when the AND would otherwise overwrite it.

An invariant one-argument pure integer helper can run once on entry to
a guarded do-loop or a top-tested unsigned loop with a proven positive
initial trip count. A guarded loop splits the incoming edge to preserve
the zero-trip path. The pass requires an unchanged argument on the
backedge, a single arithmetic use and no competing fixed register
constraints. The result remains in D0. In fixed loops, counter setup
stays next to the test so DBRA selection can still recognize it.

`M68kEffectFlowTests` checks code bytes and peak modeled Copper68k cycles.
Controls exercise different fields, mixed masks, high register pressure,
zero iterations and an argument that changes with the loop index.

| Fixture | 68000 | 68020 | 68040 | 68060 |
| --- | --- | --- | --- | --- |
| StoreJoin | 88/384 → 84/384 | 84/84 → 80/84 | 84/32 → 80/32 | 84/32 → 80/32 |
| Twin | 42/2850 → 42/2478 | 46/569 → 44/474 | 42/298 → 42/267 | 42/298 → 42/267 |
| PureLoop | 54/2960 → 52/1032 | 60/609 → 60/205 | 54/333 → 52/115 | 54/333 → 52/115 |
| FixedPure | 38/726 → 34/284 | 42/174 → 38/79 | 38/80 → 34/29 | 38/80 → 34/29 |

## By-value struct arguments, loop stores and repeated guards

The inliner can replace a by-value argument to a private static helper
with scalar field reads at the original stack push. It accepts a single
reference-free local struct of up to 32 bytes, one or two 32-bit field
reads and a small scalar computation. The replacement must fit the
estimated byte budget for argument setup, call and result handling.
The original local initialization and argument evaluation remain ordered.
Other call sites retain the existing ABI.

For a top-tested loop that updates one initialized local field, the
preheader reads the original value and a header phi carries it across
iterations. The exit stores the final value once. A zero-trip loop writes
back the original bits in private frame storage. The pass requires an
exact four-byte match and a single exit with no other predecessors.
It rejects volatile accesses, intervening calls and additional memory
operations in the loop.

A loop guard can imply a later comparison on the same path. The pass
follows up to eight single-predecessor edges through copies and
single-input phis. For constant limits it checks implication at the
signed and unsigned boundary values. For runtime limits it requires the
same operands and an identical or complementary comparison. Merges and
updated indices stop the proof.

`M68kEffectFlowTests` checks code bytes and peak modeled Copper68k cycles
before and after optimization. Controls include a helper that observes
and modifies the field, zero trips and a narrower inner bound that must
remain conditional.

| Fixture | 68000 | 68020 | 68040 | 68060 |
| --- | --- | --- | --- | --- |
| SelectField | 78/390 → 50/232 | 76/78 → 48/48 | 76/29 → 48/19 | 76/29 → 48/19 |
| CombineFields | 88/444 → 62/290 | 86/91 → 60/62 | 86/34 → 60/25 | 86/34 → 60/25 |
| UpdateField | 92/2788 → 90/1668 | 94/558 → 92/340 | 88/286 → 86/192 | 88/286 → 86/192 |
| Bounded | 42/1172 → 34/814 | 50/252 → 40/155 | 42/157 → 34/108 | 42/157 → 34/108 |
| Correlated | 46/2082 → 42/1568 | 58/518 → 50/294 | 46/271 → 42/207 | 46/271 → 42/207 |

## Checked arithmetic, two-address operands and static addresses

Range analysis tracks the extrema of products with word-sized operands
when every possible product fits a signed long. Outside exception regions,
the optimizer removes a signed addition check when both extrema fit.
A checked unsigned product of two unsigned words fits in 32 bits. The
signed multiply helper can become a native multiply for signed words or
for unsigned words whose product cannot exceed `Int32.MaxValue`.
Unknown bounds retain the original checked operation.

The backend recognizes the runtime's signed 32-bit checked multiply by
its signature, instructions, comparison limits and overflow intrinsic.
A direct call keeps its original IL offset. The compiler counts both
explicit calls and calls synthesized for checked multiplication. A
single site can use D0 and D1 directly. Two eligible sites in one short
try can share a handler and omit the multiply routine. On the 68000 a
value live across either product retains the helper boundary so the
software product can use D2 and D3. The range proof for a bounded
product and a following checked addition applies in either form.

Two signed words fit one `MULS.W`. For two unsigned words in a signed
expression, `MULU.W` followed by a sign test detects exactly the products
above `Int32.MaxValue`. Only word consumers can discard both upper halves.
A checked multiply still observes the full inputs when the result is
subsequently narrowed or discarded.

For full-width signed inputs the 68000 multiplies magnitudes, checks
the high partial product and carry, then validates the sign. This also
handles `Int32.MinValue`. The later CPUs use `MULS.L` and test V.
The 68040 and 68060 also select the single-register result form of
[`MULU.L`](https://www.nxp.com/docs/en/reference-manual/M68000PRM.pdf#page=242)
for variable unsigned products. The
[68060 instruction summary](https://www.nxp.com/docs/en/data-sheet/MC68060UM.pdf#page=43)
distinguishes this form from a 64-bit result. The 68000 and 68020
keep a short unsigned loop with early exits for small multipliers.

Exclusive constant operands can use carry checks, rotations or
[`ASL.L`](https://www.nxp.com/docs/en/reference-manual/M68000PRM.pdf#page=126),
which reports a sign change during any step of a shift. Other factors
can use a single unsigned comparison against the range of safe inputs
before a shift/add sequence or partial products. Signed bounds are
biased by the lower limit. The budget for a constant on the left also
covers a zero or one in D1.

`CheckedInt32MultiplicationTests` and `M68kCheckedProductTests` measure
successful and overflowing inputs separately. The following figures
compare the linked `Direct` fixture with revision `1c5815927` in bounded
mode. The last four columns give modeled Copper68k cycles.

| CPU | Bytes before | Bytes after | 7 × 13 before | 7 × 13 after | MinValue × −1 before | MinValue × −1 after |
| --- | ---: | ---: | ---: | ---: | ---: | ---: |
| 68000 | 618 | 92 | 4,142 | 304 | 6,122 | 376 |
| 68020 | 624 | 38 | 1,216 | 53 | 1,543 | 57 |
| 68040 | 618 | 38 | 439 | 12 | 645 | 13 |
| 68060 | 618 | 38 | 439 | 12 | 645 | 13 |

After spill-free coloring, a call result copied from D0 to D1 can remain
in D0 when a following commutative operation can overwrite its dying
right operand. The allocator exchanges D0 and D1 over at most twelve
integer instructions, checking liveness, fixed assignments, forbidden
registers and interference. Interior register equalities are preserved,
and the exchange cannot introduce a callee-saved register.

The emitter can reuse a linked static address already in the requested
address register on a conditional edge. This requires a single predecessor,
the same linked label, no intervening edge copies and no alternate entry.
Only the address is reused. Field loads and stores still execute.

`M68kOperandCostTests` checks 64 input pairs on each target, including
signed overflow boundaries. Each optimized example also requires zero
spills and zero bytes of register saves. The table shows code bytes and
peak modeled Copper68k cycles. Checked fixtures use the application profile
with full exceptions. Their size savings include runtime code that becomes
unreachable when the last overflow check disappears. A program with other
throwing operations may still need that code.

| Fixture | 68000 | 68020 | 68040 | 68060 |
| --- | --- | --- | --- | --- |
| SafeAdd | 520/162 → 30/148 | 520/37 → 30/33 | 520/13 → 30/11 | 520/13 → 30/11 |
| Scale | 680/4050 → 22/134 | 680/1196 → 22/43 | 680/434 → 22/10 | 680/434 → 22/10 |
| UnsignedProduct | 536/1272 → 24/194 | 536/300 → 24/51 | 536/155 → 24/10 | 536/155 → 24/10 |
| KeepLeft | 30/152 → 26/144 | 30/32 → 26/30 | 30/13 → 26/11 | 30/13 → 26/11 |
| Base | 62/222 → 56/210 | 62/49 → 56/46 | 62/17 → 56/16 | 62/17 → 56/16 |

## Variable division, masked shifts and private stack buffers

A quotient and remainder can share one divide when both operands have
the same value numbers. Within a basic block the comparison includes
pure integer casts, masks, shifts and arithmetic. It distinguishes widths,
signedness, operand versions and immediate counts. The first division
retains its position and divide-by-zero check. The second result has a
physical register constraint visible to the allocator.

On the 68000, word operands can select `DIVS.W` or `DIVU.W` with a
zero check when required. For two signed words, the overflow path
recovers the 32-bit quotient of −32,768 divided by −1. A full unsigned
dividend can use two word divisions when its high word would overflow
a single quotient. The 68020 also uses bounded word forms where the
conversion cost is small. A native long division that only needs the
quotient uses equal register fields to discard the remainder
([Motorola programmer’s reference](https://www.nxp.com/docs/en/reference-manual/M68000PRM.pdf#page=199)).
The allocator can then keep other values in D2 in an isolated leaf.
On the 68040 and 68060 it retains the conservative assignment when
several values span the divide and changing the save sequence could
increase modeled cycles.

The shift emitter absorbs a single-use CIL count mask. It omits the
mask when the count is already in range. Otherwise only the low word
of a register count needs masking. A small mask can supply the zero
upper bits of a later byte or word conversion. Packed-bit loops accept
both the masked and range-proven forms. Unary negation and unsigned
complement respect CIL integer promotion, including narrow inputs at
their signed limits.

For a fixed private stack buffer, initialization tracks bytes covered by
stores at known offsets. A longword clear disappears only when all four
bytes will be written before an observation. Partial coverage, dynamic
offsets and reads preserve any required clears. The scan stops at
unknown calls and volatile operations. Reuse of the buffer address also
requires the original address register to remain intact. Independently,
a shared unwind table can direct methods with no saved registers to the
last `RTS` of an existing restore routine.

The comparisons below use bounded mode against revision `b498c0ab0`.
`SignedPair` adds a signed-word quotient and remainder with a local
zero-divisor handler. Its 68000 allocation drops from 24 to 4 saved
bytes and eliminates one spill. `Whole` overwrites and then reads all
five longwords of a private buffer. Cycle counts come from Copper68k.
Each test checks its target's code size and cycles independently.

| CPU | SignedPair bytes | Cycles for 7 and 13 | Cycles for 0 and 0 | Whole bytes | Whole cycles |
| --- | ---: | ---: | ---: | ---: | ---: |
| 68000 | 636 → 456 | 850 → 336 | 972 → 802 | 146 → 108 | 546 → 430 |
| 68020 | 504 → 430 | 157 → 77 | 204 → 181 | 132 → 96 | 177 → 151 |
| 68040 | 502 → 430 | 34 → 16 | 78 → 70 | 132 → 96 | 40 → 32 |
| 68060 | 502 → 430 | 34 → 16 | 78 → 70 | 132 → 96 | 40 → 32 |

## Bounded division, packed integers and terminal counters

For a 32-bit quotient `q = x / y`, both `x - q * y` and `x - y * q`
can use the remainder of the original divide. The proof checks the
operand versions, signedness and uses of the product. Evaluation of the
operands and the first fault stay in place. A preceding successful divide in the block
by the same value proves that a later divisor is nonzero. When the divisor
is strictly larger in magnitude than the dividend, the quotient is zero
and the remainder is the dividend. Input loads, calls and possible faults
still execute.

On the 68000, a range proof on the high word can select a single
`DIVU.W`. This also works when a decimal conversion carries the preceding
remainder into the next limb. On later CPUs, an isolated register divisor
can double as the remainder destination. The assembly listing uses
`DIVSL.L` or `DIVUL.L` for the two-result form with a 32-bit dividend
([Motorola programmer’s reference](https://www.nxp.com/docs/en/reference-manual/M68000PRM.pdf#page=196)).
The allocator compares candidates against the original allocation and
rejects additional callee saves, spills, reloads or spill-frame growth.

An unsigned divisor of the form `1u << k` cannot be zero. The quotient
and remainder partition the high and low bits of the dividend. The
68000 uses shifts and masks. The 68020, 68040 and 68060 can use register
bit fields with a dynamic width. A width field of zero represents 32
bits, including when the masked shift count is zero
([Motorola bit-field reference](https://www.nxp.com/docs/en/reference-manual/M68000PRM.pdf#page=140)).
The backend tracks both register inputs, including the width register.
For packed arithmetic, known low bits survive narrowing. Consecutive
AND masks retain their intersection in either order. The peephole pass
checks live flags before folding a register transfer or a partial write.

When only the counter or its previous value survives a loop, the
optimizer proves termination and checks that the last step cannot wrap.
It keeps the empty-loop result separate. Calls, observable stores and
possible faults prevent removal. An isolated comparison with zero can
use a test without allocating the zero literal. Compound comparisons
and loop guards retain their specialized lowering. A near tail jump can
use a short branch when its target and layout are stable. On the 68040
and 68060 a pair of unconditional frame saves uses `MOVEM`, with the
same register order used for exception restoration.

The table compares bounded output with revision `4c08e4ad5`. Each cell
contains code bytes and Copper68k cycles for inputs 7 and 13, before
and after optimization. `RecoveredPair` combines the quotient and the
reconstructed remainder. `DynamicPair` uses a variable power of two.
`DecimalPair` divides four consecutive 16-bit limbs by 10,000. `DeadSum`
returns the original argument after an unused accumulation.

| CPU | RecoveredPair | DynamicPair | DecimalPair | DeadSum |
| --- | ---: | ---: | ---: | ---: |
| 68000 | 512 / 620 → 474 / 414 | 508 / 524 → 38 / 190 | 344 / 1,852 → 164 / 1,038 | 60 / 862 → 12 / 52 |
| 68020 | 444 / 102 → 392 / 64 | 436 / 77 → 36 / 34 | 218 / 382 → 138 / 272 | 58 / 186 → 12 / 11 |
| 68040 | 448 / 21 → 392 / 11 | 436 / 20 → 36 / 14 | 218 / 71 → 130 / 47 | 58 / 111 → 12 / 4 |
| 68060 | 448 / 21 → 392 / 11 | 436 / 20 → 36 / 14 | 218 / 71 → 130 / 47 | 58 / 111 → 12 / 4 |

For `DecimalPair` on the 68000, the four spills and five reloads disappear
and the saved-register area shrinks from 24 to 16 bytes. The regression
tests keep separate code-size and cycle limits for each CPU, including
the zero-divisor and signed boundary cases.

## Private locals in protected code and guarded register copies

A single-assignment 32-bit integer local confined to a protected region
with a discard frame can stay in a virtual register. Each load must lead
back to the store through unique normal predecessors inside the region.
A loop, a join along that path, a handler read, a volatile access or an
escaped address keeps the home in memory. Copies from byte and word
values retain the source signedness. The allocator checks the candidate
against the same branch and division choices with the homes intact, then
against the original function. More spills, reloads, spill space or
callee saves disqualify a candidate. The same check applies when choosing
between widening a narrow value in place and using a fresh register.

The final passes forward a saved register across a guard only when the
reload has a unique incoming edge and the saved value is still available.
They preserve live flags, pinned addresses and observable upper words.
An unsigned array index comparison also rejects negative indices because
array lengths fit in a nonnegative signed 32-bit integer. The null check
and the exceptional transfer remain in place. On the 68020, eligible
padding before a loop test moves out of the repeated path. The layout
pass updates symbolic return addresses and preserves fixed addends.

Each pair below gives **code bytes / modeled cycles** before and after the
changes from `5c4fcd912`. The scalar fixtures use inputs `(7, 13)`.
`ConsoleIO` uses the benchmark input path. Its EOF path has a separate
budget on every CPU.

| CPU | ProtectedCall | ProtectedWord | GuardedStackArguments | ConsoleIO |
| --- | ---: | ---: | ---: | ---: |
| 68000 | 66 / 256 → 26 / 128 | 64 / 214 → 34 / 104 | 114 / 462 → 92 / 394 | 4,612 / 29,224 → 4,580 / 26,622 |
| 68020 | 72 / 60 → 26 / 28 | 70 / 52 → 36 / 25 | 120 / 102 → 92 / 86 | 4,720 / 7,034 → 4,644 / 6,069 |
| 68040 | 72 / 25 → 26 / 12 | 70 / 22 → 36 / 11 | 120 / 41 → 92 / 34 | 4,636 / 2,838 → 4,564 / 2,216 |
| 68060 | 72 / 25 → 26 / 12 | 70 / 22 → 36 / 11 | 120 / 41 → 92 / 34 | 4,636 / 2,838 → 4,564 / 2,216 |

## Repeated length checks, counted chunks and register tests

A successful checked dereference proves that the same reference is
non-null through full-width copies. A second length read can reuse the
first across scalar copies and a private guard. Keep the first fault and
compare allocations with and without reuse. A temporary copy needs no
separate GC root when an identical reference covers it at every safepoint.
A known nonthrowing length read needs no temporary publication. Its
paired clear can disappear only when all incoming paths left the slot
empty. Spill roots and managed by-reference owners stay separate.

For a counted chunk, prove that the index starts nonnegative and advances
by one with the trip counter. The strict signed limit must be the same
buffer's remaining length, optionally capped by a signed minimum. A
different buffer, skipped step, larger cap on the wrong branch or
exception region retains the check. The tests execute valid accesses and
faulting paths with peephole optimization disabled, bounded and at a
fixed point.

Late register rewrites share small masks, fold updated indices into
displacements and preserve full-width index reads, implicit return
values and live flags. On the 68000, doubling can replace a one-bit left
shift when the flags agree. An address comparison with zero can use a
dead caller-scratch data register on that CPU. The later targets can
test the address register directly with `TST.L` as described in the
[Motorola programmer’s reference](https://www.nxp.com/docs/en/reference-manual/M68000PRM.pdf#page=297).

Each pair gives **code bytes / modeled cycles** from `ebba83b2f` to this
revision. The two check fixtures use fixed-point optimization.
`ConsoleIO` has independent limits for the input and EOF paths. All three
images retain their previous saved-register counts with no spills or
reloads. Each target runs on its own CPU model.

| CPU | CheckAliases | CheckChunks | ConsoleIO input | ConsoleIO EOF |
| --- | ---: | ---: | ---: | ---: |
| 68000 | 2,350 / 14,734 → 2,238 / 13,784 | 3,676 / 28,778 → 3,020 / 23,022 | 4,580 / 26,622 → 4,316 / 20,192 | 4,580 / 14,600 → 4,316 / 10,162 |
| 68020 | 2,342 / 3,555 → 2,230 / 3,356 | 3,764 / 7,008 → 3,108 / 5,655 | 4,644 / 6,069 → 4,376 / 4,569 | 4,644 / 3,314 → 4,376 / 2,275 |
| 68040 | 2,338 / 1,352 → 2,226 / 1,287 | 3,666 / 2,683 → 3,004 / 2,215 | 4,564 / 2,216 → 4,304 / 1,586 | 4,564 / 1,251 → 4,304 / 814 |
| 68060 | 2,338 / 1,352 → 2,226 / 1,287 | 3,666 / 2,683 → 3,004 / 2,215 | 4,564 / 2,216 → 4,304 / 1,586 | 4,564 / 1,251 → 4,304 / 814 |

## Induction across calls, division under pressure and packed output

A private loop can keep its base and counter across an internal call
when both the register ABI and the callee instructions prove they
survive. The backend checks the incoming edges, frame accesses, live
flags and final counter use. It can advance an address by a constant
stride, use a spare saved register for an inner `DBRA`, or start an
affine word result once and increment it at the store. Every alias of
a helper must permit inlining before the last rewrite can remove a
call. Stack observations, extra entries and unknown calls block the
corresponding rewrites.

The allocator can release unused scratch registers for an isolated
integer division with values live across it and a call in the same
function. It compares both clobber masks using the same instruction
selection and rejects an increase in saved registers, spills, reloads
or frame size. The tests exercise both bounded and fixed-point
optimization with three and five values under pressure. Late rewrites
also keep the original widths of memory accesses in packed output,
preserve live condition codes and leave the native RAM update option
in control of memory read-modify-write instructions.

The 68000 can continue a second shift from the first result, avoiding
repeated steps without adding a word. The 68020, 68040 and 68060
can replace a complete unsigned decimal quotient estimate and its
correction with the 32-bit dividend form of `DIVUL.L`. The match
requires the exact quotient and remainder calculation, its correction
and dead scratch registers and flags. This form returns a 32-bit remainder and quotient, as listed
in the [MC68060 instruction summary](https://www.nxp.com/docs/en/data-sheet/MC68060UM.pdf#page=41).
The loop can put the first dividend in the quotient register and start
each subsequent iteration there directly.

The following measurements compare `2cef60110` with this revision.
Each pair gives **HUNK code bytes / modeled cycles**. The first two
columns measure separate routines in the same CopperBars image. The
tests check all 36 WAIT positions, the vertical wrap, neighboring data
and saved registers. FileStats uses the six-byte report input. Its
68000 allocation drops from three spills and three reloads to zero.

| CPU | UpdateCopperWaits | BuildCopperList | FileStats | 32-bit integer output | 64-bit integer output |
| --- | ---: | ---: | ---: | ---: | ---: |
| 68000 | 1,154 / 7,370 → 1,016 / 1,832 | 1,154 / 34,160 → 1,016 / 24,296 | 888 / 3,284 → 848 / 3,182 | 3,178 / 23,290 → 3,144 / 20,442 | 3,904 / 59,564 → 3,846 / 51,794 |
| 68020 | 1,182 / 1,615 → 1,048 / 505 | 1,182 / 7,822 → 1,048 / 5,901 | 822 / 774 → 800 / 761 | 3,236 / 5,673 → 3,144 / 4,339 | 3,942 / 14,318 → 3,886 / 11,822 |
| 68040 | 1,184 / 847 → 1,034 / 207 | 1,184 / 3,554 → 1,034 / 2,189 | 818 / 332 → 798 / 323 | 3,150 / 1,995 → 3,068 / 1,253 | 3,884 / 4,821 → 3,826 / 4,109 |
| 68060 | 1,182 / 887 → 1,034 / 207 | 1,182 / 3,554 → 1,034 / 2,189 | 818 / 332 → 798 / 323 | 3,150 / 1,995 → 3,068 / 1,253 | 3,884 / 4,821 → 3,826 / 4,109 |

## Frame arguments, stack addresses and character conversion

A private buffer filled from consecutive longword arguments can take its
first fields directly from D0/D1/A0/A1 with MOVEM. Stack arguments follow
the final save area, and a byte-sized Boolean comes from the low byte of
its slot. The compiler tracks copies through the allocated block, checks
every field and the final pointer, length and flag, and recomputes the
save set before emitting unwind information. This requires fewer saves
and a spill-free frame. A read before the call, a narrow write, reordered
fields, a volatile operation or a GC root keeps the original preparation.

For other frames, consecutive longword stores can advance a register to
the address required by a later LEA. The original access widths, order and
flags are preserved. A private aggregate initialized after a call can omit
its entry clear only for bytes overwritten on all paths before observation.
The DOS example keeps four bytes of trailing padding. Its execution test
starts with a dirty stack and covers directory traversal, library failure
and lock failure.

PEA records a four-byte push, including when a literal address has a
relocation. A frame address held through balanced pushes and annotated
calls can replace a second SP calculation if both the alias and the
reaching LEA agree and X, V and C are dead. Unreferenced block markers
on a fallthrough allow stack forwarding. A named entry, return address
or pointer into the replacement prevents it.

Character conversion can put the sample before its fallback and shared
store. The original entry still checks for zero iterations. A 68020
selector can use a word displacement to keep the latch aligned. In the
optional shared exception restore, only a two-register scalar save needs
backward traversal. Comparing its byte count in place reduces the helper
from 52 to 48 bytes. The budgets cover all twelve register counts and
both initial X states.

Each cell gives Hunk code bytes / modeled cycles before and after the
changes. ConsoleIO uses the input path. EOF has an independent limit.
The console program saves 20 fewer bytes of registers and the 64-bit
formatter saves 28 fewer on every target. The tests also cap spill
stores, reloads and spill-frame bytes.

| CPU | ConsoleIO | DOS traversal | 32-bit integer output | 64-bit integer output |
| --- | ---: | ---: | ---: | ---: |
| 68000 | 4,284 / 20,080 → 4,240 / 19,424 | 562 / 3,788 → 534 / 2,792 | 3,144 / 20,442 → 3,090 / 19,794 | 3,846 / 51,794 → 3,738 / 50,842 |
| 68020 | 4,284 / 4,512 → 4,228 / 4,322 | 794 / 1,011 → 538 / 752 | 3,144 / 4,339 → 3,076 / 4,184 | 3,886 / 11,822 → 3,776 / 11,597 |
| 68040 | 4,220 / 1,555 → 4,180 / 1,481 | 792 / 293 → 534 / 228 | 3,068 / 1,253 → 3,016 / 1,216 | 3,826 / 4,109 → 3,718 / 4,048 |
| 68060 | 4,220 / 1,555 → 4,180 / 1,481 | 792 / 293 → 534 / 228 | 3,068 / 1,253 → 3,016 / 1,216 | 3,826 / 4,109 → 3,718 / 4,048 |

## Fixed frame buffers, indexed stores and bounded arithmetic

A loop can use SP in place of a saved register that carries the address
of the first byte of a fixed local frame. The allocator checks every phi
input and copy back to its local address, then recomputes preservation
before emitting the frame and unwind information. Dynamic allocations,
outgoing stack arguments, exception handlers, GC homes and unresolved
parallel moves block this substitution.

After allocation, the optimizer follows a temporary address register
through local branches and loop backedges. If every definition copies SP
and every use stores into the same stationary buffer, the stores can
address SP directly. A register adjustment to SP invalidates the alias
even when the old address still lives in a register. The word and long
forms of self-subtraction on an address register have distinct input
dependencies.

A narrow conversion can use the updated array index with a compensating
displacement when the selected value reaches only a narrow store. On
the 68020 a padding word can move behind an unconditional branch if
each local selector moves with its target. The aligned loop test stays
at its original address. The three-write test clobbers scratch registers
at each native call and checks the exact byte stream.

An equality chain can subtract successive differences of one to eight
when the operand dies on each matching exit and only equality matters.
For unsigned word products, both operand bounds must hold on every
incoming edge before the compiler removes a mask. A redundant byte or
word extension can use a long copy only when the sign flag is either
dead or unchanged.

The table reports Hunk code bytes / modeled cycles. ConsoleIO measures
input. CopperBars measures list construction. Its frame-update budgets
remain 1,832 / 505 / 207 / 207 cycles in CPU order. Both console tests
save four fewer register bytes per target and keep zero spills.

| CPU | ConsoleIO | Three native writes | CopperBars |
| --- | ---: | ---: | ---: |
| 68000 | 4,240 / 19,424 → 4,228 / 19,296 | 1,824 / 6,516 → 1,812 / 6,460 | 1,016 / 24,296 → 998 / 23,960 |
| 68020 | 4,228 / 4,322 → 4,212 / 4,216 | 1,840 / 1,534 → 1,820 / 1,381 | 1,048 / 5,901 → 1,032 / 5,797 |
| 68040 | 4,180 / 1,481 → 4,172 / 1,470 | 1,818 / 554 → 1,812 / 547 | 1,034 / 2,189 → 1,008 / 2,173 |
| 68060 | 4,180 / 1,481 → 4,172 / 1,470 | 1,818 / 554 → 1,812 / 547 | 1,034 / 2,189 → 1,008 / 2,173 |

## Repeated stack arguments and aligned loop setup

When a native argument vector repeats one tag, the backend can load it
once into an unused caller-clobbered register. It checks the entire run
for alternate entries, explicit instruction effects, alignment and live
values. On the 68000, 68040 and 68060, an ordered value and tag can share
one predecrement MOVEM. The tag must be in the lower register. The 68020
uses separate pushes for a pair because this takes the same space and
fewer modeled cycles. If D0 carries a value, a free A0 or A1 can hold
the tag. Neither strategy changes the stack layout or final flags.

The 68020 can shorten two instructions together before a longword-aligned
loop. It pairs an absolute read with a second short read, a redundant
register copy or a nearby loop guard. A short branch must still reach
its target after any pending padding. The paired change saves four bytes
and preserves the loop alignment. Across 42 compiled loops this removed
168 bytes and 93 modeled cycles.

Each cell gives code bytes and modeled cycles before and after the
change. The three-tag case includes setup and return. The application
tests check the native argument vectors and independently limit register
saves, spills, reloads and spill-frame bytes.

| CPU | Three tags | MUISunflower | MUITaskList |
| --- | ---: | ---: | ---: |
| 68000 | 32 / 124 → 26 / 112 | 862 / 2,802 → 860 / 2,798 | 2,000 / 3,782 → 1,996 / 3,770 |
| 68020 | 32 / 25 → 26 / 22 | 846 / 619 → 836 / 601 | 1,980 / 815 → 1,972 / 808 |
| 68040 | 32 / 10 → 26 / 8 | 846 / 202 → 844 / 202 | 1,984 / 264 → 1,976 / 262 |
| 68060 | 32 / 10 → 26 / 8 | 846 / 202 → 844 / 202 | 1,984 / 264 → 1,976 / 262 |

## PC-relative HUNK loads

The linker can turn a local immediate MOVEA into LEA and use a signed
PC-relative displacement for longword reads from initialized storage.
Each form saves two code bytes and a relocation. An Amiga library call
still reads its base from memory every time, including after callbacks
that change the slot.

This selection runs for optimized application and freestanding HUNKs.
An explicit size policy can disable the respective address option.
The default selection leaves resident images and the external collector
ABI unchanged. The linker checks the decoded instruction boundary,
labels, address addends, overrides, and final displacement. Separate BSS
and imported addresses keep their relocations. For an aligned 68020
loop, two loads in one alignment region can shorten together. A single
load may consume existing padding, but cannot add an executed NOP.

A frequently read compiler-owned platform slot can use four initialized
bytes when two short reads cover that cost. The compiler reserves space
for intervening alignment and checks the original reads before placing
the slot. The tests execute relocated images at two bases and change a
library slot both through a callback and with an explicit store.

The first three columns of measurements sum ConsoleIO, CopperBars, DOS,
FileStats, IFFInspect, MUISunflower, MUITaskList, Polymorphism and
StopwatchBenchmark. The last column measures the initial MUITaskList
tag-vector path. Register saves, spills, reloads and spill frames held
steady in all 36 builds.

| CPU | Linked code bytes | Image bytes | Relocations | MUITaskList modeled cycles |
| --- | ---: | ---: | ---: | ---: |
| 68000 | 21,710 → 21,298 | 25,984 → 24,628 | 950 → 743 | 3,770 → 3,618 |
| 68020 | 21,770 → 21,372 | 26,036 → 24,724 | 949 → 748 | 808 → 770 |
| 68040 | 21,448 → 21,036 | 25,720 → 24,372 | 950 → 743 | 262 → 262 |
| 68060 | 21,448 → 21,036 | 25,720 → 24,372 | 950 → 743 | 262 → 262 |

## Keeping packed words in registers

A packed byte shift can load the same longword twice, once for its
incoming byte and once to shift the rest. The compiler traces each ref
or out argument to an ordinary reference-free stack local at every
direct call. A wrapper can forward that proof from its callers, including
an incoming argument passed straight on the stack. A repeated argument,
an unknown address, an external entry or an unresolved cycle prevents
the optimization. The independent field-alignment check still tracks the
minimum known extent of each argument separately.

The emitter identifies adjacent nonvolatile stores and reloads through
different proven parameters. The late optimizer checks the instruction
boundaries and address registers after displacement folding. It alternates
the existing data registers across a pair of shifts or feeds a final
incoming byte directly into a retained word. All stores stay in order.
An alternate entry, a live scratch register or an observable change in
flags prevents the rewrite.

The four-word test saves six bytes on each CPU. Seven iterations save
252 modeled cycles on the 68000, 63 on the 68020 and 21 on the 68040
and 68060. The 64-bit console output test saves 16 bytes and 2160,
540, 180 and 180 modeled cycles respectively. The tests cap code size,
modeled cycles and saved bytes per CPU and require zero spills.

## Wide integer arithmetic and fixed-point shifts

Before allocation, the compiler follows a single-use tree from a
truncating conversion back through unchecked arithmetic. A sum, product,
left shift or bitwise operation observed only through its low 32 bits
can be computed modulo 2^32. Wide inputs still come from the original
loads. Checked arithmetic, exception boundaries, byref owners and
observable memory operations keep their semantics. A variable wide shift
retains six count bits even when its result fits in one register.

For full products, the compiler tracks how each operand was extended.
A pair of word-sized operands can use a word multiply. For a signed
word times an unsigned word it biases the unsigned operand and adds
back the correction. A signed digit expansion for a constant must fit
in the 24 bytes occupied by the general multiplication loop and its
setup. Power-of-two products use shifts. Repeated products can share
a pair that is still live in the same basic block.

The 68020 and 68040 can use a long multiply with distinct high and low
result registers. For two unrestricted 64-bit inputs, the low product
needs both halves and each cross term contributes only its low half.
The 68000 and 68060 can use a 32-step loop for widened longwords, correcting
the high half for signed inputs. The 68060 would trap on the two-register
multiply. See the [M68000 family programmer's reference](https://www.nxp.com/docs/en/reference-manual/M68000PRM.pdf#page=241)
and the [MC68060 exception description](https://www.nxp.com/docs/en/data-sheet/MC68060UM.pdf#page=240).

When a shift selects a 32-bit window, the code generator can read the
upper register directly or combine the two halves. An aligned 16-bit
window needs a word transfer and a swap. A variable right shift can omit
the unused upper result while keeping the zero and small count paths.

Repeated products also share equivalent byte and word conversions when
both the narrow conversion and the subsequent extension agree. To combine
the high and low halves of one value, the compiler can apply a logical
operation, add or subtract directly on the two registers. The upper half
of a word product with two unsigned operands is zero. This also makes a
logical shift of the low register sufficient for many scaled results.

On the 68000 and 68060 a word times a longword can use two unsigned word
multiplies. The first forms the upper partial product. A negative word
operand requires subtracting the longword from that partial product.
A negative longword requires subtracting the word from the upper 16 bits
of the partial product. The second multiply supplies the low product.
ADD and ADDX combine them, keeping the carry into the upper word. The
result fits in 48 bits. The allocator checks the cost of releasing the
unused scratch registers, including the case of two competing products.

For shifts by 7 or 15, one doubling retains the boundary bit in X.
A byte or word transfer followed by a rotation or a swap places the
window, then ADDX restores that bit. For shifts by 9 or 17 a shift and
a rotation through X can precede the transfer. The 68020 can select a
bit field for a suitable constant window. A sign fill on the 68000 can
double the register and subtract it from itself with extend. This form
requires a dead zero flag if it replaces a shift after instruction selection.

Late simplification removes operations on known zero bits when their
flags are dead. A subsequent mask can overwrite all the bits changed
by an earlier logical operation. A byte or word literal can also feed a
same-width immediate operation if its temporary register dies there.
The tests compare each target with the original code for live flags
and partial writes. They budget the code and the sum of peak modeled
cycles over all 64 effective shift counts independently on each target.

Allocation is compared with the original function for spills, reloads,
frame bytes and saved registers. The wide arithmetic tests compare
execution with the CLR and limit bytes and modeled cycles separately
for each CPU, including the code and saved registers of called helpers.

## Mask composition and shift counts

The integer optimizer composes constant AND, OR and XOR operations by evaluating each output bit with its input clear and set. It can replace the pair when one mask or a literal matches both results. Across `conv.u1` or `conv.u2` it keeps the unsigned conversion, accounts for its zero-filled bits and checks that the intermediate and literals are private. It leaves signed and checked conversions in place.

A zero-extended input can keep a signed `MOVEQ` mask for AND when its high bits have no effect. This also keeps the literal short with peephole optimization disabled. In bounded mode, a longword read at zero displacement through a dead address register can use a sign-extended absolute short address in one rewrite. A following `MOVEQ` can supply a combined mask directly. Both changes leave room for later instructions within the eight-rewrite limit. Live bases, independent entries and relocations prevent the direct load.

Outside loops, a combined AND can use a shared longword if the copy preserved every bit the mask needs. Changing a loop constant before allocation can require another saved register. The late pass uses the existing destination and checks each mask register on every path, including loop back edges. An unknown entry, a conflicting definition or a search beyond 32 instructions stops the proof. If only the second mask is known, the first operation stays in place.

Complementary XOR masks can become a byte or word `NOT` before zero extension. For example, `(byte)(a ^ -16) ^ 15` becomes `(byte)~a`. The pass keeps the original operands if bounded cleanup could leave a long literal behind or a 68020 loop could trade a hoisted `MOVEQ` for a slower alignment `NOP`.

When a byte or word is copied into a temporary, `MOVEQ` can initialize its high bits before the copy. A final `NOT.L` then produces the complemented value and sets the flags without a separate `ANDI.L`. The pass leaves known inputs available for constant folding. It can remove a mask loaded between the copy and the operation if the register is dead afterwards and control cannot enter the sequence.

When the final XOR supplies other high bits, the pass can copy their complement from a register or load it as an immediate. A byte or word move overwrites the low part of the destination before `NOT.L`. Only a word move can take the low bits directly from an address register.

A word immediate proves the first mask if the conversion discards every unknown bit. The pass also follows copies of a shared longword and its complement, and checks masks formed by `SWAP`, `ADDQ.W` or `SUBQ.W` after `MOVEQ`. These folds require agreement on every incoming path and preserve live flags.

In bounded mode, the optimizer coalesces the next copy of the input before spending rewrites on dead mask loads. It can remove both transfers around a commutative update together when both temporaries are dead. For addition, the copy back stays if carry or overflow is live.

The pass preserves high bits set by OR and XOR. For example, `(byte)(a & 15) | -16` reduces to `a | -16`. It recognizes a literal built with `MOVEQ` and `NOT` only when control cannot enter between them. A combined AND can use a third register if its value is already live after the sequence. Before replacing a mask, the pass checks whether another pass could remove the conversion or replace its immediate with an existing register. On the 68000 it also leaves room for a cheaper word operation. A byte or word update preserves the higher bits of a register. When those bits make a later mask redundant, `TST` can still supply live condition codes.

After allocation the same reasoning applies to direct immediates and constants loaded with `MOVEQ`. The operand order can change when a commutative long operation uses the literal register as its destination. A byte or word write must preserve the untouched lanes of its destination. The pass drops a temporary only when it has no later reader and checks X, C and V before combining modular additions or subtractions.

The shift pass uses the low six bits of a register count. Rotations through X have a period one bit longer than ordinary rotations. Reversing an ordinary rotation requires dead carry. Two narrow doublings remain separate on the 68000 when two adds beat one shift. The 68020 can still use a field extract, and the 68040 and 68060 retain single-instruction masks where a shorter sequence would cost another modeled cycle. A separate entry into an instruction sequence or an intervening alignment request blocks fusion.

`M68kLoadedCopyTests.StagedOperands` checks the encoding, memory accesses, live registers, live condition codes and modeled costs. `M68kMaskedArithmeticTests` checks 56 C# functions in fixed-point mode, 39 in bounded mode and two with peepholes disabled. The table totals code bytes, peak modeled cycles and allocator-reported saved bytes for the 56 fixed-point functions. Each cell compares the same fixtures built with the compiler at `6506cac97` and with the mask and shift optimizations. The tests enforce each limit per function and CPU. The sample needs no spills, reloads or spill frames.

| CPU | Code bytes | Peak cycles summed | Saved bytes |
| --- | ---: | ---: | ---: |
| 68000 | 2,650 → 2,140 | 20,902 → 17,548 | 568 → 548 |
| 68020 | 2,730 → 2,230 | 4,357 → 3,700 | 568 → 548 |
| 68040 | 2,680 → 2,160 | 2,363 → 1,986 | 568 → 548 |
| 68060 | 2,680 → 2,160 | 2,363 → 1,986 | 568 → 548 |

## Stack arguments, frame stores and aligned branches

The allocator can pass an address-taken integer or unmanaged aggregate home directly on the stack. For a run of single-use local or argument addresses followed by the corresponding pushes in reverse order, it emits `PEA (A7)` or `PEA d16(A7)`. Each displacement includes earlier pushes and any reserved return buffer. The original home stays address-exposed for initialization, argument copies and frame reporting. A frame outside signed displacement range, a dynamic frame, an exception handler or a home containing GC references keeps the original address calculation. The allocation comparison rejects increases in spills, reloads, spill-frame bytes or saved registers.

The optimizer can replace a byte load, addition and store with `ADD.B Dn,d16(A7)` when the load and store use the same stack slot. The loaded byte must supply one of the two operands. Both the temporary and the result must be dead after the store, as must carry and overflow. The memory operation retains the original read, write and values of N, Z and X.

Stack stores can absorb a two- or four-byte reservation across independent register setup. The stack pointer steps by two for a byte. A repeated store is removable only on a path that preserves the source, address and memory. Incoming edges, flag consumers, opaque operations and observable stack adjustments block the rewrite. The flag check follows both sides of a forward conditional and checks a known callee's prefix before discarding a condition-code writer. An empty direct `System.Object` base-constructor call stays visible through reachability analysis and inlining. Removing the call and unused receiver copies just before ABI preparation preserves allocation, user constructors and finalizer registration under heap pressure.

The default optimized runtime keeps every unwind descriptor and relocation name. Identical private restore routines can share their first instruction when saved-register order and frame displacement agree. An empty restore is a single `RTS` independent of frame size. This adds no dispatch instruction. Explicit application size options retain their own metadata-sharing policy.

On the 68020, two word branches in one alignment region can lose their extension words even when they have different targets. A PC-relative HUNK load can supply one of the two savings. The signed branch distance accounts for the partner only if it lies between the branch and its destination. A single backward branch in the last region can shrink if there is no aligned BSS to preserve. A remaining alignment word can precede a straight-line prologue after a verified `RTS`. Labels, range checks and the previous method's end are preserved. Tests cover the last legal displacements, different exits, relocated loads, return addresses, block-end markers, repeated linking and independently aligned entries.

The console 64-bit formatting test includes unwind metadata. Its four CPU budgets also limit saves and require zero spills and reloads.

| CPU | Code bytes before | Code bytes after | Modeled cycles before | Modeled cycles after | Saved bytes before | Saved bytes after |
| --- | ---: | ---: | ---: | ---: | ---: | ---: |
| 68000 | 3668 | 3596 | 48510 | 48238 | 296 | 248 |
| 68020 | 3700 | 3634 | 10995 | 10942 | 296 | 248 |
| 68040 | 3654 | 3590 | 3865 | 3847 | 296 | 248 |
| 68060 | 3654 | 3590 | 3865 | 3847 | 296 | 248 |

## Multiple accumulators, normalized returns and known bits

For a loop with two accumulators feeding a final reduction, the allocator
tries to keep the result in D0. It swaps connected groups only when the
register constraints and existing coalesced copies survive. Two updates
can also share an arithmetic sample when the same inputs and result
registers survive the first update.

For private direct calls in freestanding code, the caller can reuse a byte
or word extension when every return has the same normalized kind and the
call adapter keeps the value in D0. A masked long return alone does not
qualify. Checked conversions retain their checks.

The mask pass tracks bits known to be zero or one through longword logic
and immediate shifts. At joins it keeps only facts shared by every input.
It removes an identity AND or OR and its single-use constant when the
result already occupies the input data register.

`M68kOperandCostTests` checks each CPU independently over 64 input pairs.
Cells show emitted bytes and peak modeled cycles before and after each
change. The six cases below require zero spills and zero saved bytes.
The five unchanged controls cover a third accumulator, a masked long
return, mixed returns, packed fields and a join with an unknown input.
Only the mixed-return control allows an existing four-byte register save.

| Fixture | 68000 | 68020 | 68040 | 68060 |
| --- | --- | --- | --- | --- |
| Dual | 56/2168 → 50/1792 | 64/383 → 58/320 | 56/298 → 50/235 | 56/298 → 50/235 |
| Fold | 44/2354 → 42/2350 | 46/430 → 44/429 | 44/262 → 42/261 | 44/262 → 42/261 |
| SignedCall | 24/124 → 18/112 | 24/30 → 18/26 | 24/11 → 18/8 | 24/11 → 18/8 |
| Narrow | 28/132 → 26/132 | 28/30 → 26/29 | 28/11 → 26/10 | 28/11 → 26/10 |
| ShiftMask | 28/130 → 24/118 | 28/27 → 24/25 | 28/10 → 24/9 | 28/10 → 24/9 |
| Merge | 52/196 → 46/180 | 52/42 → 46/39 | 52/15 → 46/14 | 52/15 → 46/14 |

## Known-bit branches, loop alignment and shared expressions

The branch pass also uses the known bits of a 32-bit integer compared
with a constant. A conflicting bit disproves equality, even for a value
inside the numerical bounds. For ordered comparisons the pass checks
both extrema in the appropriate signed or unsigned order.

The analysis computes a fixed point across phi inputs before using loop
facts. Addition and subtraction preserve low bits up to the first
unknown carry or borrow input. This proves an aligned offset stays
aligned across a multiple-of-four step, including unsigned wraparound.
Unresolved cycles and runs exceeding 40 rounds discard the phi facts.
Loop masks with proven identity become copies before register allocation.

After allocation, repeated expressions can reuse a surviving data
register across several accumulator updates. An intervening single-use
copy can stay in its source register when its immediate consumer is an
independent in-place update. For a lowered integer product, the pass
checks both operand chains, the unchecked multiply and the D0 result
before removing duplicate setup and arithmetic. It does not merge
separate memory reads or cross calls.

The ten added `M68kOperandCostTests` fixtures each check 64 input pairs
and require zero spills and zero saved bytes. Each cell gives emitted
bytes and peak modeled cycles before and after the changes. `Maybe`
and `OddStride` retain their original code sizes and cycle budgets.
`Distinct` reuses the sum twice and still computes the difference.

| Fixture | 68000 | 68020 | 68040 | 68060 |
| --- | --- | --- | --- | --- |
| SetFlag | 32/116 → 16/82 | 32/25 → 16/18 | 32/12 → 16/7 | 32/12 → 16/7 |
| Impossible | 36/120 → 16/82 | 34/25 → 16/18 | 36/12 → 16/7 | 36/12 → 16/7 |
| Stride | 62/2302 → 48/1424 | 70/447 → 58/321 | 62/331 → 48/174 | 62/331 → 48/174 |
| StrideTest | 58/1800 → 44/1172 | 70/446 → 54/289 | 58/237 → 44/142 | 58/237 → 44/142 |
| Shared | 72/3180 → 64/2436 | 78/573 → 70/449 | 72/456 → 64/332 | 72/456 → 64/332 |
| Distinct | 76/3308 → 72/2936 | 80/603 → 76/541 | 76/488 → 72/426 | 76/488 → 72/426 |
| Separated | 70/2932 → 64/2436 | 76/542 → 70/449 | 70/425 → 64/332 | 70/425 → 64/332 |
| Products | 154/19296 → 98/7908 | 98/2623 → 82/1135 | 92/551 → 76/365 | 92/551 → 76/365 |

## Private call bit facts, packed arithmetic and loop exits

For eligible private helpers, the compiler intersects known-zero and
known-one bits across all direct callers for each 32-bit integer argument.
It uses those facts when analyzing the helper and intersects the facts
from all its returns before simplifying a caller. Unknown inputs and mixed
return paths discard conflicting evidence. The call itself remains in place.

If no bit can be set in both operands of an unchecked addition, its result
has the same known bits as a bitwise OR. This can remove a subsequent mask
without changing the original add. A fully determined masked result can
become a MOVEQ constant. Observable producers still execute.

For a zero-based unit counter and a zero-based offset advanced by 1, 2, 4
or 8 in the same single-block loop, the compiler can reconstruct the offset
from the actual exit index. It requires a single exit use and no observable
local storage. The new operation replaces an exit copy, avoids keeping the
bound live and preserves unsigned wraparound. Checked updates and extra
exits are excluded.

The table shows emitted bytes and peak modeled cycles over 64 input pairs
in `M68kOperandCostTests`. Each CPU has separate limits. The mixed-caller,
mixed-return, overlapping-field and early-exit controls keep their baseline
budgets. The mixed-return case allows its existing four-byte save. The
other eleven new cases require zero saved bytes and all require zero spills.

| Fixture | 68000 | 68020 | 68040 | 68060 |
| --- | --- | --- | --- | --- |
| ReturnMask | 34/148 → 24/100 | 34/33 → 24/23 | 34/12 → 24/8 | 34/12 → 24/8 |
| ArgumentMask | 38/136 → 32/120 | 38/30 → 32/27 | 38/13 → 32/12 | 38/13 → 32/12 |
| ArgumentTest | 40/132 → 28/112 | 40/30 → 28/25 | 40/14 → 28/12 | 40/14 → 28/12 |
| Disjoint | 48/192 → 42/176 | 48/41 → 42/38 | 48/16 → 42/15 | 48/16 → 42/15 |
| PackedLow | 24/122 → 12/70 | 24/25 → 12/16 | 24/10 → 12/5 | 24/10 → 12/5 |
| ExitOne | 50/1792 → 46/1540 | 58/320 → 54/288 | 50/235 → 46/203 | 50/235 → 46/203 |
| ExitFour | 50/1792 → 50/1556 | 58/320 → 58/293 | 50/235 → 50/205 | 50/235 → 50/205 |

`WordMask` separately covers a correctness issue in word-sized AND folding.
For a mask of 65535 in the destination, MOVEQ zero followed by MOVE.W
defines the entire return register. The old sequence left its upper word
unchanged, so its timing is excluded from the comparison. The corrected
fixture uses 16 bytes on all four targets.

## Equivalent induction variables, shared literals and bit propagation

In a single-body loop, a second integer counter can use the control
counter's header and body values when both have the same literal seed
and unchecked increment. This works for nonzero seeds and non-unit steps.
The pass requires compatible register constraints and rejects observable
local storage, extra backedges and independently used updates.

Large integer constants can be shared across joins when the defining
block dominates the use. Within a block the allocator can also keep a
literal across a call. Trial allocation excludes clobbered registers
and rejects spills, new callee saves and additional broken copy
preferences. On a single incoming edge, the pass leaves same-register
reloads to the late optimizer to avoid adding a return move.

For an unchecked 32-bit product, the first unknown bit in each factor
and the guaranteed trailing zeros in the other bound the known low bits.
Arithmetic right shifts propagate a proven sign. A variable shift keeps
only the facts shared by every count consistent with its low five bits.

Each cell shows emitted bytes and peak modeled cycles over 64 input pairs
in `M68kOperandCostTests`. All eleven fixtures require zero spills and
zero saved bytes. The different-step, deep-branch and unrestricted-shift
controls retain their original budgets.

| Fixture | 68000 | 68020 | 68040 | 68060 |
| --- | --- | --- | --- | --- |
| Twins | 46/1660 → 42/1408 | 54/288 → 50/256 | 46/203 → 42/171 | 46/203 → 42/171 |
| Paired | 58/4196 → 50/3696 | 62/1241 → 56/1149 | 58/423 → 50/329 | 58/423 → 50/329 |
| JoinMask | 48/196 → 42/184 | 48/44 → 42/41 | 48/17 → 42/16 | 48/17 → 42/16 |
| CallMask | 38/168 → 34/160 | 38/36 → 34/34 | 38/13 → 34/13 | 38/13 → 34/13 |
| ProductAlign | 24/114 → 20/102 | 22/41 → 16/38 | 22/9 → 16/6 | 22/9 → 16/6 |
| ProductBits | 34/142 → 24/120 | 32/46 → 22/41 | 32/12 → 22/9 | 32/12 → 22/9 |
| SignShift | 30/134 → 24/118 | 30/27 → 24/24 | 30/10 → 24/9 | 30/10 → 24/9 |
| BoundShift | 44/194 → 38/182 | 44/42 → 38/39 | 44/18 → 38/15 | 44/18 → 38/15 |

## Conditional arithmetic, invariant terms and equal arguments

For an unchecked 32-bit add or subtract immediately after a join, a
single-use choice between zero and a small constant can become a quick
update on the nonzero edge. The zero edge forwards the original value.
The pass leaves checked operations and comparisons that already produce
a Boolean alone.

An unchanged loop input can carry a precomputed expression instead of
the original value when that expression is its only use in the body.
The allocator moves a pure chain of integer operations on constants
and immediate shifts to the preheader. Calls and memory accesses stay
in place. Trial allocation checks spills, saved registers and copy
preferences. Shifted terms also require a single-use D0 result to consume
the term in place. The no-call `FixedTerm` example grew in an earlier
trial, so the final pass leaves it unchanged.

For private register-only helpers, all surviving direct calls must agree
that the same SSA value reaches both arguments through plain copies.
The callee can then use one entry value, allowing unused argument cleanup
to remove redundant caller moves. This is limited to straight-line integer
helpers without memory effects and preserves the formal calling convention.
Separate reads and differing arguments at any call site prevent merging.

Each cell shows emitted bytes and peak modeled cycles over 64 input pairs.
The fourteen new `M68kOperandCostTests` fixtures require zero spills and
zero saved bytes, with separate byte and cycle limits on every CPU. The
seven unchanged cases cover Boolean increments, two nonzero choices,
unprofitable or varying loop terms, a single shift helper call, differing
call sites and independent reads.

| Fixture | 68000 | 68020 | 68040 | 68060 |
| --- | --- | --- | --- | --- |
| PlusFlag | 32/156 → 30/148 | 32/36 → 30/35 | 32/13 → 30/12 | 32/13 → 30/12 |
| MinusFlag | 34/160 → 30/156 | 34/37 → 30/36 | 34/14 → 30/13 | 34/14 → 30/13 |
| NegFlag | 32/156 → 30/148 | 32/36 → 30/35 | 32/13 → 30/12 | 32/13 → 30/12 |
| CallTerm | 72/5066 → 68/3374 | 76/1030 → 72/697 | 72/575 → 68/392 | 72/575 → 68/392 |
| TermMask | 70/4322 → 64/3346 | 74/906 → 68/692 | 70/544 → 64/390 | 70/544 → 64/390 |
| SameArgs | 18/88 → 16/84 | 18/20 → 16/19 | 18/7 → 16/6 | 18/7 → 16/6 |
| RepeatMix | 44/264 → 42/264 | 44/60 → 42/60 | 44/23 → 42/23 | 44/23 → 42/23 |

## Address reuse, affine offsets and carry flags

These rewrites run after register allocation. Each removes at least one
instruction without introducing a temporary, spill or register save.

* A repeated register-to-register `MOVEA.L` is redundant when every incoming
  path establishes the same register pair and preserves both values. The
  backward search stops at calls, backedges, unknown entries and barriers.
* In a single-entry loop with two `MOVEQ` seeds and two `ADDQ.L` updates,
  the offset can replace a shifted index plus a small constant when both
  the seed and stride match. The proof checks all writes in the loop and
  requires dead condition codes after the expression.
* For unsigned longword arithmetic, `sum < addend` uses carry directly.
  For `difference > minuend`, the original minuend must still be available.
  The optimizer changes HI/LS to CS/CC on the branch or set instruction
  and checks that no later consumer needs the discarded comparison flags.

Each cell shows emitted bytes and peak modeled cycles over 64 input pairs
before and after optimization. The four targets have separate ceilings in
`M68kOperandCostTests`. The tests also require zero spills and saved bytes
and cover a changed address, a different stride and inclusive comparisons.

| Fixture | 68000 | 68020 | 68040 | 68060 |
| --- | --- | --- | --- | --- |
| AddressJoin | 44/166 → 40/158 | 44/36 → 40/34 | 44/18 → 40/16 | 44/18 → 40/16 |
| AddressSplit | 28/92 → 22/80 | 28/22 → 22/19 | 28/9 → 22/7 | 28/9 → 22/7 |
| AffineStride | 56/2648 → 54/2400 | 62/567 → 60/443 | 56/358 → 54/327 | 56/358 → 54/327 |
| AffineOffset | 58/2896 → 54/2400 | 64/598 → 60/443 | 58/389 → 54/327 | 58/389 → 54/327 |
| CarryStep | 34/156 → 32/150 | 34/34 → 32/33 | 34/13 → 32/12 | 34/13 → 32/12 |
| BorrowStep | 36/160 → 34/154 | 36/35 → 34/34 | 36/14 → 34/13 | 36/14 → 34/13 |
| CarryFlag | 30/148 → 28/142 | 30/34 → 28/33 | 30/13 → 28/12 | 30/13 → 28/12 |
| BorrowFlag | 34/156 → 32/150 | 34/36 → 32/35 | 34/15 → 32/14 | 34/15 → 32/14 |

## Invariant loop addresses, partial writes and equality branches

A repeated MOVEA.L or fixed-displacement LEA at a loop header can go
when every incoming path supplies the same address. The proof checks
the entry separately from the back edge. A changed input, overwritten
destination, auto-update, untracked entry or opaque instruction blocks
reuse. The pass also accounts for the word counter written by DBRA.

Before a byte or word load, the compiler can discard a full-register
initialization when every entry supplies the required upper bits and
the loop preserves them. Narrow arithmetic and shifts can change the
low part. If the upper bits are unknown initially, a DBRA back edge can
skip the seed after the first iteration when the load replaces all the
bits that changed. The memory reads keep their original width and order.

On the equality edge of a longword comparison, AND and OR of equal
registers are identities. SUB and EOR of equal inputs give zero. A test
against zero or a comparison with an all-ones mask can also prove an
identity. The compiler checks all incoming paths and stops at writes to
either operand. A removed identity must have no live flag outputs.
Replacing SUB with MOVEQ requires a dead extend bit.

## Loop header flags, shared setup and common branch prefixes

A register TST at a loop header can reuse the required condition codes
when the incoming path and every back edge supply them independently.
The proof cannot use the header test itself. A DBRA edge preserves the
flags but changes its counter, so it cannot establish a test of that
counter. Arithmetic sign and zero flags alone cannot replace a live
carry or overflow result. For ordinary backward branches, require a
direct arithmetic update at the latch and give countdown rotation first
choice so the hot path can also skip the header branch.

After a single-entry DBRA traversal, the next setup can reuse a saved
scaled length, masked bound, decremented count or address with a fixed
displacement. The source and saved value must survive the entire loop.
The pass removes the duplicate calculation or copies the saved value
into the allocated destination. It leaves the traversals and their
memory operations in their original order.

When both sides of a branch copy the same register and transform it in
different temporaries, a common prefix can run before the predicate.
The pass checks the predicate inputs, live flags and both arms' uses.
It renames the arithmetic consumer on one path only if that path can
discard both scratch values. No additional register or save is needed.

## Runtime loop results, RAM tests and shared branch tails

For a loop entered through DBRA, the low word of the incoming counter
gives the exact trip count. When the upper word is proven zero, a private
zero-based unit counter can start with that count and omit its increment.
Two consecutive private unit counters can share the count. For strides
of two, four or eight, a preceding copy and left shift can supply the
scaled length even on a zero-trip path.

A bounded ADDQ bias or an unsigned lower-bound guard can prove at least
four iterations without word overflow. In that case the removed update
can pay for a doubling or shift after DBRA, or for adding or subtracting
the available length from a MOVEQ seed before the loop. The body must
leave the counter intact and cannot observe the reconstructed results
or depend on changed flags. Dead indices are removed first.

Within generated ranges opted into `FoldNativeRamUpdates`, MOVE to or
from ordinary RAM already sets the flags of a same-width TST at the same
address. Up to six intervening instructions may preserve those flags and
the base register without accessing memory, changing A7 or crossing an
entry point. Keep the option disabled for volatile, synchronized or
device memory.

A forward branch can share a suffix even when the arms used different
scratch data registers. The pass retargets a full-width definition, checks
the intermediate operations and common destination, and requires both
temporaries dead at the join. Binary operations can consume the same
independent register on both paths. At the first ADD, AND, OR or EOR
the inputs may also exchange places by changing the source of the
initial MOVE. SUB keeps its operand order. This adds no moves, branches
or stack slots.

## Shared addresses, return widths and private frame slots

When an indexed LEA feeds a single load or store, the optimizer can
reuse another address register across a join. Every predecessor must
prove the same base, index width, scale and displacement difference.
The final access must fit a signed word displacement and the temporary
must die. An exact address can also cross a straight, single-entry DBRA
loop if the base, holder and index are invariant. The incoming path
must establish the address independently of the back edge.

After a direct internal call with known register effects, the compiler
checks the possible set bits in D0 and its byte and word sign extensions.
It follows forward branches within the callee for up to 48 instruction
visits. Every reachable return must make the caller's mask or extension
redundant. Live result flags, unknown control flow, stack changes and
memory writes prevent removal.

Small single-block frames containing only private locals can reuse
equal-size slots after the last use of a local and its address copies.
Every byte must be written before observation. The pass excludes managed
roots, escaping addresses, volatile operations, exception handlers and
dynamic frames. It runs after register allocation and before emission of
stack references and unwind records. In the two-struct benchmark, separate
lifetimes reduce the frame from 16 to 8 bytes and the code from 104 to
100 bytes. Overlapping lifetimes retain the 16-byte frame.

## Constants at joins, register logic and loop results

The allocated optimizer reuses a signed `MOVEQ` literal only when the
same register holds all 32 bits on every incoming path. It can drop a
reload into that register or redirect a longword arithmetic or comparison
operand when the temporary dies. A live flag set by the load, an
independent entry or an unresolved predecessor prevents the rewrite.

For up to seven longword register instructions starting with a copy,
the optimizer evaluates all eight bit combinations of up to three
inputs. It can replace the expression with one instruction or blend
into an existing input using `EOR`, `AND`, `EOR`. The last instruction
must produce the same result and flags. Other modified registers must
be dead. Both rewrites preserve the 68020 loop alignment guard.

A single-entry fixed-count `DBRA` loop can compute a final longword
offset directly when only the last quick addition or subtraction
touches it in the loop. The optimizer uses the unsigned low word of
the initial counter plus one, with 32-bit wrapping arithmetic. The
body must leave the counter alone and the step's flags must be dead
on both paths. If the result fits the original initialization, the
step disappears. For a larger result such as 400 after 100 steps of
four, the same space can hold a single shift after the loop. That
form requires at least four trips and keeps the original exit address.

## Address register arithmetic

The optimizer follows up to 32 adjacent updates to the same address register. It reads only decoded instructions. A word inside an immediate can look like an opcode, and a relocation, independent entry or requested alignment can make a fold unsafe. Word operands of `ADDA` and `SUBA` are sign extended before accumulating the displacement modulo 2^32. The final displacement decides the encoding even if an intermediate result did not fit in a word.

A zero adjustment disappears. The pass uses a quick update for magnitudes up to eight, `LEA` for a signed displacement and `SUBA.W #-32768,An` for a positive step of 32,768. Larger totals use `ADDA.L` only if that saves bytes. In fixed-point mode a single word-immediate update can become a faster `LEA` on the 68000. The 68020 retains pairs of quick updates when `LEA` would tie on both size and modeled cycles.

Two updates of A0–A6 can also combine across up to seven non-trapping
data-register moves or arithmetic instructions. The result must fit in
the first update's space. The intervening instructions retain their
order and condition-code effects.

For three to sixteen consecutive moves between data registers and one
cursor, the optimizer works backwards from the final pointer adjustment.
Each access must match the next byte, word or longword in memory order.
Runs containing stores require the native RAM opt-in and must fall
inside an eligible code range. Postincrement handles forward traversal. Reverse traversal uses
predecrement except on the 68020, where three displaced word reads and
the final update cost fewer modeled cycles. Both rewrites preserve the
68020 loop alignment guard and require a byte saving.

## Pointer updates, unsigned intervals and bit updates

All three transformations operate on allocated instructions and shorten
the matched sequence without allocating a register or adding a stack access.

* Fold a matching address increment after a transfer or a decrement before
  it into the memory operand. Up to three non-faulting register instructions
  can intervene if they leave the base untouched. The pass also handles
  longword arithmetic memory sources. It excludes A7, base aliases and
  68000 pre-decrement longword stores. In the latter case the emulator
  observes two word writes in reverse address order.
* Combine an unsigned lower-bound failure and a compatible upper-bound
  branch into an unsigned comparison of the biased value. The upper bound
  may cross the signed 32-bit boundary. Reuse only dead operands, require
  dead flags on both exits and reject mixed signed and unsigned ordering.
* Use register BSET or BCLR for conditional updates of the same bit.
  When the original bit selects between an update and a quick adjustment,
  the update's Z flag selects the return path. BCHG also replaces a toggle
  and a separate test of the original bit when the mask and original
  register are dead. Memory updates are excluded.

The following entries show emitted bytes and peak modeled cycles before
and after optimization. The interval tests include values on both sides
of each bound. Separate cases retain a live input and a mismatched bit.
Each compiled case has independent CPU ceilings and requires zero spills
and zero saved bytes. The pointer instruction tests also compare memory
transactions, registers and flags against the unfused sequence.

| Fixture | 68000 | 68020 | 68040 | 68060 |
| --- | --- | --- | --- | --- |
| PrevPtr | 18/86 → 14/74 | 18/18 → 14/18 | 18/8 → 14/6 | 18/8 → 14/6 |
| Window | 32/116 → 26/106 | 32/27 → 26/24 | 32/12 → 26/10 | 32/12 → 26/10 |
| WideWindow | 32/118 → 26/106 | 34/28 → 26/24 | 32/11 → 26/10 | 34/12 → 26/10 |
| SetOld | 28/102 → 20/92 | 28/23 → 20/20 | 28/9 → 20/7 | 28/9 → 20/7 |
| ClearOld | 28/102 → 20/94 | 28/23 → 20/20 | 28/9 → 20/7 | 28/9 → 20/7 |
| FlipOld | 30/116 → 26/102 | 30/25 → 26/23 | 30/12 → 26/9 | 30/12 → 26/9 |

## Arithmetic memory operands, displacements and partial registers

After loop recognition, the backend uses three kinds of evidence to remove
instructions without allocating registers or adding saves.

* A byte, word or longword MOVE into a dead temporary can feed ADD, SUB,
  CMP, AND or OR directly from memory. The consumer must immediately
  follow the load and use the same width. Indirect, post-increment,
  pre-decrement and signed displacement forms keep the original access
  and address update. Stack operands are excluded from this rule.
* A constant address adjustment can become part of a load, store or
  arithmetic operand if the adjusted register dies and the combined
  displacement fits a signed word. An offset of zero needs no extension
  word. Repeated LEA across a join requires the same source, destination
  and displacement on all paths and no intervening register changes.
* The optimizer follows data-register copies and predecessor edges to
  prove byte and word normalization. Narrow arithmetic preserves higher
  bits even when the low part wraps. A mask or sign extension can be
  removed only when all paths agree and NZVC are dead. Unknown entries,
  backedges and calls stop the proof.

Each cell reports bytes and peak modeled cycles from the baseline and
updated compiler. The first ten rows are instruction tests. The four
arithmetic addressing rows take maxima over five operations and three
widths. Tests check each original and optimized sequence for identical
memory transactions, live registers and flags, and reject cycle increases
on individual inputs. The last row is compiled C# with zero spills and
saved bytes. Compiled AddFromPointer and FieldOffset retained their
baseline sizes and peak modeled cycles on every CPU.

| Fixture | 68000 | 68020 | 68040 | 68060 |
| --- | --- | --- | --- | --- |
| Indirect | 6/36 → 4/30 | 6/8 → 4/7 | 6/3 → 4/2 | 6/3 → 4/2 |
| Post | 6/36 → 4/30 | 6/8 → 4/7 | 6/3 → 4/2 | 6/3 → 4/2 |
| Pre | 6/38 → 4/32 | 6/9 → 4/8 | 6/3 → 4/2 | 6/3 → 4/2 |
| Offset | 8/40 → 6/34 | 8/8 → 6/8 | 8/3 → 6/2 | 8/3 → 6/2 |
| AddField | 10/42 → 6/34 | 10/10 → 6/8 | 10/3 → 6/2 | 10/3 → 6/2 |
| Adjust | 10/44 → 6/32 | 10/9 → 6/7 | 10/4 → 6/2 | 10/4 → 6/2 |
| StoreAdjust | 10/44 → 4/28 | 10/9 → 4/6 | 10/3 → 4/2 | 10/3 → 4/2 |
| SharedBase | 16/62 → 12/54 | 16/14 → 12/12 | 16/6 → 12/5 | 16/6 → 12/5 |
| ByteAdd | 20/66 → 14/50 | 20/15 → 14/12 | 20/7 → 14/6 | 20/7 → 14/6 |
| SignJoin | 16/58 → 14/54 | 16/17 → 14/15 | 16/7 → 14/6 | 16/7 → 14/6 |
| JoinByteSum | 46/184 → 40/168 | 46/41 → 40/38 | 46/19 → 40/18 | 46/19 → 40/18 |

## Register permutations, live flags and separated operands

Parallel copies at block edges, incoming arguments and native export
adapters drain independent moves before exchanging register cycles.
A cycle of two to four registers takes one fewer EXG than the number of
registers. The resolver verifies the resulting permutation and only
requests a frame slot for a plan using temporary storage. The 68020
retains a free scratch register for a four-register cycle because the
model charges 10 cycles for three exchanges including RTS, compared
with 9 for five moves including RTS. Longer cycles use the existing
temporary scheme.

When a mask or sign extension cannot change the value, the backend
checks the flags needed by successors. It removes the instruction if
every incoming path provides those flags. For example, MOVE.B into
a zero-initialized register gives the correct Z but may give a different
N from ANDI.L #255. A full-width TST replaces the mask when necessary.
Arithmetic carry and overflow cannot substitute for logical flags.

A memory read can absorb its arithmetic consumer across up to three
independent register instructions or forward unconditional branches.
Each edge must be the sole incoming path. The pass preserves the read
and its address update in place. It rejects intervening memory accesses,
register dependencies, traps and conflicting flag effects.

Each cell compares emitted bytes and peak modeled cycles including RTS.
The permutation baseline uses a scratch register. The other baselines
are the original instruction sequences. Each target has independent
ceilings. Tests also check the observable flags, register contents and
memory accesses. The phi swap uses no temporary slot or saved register.

| Fixture | 68000 | 68020 | 68040 | 68060 |
| --- | --- | --- | --- | --- |
| SwapData | 8/28 → 4/22 | 8/7 → 4/6 | 8/4 → 4/2 | 8/4 → 4/2 |
| SwapAddress | 8/28 → 4/22 | 8/7 → 4/6 | 8/4 → 4/2 | 8/4 → 4/2 |
| SwapMixed | 8/28 → 4/22 | 8/7 → 4/6 | 8/4 → 4/2 | 8/4 → 4/2 |
| RotateThree | 10/32 → 6/28 | 10/8 → 6/8 | 10/5 → 6/3 | 10/5 → 6/3 |
| RotateFour | 12/36 → 8/34 | 12/9 → 12/9 | 12/6 → 8/4 | 12/6 → 8/4 |
| ZeroFlags | 12/44 → 6/28 | 12/11 → 6/8 | 12/4 → 6/3 | 12/4 → 6/3 |
| SignFlags | 12/44 → 8/32 | 12/11 → 8/9 | 12/4 → 8/4 | 12/4 → 8/4 |
| StaleFlags | 14/48 → 10/36 | 14/12 → 10/10 | 14/5 → 10/5 | 14/5 → 10/5 |
| AcrossMove | 8/40 → 6/34 | 8/9 → 6/8 | 8/4 → 6/3 | 8/4 → 6/3 |
| AcrossAlu | 10/52 → 8/46 | 10/10 → 8/9 | 10/5 → 8/4 | 10/5 → 8/4 |
| AcrossBranch | 10/46 → 8/30 | 10/11 → 8/7 | 10/4 → 8/2 | 10/4 → 8/2 |

### Immediate operands and subtraction flags

After allocation, combine same-width additions and subtractions or pairs
of AND, OR or XOR immediates across up to two independent register moves.
Arithmetic requires dead X, C and V. Drop identities only when their flag
writes are dead. Keep quick pairs if the replacement would need a larger
final instruction.

A dead load temporary can feed TST or CMPI directly from memory. Keep the
original read width and address update. A preceding zero extension can go
when the literal fits and only unsigned ordering or equality is needed.
A copy followed by subtraction can supply the flags for a comparison of
the original inputs if all paths preserve those inputs and the needed flags.
These rewrites shorten existing sequences without requesting registers or
adding stack accesses.

Each cell shows bytes/peak modeled cycles before and after, including RTS.
`M68kLoadedCopyTests.ImmediateOperands` checks the four ceilings separately
and compares each input against the original sequence on the same model.

| Fixture | 68000 | 68020 | 68040 | 68060 |
| --- | --- | --- | --- | --- |
| QuickPair | 6/32 → 4/24 | 6/6 → 4/5 | 6/3 → 4/2 | 6/3 → 4/2 |
| QuickGap | 8/36 → 6/28 | 8/7 → 6/6 | 8/4 → 6/3 | 8/4 → 6/3 |
| AndPair | 14/48 → 8/32 | 14/10 → 8/7 | 14/3 → 8/2 | 14/3 → 8/2 |
| OrPair | 10/32 → 6/24 | 10/8 → 6/6 | 10/3 → 6/2 | 10/3 → 6/2 |
| XorCancel | 14/48 → 2/16 | 14/10 → 2/4 | 14/3 → 2/1 | 14/3 → 2/1 |
| ImmediatePair | 14/48 → 4/24 | 14/10 → 4/5 | 14/3 → 4/2 | 14/3 → 4/2 |
| BytePredicate | 12/42 → 6/28 | 12/11 → 6/8 | 12/4 → 6/2 | 12/4 → 6/2 |
| WordPredicate | 10/36 → 8/32 | 10/9 → 8/8 | 10/3 → 8/2 | 10/3 → 8/2 |
| LongPredicate | 10/44 → 8/38 | 10/11 → 8/8 | 10/3 → 8/2 | 10/3 → 8/2 |
| MemoryTest | 8/32 → 4/24 | 8/9 → 4/7 | 8/4 → 4/2 | 8/4 → 4/2 |
| Difference | 8/34 → 6/28 | 8/7 → 6/6 | 8/4 → 6/3 | 8/4 → 6/3 |
| ImmediateDifference | 12/36 → 8/28 | 12/9 → 8/7 | 12/4 → 8/3 | 12/4 → 8/3 |
| BranchDifference | 12/46 → 10/40 | 12/10 → 10/9 | 12/6 → 10/5 | 12/6 → 10/5 |
| DirectByte | 8/32 → 6/28 | 8/9 → 6/8 | 8/3 → 6/2 | 8/3 → 6/2 |

### Immediate shifts, mixed masks and shifted-bit predicates

Combine same-direction immediate long shifts or rotates when the sum fits
one instruction. For a masked half swap or two equal opposite shifts,
fold the discarded bits into the final ANDI. Ordinary rotates preserve X.
Removing shifts requires dead X when the replacement no longer supplies it.

For mixed AND, OR, XOR and NOT operations, evaluate each result bit for
both possible input bits. Keep a single operation only if its truth table
matches across the full width. A preceding word operation leaves the high
word unchanged. An all-ones XOR can use NOT.

When a bit test inspects the last bit shifted out of a saved input, use
CC for EQ and CS for NE. Keep the saved input if live. Preserve the test
when Z is needed beyond the branch or condition byte. These changes operate
on allocated registers and add no stack accesses or register saves.

Each cell shows bytes/peak modeled cycles before and after, including RTS.
The tests compare each input on the same CPU and enforce independent budgets.

| Fixture | 68000 | 68020 | 68040 | 68060 |
| --- | --- | --- | --- | --- |
| ShiftEight | 6/48 → 4/40 | 6/10 → 4/7 | 6/3 → 4/2 | 6/3 → 4/2 |
| RotateFive | 6/42 → 4/34 | 6/12 → 4/8 | 6/3 → 4/2 | 6/3 → 4/2 |
| ShiftMask | 12/80 → 10/36 | 12/13 → 10/9 | 12/4 → 10/3 | 12/4 → 10/3 |
| ReverseMask | 12/64 → 8/32 | 12/14 → 8/7 | 12/4 → 8/2 | 12/4 → 8/2 |
| RotateMask | 12/80 → 10/36 | 12/15 → 10/9 | 12/4 → 10/3 | 12/4 → 10/3 |
| OrAnd | 14/48 → 8/32 | 14/10 → 8/7 | 14/3 → 8/2 | 14/3 → 8/2 |
| XorOr | 14/48 → 8/32 | 14/10 → 8/7 | 14/3 → 8/2 | 14/3 → 8/2 |
| NotXor | 10/38 → 8/32 | 10/8 → 8/7 | 10/3 → 8/2 | 10/3 → 8/2 |
| AllOnes | 8/32 → 4/22 | 8/7 → 4/5 | 8/2 → 4/2 | 8/2 → 4/2 |
| ShiftBranch | 14/52 → 8/38 | 14/13 → 8/10 | 14/6 → 8/4 | 14/6 → 8/4 |
| LeftSet | 12/50 → 6/36 | 12/13 → 6/10 | 12/5 → 6/3 | 12/5 → 6/3 |
| RotateSetLive | 12/52 → 8/42 | 12/13 → 8/11 | 12/5 → 8/4 | 12/5 → 8/4 |

### Register arithmetic after allocation

After the transfer pass redirects a commutative operation to its final
destination, forward the original input across up to two independent
register moves. ADD, AND, OR and EOR can then consume the input directly.
The temporary must be dead and its source must remain unchanged.

A negated operand changes ADD to SUB or SUB to ADD. Complementing one
input of EOR can instead complement the result. NOT followed by adding
one becomes NEG, and NEG followed by subtracting one becomes NOT.
Changes to arithmetic flags require dead carry, overflow and extend.

Cancel inverse ADD/SUB pairs or repeated EORs across up to three updates
of the same kind to the same accumulator. Reject any update that reads
the accumulator as its second input. If an adjacent pair cancels and the
flags remain observable, TST can supply the needed flags. All three
rewrites use existing registers and shorten register-only sequences.

Each cell shows bytes/peak modeled cycles for the original sequence and
the optimized result including RTS. `M68kLoadedCopyTests.RegisterArithmetic`
checks live registers, live flags, memory and cycles on each input with
separate byte and cycle limits per CPU.

| Fixture | 68000 | 68020 | 68040 | 68060 |
| --- | --- | --- | --- | --- |
| ReassignAdd | 8/32 → 4/24 | 8/7 → 4/5 | 8/4 → 4/2 | 8/4 → 4/2 |
| ReassignAnd | 8/32 → 4/24 | 8/7 → 4/5 | 8/4 → 4/2 | 8/4 → 4/2 |
| ReassignOr | 8/32 → 4/24 | 8/7 → 4/5 | 8/4 → 4/2 | 8/4 → 4/2 |
| ReassignXor | 8/32 → 4/24 | 8/7 → 4/5 | 8/4 → 4/2 | 8/4 → 4/2 |
| ReassignGap | 10/36 → 6/28 | 10/8 → 6/6 | 10/5 → 6/3 | 10/5 → 6/3 |
| NegAdd | 8/34 → 4/24 | 8/7 → 4/5 | 8/4 → 4/2 | 8/4 → 4/2 |
| NegSub | 8/34 → 4/24 | 8/7 → 4/5 | 8/4 → 4/2 | 8/4 → 4/2 |
| NotXorRegister | 8/34 → 6/30 | 8/7 → 6/6 | 8/4 → 6/3 | 8/4 → 6/3 |
| NotIncrement | 6/30 → 4/22 | 6/6 → 4/5 | 6/3 → 4/2 | 6/3 → 4/2 |
| NegDecrement | 6/30 → 4/22 | 6/6 → 4/5 | 6/3 → 4/2 | 6/3 → 4/2 |
| CancelSum | 8/40 → 4/24 | 8/7 → 4/5 | 8/4 → 4/2 | 8/4 → 4/2 |
| CancelDifference | 8/40 → 4/24 | 8/7 → 4/5 | 8/4 → 4/2 | 8/4 → 4/2 |
| CancelXor | 8/40 → 4/24 | 8/7 → 4/5 | 8/4 → 4/2 | 8/4 → 4/2 |
| CancelTest | 6/32 → 4/20 | 6/6 → 4/5 | 6/3 → 4/2 | 6/3 → 4/2 |
| CancelDead | 6/32 → 2/16 | 6/6 → 2/4 | 6/3 → 2/1 | 6/3 → 2/1 |

### Reversed comparisons and chained addresses

When a memory load supplies the destination of CMP and the temporary
dies, move the read into CMP and reverse the following Bcc or Scc.
Preserve the read width, displacement and address updates. The swap
preserves X and Z. Reject other live flags after the consumer.

For a redundant register comparison in the opposite order, prove that
every incoming path supplies the reversed relation. Check all NZVC bits
during that search because the new condition can need additional flags.
For example, reversing CS to HI adds a dependency on Z. A mixed ordering
at a join permits only equality reuse.

Combine address copies, immediate adjustments and LEA displacements when
the signed sum fits 16 bits and the intermediate address dies or is
overwritten by the final LEA. A zero sum can use MOVEA.L. Exclude A7,
relocations and internal entries. Each rewrite shortens the sequence
after register allocation without using new temporary registers.

Each cell shows bytes/peak modeled cycles before and after including RTS.
`M68kLoadedCopyTests.ComparisonAndAddressChains` enforces independent
limits and compares execution for each input on the same processor model.

| Fixture | 68000 | 68020 | 68040 | 68060 |
| --- | --- | --- | --- | --- |
| MemoryHigher | 8/34 → 6/30 | 8/10 → 6/9 | 8/4 → 6/3 | 8/4 → 6/3 |
| MemoryLowerSame | 8/34 → 6/30 | 8/10 → 6/9 | 8/4 → 6/3 | 8/4 → 6/3 |
| MemoryCarryClear | 8/34 → 6/30 | 8/10 → 6/9 | 8/4 → 6/3 | 8/4 → 6/3 |
| MemoryCarrySet | 8/34 → 6/30 | 8/10 → 6/9 | 8/4 → 6/3 | 8/4 → 6/3 |
| MemoryEqual | 8/34 → 6/30 | 8/10 → 6/9 | 8/4 → 6/3 | 8/4 → 6/3 |
| MemoryNotEqual | 8/34 → 6/30 | 8/10 → 6/9 | 8/4 → 6/3 | 8/4 → 6/3 |
| MemoryGreaterEqual | 8/34 → 6/30 | 8/10 → 6/9 | 8/4 → 6/3 | 8/4 → 6/3 |
| MemoryLess | 8/34 → 6/30 | 8/10 → 6/9 | 8/4 → 6/3 | 8/4 → 6/3 |
| MemoryGreater | 8/34 → 6/30 | 8/10 → 6/9 | 8/4 → 6/3 | 8/4 → 6/3 |
| MemoryLessEqual | 8/34 → 6/30 | 8/10 → 6/9 | 8/4 → 6/3 | 8/4 → 6/3 |
| PostBranch | 10/46 → 8/42 | 10/11 → 8/10 | 10/5 → 8/4 | 10/5 → 8/4 |
| WordField | 10/38 → 8/34 | 10/10 → 8/9 | 10/4 → 8/3 | 10/4 → 8/3 |
| PreLong | 8/42 → 6/38 | 8/11 → 6/10 | 8/4 → 6/3 | 8/4 → 6/3 |
| ReverseJoin | 12/46 → 10/40 | 12/11 → 10/10 | 12/6 → 10/5 | 12/6 → 10/5 |
| ReverseBranch | 12/46 → 10/40 | 12/11 → 10/10 | 12/6 → 10/5 | 12/6 → 10/5 |
| ReverseWord | 10/34 → 8/30 | 10/9 → 8/8 | 10/5 → 8/4 | 10/5 → 8/4 |
| LeaPair | 10/32 → 6/24 | 10/8 → 6/6 | 10/3 → 6/2 | 10/3 → 6/2 |
| LeaZero | 10/32 → 4/20 | 10/8 → 4/5 | 10/3 → 4/2 | 10/3 → 4/2 |
| LeaCopy | 8/28 → 6/24 | 8/7 → 6/6 | 8/3 → 6/2 | 8/3 → 6/2 |
| LeaInPlace | 10/32 → 6/24 | 10/8 → 6/6 | 10/3 → 6/2 | 10/3 → 6/2 |
| CopyQuickLoad | 10/44 → 6/32 | 10/9 → 6/7 | 10/4 → 6/2 | 10/4 → 6/2 |
| CopyQuickStore | 8/40 → 6/32 | 8/8 → 6/7 | 8/4 → 6/3 | 8/4 → 6/3 |

### Physical register values and indexed displacements

A bounded search over up to 24 predecessor edges tracks full data-register
values after allocation. At a join, keep only registers proven to carry
the requested value on every incoming edge. Unknown entries, backedges
and calls end the search. Even partial writes invalidate the old value.

* A long immediate ADD, SUB, AND, OR, EOR or CMP can read a register
  already holding the literal from MOVE.L, MOVEQ or a full register copy.
* A brief indexed access can absorb a base displacement when the combined
  displacement fits a signed byte. Keep the data index width and scale.
  The 68000 uses unscaled indexing. IndexScaled uses a scale of four on
  the other targets. Preserve the index even when displacements cancel.
* A MOVE.L between equal data registers can disappear if its NZVC writes
  are dead. The proof follows full copies in either direction.

All three rewrites shorten the sequence without adding registers or
stack operations. On the 68020, skip single-word savings before a requested
loop alignment in the analysis range. An executed padding NOP can consume
the saving and increase the loop cost.

Each cell shows bytes/peak modeled cycles before and
after including RTS. `M68kLoadedCopyTests.PhysicalValues` compares each
input against the original sequence and enforces separate limits per CPU.

| Fixture | 68000 | 68020 | 68040 | 68060 |
| --- | --- | --- | --- | --- |
| ReuseAdd | 20/60 → 16/52 | 20/14 → 16/12 | 20/6 → 16/6 | 20/6 → 16/6 |
| ReuseSub | 20/60 → 16/52 | 20/14 → 16/12 | 20/6 → 16/6 | 20/6 → 16/6 |
| ReuseAnd | 20/60 → 16/52 | 20/14 → 16/12 | 20/6 → 16/6 | 20/6 → 16/6 |
| ReuseOr | 20/60 → 16/52 | 20/14 → 16/12 | 20/6 → 16/6 | 20/6 → 16/6 |
| ReuseXor | 20/60 → 16/52 | 20/14 → 16/12 | 20/6 → 16/6 | 20/6 → 16/6 |
| ReuseCompare | 20/58 → 16/50 | 20/14 → 16/12 | 20/6 → 16/6 | 20/6 → 16/6 |
| ReuseCopied | 24/72 → 20/64 | 24/16 → 20/14 | 24/8 → 20/8 | 24/8 → 20/8 |
| IndexLoad | 10/42 → 6/34 | 10/10 → 6/8 | 10/3 → 6/2 | 10/3 → 6/2 |
| IndexStore | 10/42 → 6/34 | 10/10 → 6/8 | 10/3 → 6/2 | 10/3 → 6/2 |
| IndexScaled | 12/46 → 8/38 | 12/11 → 8/9 | 12/4 → 8/3 | 12/4 → 8/3 |
| IndexZero | 10/42 → 6/34 | 10/10 → 6/8 | 10/3 → 6/2 | 10/3 → 6/2 |
| IndexNegative | 10/42 → 6/34 | 10/10 → 6/8 | 10/3 → 6/2 | 10/3 → 6/2 |
| IndexArithmetic | 10/44 → 6/36 | 10/10 → 6/8 | 10/3 → 6/2 | 10/3 → 6/2 |
| EqualJoin | 16/56 → 14/52 | 16/12 → 14/11 | 16/8 → 14/7 | 16/8 → 14/7 |
| EqualChain | 18/60 → 16/56 | 18/13 → 16/12 | 18/9 → 16/8 | 18/9 → 16/8 |
| EqualReverse | 16/56 → 14/52 | 16/12 → 14/11 | 16/8 → 14/7 | 16/8 → 14/7 |

### Arithmetic signs, sign bits and common branch operations

* After same-width data-register addition, subtraction or negation,
  TST followed by GE or LT can use PL or MI directly. TST clears V,
  so this checks the sign of the wrapped result even on overflow.
  Keep TST if later code needs C or V.
* For BTST of register bits 7, 15 and 31, a byte, word or long TST
  supplies N for PL or MI. A matching MOVE or arithmetic producer
  already supplies N. Only the latter case can retain live C and V.
  Both rewrites support conditional branches and Scc to a data register.
* Identical register operations at the start of both private successors
  can execute before a register TST or CMP when they preserve its inputs
  and neither arm needs their NZVC flags. Hoisting saves one encoded
  instruction while each path still executes the operation once.

The passes preserve the 68020 alignment guard and require no extra
registers or stack slots. Each cell shows bytes/peak modeled cycles before
and after including RTS. `M68kLoadedCopyTests.SignAndBranchPaths` checks
each input against the original and applies independent limits per CPU.

| Fixture | 68000 | 68020 | 68040 | 68060 |
| --- | --- | --- | --- | --- |
| SignSub | 10/40 → 8/36 | 10/9 → 8/8 | 10/5 → 8/4 | 10/5 → 8/4 |
| SignAdd | 10/40 → 8/36 | 10/9 → 8/8 | 10/5 → 8/4 | 10/5 → 8/4 |
| SignNeg | 8/32 → 6/28 | 8/8 → 6/7 | 8/4 → 6/3 | 8/4 → 6/3 |
| SignQuick | 8/34 → 6/30 | 8/8 → 6/7 | 8/4 → 6/3 | 8/4 → 6/3 |
| SignSubQuick | 8/34 → 6/30 | 8/8 → 6/7 | 8/4 → 6/3 | 8/4 → 6/3 |
| SignWord | 8/30 → 6/26 | 8/8 → 6/7 | 8/4 → 6/3 | 8/4 → 6/3 |
| SignByte | 8/30 → 6/26 | 8/8 → 6/7 | 8/4 → 6/3 | 8/4 → 6/3 |
| BitSeven | 8/32 → 6/26 | 8/8 → 6/7 | 8/3 → 6/3 | 8/3 → 6/3 |
| BitFifteen | 8/32 → 6/26 | 8/8 → 6/7 | 8/3 → 6/3 | 8/3 → 6/3 |
| BitThirtyOne | 10/38 → 8/32 | 10/9 → 8/8 | 10/4 → 8/4 | 10/4 → 8/4 |
| BitLoadedWord | 12/46 → 8/36 | 12/12 → 8/10 | 12/5 → 8/4 | 12/5 → 8/4 |
| BitArithmetic | 10/40 → 6/30 | 10/9 → 6/7 | 10/4 → 6/3 | 10/4 → 6/3 |
| HoistQuick | 18/58 → 16/58 | 18/13 → 16/13 | 18/7 → 16/7 | 18/7 → 16/7 |
| HoistXor | 18/58 → 16/58 | 18/13 → 16/13 | 18/7 → 16/7 | 18/7 → 16/7 |
| HoistCompare | 18/60 → 16/60 | 18/13 → 16/13 | 18/7 → 16/7 | 18/7 → 16/7 |

### Partial registers, Boolean arithmetic and aligned headers

The physical register analysis intersects known values at forward joins for the width read by the consumer. A word transfer proves byte equality too. It takes a full-width proof to remove a longword copy. The optimizer preserves moves with live condition codes and can replace immediate ADD, SUB, AND, OR, EOR and CMP operands with matching low bits already in a register.

A sign-extended Scc byte represents zero or minus one. When the temporary dies and X, C and V are dead, exchanging ADD.L and SUB.L consumes this mask directly and removes NEG.L. The 68000 retains EXT.W and EXT.L. Later targets use EXTB.L.

Before a requested 68020 alignment, the optimizer looks up to eight instructions ahead for a second two-byte register value saving in the same straight-line region. Both edits must be safe before either is applied. Saving four bytes keeps the header alignment unchanged. These post-allocation edits introduce no stack traffic or new register saves.

`M68kLoadedCopyTests.NarrowAndAligned` checks linked bytes and peak modeled cycles separately for each CPU. Cells show bytes/cycles before and after peephole optimization of each fixture, including RTS.

| Fixture | 68000 | 68020 | 68040 | 68060 |
| --- | --- | --- | --- | --- |
| WordToByte | 16/52 → 14/48 | 16/12 → 14/11 | 16/8 → 14/7 | 16/8 → 14/7 |
| LongToWord | 16/52 → 14/48 | 16/12 → 14/11 | 16/8 → 14/7 | 16/8 → 14/7 |
| ByteChain | 20/60 → 18/56 | 20/14 → 18/13 | 20/10 → 18/9 | 20/10 → 18/9 |
| WordMask | 18/52 → 16/48 | 18/13 → 16/12 | 18/6 → 16/6 | 18/6 → 16/6 |
| ByteMask | 18/52 → 16/48 | 18/13 → 16/12 | 18/6 → 16/6 | 18/6 → 16/6 |
| WordXor | 18/52 → 16/48 | 18/13 → 16/12 | 18/6 → 16/6 | 18/6 → 16/6 |
| ByteCompare | 18/52 → 16/48 | 18/13 → 16/12 | 18/6 → 16/6 | 18/6 → 16/6 |
| WordAdd | 18/52 → 16/48 | 18/13 → 16/12 | 18/6 → 16/6 | 18/6 → 16/6 |
| WordLiteral | 16/48 → 14/44 | 16/12 → 14/11 | 16/6 → 14/6 | 16/6 → 14/6 |
| BoolAdd | 14/48 → 12/42 | 14/12 → 10/10 | 14/7 → 10/5 | 14/7 → 10/5 |
| BoolSubtract | 14/48 → 12/42 | 14/12 → 10/10 | 14/7 → 10/5 | 14/7 → 10/5 |
| BoolExtended | 14/48 → 12/42 | 12/11 → 10/10 | 12/6 → 10/5 | 12/6 → 10/5 |
| AlignedCopies | 14/44 → 10/36 | 14/10 → 10/8 | 14/7 → 10/5 | 14/7 → 10/5 |
| AlignedMasks | 18/52 → 14/44 | 18/12 → 14/10 | 18/5 → 14/5 | 18/5 → 14/5 |
| AlignedMixed | 18/48 → 14/40 | 18/12 → 14/10 | 18/6 → 14/5 | 18/6 → 14/5 |

### Redundant masks, opposite constants and common branch suffixes

The allocated operand pass checks the bits an immediate AND would clear or an immediate OR would set. It follows at most 24 predecessor edges through register copies, partial writes, immediate logical operations and constant logical longword shifts. Every incoming path must agree. Unknown entries, barriers and back edges stop the proof. A redundant operation with live NZVC becomes a same-width TST, which also preserves X.

After looking for an exact literal match, ADDI and SUBI can use the opposite value already in a register by swapping ADD and SUB. This requires dead X, C and V and excludes quick-immediate magnitudes. Byte and word matches use only the bits consumed.

At a forward BRA, up to eight identical register instructions immediately before the branch and its destination can share the second copy. The existing branch targets that copy. The pass protects alternate entries, return addresses, branch reach and requested alignments. Neither path adds a branch or changes the order of its arithmetic. The three rewrites run after allocation and require no new registers or stack operations.

`M68kLoadedCopyTests.MaskAndSuffix` compares linked bytes and peak modeled cycles including RTS. Each CPU has separate limits. Each input must also execute in no more modeled cycles than its original sequence.

| Fixture | 68000 | 68020 | 68040 | 68060 |
| --- | --- | --- | --- | --- |
| SetAcross | 16/56 → 12/44 | 16/11 → 12/9 | 16/4 → 12/4 | 16/4 → 12/4 |
| ClearAcross | 18/64 → 12/48 | 18/12 → 12/9 | 18/5 → 12/4 | 18/5 → 12/4 |
| ClearByte | 14/48 → 10/40 | 14/10 → 10/8 | 14/5 → 10/4 | 14/5 → 10/4 |
| ClearWord | 12/40 → 10/36 | 12/9 → 10/8 | 12/4 → 10/4 | 12/4 → 10/4 |
| ShiftLow | 14/62 → 8/46 | 14/13 → 8/10 | 14/5 → 8/4 | 14/5 → 8/4 |
| ShiftHigh | 12/54 → 8/42 | 12/11 → 8/9 | 12/4 → 8/4 | 12/4 → 8/4 |
| KnownJoin | 28/78 → 22/62 | 28/17 → 22/14 | 28/7 → 22/6 | 28/7 → 22/6 |
| NegAddLong | 14/44 → 10/36 | 14/10 → 10/8 | 14/3 → 10/3 | 14/3 → 10/3 |
| NegSubLong | 14/44 → 10/36 | 14/10 → 10/8 | 14/3 → 10/3 | 14/3 → 10/3 |
| NegAddWord | 10/32 → 8/28 | 10/8 → 8/7 | 10/3 → 8/3 | 10/3 → 8/3 |
| NegSubByte | 8/28 → 6/24 | 8/7 → 6/6 | 8/3 → 6/3 | 8/3 → 6/3 |
| TailOne | 18/66 → 16/66 | 18/15 → 16/15 | 18/7 → 16/7 | 18/7 → 16/7 |
| TailPair | 22/74 → 18/74 | 22/16 → 18/16 | 22/8 → 18/8 | 22/8 → 18/8 |
| TailThree | 26/82 → 20/82 | 26/17 → 20/17 | 26/9 → 20/9 | 26/9 → 20/9 |

### Predictable bit branches, result flags and effective addresses

A register BTST followed by a forward BEQ or BNE can disappear when all incoming paths prove the tested bit and Z is dead after the branch. The proof follows immediate BCHG, BCLR and BSET as well as shifts and masks. For a taken branch, at most eight straight-line fall-through instructions are removed with it. Alternate entries, barriers and alignment boundaries block deletion.

A register TST can reuse flags across forward joins when every predecessor supplies the live flags for the same register and width. Arithmetic results supply N and Z. The pass keeps TST if it must clear C or V after arithmetic. The search stops after 24 predecessor edges.

The address pass looks back up to 12 straight-line instructions for a matching LEA with an unchanged base, result and optional data index. It replaces a displacement or brief indexed operand with register indirect addressing, or a duplicate LEA with MOVEA.L. It requires an extension word saving and keeps memory operations in their original order and width. All three passes operate on physical registers without allocating stack slots or adding register saves.

`M68kLoadedCopyTests.BitsFlagsAndAddresses` checks linked bytes and peak modeled cycles including RTS before and after optimization. Each test also compares live registers, live condition codes, memory and data accesses and rejects slower samples.

| Fixture | 68000 | 68020 | 68040 | 68060 |
| --- | --- | --- | --- | --- |
| BitClearSkip | 18/66 → 10/40 | 18/13 → 10/8 | 18/6 → 10/4 | 18/6 → 10/4 |
| BitSetSkip | 18/66 → 10/40 | 18/13 → 10/8 | 18/6 → 10/4 | 18/6 → 10/4 |
| BitTaken | 18/60 → 8/32 | 18/13 → 8/7 | 18/5 → 8/3 | 18/5 → 8/3 |
| BitShift | 14/64 → 8/46 | 14/14 → 8/10 | 14/6 → 8/4 | 14/6 → 8/4 |
| BitPartial | 20/70 → 12/44 | 20/14 → 12/9 | 20/7 → 12/5 | 20/7 → 12/5 |
| FlagsAdd | 10/36 → 8/32 | 10/9 → 8/8 | 10/5 → 8/4 | 10/5 → 8/4 |
| FlagsWord | 10/34 → 8/30 | 10/9 → 8/8 | 10/5 → 8/4 | 10/5 → 8/4 |
| FlagsByte | 10/34 → 8/30 | 10/9 → 8/8 | 10/5 → 8/4 | 10/5 → 8/4 |
| FlagsJoin | 16/54 → 14/50 | 16/14 → 14/13 | 16/7 → 14/6 | 16/7 → 14/6 |
| FlagsLogical | 14/44 → 12/40 | 14/11 → 12/10 | 14/5 → 12/4 | 14/5 → 12/4 |
| AddressLoad | 12/44 → 10/40 | 12/10 → 10/10 | 12/4 → 10/4 | 12/4 → 10/4 |
| AddressStore | 12/40 → 10/36 | 12/10 → 10/9 | 12/4 → 10/4 | 12/4 → 10/4 |
| AddressAdd | 12/46 → 10/42 | 12/11 → 10/10 | 12/4 → 10/4 | 12/4 → 10/4 |
| AddressLea | 12/36 → 10/32 | 12/9 → 10/8 | 12/4 → 10/4 | 12/4 → 10/4 |
| AddressIndex | 12/50 → 10/44 | 12/13 → 10/12 | 12/4 → 10/4 | 12/4 → 10/4 |

### Common upper bits, inverse shifts and indexed address differences

A longword immediate comparison can use a byte or word when every incoming path proves the register and literal have identical nonzero upper bits. This preserves equality, unsigned borrow and X. Live N or V blocks narrowing. Existing range passes handle zero extension.

Equal-count opposite logical longword shifts cancel when the first shift discards only known zeros and X is dead after the second. If other flags are live, a longword TST reproduces NZVC. A sign extension can disappear when the source sign bit and all the replaced bits are uniformly clear or uniformly set and the written flags are dead.

Brief indexed addresses with the same unchanged base, index, width and scale differ by the signed displacement difference. All four CPUs can reuse a previous LEA when doing so eliminates a temporary LEA and the combined displacement fits a signed word. At equal size, replacing an indexed MOVE with a displacement MOVE is enabled only on the 68000 and 68020. The 68040 and 68060 tests require byte-for-byte unchanged code for these two cases.

`M68kLoadedCopyTests.PrefixShiftAffine` checks linked bytes and peak modeled cycles including RTS before and after optimization. The fixtures also check live registers, live flags, memory contents and data accesses. The budgets are independent per CPU.

| Fixture | 68000 | 68020 | 68040 | 68060 |
| --- | --- | --- | --- | --- |
| PrefixByte | 16/46 → 14/40 | 16/11 → 14/10 | 16/4 → 14/4 | 16/4 → 14/4 |
| PrefixWord | 16/46 → 14/40 | 16/11 → 14/10 | 16/4 → 14/4 | 16/4 → 14/4 |
| PrefixNegative | 16/46 → 14/40 | 16/11 → 14/10 | 16/4 → 14/4 | 16/4 → 14/4 |
| ShiftUpper | 12/64 → 8/32 | 12/14 → 8/7 | 12/6 → 8/4 | 12/6 → 8/4 |
| ShiftLower | 14/88 → 8/32 | 14/15 → 8/7 | 14/5 → 8/3 | 14/5 → 8/3 |
| ShiftFlags | 10/56 → 8/28 | 10/13 → 8/7 | 10/5 → 8/4 | 10/5 → 8/4 |
| KnownExtWord | 12/44 → 10/40 | 12/9 → 10/8 | 12/5 → 10/4 | 12/5 → 10/4 |
| KnownExtLong | 14/52 → 12/48 | 14/11 → 12/9 | 14/5 → 12/4 | 14/5 → 12/4 |
| KnownExtNegative | 14/52 → 12/48 | 14/11 → 12/9 | 14/5 → 12/4 | 14/5 → 12/4 |
| AffineLoad | 14/56 → 12/48 | 14/16 → 12/12 | 14/5 → 12/4 | 14/5 → 12/4 |
| AffineStore | 14/52 → 12/44 | 14/15 → 12/12 | 14/5 → 12/4 | 14/5 → 12/4 |
| AffineNegative | 16/60 → 12/48 | 16/16 → 12/12 | 16/5 → 12/4 | 16/5 → 12/4 |
| AffineWide | 14/56 → 12/48 | 14/16 → 12/12 | 14/5 → 12/4 | 14/5 → 12/4 |
| AffineDirect | 12/50 → 12/48 | 12/13 → 12/12 | 12/4 → 12/4 | 12/4 → 12/4 |
| AffineWrite | 12/46 → 12/44 | 12/13 → 12/12 | 12/4 → 12/4 | 12/4 → 12/4 |

### Modular arithmetic, comparison outcomes and rotation composition

Before an unsigned byte or word mask, a longword immediate operation can use only the retained bits. The optimizer drops identity operations, selects ADDQ or SUBQ for small residues and narrows other eligible immediates. A following byte or word store can also make the mask redundant if the register dies there. The store keeps its width and addressing mode. Live X prevents arithmetic narrowing.

For a conditional branch after CMP or CMPI, the optimizer follows up to 24 predecessor edges. It uses the relation established on each edge even when a later instruction overwrites the flags, provided the compared operands survive. Signed and unsigned ordering stay separate. Equality works in either order. The pass handles reversed register comparisons and maps immediate bounds to the possible relations at the new comparison. Every incoming path must agree, and NZVC must be dead after the branch. Removing an always-taken branch also requires a short private fall-through arm.

Longword rotations and SWAP compose modulo 32. The pass can cross independent register moves and accept logical shifts when the original bits that would wrap are known zero and X is dead. Live carry blocks this rewrite. A zero net rotation with live NZV becomes TST.L. The pass accepts only smaller encodings and checks requested loop alignment.

`M68kLoadedCopyTests.ModularPathRotation` measures linked bytes and peak modeled cycles including RTS before and after optimization. It checks each CPU independently, compares live state and data accesses and rejects slower samples.

| Fixture | 68000 | 68020 | 68040 | 68060 |
| --- | --- | --- | --- | --- |
| ModWord | 14/48 → 10/36 | 14/10 → 10/8 | 14/3 → 10/3 | 14/3 → 10/3 |
| ModByte | 14/48 → 10/36 | 14/10 → 10/8 | 14/3 → 10/3 | 14/3 → 10/3 |
| ModZero | 14/48 → 8/32 | 14/10 → 8/7 | 14/3 → 8/2 | 14/3 → 8/2 |
| ModStore | 14/52 → 12/44 | 14/11 → 12/10 | 14/5 → 12/5 | 14/5 → 12/5 |
| ModStoreMask | 20/68 → 10/40 | 20/14 → 10/9 | 20/6 → 10/5 | 20/6 → 10/5 |
| ModLogic | 14/52 → 6/32 | 14/11 → 6/7 | 14/5 → 6/3 | 14/5 → 6/3 |
| PathUnsigned | 24/84 → 16/62 | 24/17 → 16/12 | 24/8 → 16/6 | 24/8 → 16/6 |
| PathSigned | 24/84 → 16/62 | 24/17 → 16/12 | 24/8 → 16/6 | 24/8 → 16/6 |
| PathEqual | 24/84 → 16/62 | 24/17 → 16/12 | 24/8 → 16/6 | 24/8 → 16/6 |
| PathReverse | 16/68 → 12/54 | 16/13 → 12/10 | 16/8 → 12/6 | 16/8 → 12/6 |
| PathTaken | 24/78 → 14/54 | 24/17 → 14/11 | 24/7 → 14/5 | 24/7 → 14/5 |
| RotateHalf | 8/72 → 6/28 | 8/13 → 6/7 | 8/4 → 6/3 | 8/4 → 6/3 |
| RotateCancel | 8/52 → 4/24 | 8/13 → 4/5 | 8/4 → 4/2 | 8/4 → 4/2 |
| RotateGap | 10/76 → 8/32 | 10/14 → 8/8 | 10/5 → 8/4 | 10/5 → 8/4 |
| RotateSwap | 8/52 → 6/48 | 8/11 → 6/9 | 8/4 → 6/3 | 8/4 → 6/3 |
| RotateShift | 12/80 → 10/36 | 12/15 → 10/9 | 12/6 → 10/5 | 12/6 → 10/5 |
| RotateTest | 6/44 → 4/20 | 6/12 → 4/5 | 6/3 → 4/2 | 6/3 → 4/2 |

### Partial-register writes, constant reuse and conditional fall-through

The allocated operand pass tracks the byte or word written by a register-only instruction. It can remove the instruction when every forward path overwrites those bits before a read and its written flags are dead. The proof stops at barriers, unknown entries into unanalysed code, back edges or a budget of 24 visited instructions. Memory loads remain in place.

For a longword immediate MOVE, an existing register can supply the same value or produce it with SWAP, NOT.L or quick arithmetic. ADDQ and SUBQ require dead X, C and V. The 68000 and 68020 may copy another register before the transform. The 68040 and 68060 keep the literal when the transform would require a separate copy. These alternatives need no additional register or stack slot.

A conditional branch over a private forward BRA can invert its condition and use the BRA target. The target must remain within short reach in the same alignment region. Before a requested alignment, the pass requires a second compatible pair within 16 instructions. Both changes are planned together so the linked savings total four bytes.

`M68kLoadedCopyTests.PartialConstantLayout` records linked bytes and peak modeled cycles including RTS before and after optimization. It checks each CPU independently and rejects slower samples, changed live state and altered data accesses. The three two-instruction synthesis cases require unchanged bytes on the 68040 and 68060.

| Fixture | 68000 | 68020 | 68040 | 68060 |
| --- | --- | --- | --- | --- |
| DeadByte | 10/40 → 8/36 | 10/8 → 8/7 | 10/5 → 8/4 | 10/5 → 8/4 |
| DeadWord | 10/40 → 8/36 | 10/8 → 8/7 | 10/5 → 8/4 | 10/5 → 8/4 |
| DeadAdd | 10/40 → 8/36 | 10/8 → 8/7 | 10/5 → 8/4 | 10/5 → 8/4 |
| DeadAcross | 14/52 → 12/48 | 14/11 → 12/10 | 14/7 → 12/6 | 14/7 → 12/6 |
| DeadBoth | 16/54 → 14/50 | 16/13 → 14/12 | 16/7 → 14/6 | 16/7 → 14/6 |
| LiteralReuse | 16/44 → 12/36 | 16/11 → 12/9 | 16/4 → 12/4 | 16/4 → 12/4 |
| LiteralJoin | 22/60 → 18/52 | 22/15 → 18/13 | 22/7 → 18/7 | 22/7 → 18/7 |
| LiteralSwap | 18/52 → 14/44 | 18/12 → 14/11 | 18/5 → 14/5 | 18/5 → 14/5 |
| LiteralNot | 18/52 → 14/46 | 18/12 → 14/10 | 18/5 → 14/5 | 18/5 → 14/5 |
| LiteralQuick | 20/60 → 16/52 | 20/13 → 16/11 | 20/6 → 16/6 | 20/6 → 16/6 |
| CopySwap | 16/44 → 14/40 | 16/11 → 14/11 | 16/4 → 16/4 | 16/4 → 16/4 |
| CopyNot | 16/44 → 14/42 | 16/11 → 14/10 | 16/4 → 16/4 | 16/4 → 16/4 |
| CopyQuick | 18/52 → 16/52 | 18/12 → 16/11 | 18/5 → 18/5 | 18/5 → 18/5 |
| FallEqual | 12/48 → 10/46 | 12/11 → 10/9 | 12/5 → 10/5 | 12/5 → 10/5 |
| FallUnsigned | 12/48 → 10/46 | 12/11 → 10/9 | 12/5 → 10/5 | 12/5 → 10/5 |
| FallAligned | 24/86 → 20/82 | 24/19 → 20/15 | 24/10 → 20/10 | 24/10 → 20/10 |

### Address propagation across joins, bounded comparisons and dynamic bit operations

The address pass follows an effective address and candidate address registers backwards through up to 24 predecessor edges. It recognizes register copies, displacement and brief indexed LEAs, immediate word address arithmetic, quick adjustments and simple MOVE postincrements or predecrements. Each path must prove the same register holds the requested address. A changed index, unknown entry or unresolved back edge prevents reuse. The access keeps its position and width.

After allocation, unsigned bounds and known set or clear bits can prove a longword comparison or sign test even after unrelated instructions overwrite the flags. Bounds join by taking the union of incoming ranges and retaining only common bit facts. Constant additions and subtractions require a proof that the interval does not wrap. A non-contiguous mask can disprove equality inside the numerical range. These facts also eliminate redundant low-bit masks and private unreachable correction paths.

A register BTST followed by a conditional BSET or BCLR using the same registers can become one unconditional update. Both paths report the old bit in Z. A second dynamic test or update can also supply the original test result directly. An index mask of 31 can disappear when the index dies and the removed flags are unused. Memory destinations are excluded.

`M68kLoadedCopyTests.AffineRangeBits` measures linked bytes and peak modeled cycles including RTS before and after optimization. Each target has independent size and cycle limits. Each sample checks live state, data accesses and memory contents and rejects increased modeled cycles.

| Fixture | 68000 | 68020 | 68040 | 68060 |
| --- | --- | --- | --- | --- |
| JoinLoad | 16/56 → 14/52 | 16/13 → 14/13 | 16/6 → 14/6 | 16/6 → 14/6 |
| JoinStore | 16/52 → 14/48 | 16/13 → 14/12 | 16/6 → 14/6 | 16/6 → 14/6 |
| JoinPaths | 22/62 → 20/58 | 22/15 → 20/15 | 22/6 → 20/6 | 22/6 → 20/6 |
| JoinIndex | 16/62 → 14/56 | 16/16 → 14/15 | 16/6 → 14/6 | 16/6 → 14/6 |
| JoinPost | 18/68 → 16/64 | 18/16 → 16/16 | 18/7 → 16/7 | 18/7 → 16/7 |
| JoinPre | 18/70 → 16/66 | 18/17 → 16/17 | 18/7 → 16/7 | 18/7 → 16/7 |
| RangeHole | 20/68 → 12/46 | 20/14 → 12/9 | 20/6 → 12/4 | 20/6 → 12/4 |
| RangeUpper | 22/76 → 14/54 | 22/15 → 14/10 | 22/7 → 14/5 | 22/7 → 14/5 |
| RangeLower | 20/68 → 12/46 | 20/14 → 12/9 | 20/6 → 12/4 | 20/6 → 12/4 |
| RangeSign | 18/62 → 12/48 | 18/13 → 12/9 | 18/6 → 12/4 | 18/6 → 12/4 |
| RangeMask | 18/64 → 12/48 | 18/12 → 12/9 | 18/5 → 12/4 | 18/5 → 12/4 |
| RangeJoin | 32/90 → 24/68 | 32/20 → 24/15 | 32/9 → 24/7 | 32/9 → 24/7 |
| DynamicSet | 8/36 → 4/24 | 8/10 → 4/6 | 8/4 → 4/2 | 8/4 → 4/2 |
| DynamicClear | 8/40 → 4/26 | 8/10 → 4/6 | 8/4 → 4/2 | 8/4 → 4/2 |
| DynamicToggle | 6/30 → 4/24 | 6/8 → 4/6 | 6/3 → 4/2 | 6/3 → 4/2 |
| DynamicRepeat | 6/28 → 4/22 | 6/8 → 4/6 | 6/3 → 4/2 | 6/3 → 4/2 |
| DynamicMask | 12/44 → 6/28 | 12/10 → 6/7 | 12/4 → 6/3 | 12/4 → 6/3 |

### Guarded subtraction, upper-bit reuse and single-bit extraction

A forward conditional branch can use the flags from a matching fallthrough subtraction. The destination and X must both be dead on the taken edge. NZVC agree at the original width. The subtraction can use the compared register or an existing copy. On the 68000, moving SUB.L or SUBI.L before the branch increases taken-path cost, so the longword form requires SUBQ.L.

A byte or word MOVE can omit a preceding MOVEQ, CLR.L or immediate MOVE.L when all incoming paths prove the retained upper bits already match. A full-width read between loads preserves that proof. The partial move supplies NZVC and leaves X unchanged. Indexed sources and self-copies are excluded.

A shift or rotation followed by a single-bit ANDI can become BTST on the original operand when only Z survives and the result register dies. Constant counts account for the original width, rotation wrap and arithmetic sign fill. For LSR.L with a register count and a mask of one, count bit 5 must be clear so the shift and bit test agree. The rewrite can also remove a private input copy.

All three rewrites run after allocation, shrink the sequence and use only existing registers. They introduce no stack traffic or register saves. `M68kLoadedCopyTests.CompareUpperExtract` checks independent limits for linked bytes and peak modeled cycles including RTS. Each cell shows bytes/cycles before and after optimization. Each input must preserve live state, memory contents and data accesses without increasing modeled cycles.

| Fixture | 68000 | 68020 | 68040 | 68060 |
| --- | --- | --- | --- | --- |
| SubtractLong | 12/54 → 12/54 | 12/10 → 10/9 | 12/6 → 10/5 | 12/6 → 10/5 |
| SubtractSigned | 12/48 → 10/44 | 12/10 → 10/9 | 12/6 → 10/5 | 12/6 → 10/5 |
| SubtractByte | 12/48 → 10/44 | 12/10 → 10/9 | 12/6 → 10/5 | 12/6 → 10/5 |
| SubtractLiteral | 22/74 → 22/74 | 22/15 → 16/12 | 22/7 → 16/6 | 22/7 → 16/6 |
| SubtractQuick | 16/56 → 12/48 | 16/12 → 12/10 | 16/7 → 12/6 | 16/7 → 12/6 |
| SubtractQuickLong | 18/66 → 12/52 | 18/13 → 12/10 | 18/7 → 12/6 | 18/7 → 12/6 |
| SubtractCopy | 14/58 → 14/58 | 14/11 → 12/10 | 14/7 → 12/6 | 14/7 → 12/6 |
| UpperByte | 14/56 → 12/52 | 14/14 → 12/13 | 14/7 → 12/6 | 14/7 → 12/6 |
| UpperWord | 14/56 → 12/52 | 14/14 → 12/13 | 14/7 → 12/6 | 14/7 → 12/6 |
| UpperOnes | 14/56 → 12/52 | 14/14 → 12/13 | 14/7 → 12/6 | 14/7 → 12/6 |
| UpperJoin | 20/72 → 18/68 | 20/18 → 18/17 | 20/10 → 18/9 | 20/10 → 18/9 |
| ExtractBranch | 18/78 → 12/50 | 18/15 → 12/10 | 18/7 → 12/5 | 18/7 → 12/5 |
| ExtractBoolean | 14/56 → 8/34 | 14/13 → 8/8 | 14/6 → 8/4 | 14/6 → 8/4 |
| ExtractLeft | 16/64 → 10/40 | 16/15 → 10/9 | 16/6 → 10/4 | 16/6 → 10/4 |
| ExtractRotate | 14/54 → 10/40 | 14/14 → 10/9 | 14/6 → 10/4 | 14/6 → 10/4 |
| ExtractSign | 14/54 → 8/34 | 14/13 → 8/8 | 14/6 → 8/4 | 14/6 → 8/4 |
| ExtractDynamic | 22/136 → 12/48 | 22/17 → 12/11 | 22/7 → 14/5 | 22/7 → 14/5 |

## Allocated memory operations, word counters and live register bits

After allocation the compiler can fold a cursor adjustment into the original read, write, comparison or memory update. It retains the access width and order and checks the address register, live flags, stride, instruction effects and entry labels. General cursor folding excludes A7. An explicit stack read followed by a matching stack release can use `(A7)+` instead. On a byte read A7 advances by two, just as on a word read. The dataflow model records the same stack delta. Predecrement longword stores and read-modify-write instructions keep the separate adjustment on models where folding would change the bus trace. A separated pointer load can also target the final address register directly when the old address and temporary are unobserved, including on an empty-loop exit.

When an entry branch tests a single bit and the original value remains live, the allocator can see a single read for `BTST`. It can then avoid holding the mask and a destructive copy in separate registers. Only a branch on Z consumes that test. For a count replaced by a direct calculation, the compiler drops unused initial values before assigning registers if no local or argument has a memory home.

The decoder treats immediate and register bit numbers as part of the same memory instruction. An unknown word before a branch or data boundary cannot consume the branch or the next section as its operand.

A preceding value-producing operation can supply a test's flags at the matching width. A comparison at a signed or unsigned boundary can use TST and a remapped condition when no later use needs different flags. EXT.W only describes the low word. Variable shift counts can preserve X, so a later extend operation still blocks an unsafe fold. An independent MOVEQ can run before a register operation so its result flags reach a branch without a second test. An arithmetic or logical instruction with an identity operand can disappear when the register still holds that literal and all affected flags are dead. The 68000 application pass can also remove a dead full-width copy that repeats the preceding instruction's flags.

A copy shifted left by 16 and combined with an unsigned low word can use SWAP and a word move into the original register. The compiler proves that the two inputs occupy disjoint bits, preserves the read width and address update, and adds TST.L when the whole result supplies N or Z. A live temporary or a different extend flag blocks the rewrite.

A bounded walk follows the bits changed by a mask, extension, shift or partial write through consumers and branches. It stops at unsupported operations, external transfers and calls. This permits word immediates, quick arithmetic and shorter normalization sequences when the upper bits are dead. The 68020 and later can use EXTB.L and scaled brief indexes. The 68000 and 68020 can build selected long literals with MOVEQ followed by SWAP or a narrow NOT when the required flags agree.

A DBcc counter may share the longword length load even when the caller needs a zero-extended word result. For a search that uses only the low word of the original length after the loop, the initial longword can go straight to the length register. Clearing the counter and copying the low word into it then replaces a second longword transfer. The compiler checks the upper bits on every exit. Signed word reductions can defer sign extension to the nonempty exit when the initial value fits. Shared signed sums can then use ADDA.W alongside a word XOR. Unsigned and wide initial values retain their own upper-bit semantics.

Result assignment can exchange D0 with the original result register inside a closed region, including a counted loop. The exchange covers data operands and supported brief indexes. Shorter local cases reuse a dying source or bypass register shuffles. Three moves through a dead temporary can become a single EXG. An independent counter update between the moves stays in the loop. Empty-loop defaults can go straight into D0 when the nonempty path overwrites the old temporary before reading it. A copied argument can be updated in place, even across the first block marker, when no branch can bypass the copy. A long literal and the copied operand can use an immediate instruction. On the 68000, three short moves also allow a byte to be zero-extended while preserving the original longword flags. These changes use the allocated registers without adding spill slots, saves or restores.

A canonical boolean followed by SEQ or SNE can collapse to one comparison result. A low-bit test can use the carry from a byte shift when the shifted byte is dead and the new flags have no other observers. On the 68020 the immediate bit test costs less. A shared commutative operation may precede the predicate when the other input can hold the result and all reads on both paths can be renamed safely. A register copy and a branch to a single operation followed by RTS may instead use the original operand and return directly in the same space.

A private helper that reads a longword at a fixed address can expose that read directly to its caller. This includes ordinary nonvolatile pointer reads. The optimizer keeps each access at its original call site, even when a value is discarded or the same helper is called twice. It respects explicit inlining exclusions. A final read can become the source of a commutative operation if the result register can hold the earlier partial result without crossing an entry or changing access order.

A comparison can use the original memory operand directly. Exchanging operands requires reversing the consumer and checking every other live flag. A register comparison must have register-direct addressing before a preceding constant can replace its operand. For a test and update of the same bit, BSET, BCLR or BCHG can report the old bit in Z. When a full-width addition or subtraction leaves C equal to X, a cleared result register and ADDX.B can capture the carry or borrow.

On a private zero edge of a long test or load, the tested data register is already clear. A partial write can reuse it without a second MOVEQ. A byte or word copy into a cleared register can replace a mask when the sign of the narrow result is unobserved. The 68040 and 68060 can use an in-place ANDI.L for a copy that would otherwise return to the original register. Neither change narrows the original memory read.

### Loops and addressing modes

A loop starting at zero can put its comparison at the bottom when the first test is known to succeed. The pass proves that no outside edge can enter the body, that the increment reaches the comparison and that a call preserves the counter. This retains the original trip count and any copy of the index used inside the loop.

A short `DBcc` search can reuse its own counter for the returned mask. An early match leaves the high byte clear and exhaustion leaves the low word at $FFFF. A byte `Scc` sets the low byte, then a word negation or increment produces the requested Boolean. A one-way arm can also reuse the zero known from a preceding comparison.

A zero-terminated scan can load its base into the result register before copying it to the cursor. For byte lengths, adding the final cursor to the complemented base discounts the terminator. For signed pointer differences, shifting discards the low bits from the extra word or longword. A logical shift with a final decrement keeps that decrement to preserve wraparound at zero.

For a 1:2:1 filter the pair sums a+b and b+c share the middle sample. Unsigned filters can retain the carry from each addition with `ROXR` where that lowers the cost. The compiler can also compute a four-sample mean from a+b and c+d and retain b+c for the next iteration. Reusing earlier samples requires the sliding-window option. Without that option the compiler retains the original read order, including for overlapping buffers.

On the 68020 a pair of short forward branches can replace two word branches without moving a loop off its longword boundary. A fixed transfer can execute its first iteration in an existing alignment slot. The compiler adjusts the counter and keeps the remaining iterations on the original back edge. A single unused slot can also hold a return constant or the initial negation for a scan.

A loop ending in a quick increment or decrement can use that operation’s zero flag for the next iteration. Only the original entry needs the zero-trip test. The step and test must use the same register and width, and the changed carry and overflow flags must be dead on both successors.

A signed test against 1 or −1 can use a zero test and a remapped condition when a MOVEQ supplies the comparison operand and its register dies at the compare. If a positive MOVEQ starts a signed countdown, the first iteration is known to execute. The compiler moves the test below the decrement, keeping TST.L and BGT if another entry, a write or an opaque call could change the counter. This handles the subtraction of one from INT_MIN. For a preserved counter the decrement alone sets all required flags. The 68000 can use SUBQ.W because the upper word stays zero.

The counted-loop matcher handles preheaders laid out after the body, lengths returned in zero-extended form, signed scaling, full-width products on the 68020 and later, and cursor copies needed only on exit. A setup value can be skipped on subsequent DBcc iterations if the next partial write replaces every bit that can reach a consumer. The 68020 checks how many words disappear before an aligned header. Two independent savings can be paired to avoid executing a new alignment NOP.

After register allocation, a fixed register-only sum of an arithmetic progression can use `n * base + stride * n * (n - 1) / 2` plus its initial value. For wrapping 32-bit arithmetic, a count between 2 and 256 can scale the base with one shift or with two shifts and an addition or subtraction. The multiplier must have the form `2^k` or `(2^k ± 1) * 2^j`. The compiler checks every incoming edge and rejects calls, memory accesses, observable flags, or an index, limit or updated sample needed after the loop. For a leaf method returning a sum, the same proof can remove the loop before allocation. An input read that was already outside the loop remains in the entry block. Before allocation the compiler can also split `base + i` or `base - i` into a scaled base and a constant bias, including a separate block for the index increment. Where a longer shift sequence would grow the code, the 68040 and 68060 can use a native long multiply. The 68000 and 68020 keep the loop for those cases.

Rectangular transfers can reuse a proven dead pitch register for the gap to the next row. The optimizer also checks the saved column bound and any private temporary frame before simplifying a rotated pair of loops. Rolling windows accept longer constant spans. Signed byte streams accept either two extensions or a single EXTB.L on CPUs that support it. Signed word filters can accumulate through MOVEA.W and ADDA.W. Distance loops use the subtraction's carry or signed condition to obtain an unsigned magnitude, including the difference between signed extremes. Reusing earlier samples, widening memory accesses, and native memory updates retain their respective memory policy gates.

For dense switches a single unsigned comparison covers negative and out-of-range indices. Pure integer arms can use byte, word or long result tables. Indexed access on later targets can select a scaled word index, including for palette and histogram accesses. When final placement keeps the table within a signed byte of the index extension word, a PC-indexed read can replace the table address and load. This removes four bytes without shifting any later loop off a longword boundary. Independently entered instructions, ordinary address users and reordered HUNK layouts keep the separate address. For eight signed or full-width results, `SUBQ.L #8` can check the bound and leave an index from −8 to −1. The linker adds the table length to the displacement only when the adjusted value still fits. On the 68020 it also recognizes a MOVEQ and register compare when the scratch value dies on both paths and saving a word preserves all later alignments. Unsigned byte and word results keep their zero upper bits. An indirect dispatch can also read a jump target directly from the PC-relative table while retaining every control-flow edge. Branch relaxation and return merging protect address-taken instructions, including references through label addends.

A masked length can count down in its original data register while an ascending sample advances by the base or by one. This handles several consumers of `base * i` or `base + i`, including a checksum alongside one or more sums. The proof covers a native long multiply and the 68000 software product sequence. All removed temporaries, flags and loop-control registers must be dead on exit. A separate index or descending sample can use the original sample temporary. A base that is already assigned and dead on exit can advance in place when no other operation needs its original value.

A loop over an unsigned longword length can use SUBQ.L and BNE when the length is dead on exit. If the body reads the ascending index, the two counters advance independently. A reduction that returns zero on empty input can branch on the initial length copy before clearing the accumulator. The body retains the original read widths, addresses and iteration order. A private argument that already holds the correct result on the zero path can skip a round trip through a saved register.

A zero-seeded counter that increments once for each decrement of a second unsigned input until either input runs out can use an unsigned minimum. A one-based sum or bitwise reduction over `i + 1` can count from the bound down to one when neither the index nor its temporary escapes. A separate enabling condition stays outside the countdown.

For two induction variables the compiler can count down in the length register and update a scaled index by its stride. An invariant part of a register-only sample can be computed once on the nonempty path. An unused counter no longer needs to advance alongside a constant step. Where only the final value matters, a shift and an addition or subtraction replace the entire loop. A live final index can instead take the original masked length before the loop. A reduction over just the indices can run in descending order when the operator is commutative or repeated subtraction gives the same wrapping result.

When a reduction adds `stride * i + bias` on each iteration, the computed term can advance by the stride. For a unit stride, seeding the sum with `(bias - 1) * n` and adding the countdown from `n` through one can remove a second register update. On the 68040 and 68060, an even stride also permits a single low product `n * ((stride / 2) * (n - 1) + bias)` with wrapping longword arithmetic. These shortcuts require dead intermediate values and a safe zero-trip path. A separate read in the body must keep its execution count and position.

For a product sum starting at index zero the multiplier is the triangular number `n * (n - 1) / 2`. Through 256 terms it fits a positive signed word. The replacement preserves the input width and signedness. For a power-of-two count, XOR with a constant permutes the low index bits. Each low bit is set in exactly half the indices, so the compiler can also compute wrapping sums of bitwise AND and OR directly. Each formula includes the original seed.

Internal register-only calls can use the argument list to determine which volatile registers are dead. Tail transfers also keep the caller's restored registers and reserved bases live. A branch replaced with a direct return inherits the return's register and flag requirements. Unknown conventions retain the full barrier. A short absolute read can go straight into an argument register. Within a basic block, repeated calculations of the same displaced address can share a register when all intermediate reads and writes keep their width and order.

A rotated reduction can share one increment between the next index and an update of the sum. A narrow operation must see the same low bits, and a live X must come from the same arithmetic. Even when the entry block is separate, a one-based reduction can copy the bound to the index and branch on that copy's flags at the latch. A signed loop skips negative counts. For an ascending index with multiple accumulators, the independent seeds execute before the zero-length guard so the empty case still returns each initial value.

A tail countdown that exchanges two registers once per step depends only on the low bit of its input. Testing that bit and executing EXG at most once handles the entire unsigned range, including zero and `0xFFFFFFFF`. A body that adds or subtracts the old counter value still executes in descending order. Both folds require a private loop, dead scratch registers and dead exit flags. The 68020 keeps the zero guard when a parity test alone would slow that path.

Returning calls with known effects can stay in a counted loop when they leave the index, bound and stack position intact. The compiler keeps frame addresses and fixed stack reads in their original order relative to calls and stores. When only the argument uses `base + i`, the base can advance one step per call and a separate long count can run down to zero. Signed negative lengths still skip the loop. The 68020 retains the original control flow where rotation could require extra alignment.

A fixed-count stream that rereads the last or next element can use the advanced pointer. A single postincrement per iteration and a known DBRA count determine the displacement. A last-element read uses predecrement, preserving the memory read even if another stream aliases it. Both pointer values must be dead on exit.

A guarded reduction can keep its seed, loop value and final arithmetic in one data register. If two signed byte extrema are subtracted, their difference fits in a signed word. The 68000 can extend the difference once. For signed word extrema a word source for `SUBA` supplies the sign extension. When returning the winning index, the upper word of the original length cancels against the same upper word in the saved countdown value. The mask remains when the normalized length or its flags have another consumer. The final index calculation can add the difference to the existing −1 sentinel when the loop preserves it and the resulting carry and extend are dead. A reduction that stops updating at a fixed unsigned limit can stop iterating at that limit too. A guarded DBEQ tests both the remaining length and the cap. A repeated AND or OR with the same input needs only one operation. Byte and word AND reductions keep the full empty result and can initialize only the low bits after the length test on the 68000 and 68020. On the 68040 and 68060 a repeated wrapping addition or subtraction can use a long multiply followed by a single update.

For a fixed scan, the instruction setting up DBRA can supply the constant for the final index calculation. The unmodified count must fit in a register that stays free across the entire scan. A small complement or a short increment can also construct a word count just outside MOVEQ range. The comparison and update use the original element width. For counts near 65,536, the initial counter and the no-match sentinel can use the same signed representation. DBRA leaves the high word intact. Subtraction still gives the full index because both operands have the same high-word adjustment. The compiler can also derive the counter from the sentinel in an address register. The 68020 selection accounts for loop padding.

At exactly 65,536 iterations a winning index can be recorded as its full complement. DBRA preserves the upper ones from MOVEQ #-1. A zero sentinel becomes -1 on the final NOT.L. The scan for a zero terminator can return its postincremented address minus one element directly. Pointer differences from that scan are exact multiples of the element width, so signed division by the element width needs no rounding correction.

The 68000 and 68020 run-length encoders can detect a full packet when the byte counter wraps, undoing the increment on a mismatch. The last byte ends a packet without probing the next address. The 68040 and 68060 retain the explicit limit comparison to avoid an extra operation on mismatch. The tests cover constant runs, mixed runs and distinct neighboring bytes, including lengths around 255 and 65,535.

For signed word distances on the 68020 and later, an address register can sign-extend both operands through `MOVEA.W` and `SUBA.W`. This preserves a 17-bit difference for the long multiply. The data register freed by this choice accumulates the result and supplies the same comparison to an early-exit DBcc.

Signed averages account for overflow before rotating the sign bit into the result. A clamp can reuse the comparison with the sign-extended candidate to select the proper limit. Word and long multiword loops can keep carry or borrow in X between limbs. No loop pass may insert a flag-changing operation between an extend producer and its consumer. A running total in D0 can remain there while a dead scratch register supplies a shifted copy to a store. The unshifted result stays available for the next window and the final return.

For a byte prefix sum the accumulator can occupy the result register throughout the loop. The load uses a separate zero-extended byte register, and the narrow store reads the low byte of the running total. The empty path still returns the seed. Quick operations with a brief word index observe only its low word.

For an aligned loop, a word branch over the body followed by compiler-owned padding can shrink by four bytes. A short branch replaces the word branch and the NOP. The end marker of the preceding block follows the new instruction boundary. Return addresses, independent labels, addend references and unrelated analysis anchors protect the original words.

For a guarded count, the successful iterations must form a prefix. A fixed power-of-two step usually needs just a bias, a logical shift and a comparison with the trip bound. The bias is subtracted before shifting to keep all 32 input bits. When a step can cross zero, the low bits identify the residue class. If it contains no value at or below the floor, all iterations succeed. A unit step with an equality stop uses the wrapping difference. Signed comparisons retain a signed guard. A bound that decreases once per success limits the prefix to `n - (n >> 1)`. The zero-trip path and any outer guard retain their input reads. If a failed comparison exits and the old input dies there, subtracting `floor + 1` can set the carry flag for both the test and the update. A live final index of an otherwise complete loop is the original trip count.

An update that accumulates the index sums the integers from zero through `k - 1` for a successful prefix of length `k`. On the 68040 and 68060 the compiler forms `(k >> 1) * ((k - 1) | 1)`. Dividing the even factor before multiplication preserves bit 31. The 68000 and 68020 keep the additions and exit on the first failure if all subsequent tests are guaranteed to fail. The same proof can remove the inactive suffix of a variable-step loop. Any guest accesses inside a successful update still execute in order.

A loop whose only live output is overwritten on every iteration can return the last value directly. The initial result still applies on an empty range. For linear updates, the compiler combines the step with the iteration count using wrapping arithmetic at the original width. A repeated XOR by a literal uses parity. An invariant AND or OR needs only the first nonempty iteration. Fixed sums can reuse a previously hoisted call or load without duplicating it. Repeated guest reads must still execute the original number of times.

For an unsigned index ranging from zero up to but excluding `n`, a conditional overwrite with an invariant value needs only the first matching index. For `(i & mask) != 0` that index is `mask & -mask` when the mask is nonzero. A count over the same range can use a prefix, a suffix, or residues modulo a power of two. Subtracting the first match before shifting avoids overflow near `uint.MaxValue`. For example, the number of odd indices is `n >> 1` and the number of even indices is `n - (n >> 1)`.

For a conditional assignment of the index itself, the compiler uses the last matching index. A prefix caps that index. A low-bit equality rounds down to the last complete period after the first match. For a failed masked inequality, the previous match lies immediately before the run of equal masked values. All three calculations retain the original result for an empty range or a range without a match.

A repeated read on alternating iterations can still produce a different value on every access. The compiler counts the matching indices and runs the read once for each, in order. When an immediate long shift supplies the count, its zero flag also supplies the entry test.

For a private scalar function counting down to zero, constant adjustments to both the argument and the recursive result can be combined. For example, `f(n, x) = f(n - 1, x + 1) + 1` with `f(0, x) = x` returns `x + 2*n`. The update `k - f(n - 1, x)` cancels in pairs. A depth-dependent term can be accumulated in a loop. A repeated read during the return path needs exactly one ordered access per level, including zero accesses at depth zero. The compiler checks the direct self call, unsigned stopping rule, base case, argument copies and wrapping integer operations before changing control flow.

A reduction over a scaled induction variable can advance the sample by the scale with ADDQ. It keeps the original index or bound when the latch or exit still needs it. A load that already establishes the empty-loop flags can replace a separate test. The 68000 can keep CMP.L for the latch when it costs less than a separate countdown.

A running term can start in an address register and advance in a data register. This lets several reductions share an increasing or decreasing term, even when the 68000 would have needed a software product in each iteration. A separate index update can disappear if the counter alone controls the loop and the index and its flags are dead. The entry guard still handles a zero count. For selected scans on the 68000 and 68020 a mask can use an existing temporary and a register AND inside the loop for the same total byte count as an immediate AND.

### Arrays and scaled offsets

The compiler can form a constant address and its successor directly. When two reads are a single stride apart, one postincrement or predecrement can supply both addresses. Each access keeps its original width and position in the memory trace. Two row cursors can share the scaled column count when they have the same element size.

On the 68020, 68040 and 68060, comparison and bit-stream loops can store a full byte mask with `Scc (An)+`. The 68000 keeps the register form because a memory `Scc` would also read the destination. Aligned zero fills on the 68040 and 68060 can clear widened elements directly. On the 68020 the register store costs fewer modeled cycles. For a register-supplied byte fill on the 68060, zero extension and a multiplication by `$01010101` form the repeated longword in the same twelve bytes as the shift and copy sequence. Only the low product is needed. See [MC68060 User’s Manual, table 10-9](https://www.nxp.com/docs/en/data-sheet/MC68060UM.pdf#page=312).

A static structure field can stay in its assigned register between a store and a later read, including across one private branch. The analysis checks field offsets, widths, register writes and parallel copies. It stops at calls, volatile accesses and possible aliases. The store itself stays visible to other code.

A known nonnegative array length can provide a constant allocation size if the full size including the runtime header fits an unsigned longword. Both the allocator request and the header use the checked size, even if the call clobbers the scratch register. Dynamic lengths retain the overflow checks. A displacement divisible by a power-of-two scale can use a quick increment or decrement before scaling when carry, overflow and extend are dead.

An immediately matching 32-bit array read after a successful 32-bit element store can reuse the stored value. The proof follows plain copies of the array, index and value in one block. It requires the value to remain live and stops at another memory access, an exception handler or a volatile operation. For a fixed loop storing its own index and summing the same indices, the sum register can count down with DBRA. The stores use postincrement in the original order. After the last store the compiler writes the triangular sum directly. The count is limited to 2 through 128 so that MOVEQ initializes the entire counter and the sum fits a word.

### Frame and register pressure

For an empty input, an index search can return a sentinel such as −1 directly from D0. On the 68020, the compiler can shorten the sentinel setup and eliminate a separate cursor copy together. Removing both words preserves loop alignment. Moving the pointer read into an address register requires that the incoming pointer register and the old temporary are unused on the empty path. The read itself keeps its original position and width.

A reduction can put its running value directly in the return register, including when a sample or countdown originally occupied that register. Only an unused volatile register can take the temporary, and every affected path must observe the same live values and flags. The 68040 and 68060 can combine a signed byte extension and a word address update into `EXTB.L` and a long data-register update. The original form is faster on the 68020.

For a straight-line reduction that spills on its first allocation, the compiler can move pure integer arithmetic to the point where its inputs are available. It keeps all native reads in order, rebuilds liveness and interference, and retries allocation. The compiler rejects any schedule that leaves a spill or increases the set of saved registers or the number of copies. Calls, volatile operations, checked arithmetic and managed references exclude this case. Loop setup can write values directly into their final registers. A zero or all-ones operand can disappear across a call that demonstrably preserves it, provided the operation is an identity and its altered flags are dead.

An initial clear of a private stack longword can disappear when direct scalar field stores overwrite all four bytes before any observation. The proof stops at calls, safepoints and control transfers. For a small freestanding frame without collection or exception handling, a direct static call with no arguments can precede the overwrite if no local address has been formed and the call cannot observe the caller’s frame. It excludes exception handlers, garbage collector roots, unknown pointer uses and volatile stores, and leaves large runs of frame clears to their existing size comparison.

For a single remaining clear in a small fixed frame, the same byte
coverage can leave just one byte or one aligned word to initialize.
The offset follows big-endian memory order. The clear keeps its
displacement encoding and needs no scratch register. Offset zero stays
eligible for allocation by predecrement. Grouped clears, managed roots
and exception frames keep their existing initialization plans.

When a caller initializes a private frame slot through a direct call, a straight-line callee must write every byte before any read. The proof tracks field offsets, widths and padding. It rejects escaping addresses, unknown accesses and managed references. Two halves taken from the same longword can initialize a fresh aligned stack slot in one store. This transformation applies only to the private slot.

After register allocation, separate return paths can drop a common save if no path writes the saved register. All restores must match the save, with no outside entries, other stack accesses or uses of the flags produced by the removed instructions. A short XOR mask can apply directly to a dying argument before a final addition, freeing a temporary register. A dying transfer from an address register into a data register for a long comparison can use CMPA.L if the compared values and required flags are unchanged. Where the 68020 would need new alignment padding, adjacent absolute references can be shortened together if their combined saving preserves loop alignment.

For a private temporary in a register-only leaf, the compiler first looks for a call-clobbered register unused throughout the body. It respects both halves of a wide result and any promise to preserve D1. A sum can instead live in A0 or A1 if the flags set by the original addition or subtraction are dead. An index can take over a limit register when the limit only feeds comparisons and can move to a free address register. A zero seed can use SUBA, or MOVEA.W on the 68020 when the shorter instruction would put alignment padding inside the loop. A full input copy can also let the two registers exchange roles, removing the final return copy even when both inputs are needed.

A register-only leaf with no calls, stack references or external entries can narrow a matched MOVEM pair to registers the body still writes. One remaining register can use ordinary stack moves when their condition codes are dead. When the last clobber disappears, both instructions can go. The stack update matcher requires an unchanged address and checks the live flags after the final store. A fixed stack displacement can retain a DBRA loop around an internal call, provided the frame stays balanced and the bound is independent of every access. When a saved data register holds a copied argument, its uses can stay in the original argument register if every path through the uses includes the assignment and no later instruction needs that argument register.

A small private helper that reads a fixed guest address can be expanded at its call site. The compiler restricts sharing to cases where the direct reads fit in the space of the calls and helper. Each access still executes at its original point, including repeated reads and discarded results. The absolute short form needs a sign-extended 16-bit address. Address folding also checks the effective address after applying any displacement. A fixed store can keep its value in a register while the address becomes part of the store instruction. A constant added to or subtracted from an address register can fold into the base if the offset register and the flags it produced are dead. Several nearby accesses can share one base. Independent absolute accesses remain when sharing would cost more bytes or cycles.

A long absolute operand that fits after sign extension can use the shorter encoding in a move, comparison or arithmetic instruction. The 68020 retains the long form of a word load into an address register when it costs fewer modeled cycles. When shortening an address would require a new alignment NOP before a 68020 loop, an absolute long operand can instead replace a MOVEA.W and indirect read in the same six bytes. The encoding sign-extends the original literal and keeps the read width. The compiler checks the path to the loop and the lifetime of the address register. Commutative arithmetic can read directly into the original accumulator when the saved copy dies. The 68020 loads and negates a longword at an absolute short address when this costs one fewer cycle than subtracting it from zero. For a zero added to or subtracted from itself, removing the operation must also preserve the explicit clearing of the extend bit.

A literal address that is still in a register after an intervening use can supply a second address. Small differences use ADDQ or SUBQ on the address register. A signed displacement that replaces a long immediate can use LEA. The original literal's sign extension and the 32-bit wrapping difference both matter. An intervening write to the register, including a cursor update, ends the proof.

After tail-call conversion the private argument assignment can put a returned accumulator directly in D0. A shared return value can use D0 across a second branch arm when neither arm needs the old D0 and both reach the same return. The compiler keeps a call's word displacement if removing the following jump would otherwise leave a short displacement of zero.

A frame load that supplies a branch can also supply the value and flags in a private successor. The optimizer checks the stack base, displacement, access width, instruction effects and every incoming edge. A store through a locally computed field address can supply an immediate reload of that slot when neither address register changed.

An incoming D0 argument can stay in the return register through two exits if their short-lived constants can share D1. The allocator checks interference and all previously coalesced copies first. For a private integer helper that returns a masked or logically shifted value, every return must write the full register and prove the requested range before the caller can omit a narrowing conversion.

A byte, word or longword load sets the same flags as a test of the loaded register at that width. The compiler can move an independent register copy before the load, then omit the test. This also works for a displacement, a brief index, postincrement and predecrement. A copy that writes the index, reads the updated address or depends on the loaded value stays in place. The compiler checks entry points, alignment and the register state consumed by indirect jumps.

A reversed subtraction can use a dying data operand as the destination and copy the result to the return register. This removes a trip through an address register. The final move preserves the original NZVC result and the compiler requires X to be dead. Addition can operate on the return register directly if carry and overflow are dead too.

### Exception dispatch and register restoration

The dispatcher looks up the first matching return address in the unwind table. A single entry needs one comparison. For up to 128 entries the counter fits in MOVEQ. The 68020 uses SUBQ.B and BNE for these short tables and a long decrement for larger ones. The other targets can use DBRA for up to 65,536 entries. On the 68000, starting indexes 65,408 through 65,535 also fit in a sign-extended MOVEQ because DBRA reads only the low word. A narrow table still checks the full relative address before comparing low words.

If every frame has a four-byte adjustment and none uses a dynamic stack, reading the return address with postincrement computes the frame base. Otherwise A0 holds the cursor during the table search. For a table with dynamic frames the dispatcher moves the cursor to D0, reads the descriptor in A0 and chooses between the saved A5 anchor and the adjusted cursor. It stores the frame base before invoking an initializer cleanup. An identical frame size with no saved registers allows a constant stack advance without reloading the descriptor. The collector retains its existing metadata layout.

Static frames can copy an absolute descriptor straight into the exception context. If no cleanup needs the row base, `CMP.L (A1)+,D1` consumes the return address and reading the descriptor advances A1 to the state field. The miss path accounts for the bytes already read. Relative entries and rows with cleanup retain the original row address.

A single nonempty handler target allows a direct branch. If some rows only unwind, the dispatcher tests the state field at its stored width first. For multiple targets it branches on a zero state before forming the jump address. `ADDA.W` sign-extends a relative word offset directly into A1. The dispatcher checks the cleanup field separately, so a zero cleanup never needs an address register.

Typed catches can test the descriptor chain at the point of use when only one test is needed. Multiple tests share a helper. Exception reason checks can subtract small successive differences in D0, which is scratch until the exception object has been selected. When the protected body of one `finally` can only work on local values and has a single continuation, the compiler branches through the handler directly. A call or checked operation in the protected body, nested handlers and different continuation targets retain runtime dispatch. A straight-line method that only updates a single 32-bit integer local can also shed its exception frame before register allocation. The rewritten instructions keep their original IL offsets.

Catch handlers enter at the frame base. When the handler uses the exception or can rethrow it, `MOVE.L A0,(A1)` writes the active object there. Only a `finally` needs a pending action. Each entry into that handler sets the continuation. A collector still gets initialized root slots and the full register snapshot. The displacement form of `MOVEM.L` restores D2–D7 and A2–A6 with the exception context in A6 as the original base. The [M68000 family programmer’s reference](https://www.nxp.com/docs/en/reference-manual/M68000PRM.pdf#page=232) defines the transfer order.

In a catch-only image without a collector, handlers that all discard the exception can omit both frame slots. A built-in fault at a fixed stack depth can branch to the first matching local handler. The compiler checks the innermost region first and preserves clause order. It retains an absolute transfer until the method layout proves a short conditional branch can reach the handler. Calls that can unwind to a caller, rethrows, dynamic stack frames and cleanup handlers retain dispatch.

A return through a private integer local can pass its value in D0 when all paths write the slot immediately before the same exit. The emitter retains any required sign or zero extension. For small catch frames it checks for reads before writes from the method entry and each handler independently. Taking the address or reading a wider value prevents removal of a narrow slot's initialization.

A private dispatcher can preserve A6 alone when it has no collector and leaves the other saved registers in place. Its restore thunks update the physical registers directly. The shared interpreter and external collector keep the full snapshot. The compiler measures the private thunks before selecting a shared interpreter.

Private restore routines use scalar loads for one or two saved registers in reverse push order. Ordered saves can use MOVEM from three registers on the 68000, 68040 and 68060. The 68020 uses six registers at zero displacement and seven with an offset. Only consecutive snapshot slots share a store. This takes at least four registers on the 68020 and two on the other targets. With two scalar saves on the 68000, a frame adjustment of one to eight bytes fits in a single ADDQ. Indirect reads then save two bytes at equal modeled cost. The routines write directly through A6 unless they must restore A6 itself. The dispatcher preserves the context in D1 only when a restore could change A6. The code preserves X and adjusts the base address first if a displacement would exceed 32,767 bytes.

The optional shared application unwind helper reads the low words of the saved-byte count and the eleven-bit register mask. Frame offsets remain 32-bit. Rotating the mask puts its next bit in C without modifying X. LEA addresses the snapshot relative to A6. This shortens the helper from 62 to 52 bytes. Tests check both scalar save order and MOVEM order, including a 65,536-byte frame.

Each of 46 exception and initialization fixtures has separate limits for linked bytes and modeled cycles on each CPU. The tests also check spills, reloads, spill-frame size and register saves. Against revision `bd967672e`, `TryCatchEntry` falls from 544 bytes and 1,208 cycles to 292 bytes and 494 cycles on the 68000. It falls from 542 to 292 bytes on the other targets. Cycles fall from 275 to 115 on the 68020 and from 101 to 52 on the 68040 and 68060. The straight-line `FinallyEntry` compiles to `MOVEQ` and `RTS`, four bytes on each CPU.

### Static initialization and repeated checks

Each runtime initializer uses a byte. A negative marker allows both recursive and subsequent accesses to skip the call. A positive marker selects the cached failure wrapper. The data section packs the bytes together and aligns the following objects once. The assembly listing gives every state byte its own label.

After register allocation the compiler walks the control flow from entry, stopping at the first check of each constructed type on each path. It can remove a later check only when every path to it already passed a check. A check inside a loop that can execute zero times cannot justify dropping the first check after the loop. Methods with exception handlers or volatile accesses keep their checks.

An application without collection or exception support can initialize a four-byte static integer in the image when the entire initializer writes one literal to its own type. The compiler excludes escaped fields, explicit calls to the initializer and types with other reachable methods. Mutable storage remains writable. For an immutable field, a small literal fits in `MOVEQ`. After operand folding, a single absolute longword load can use a same-width immediate if no other relocation needs the slot.

### Arithmetic and constant evaluation

An unsigned comparison can select an even value and its successor by subtracting to set X, loading half the even value with `MOVEQ` and doubling it with `ADDX.W`. This is exact from −256 through 255. The change requires dead flags and a dead subtraction destination. A constant on the left of a comparison or subtraction can also leave the original memory operand on the right, with its index and access width intact.

The 68020 can extract a shifted signed word for Q15 arithmetic and use a static field for large right shifts. `BFEXTU` takes N from the source field, so the compiler keeps the original logical shift or mask when N is live. It also checks C, X and any count register. Short arithmetic sequences remain on the 68040 and 68060 because the documented bit-field costs differ from those in the emulator. See the [68020 timing tables](https://www.nxp.com/docs/en/data-sheet/MC68020UM.pdf#page=250), [68040 integer timings](https://www.nxp.com/docs/en/reference-manual/MC68040UM.pdf#page=306) and [68060 bit-field timings](https://www.nxp.com/docs/en/data-sheet/MC68060UM.pdf#page=316).

The two paths of a 68000 word division can share the return register through the low-word step. If all branches into that step are private and the dividend has no remaining use, placing the quotient in D0 saves the final longword copy. The divisor, order of divisions and overflow guards are unchanged.

For long shifts the compiler compares word-sized operations, exchanges, rotations and register counts. A known count can replace multiple immediate shifts. When a volatile register is dead, a `MOVEQ` count can pay for itself on the 68000 and 68020 for shifts beyond eight bits, and on later targets for shifts beyond sixteen. The 68000 can shift the remaining word after an exchange. Signed results on the 68020 and later can use `ROL.L` and `EXTB.L` to extract the high byte.

Shifts by 31 can move a single bit through X using registers already assigned to the operation. For the 68000, a logical right shift by 15 in a hot loop can also preserve bit 15 in X while moving the upper word down. These sequences check carry and extend liveness and account for the sticky zero flag of ADDX and SUBX.

A short sequence of known register values can be evaluated after allocation. The evaluator tracks which bits are defined and truncates each intermediate result to its own width. It stops at unsupported operations and keeps live condition codes. The replacement must leave just one modified register live. It must save space unless a same-size literal eliminates a word multiplication. When the result is an address displacement, a following access can also absorb it. An unchecked 32-bit conversion through an unused high half can also be eliminated earlier in the machine IR.

The 68000 product planner compares shift/add chains with partial products in base 65536. The low word of a cross product is independent of operand signedness. The planner can use either MULU.W or MULS.W for that term and absorb a negation into the combining ADD.W or SUB.W. It can reuse a multiple of the original input or the full product, or split the constant into a signed low part and a rounded high part. The emitter and callee-save analysis use the same register assignment.

For nonzero divisors that fit a word, the 68000 can divide the high half first when needed and pass the remainder to DIVU.W for the low half. A variable word divisor can try DIVU.W first and branch on overflow before extracting the result. A larger divisor exceeds the high word of the dividend, so at most 16 quotient bits remain. Constant divisors allow a tighter bound. Quotient-only and remainder-only uses omit unused work. The original managed zero and signed overflow checks remain in force.

On the 68020 and later, long multiply and divide instructions can use immediates directly. The 68020 can use shifts and additions for selected coefficients and a signed rounding correction for small power-of-two divisors. These choices account for the original register assignment and emitted length.

For a paired quotient and remainder the 68000 can split the two words of a DIVU.W result directly into the assigned output registers. Division by 65536 uses the same split. For signed division by 65536 or −65536 the high word is sign extended and only a negative dividend with a nonzero low word needs the correction toward zero. In that case subtracting 65536 from the unsigned low word gives the signed remainder.

### Regression coverage

The table compares the same 744 benchmark cases per CPU against the compiler at `fe5cad484`. Each case has a separate byte limit and modeled-cycle limit for each CPU. A case counts as improved if one or both measurements fell and neither increased. The totals sum the linked code sizes and the per-case cycle measurements for the fixed test inputs. They do not predict the size or execution time of a single application. Cycles come from Copper68k.

| CPU | Cases improved | Total bytes | Total modeled cycles |
| --- | ---: | ---: | ---: |
| 68000 | 618 of 744 | 29,458 → 23,772 | 5,773,692 → 5,661,300 |
| 68020 | 681 of 744 | 32,338 → 24,650 | 2,004,177 → 1,931,917 |
| 68040 | 661 of 744 | 30,602 → 23,586 | 706,196 → 663,242 |
| 68060 | 665 of 744 | 30,626 → 23,586 | 707,099 → 663,230 |

Selected cases show bytes/cycles. Each row names the test suite and the fixture method.

| Case | 68000 | 68020 | 68040 | 68060 |
| --- | --- | --- | --- | --- |
| Flow.Pressure | 126/520 → 78/320 | 126/93 → 78/52 | 126/45 → 78/29 | 126/45 → 78/29 |
| Selection.Config | 50/2822 → 30/108 | 52/541 → 30/21 | 50/332 → 30/6 | 50/332 → 30/6 |
| LoopKernel.Escaped | 74/1596 → 50/1144 | 70/333 → 52/268 | 72/157 → 50/105 | 72/157 → 50/105 |
| LoopKernel.Compound | 54/5880 → 36/2152 | 56/1307 → 40/599 | 54/784 → 36/204 | 54/784 → 36/204 |
| RuntimeRow.Pitched | 82/1908 → 70/1876 | 128/5089 → 74/689 | 118/1811 → 72/180 | 118/1811 → 72/180 |
| OperandCost.Products | 98/7908 → 48/1418 | 82/1135 → 50/305 | 76/365 → 50/169 | 76/365 → 50/169 |
| OperandCost.Paired | 50/3696 → 30/1130 | 56/1149 → 32/266 | 50/329 → 30/132 | 50/329 → 30/132 |
| Filter.SignedSumXor | 40/2536 → 36/2020 | 42/793 → 40/666 | 40/332 → 36/267 | 40/332 → 36/267 |
| Clamp.AbsSByte | 50/3754 → 36/2970 | 72/1822 → 36/979 | 64/1103 → 36/361 | 64/1103 → 36/361 |
| Window.FourSigned | 62/7140 → 42/5592 | 66/2137 → 44/1491 | 64/908 → 44/520 | 64/908 → 44/520 |
| Prefix.AvgSigned | 50/3956 → 40/3432 | 54/1372 → 40/1110 | 52/525 → 40/393 | 52/525 → 40/393 |
| Blend.SubLong | 38/3552 → 34/3544 | 96/3611 → 36/916 | 94/2061 → 34/328 | 94/2061 → 34/328 |
| Run.DecodePointer | 48/1992 → 44/1984 | 92/1322 → 46/725 | 84/788 → 44/233 | 84/788 → 44/233 |
| Sentinel.SquareSigned | 56/7580 → 42/6450 | 88/3551 → 42/2325 | 82/1551 → 42/456 | 82/1551 → 42/456 |
| RangeSelection.Product | 38/5976 → 10/86 | 36/2131 → 10/30 | 38/457 → 10/3 | 38/457 → 10/3 |
| LoopAndCall.CallLoop | 32/4924 → 30/4412 | 32/1165 → 30/1101 | 32/517 → 30/389 | 32/517 → 30/389 |
| LoopAndCall.Combine | 38/3226 → 28/3158 | 42/881 → 32/851 | 40/268 → 28/262 | 40/268 → 28/262 |
| ValueFlow.Index | 26/2862 → 16/72 | 30/651 → 16/15 | 26/390 → 16/6 | 26/390 → 16/6 |
| Run.Encode | 64/4650 → 54/4250 | 68/1232 → 60/1133 | 64/633 → 56/629 | 64/633 → 56/629 |
| Sentinel.EndWord | 24/1250 → 14/1212 | 26/407 → 18/401 | 24/139 → 14/134 | 24/139 → 14/134 |
| ArithmeticLoop.HighBits | 32/3892 → 28/3248 | 28/974 → 26/845 | 26/325 → 24/324 | 26/325 → 24/324 |
| Clamp.DistanceWord | 46/7198 → 36/6094 | 74/3355 → 38/2259 | 72/1421 → 36/391 | 72/1421 → 36/391 |
| EffectFlow.Observed | 112/5796 → 72/5008 | 114/1230 → 78/1167 | 108/574 → 72/466 | 108/574 → 72/466 |
| Selection.WordTable | 46/84 → 38/68 | 128/30 → 36/15 | 128/13 → 38/5 | 128/13 → 38/5 |
| RangeSelection.ArrayLoop | 840/7300 → 518/1838 | 838/1084 → 522/552 | 832/408 → 518/207 | 832/408 → 518/207 |
| Unswitch.Changing | 62/2168 → 16/66 | 70/544 → 16/14 | 62/276 → 16/6 | 62/276 → 16/6 |
| Sentinel.MaskedBins | 44/4068 → 38/3804 | 48/1241 → 36/979 | 44/331 → 36/264 | 44/331 → 36/264 |
| CallFlow.Sum | 50/1656 → 20/890 | 50/363 → 20/172 | 50/241 → 20/101 | 50/241 → 20/101 |
| CallFlow.Swap | 56/1404 → 26/100 | 56/346 → 28/22 | 56/184 → 26/10 | 56/184 → 26/10 |
| Unswitch.Rotate | 60/1902 → 26/1090 | 60/413 → 26/238 | 60/275 → 26/134 | 60/275 → 26/134 |
| Unswitch.Guard | 62/1914 → 26/906 | 66/387 → 28/177 | 62/245 → 26/104 | 62/245 → 26/104 |
| EffectFlow.LoopMask | 42/2850 → 34/2606 | 46/569 → 34/490 | 42/298 → 34/261 | 42/298 → 34/261 |
| EffectFlow.UpdateField | 90/1668 → 54/1326 | 92/340 → 58/274 | 86/192 → 54/147 | 86/192 → 54/147 |
| Unswitch.Chain | 54/1502 → 26/1360 | 58/276 → 28/243 | 54/181 → 26/168 | 54/181 → 26/168 |
| Unswitch.Twin | 54/1506 → 30/1376 | 58/276 → 34/246 | 54/181 → 30/170 | 54/181 → 30/170 |
| EffectFlow.Pressure | 90/4718 → 66/3942 | 94/904 → 66/692 | 90/631 → 66/461 | 90/631 → 66/461 |
| Factor.Guard | 50/1586 → 32/928 | 62/363 → 34/183 | 50/209 → 32/106 | 50/209 → 32/106 |
| Factor.Changing | 74/2702 → 28/94 | 86/623 → 28/20 | 74/404 → 26/9 | 74/406 → 26/9 |
| Flow.Loop | 36/1172 → 28/656 | 42/209 → 28/117 | 38/163 → 28/76 | 38/163 → 28/76 |
| CallFlow.Sink | 38/174 → 24/94 | 38/39 → 24/20 | 38/15 → 24/8 | 38/15 → 24/8 |
| Unswitch.Mix | 48/212 → 22/86 | 48/48 → 22/17 | 48/19 → 22/8 | 48/19 → 22/8 |
| CallFlow.NonTail | 54/3316 → 12/56 | 54/714 → 12/11 | 54/368 → 12/4 | 54/368 → 12/4 |
| EffectFlow.FixedPure | 34/284 → 18/96 | 38/79 → 18/22 | 34/29 → 18/7 | 34/29 → 18/7 |
| RangeFlow.LoopPhi | 36/1014 → 14/46 | 44/285 → 14/11 | 36/141 → 14/4 | 36/141 → 14/4 |
| EffectFlow.Bounded | 34/814 → 12/60 | 40/155 → 12/13 | 34/108 → 14/4 | 34/108 → 14/4 |
| Filter.FixedOddMin | 52/16536 → 34/16500 | 52/6182 → 34/6173 | 52/2067 → 36/2063 | 52/2067 → 36/2063 |
| Scan.FindZero | 40/1252 → 34/1240 | 40/533 → 34/530 | 40/141 → 34/138 | 40/141 → 34/138 |
| Window.SmoothSignedReuse | 58/4860 → 46/4080 | 62/1315 → 48/1115 | 60/656 → 46/523 | 60/656 → 46/523 |
| Window.FourWordReuse | 62/4872 → 58/4364 | 66/1253 → 58/1185 | 64/658 → 58/592 | 64/658 → 58/592 |
| RowLoop.Q15Narrow | 18/108 → 18/108 | 18/38 → 16/35 | 18/7 → 18/7 | 18/7 → 18/7 |
| Prefix.DeltaByte | 38/2792 → 36/2788 | 58/1627 → 40/791 | 58/973 → 34/327 | 58/973 → 34/327 |
| Sentinel.LengthByte | 18/1224 → 16/1218 | 20/402 → 16/399 | 18/136 → 16/135 | 18/136 → 16/135 |
| CompactLoop.FixedByteRows | 34/434 → 34/434 | 36/104 → 36/104 | 34/42 → 34/42 | 34/42 → 34/39 |
| Run.SelectValue | 22/82 → 20/82 | 22/17 → 20/17 | 22/7 → 20/7 | 22/7 → 20/7 |
| OperandCost.GuardedAdd | 674/1392 → 478/1000 | 670/315 → 476/234 | 670/106 → 476/72 | 670/106 → 476/72 |

Allocation checks cover the entry point and the compiled callees. They bound spill counts, reloads, spill-frame space and saved register bytes. Stack-free kernels also check the emitted instructions. Instruction-sequence tests compare live registers, live condition codes, memory accesses and contents with the unoptimized sequence for each input. Additional arithmetic tests cover signed limits, variable division, high-word products and the cost of each 16-bit multiplier.

## Whole-program calls

After method selection, private static helpers taking 32-bit integers in
registers can use literal arguments shared by every surviving direct call.
The compiler intersects the known arguments at each call and excludes
entry points, exports, folded aliases and address-taken methods. Unknown
values and disagreeing literals cancel the fact for that parameter.
Copies and simple arithmetic can carry the facts into branches and
switches. The existing unused-register pass removes redundant argument
setup when the corresponding formal becomes dead. The ABI stays intact
and no specialized method copies are emitted.

Raw functions are collected before any method is allocated or emitted. The
module optimizer constructs a deterministic call graph and processes strongly
connected components bottom-up. Virtual and interface calls are assigned the
closed-world target set when the metadata model can enumerate one; monomorphic
sites become direct logical calls. Framework-private virtual-shaped methods
without runtime slots remain conservative.

The general transactional inliner handles direct, single-block scalar callees.
It honors `NoInlining` and rejects recursive SCC edges, EH, `localloc`, and
safepoints. In addition to pure scalar bodies, bounded guest-memory wrappers and
attributed value-type constructors/accessors have dedicated admission rules.
Cloned instructions retain their original source origin with the caller site
appended. Nonescaping, reference-free view fields can then be promoted into
scalar values; frame forwarding distinguishes their byte ranges. See
[borrowed memory views](Compiler/MemoryViews.md) for the scope and regression checks.

General multi-block, aggregate/byref, callvirt-null-check, and EH-aware cloning
remain guarded off until their transactional clone and unwind-state paths are
implemented. Existing calls continue through the established 68k ABI staging.

Reachability starts from the entry point, exports, managed runtime and lifecycle
roots, dispatch-table targets, folded aliases, address-taken methods, and type
initializer edges. Incomplete dynamic target sets retain the compiler's full
pre-discovered dispatch closure.

## Statistics and safety

Internal per-method statistics record rounds, rewrites, removed instructions and
blocks, forwarded loads, removed stores, LICM moves, and the fixed-point cap.
Module statistics record SCCs, devirtualized and inlined calls, retained methods,
and estimated pre/post IR cost.

Every phase finishes with machine-IR verification. The pre-peephole emitter still
rejects self-moves, invalid stack round trips, missing roots, conflicting fixed
registers, and spill-allocation failures.

## 2026-08-14 corpus

The five tracked MC68000 register-allocation fixtures improved from 6,950 to
5,208 aggregate cycles (25.1%), exceeding the 10% acceptance threshold. All
seven exception-cycle fixtures and the tracked Range/Select/Where/Take/Sum LINQ
paths pass their individual budgets.

The representative code-size samples measured 5,558 bytes for IFFInspect and
4,242 bytes for MUITaskList. CopperBars emits 1,284 code bytes in a 1,348-byte
stripped HUNK, with 435 assembly instructions, 43 calls, no prohibited long
mask constants, and one retained word zero-extension mask. Across the recorded
profile samples, aggregate code changed from 11,622 to 11,534 bytes (-0.8%).

The full test assembly has seven unrelated dirty-baseline failures: two Exec ABI
count expectations, one public ABI structure cast, shadow rounding, the checked-
in compatibility ledger and profile baseline, and the optional CopperScreen DOS
diagnostic bridge. Focused optimizer, allocator, framework, exception, DOS,
aggregate, string, ABI, and CopperBars validation passes 321 tests.
