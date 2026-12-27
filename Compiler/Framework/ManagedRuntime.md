# Managed runtime model

## Scope

This document defines the runtime conventions required by the admitted .NET 10 profile. It complements the [internal compiler ABI](../InternalAbi.md), [runtime memory model](../RuntimeMemory.md), and [exception runtime](../ExceptionRuntime.md).

The runtime is closed-world and non-reflective. The compiler knows every reachable managed type, method, static field, generic instantiation, delegate shape, and platform operation before code generation.

## Numeric values and helpers

Admitted `Int64`/`UInt64` and `double` values use high:low longword pairs;
`float` uses one longword containing its IEEE bits. Calls and results follow
the [internal ABI](../InternalAbi.md), including whole-value stack overflow
when a register pair is unavailable. Managed storage retains the corresponding
target-endian value layout.

Unchecked 64-bit add/subtract/multiply, bitwise operations, masked shifts and
signed/unsigned comparisons are implemented. Full-width division/remainder use
the bundled `Integer64Arithmetic` helpers, with canonical divide-by-zero and
signed-division overflow behavior. Admitted widening and other conversion
shapes are explicit; this does not imply every checked arithmetic/conversion
opcode.

`SoftFloat` lowers single/double arithmetic, remainder, negation, comparisons
and admitted conversions to integer-only helpers. Native FPU modes retain the
same value transport and use shared runtime lowering for comparisons, negation
and conversions; native floating remainder remains unsupported. `Disabled`
rejects floating values. Numeric helpers are linked only when reachable and do
not create a general framework or runtime-discovery fallback. See
[numeric support](Net10Profile.md#numeric-support) for mode and framework limits.

## Object and descriptor layout

All managed references are 32-bit target addresses. The common object prefix is:

| Offset | Field |
|---:|---|
| 0 | type-descriptor address |
| 4 | allocation size in bytes |

Arrays and strings add a 32-bit logical length at offset 8 and begin their payload at offset 12. String payload is UTF-16 target-endian data; array payload uses the element layout and alignment chosen by the compiler.

A descriptor is the canonical runtime identity for a constructed managed type. It carries the information needed by the admitted runtime operations, including base type, interface membership, instance size, GC/reference layout, element information for arrays, and dispatch data. Descriptor addresses are stable within the linked artifact.

The layout is versioned as part of the private runtime ABI. Public package compatibility does not permit incompatible layout changes without a new runtime ABI generation.

Fixed-size class descriptors store the instance size at offset 0, the first reference bitmap at offset 4, the base descriptor at offset 8, the virtual table at offset 12 and the interface map at offset 16. Bitmap bit zero describes the first four-byte payload word at instance offset 8. A class with more than 128 payload bytes also includes the finalizer slot at descriptor offset 20 (zero when finalization is unused) and additional bitmap words starting at descriptor offset 24. The additional word count is `ceil((instanceSize - 8) / 128) - 1`. Word zero of this tail describes payload words 32 through 63; word one describes words 64 through 95, and so on. Missing references produce zero bits, including a zero tail for large reference-free boxed payloads. Inherited and constructed class layouts retain all bitmap words.

The collector reads only the tail words implied by the fixed size and advances the field address by 128 bytes per word. Small class descriptors retain their existing format; variable-size array and string descriptors continue to use their own formats. These additive class fields preserve existing offsets and ABI version. Value-type frame transport and aggregate-array element bitmaps still admit at most 32 reference positions; larger reference-bearing value layouts are rejected rather than truncated.

An admitted array of aggregates containing references uses a zero descriptor size and the `0x80000000` flag in the reference word at descriptor offset 4. Its appended fields hold element kind 2 at offset 24, element stride at offset 28 and element reference bitmap at offset 32. The collector visits the indicated four-byte reference slots within each element, advancing by that stride. Existing reference arrays retain their one-reference-per-element descriptor format; arrays without references require no element scan. These additive fields preserve the existing descriptor offsets and ABI version.

## Static initialization

Each type with runtime initialization has one state byte. Zero means initialization has yet to start. A negative value marks an initializer that is running or has completed. Recursive entry and later access both skip the call. A positive value marks failure. The runtime keeps a separate cached wrapper for each constructed type that can fail. Every subsequent access throws that same `TypeInitializationException`.

Checks are inserted only at reachable operations that require the type to be initialized. Types and state cells that are never reached are omitted.

Audited CoreLib numeric formatting paths, including stable pinned-input
StringBuilder formatting, store `CultureInfo.CurrentCulture` and
`DefaultThreadCurrentCulture` in target-owned image statics. An explicitly
assigned current culture takes precedence over the default, and an unset pair
selects the shared invariant culture. These references participate in ordinary
static GC rooting. This storage supports a single execution context;
thread/async culture flow and isolation between concurrent resident invocations
are not implemented. Named cultures remain unsupported pending target locale
data. Admission still requires the exact input/caller/layout rules in the
[binding specification](FrameworkBinding.md#stringbuilder-implementation-and-admission).

Audited Decimal formatting admits only the verified CoreLib sixteen-byte value
layout: `_flags` at offset 0, `_hi32` at offset 4 and `_lo64` at offset 8, with
no managed references. The 64-bit field uses target byte order. Logical
`Decimal.GetBits` accessors extract the significand into three words; the
formatting adapter divides these words by ten to construct a Decimal-kind
NumberBuffer with the original sign and scale. It does not reinterpret the
host-endian DecCalc union. Standard and custom UTF-16 rendering executes the
pinned CoreLib format parser and numeric renderers using verified span-owner
layouts. This includes admitted stable StringBuilder formatting; it does not
admit Decimal arithmetic, parsing or its internal union as general target
operations.

## Type tests, casts, and array stores

`isinst`, `castclass`, interface tests, and reference-array covariance use descriptors rather than public reflection metadata. A cast follows base/interface relationships encoded in the closed-world descriptor graph. Reference-array stores validate assignability before modifying the array.

Null succeeds for reference casts and fails only where the corresponding CIL operation requires a non-null value. Failed casts throw the official framework exception identity.

## Boxing and unboxing

A boxed value is an ordinary managed object:

| Offset | Field |
|---:|---|
| 0 | exact boxed type descriptor |
| 4 | allocation size |
| 8 | aligned value payload |

Boxing copies the value and preserves its exact constructed type identity. `unbox` returns a managed byref into the payload; `unbox.any` performs the required type test and copies the value. Interface dispatch on a box uses descriptor thunks that adapt the boxed payload to the value-type instance method ABI.

Only value layouts supported by the compiler may be boxed. The GC map for a box includes payload references when the admitted value layout contains managed references.

## Delegates

Delegates are immutable managed objects with a uniform invocation ABI. Their runtime data identifies the delegate type, optional closed target, invocation entry, and ordered invocation list. Single-cast delegates use an inline representation; multicast forms use compiler-known descriptors and immutable reference payloads.

The current implementation supports multicast lists up to 28 entries. `Combine` appends invocation lists, `Remove` removes the last matching subsequence, equality compares delegate type plus ordered targets and methods, and invocation returns the last result after calling each entry in order. Exceptions stop the sequence and propagate normally.

Delegate construction and calls are resolved structurally. `DynamicInvoke`, reflection-created delegates, unmanaged function-pointer conversion, and unbounded runtime delegate shapes are outside the profile.

## Aggregates and managed byrefs

Non-scalar value types are represented by a stable address to compiler-owned storage when they cannot remain entirely in registers. Whole-value copies use the exact layout and GC map. Aggregate return values use a hidden caller-provided return buffer so ownership and lifetime are explicit.

A managed byref carries compiler dataflow provenance even though its machine representation is an address. Provenance records the referent, owner needed to keep the storage alive, read-only state, and lifetime class. Array, string, box, span, and interior-field byrefs keep their managed owner live across safepoints.

The compiler rejects byrefs that escape their valid lifetime, enter unmanaged storage, merge with incompatible provenance, or are stored where the GC cannot describe them. A callee may borrow caller storage only within the verified call lifetime.

## Generics

Generic code is specialized by value layout, calling convention, GC shape, and observable type identity. Implementations may be shared only when these properties are representation-equivalent. Constructed types retain distinct descriptors and static storage even when some machine code is shared.

The closed-world model avoids runtime generic dictionaries for admitted cases. Unsupported layouts or operations are rejected during analysis.

## Strings

Managed strings are immutable UTF-16 objects. Their logical length counts UTF-16 code units. A trailing zero may be present as an implementation convenience but is never part of the string length and does not turn a managed string into a native C string.

The profile provides selected ordinal operations including indexing, equality, concatenation, substring, copying, `ToCharArray`, search, invariant integer formatting, and interpolation. Culture-sensitive operations are admitted only when the manifest names a compatible implementation; an ordinal operation must not silently become culture-sensitive or vice versa.

Important implementation properties include:

- concatenation computes a checked final length and performs at most one result allocation;
- a full-range substring may return the original immutable string;
- empty results use the canonical empty string;
- copying and search traverse UTF-16 directly without native conversion;
- integer formatting and interpolation use bounded target-side buffers and allocate only the required managed result.

### Native C-string boundary

Amiga APIs use byte-oriented, zero-terminated strings. Conversion is explicit and currently uses a validated Latin-1 contract:

- embedded `U+0000` and characters above `U+00FF` are rejected when a C string is required;
- compile-time literals may use static native data;
- short-lived calls use a scoped `CStringBuffer` with deterministic cleanup;
- longer-lived native ownership uses a disposable `CStringStorage` managed owner;
- conversion failure or native allocation failure occurs before the platform call.

Native C strings never replace managed strings inside application code. Console output that accepts a managed string uses an explicit length and therefore preserves embedded zero characters.

## Spans and memory views

The private span representation is a data address, element count, and optional managed owner. Bounds checks use the logical count, and the owner is kept live across safepoints. `Span<T>` and `ReadOnlySpan<T>` operations are admitted only for element layouts the compiler and GC can describe.

The current surface includes selected array and reference constructors, length, indexers, slicing, emptiness checks, conversions, string `AsSpan`, selected equality, and copying. Span operations do not allocate. Returning or storing a span/byref beyond its verified lifetime is rejected.

`Memory<T>` and related views retain an owning managed object plus range. Only manifest-listed members and element layouts are supported; they do not imply general support for every `System.Memory` API.

## Collections

### `List<T>`

The list implementation uses a managed array, count, and mutation version. Capacity grows geometrically, starting at four and doubling subject to checked limits. Mutation updates the version so enumeration detects modification. The admitted member set includes selected construction, capacity, indexing, mutation, searching, copying, and enumeration operations for supported scalar, reference, and selected value layouts.

StringBuilder join enumeration uses the field view only for an exact List descriptor. Admitted subclasses retain inherited or explicitly replaced public enumeration. Interface enumeration boxes a nonempty value enumerator; generic and nongeneric Current, Reset and mutation detection preserve their distinct CoreLib contracts. Empty interface enumeration uses a cached empty enumerator, while direct value enumeration keeps the List enumerator's empty/mutation behavior. Actual metadata layouts provide boxed interface dispatch and managed payload roots; synthetic value-storage layouts do not supply interface tables. Decimal List enumeration retains its released CoreLib implementation.

### `Dictionary<TKey,TValue>`

The dictionary uses target-owned parallel storage and open addressing with linear probing and a bounded load factor. Admitted key shapes include selected integral and enum types plus ordinal strings. Value shapes include selected scalars, strings, managed references, and reference-free value layouts. Enumeration and `Values` behavior are deterministic for the implementation but callers must not treat order as a public sorting guarantee.

### LINQ

LINQ support is provenance-directed, not a general `IEnumerable<T>` runtime. The analyzer admits exact source and operator chains whose layout and callback behavior it understands, including selected `Range`, `Repeat`, `Select`, `Where`, `Any`, `Take`, `Sum`, `ToArray`, `OrderBy`, and `ThenBy` cases.

Deferred operators remain deferred and invoke callbacks in .NET order. A supported terminal operation does not make an unknown producer compatible; mixed or lost provenance is rejected rather than routed through a general iterator fallback.

## Garbage collection and ownership

Descriptors, stack maps, byref provenance, delegate payloads, generic layouts, and collection storage all feed the same precise managed-reference model. Native PAL resources are not managed references and use deterministic ownership with cleanup on normal and exceptional paths.

No runtime service may infer ownership from an untyped 32-bit address. The compiler must be able to identify every managed root and interior owner at each safepoint.

The compiler emits the unwind/safepoint table in ascending return-address order after native instruction optimization. Equal addresses preserve registration order and the original root-map identifiers. Managed root walkers use lower-bound binary search, preserving the first matching site's frame adjustment and root map. The public 20-byte basic and 24-byte extended entries retain their existing field offsets; an absent address terminates the walk as before.

With `CompactApplicationGcSites` enabled, MC68000 application HUNKs using the built-in collector select private compact readers before reachability analysis. These tables retain the 32-bit count and use signed 16-bit fields: return PC relative to the table, descriptor relative to the row, exception state relative to the row, stack adjustment, root map relative to the row, and an optional cleanup pointer relative to the row. Rows occupy 10 or 12 bytes. Zero state/root/cleanup displacements mean absent. Root maps, static roots and frame descriptors keep their public layout, including dynamic-frame flags and saved-anchor offsets. Lookup checks the complete PC displacement before searching signed keys, rejecting aliases displaced by 64 KiB. Any stack adjustment or final pointer displacement outside the signed word range recompiles with the legacy readers and tables. External collector imports and other profiles/formats/CPU targets retain the public format.

`PruneApplicationLeafSites` omits return-site metadata only for direct callees whose complete machine call graph cannot throw or collect. The proof rejects opaque/native callbacks, indirect dispatch, dynamic frames, handlers and potentially throwing or collecting operations. The six raw address read/write intrinsics are recognized by their exact lowering to native memory accesses; collector entry points that inspect frames or reclaim objects remain barriers even though their bodies use these intrinsics. Recursive components qualify only when every outgoing call is proven safe. Instructions, safepoint liveness and root spills remain unchanged, and external collector configurations keep all their sites.

Immutable runtime type objects used for type-name rendering have a twenty-byte representation: the eight-byte object header, classification at offset eight, the canonical name reference at offset twelve, and default Object.ToString eligibility at offset sixteen. The reference bitmap remains two. The compiler validates the supplied ShadowRuntimeType field view against this representation. Type.ToString returns the name independently of eligibility; the internal object fallback accessor checks eligibility and throws for unsupported overrides. Eligibility is determined from method and inheritance metadata without requiring an instance layout for every type token.
