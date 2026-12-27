/*
- Copyright (C) 2026 Ilkka Lehtoranta
- SPDX-License-Identifier: MIT
 */

using System.Collections.Immutable;
using System.Reflection;
using System.Reflection.Emit;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using CopperSharp.Compiler.Backend;
using CopperSharp.Compiler.Metadata;

namespace CopperSharp.Compiler.Tests;

public sealed class M68kMachineOptimizerTests
{
	[Theory]
	[InlineData(false)]
	[InlineData(true)]
	public void CanonicalGcOwnersTraverseSharedPhiPathsAndCycles(bool distinctOwners)
	{
		var function = new M68kMachineFunction("shared-gc-owner-paths", 0);
		var block = AddBlock(function, 0, 0);
		int Owner() => function.CreateValue(CilStackValueKind.Reference,
			M68kMachineValueWidth.Long, M68kRegisterSet.Address, isGcReference: true).Id;
		var firstOwner = Owner();
		var secondOwner = distinctOwners ? Owner() : firstOwner;
		var first = firstOwner;
		var second = secondOwner;
		var joined = new List<int>();
		// Two shared inputs at each level create exponentially many paths,
		// while the number of distinct dependency nodes stays small.
		for (var depth = 0; depth < 40; depth++)
		{
			var nextFirst = Owner();
			var nextSecond = Owner();
			foreach (var value in new[] { nextFirst, nextSecond })
			{
				block.Phis.Add(new M68kMachinePhi(value,
					new Dictionary<int, int> { [0] = first, [1] = second }));
				joined.Add(value);
			}
			first = nextFirst;
			second = nextSecond;
		}
		// Close a cycle without removing either terminal owner.
		var cyclicInputs = new Dictionary<int, int>(block.Phis[0].Inputs) { [2] = first };
		block.Phis[0] = block.Phis[0] with { Inputs = cyclicInputs };
		var closedCycle = Owner();
		block.Phis.Add(new M68kMachinePhi(closedCycle,
			new Dictionary<int, int> { [0] = closedCycle }));
		var canonical = M68kByrefProvenanceAnalyzer.BuildCanonicalGcOwners(function);
		Assert.Equal(firstOwner, canonical[firstOwner]);
		Assert.Equal(secondOwner, canonical[secondOwner]);
		Assert.Equal(closedCycle, canonical[closedCycle]);
		foreach (var value in joined)
			Assert.Equal(distinctOwners ? value : firstOwner, canonical[value]);
	}

	[Theory]
	[InlineData("owned")]
	[InlineData("null")]
	[InlineData("static")]
	[InlineData("frame")]
	[InlineData("borrowed")]
	[InlineData("unknown")]
	public void ByrefJoinsSelectAnExactGcOwnerAndRejectUntrackedLifetimes(string secondKind)
	{
		var function = new M68kMachineFunction("joined-byref-owners", 0);
		var entry = AddBlock(function, 0, 0);
		var first = AddBlock(function, 1, 1);
		var second = AddBlock(function, 2, 2);
		var join = AddBlock(function, 3, 3);
		Connect(entry, first); Connect(entry, second); Connect(first, join); Connect(second, join);
		var owners = new[] { 0, 1 }.Select(_ => function.CreateValue(CilStackValueKind.Reference, M68kMachineValueWidth.Long, M68kRegisterSet.Address, isGcReference: true)).ToArray();
		foreach (var owner in owners) entry.Instructions.Add(function.CreateInstruction(M68kMachineOperation.Argument, 0, definitions: [owner.Id], argumentIndex: owner.Id));
		var addresses = new[] { 0, 1, 2 }.Select(_ => function.CreateValue(CilStackValueKind.ManagedPointer, M68kMachineValueWidth.Long, M68kRegisterSet.Address)).ToArray();
		first.Instructions.Add(function.CreateInstruction(M68kMachineOperation.ArrayAddress, 1, uses: [owners[0].Id], definitions: [addresses[0].Id]));
		second.Instructions.Add(secondKind switch
		{
			"owned" => function.CreateInstruction(M68kMachineOperation.ArrayAddress, 2, uses: [owners[1].Id], definitions: [addresses[1].Id]),
			"null" => function.CreateInstruction(M68kMachineOperation.Constant, 2, definitions: [addresses[1].Id], constantValue: M68kMachineConstant.Null) with { ManagedByrefProjection = M68kManagedByrefProjection.Null },
			"static" => function.CreateInstruction(M68kMachineOperation.Address, 2, definitions: [addresses[1].Id], sourceInstruction: new CilInstruction(2, OpCodes.Ldsflda, 1, 3)),
			"frame" => function.CreateInstruction(M68kMachineOperation.LocalAddress, 2, definitions: [addresses[1].Id], argumentIndex: 0),
			"borrowed" => function.CreateInstruction(M68kMachineOperation.Argument, 2, definitions: [addresses[1].Id], argumentIndex: 2),
			_ => function.CreateInstruction(M68kMachineOperation.Call, 2, definitions: [addresses[1].Id])
		});
		join.Phis.Add(new M68kMachinePhi(addresses[2].Id, new Dictionary<int, int> { [first.Id] = addresses[0].Id, [second.Id] = addresses[1].Id }));
		var safepoint = function.CreateInstruction(M68kMachineOperation.Call, 3, uses: [addresses[2].Id], isSafepoint: true);
		join.Instructions.Add(safepoint);
		if (secondKind is "frame" or "borrowed" or "unknown")
		{
			Assert.Throws<M68kCompilationException>(() => M68kByrefOwnerRooting.Insert(function, allowCallerBorrowedByrefs: true));
			Assert.DoesNotContain(join.Phis, phi => function.Values[phi.Definition].IsGcReference);
			return;
		}
		M68kByrefOwnerRooting.Insert(function, allowCallerBorrowedByrefs: true);
		var ownerPhi = Assert.Single(join.Phis, phi => function.Values[phi.Definition].IsGcReference);
		Assert.Equal(owners[0].Id, ownerPhi.Inputs[first.Id]);
		if (secondKind == "owned") Assert.Equal(owners[1].Id, ownerPhi.Inputs[second.Id]);
		else Assert.Contains(entry.Instructions, instruction => instruction.Definitions.Contains(ownerPhi.Inputs[second.Id]) && instruction.ConstantValue == M68kMachineConstant.Null);
		var keepAlive = Assert.Single(join.Instructions, instruction => instruction.Operation == M68kMachineOperation.ByrefOwnerKeepAlive);
		Assert.Equal([ownerPhi.Definition], keepAlive.Uses);
		Assert.True(join.Instructions.IndexOf(keepAlive) > join.Instructions.IndexOf(safepoint));
		M68kCriticalEdgeSplitter.SplitPhiEdges(function);
		M68kMachineIrVerifier.Verify(function);
	}

	[Theory]
	[InlineData(false)]
	[InlineData(true)]
	public void LoopByrefPhisRetainKnownProvenanceAndConservativelyMergeUnresolvedCycles(bool unknownIncoming)
	{
		var function = new M68kMachineFunction("loop-byref-provenance", 0);
		var entry = AddBlock(function, 0, 0);
		var loop = AddBlock(function, 1, 1);
		Connect(entry, loop);
		Connect(loop, loop);
		var seed = function.CreateValue(CilStackValueKind.ManagedPointer, M68kMachineValueWidth.Long, M68kRegisterSet.Address);
		var current = function.CreateValue(CilStackValueKind.ManagedPointer, M68kMachineValueWidth.Long, M68kRegisterSet.Address);
		var next = function.CreateValue(CilStackValueKind.ManagedPointer, M68kMachineValueWidth.Long, M68kRegisterSet.Address);
		entry.Instructions.Add(function.CreateInstruction(M68kMachineOperation.LocalAddress, 0, definitions: [seed.Id], argumentIndex: 0));
		loop.Instructions.Add(function.CreateInstruction(M68kMachineOperation.Copy, 1, uses: [current.Id], definitions: [next.Id]));
		var inputs = new Dictionary<int, int> { [entry.Id] = seed.Id, [loop.Id] = next.Id };
		if (unknownIncoming)
		{
			var unresolved = AddBlock(function, 2, 2);
			Connect(loop, unresolved);
			Connect(unresolved, unresolved);
			Connect(unresolved, loop);
			var unknown = function.CreateValue(CilStackValueKind.ManagedPointer, M68kMachineValueWidth.Long, M68kRegisterSet.Address);
			unresolved.Phis.Add(new M68kMachinePhi(unknown.Id, new Dictionary<int, int> { [loop.Id] = unknown.Id, [unresolved.Id] = unknown.Id }));
			inputs[unresolved.Id] = unknown.Id;
		}
		loop.Phis.Add(new M68kMachinePhi(current.Id, inputs));

		var provenance = M68kByrefProvenanceAnalyzer.Analyze(function, allowCallerBorrowedByrefs: true, out _);
		Assert.Equal(M68kByrefProvenanceKind.Frame, provenance[seed.Id].Kind);
		var expected = unknownIncoming ? M68kByrefProvenanceKind.Unknown : M68kByrefProvenanceKind.Frame;
		Assert.Equal(expected, provenance[current.Id].Kind);
		Assert.Equal(expected, provenance[next.Id].Kind);
	}

	[Theory]
	[InlineData(false)]
	[InlineData(true)]
	public void ReadonlyByrefArgumentCannotBecomeWritableThroughReassignmentOrLoopPhi(bool reassign)
	{
		using var module = new CompilationModule(typeof(CompilerFixtures).Assembly.Location);
		var method = module.ResolveEntryPoint("CopperSharp.Compiler.Tests.CompilerFixtures::ReadonlyByrefWriteTemplate");
		var function = new M68kMachineFunction(method.DisplayName, 0);
		var entry = AddBlock(function, 0, 0);
		var loop = AddBlock(function, 1, 1);
		Connect(entry, loop);
		Connect(loop, loop);
		var seed = function.CreateValue(CilStackValueKind.ManagedPointer, M68kMachineValueWidth.Long, M68kRegisterSet.Address);
		var current = function.CreateValue(CilStackValueKind.ManagedPointer, M68kMachineValueWidth.Long, M68kRegisterSet.Address);
		var next = function.CreateValue(CilStackValueKind.ManagedPointer, M68kMachineValueWidth.Long, M68kRegisterSet.Address);
		if (reassign)
		{
			var writable = function.CreateValue(CilStackValueKind.ManagedPointer, M68kMachineValueWidth.Long, M68kRegisterSet.Address);
			entry.Instructions.Add(function.CreateInstruction(M68kMachineOperation.ArgumentAddress, 0, definitions: [writable.Id], argumentIndex: 1));
			entry.Instructions.Add(function.CreateInstruction(M68kMachineOperation.Copy, 0, uses: [writable.Id], definitions: [seed.Id],
				sourceInstruction: new CilInstruction(0, OpCodes.Starg_S, 0, 1)));
		}
		else
			entry.Instructions.Add(function.CreateInstruction(M68kMachineOperation.Argument, 0, definitions: [seed.Id], argumentIndex: 0));
		loop.Phis.Add(new M68kMachinePhi(current.Id, new Dictionary<int, int> { [entry.Id] = seed.Id, [loop.Id] = next.Id }));
		loop.Instructions.Add(function.CreateInstruction(M68kMachineOperation.Copy, 1, uses: [current.Id], definitions: [next.Id]));
		loop.Instructions.Add(function.CreateInstruction(M68kMachineOperation.Store, 2, uses: [next.Id], memoryEffect: M68kMachineMemoryEffect.Write,
			sourceInstruction: new CilInstruction(2, OpCodes.Stind_I4, null, 3)));
		var error = Assert.Throws<M68kCompilationException>(() => M68kManagedByrefTypeTracker.TrackAndValidate(function, method, module));
		Assert.Equal(M68kDiagnosticIds.UnsupportedInstruction, error.DiagnosticId);
		Assert.Contains("Write through readonly managed byref", error.Message);
	}

	[Fact]
	public void SpanElementOwnerCopyRetainsReadonlyReferentType()
	{
		using var module = new CompilationModule(typeof(CompilerFixtures).Assembly.Location);
		var method = module.ResolveEntryPoint("CopperSharp.Compiler.Tests.CompilerFixtures::ReadonlyByrefWriteTemplate");
		var function = new M68kMachineFunction(method.DisplayName, 0);
		var block = AddBlock(function, 0, 0);
		var address = function.CreateValue(CilStackValueKind.ManagedPointer, M68kMachineValueWidth.Long, M68kRegisterSet.Address);
		var owner = function.CreateValue(CilStackValueKind.Reference, M68kMachineValueWidth.Long, M68kRegisterSet.Address, isGcReference: true);
		var element = function.CreateValue(CilStackValueKind.ManagedPointer, M68kMachineValueWidth.Long, M68kRegisterSet.Address);
		block.Instructions.Add(function.CreateInstruction(M68kMachineOperation.Argument, 0, definitions: [address.Id], argumentIndex: 0));
		block.Instructions.Add(function.CreateInstruction(M68kMachineOperation.Copy, 1, uses: [address.Id, owner.Id], definitions: [element.Id]) with
			{ ManagedByrefProjection = M68kManagedByrefProjection.SpanData });
		block.Instructions.Add(function.CreateInstruction(M68kMachineOperation.Store, 2, uses: [element.Id], memoryEffect: M68kMachineMemoryEffect.Write,
			sourceInstruction: new CilInstruction(2, OpCodes.Stind_I4, null, 3)));
		var error = Assert.Throws<M68kCompilationException>(() => M68kManagedByrefTypeTracker.TrackAndValidate(function, method, module));
		Assert.Contains("Write through readonly managed byref", error.Message);
		Assert.True(function.ManagedByrefTypes[element.Id].IsReadOnly);
		Assert.Equal("int", function.ManagedByrefTypes[element.Id].ReferentType.DisplayName);
		var provenance = M68kByrefProvenanceAnalyzer.Analyze(function, allowCallerBorrowedByrefs: true, out _);
		Assert.Equal(owner.Id, provenance[element.Id].OwnerValue);
	}

	[Fact]
	public void CallAbiLoadsPlatformBaseDirectlyIntoFixedRegister()
	{
		var function = new M68kMachineFunction("direct-platform-base", 0);
		var block = AddBlock(function, 0, 0);
		var convention = new M68kExternalCallConvention(
			"Exec",
			M68kExternalBaseSource.WritableSlot,
			M68kRegister.A6,
			-552,
			SourceAddress: 4,
			SlotSymbol: "_ExecBase");
		var memoryObject = M68kMemoryModel.LibraryBaseObject("_ExecBase");
		var flexible = function.CreateValue(
			CilStackValueKind.Int32,
			M68kMachineValueWidth.Long,
			M68kRegisterSet.DataOrAddress);
		block.Instructions.Add(function.CreateInstruction(
			M68kMachineOperation.PlatformBaseLoad,
			0,
			definitions: [flexible.Id],
			memoryEffect: M68kMachineMemoryEffect.Read,
			exactMemoryAccesses:
			[
				new M68kExactMemoryAccess(
					memoryObject,
					M68kExactMemoryAccessKind.Read,
					flexible.Id)
			],
			platformBaseConvention: convention));
		int? copiedAlias = null;
		for (var index = 0; index < 2; index++)
		{
			var copySource = flexible.Id;
			if (index == 1)
			{
				var alias = function.CreateValue(
					CilStackValueKind.Int32,
					M68kMachineValueWidth.Long,
					M68kRegisterSet.DataOrAddress);
				copiedAlias = alias.Id;
				block.Instructions.Add(function.CreateInstruction(
					M68kMachineOperation.Copy,
					index + 1,
					uses: [flexible.Id],
					definitions: [alias.Id]));
				copySource = alias.Id;
			}
			var fixedBase = function.CreateValue(
				CilStackValueKind.Int32,
				M68kMachineValueWidth.Long,
				M68kRegisterSet.From(M68kRegister.A6),
				precoloredRegister: M68kRegister.A6);
			block.Instructions.Add(function.CreateInstruction(
				M68kMachineOperation.Copy,
				index + 1,
				uses: [copySource],
				definitions: [fixedBase.Id]));
		}
		block.Instructions.Add(function.CreateInstruction(
			M68kMachineOperation.Return,
			3));

		M68kCallAbiLowering.FinalizeLogicalCalls(function);

		var loads = block.Instructions.Where(static instruction =>
			instruction.Operation == M68kMachineOperation.PlatformBaseLoad).ToArray();
		Assert.Equal(2, loads.Length);
		Assert.DoesNotContain(flexible.Id, function.Values.Keys);
		Assert.NotNull(copiedAlias);
		Assert.DoesNotContain(copiedAlias.Value, function.Values.Keys);
		Assert.DoesNotContain(block.Instructions, static instruction =>
			instruction.Operation == M68kMachineOperation.Copy);
		Assert.All(loads, load =>
		{
			var definition = Assert.Single(load.Definitions);
			Assert.Equal(
				M68kRegister.A6,
				function.Values[definition].PrecoloredRegister);
			Assert.Equal(
				definition,
				Assert.Single(load.ExactMemoryAccesses).ValueId);
		});
	}

	[Fact]
	public void FrameFieldByrefCallRequiresLiveCallerFrame()
	{
		using var module = new CompilationModule(
			typeof(CompilerFixtures).Assembly.Location);
		var method = module.ResolveEntryPoint(
			"CopperSharp.Compiler.Tests.CompilerFixtures::TailFrameAliasEntry");
		var function = CilMachineIrBuilder.Build(method, module);
		M68kCallAbiLowering.FinalizeLogicalCalls(function);
		var allocated = M68kRegisterAllocatorPipeline.Run(
			function,
			allowUntrackedManagedByrefs: true);
		var call = Assert.Single(allocated.Function.Blocks
			.SelectMany(static block => block.Instructions)
			.Where(static instruction =>
				instruction.Operation == M68kMachineOperation.Call));

		Assert.True(call.RequiresLiveCallerFrame);
	}

	[Fact]
	public void DirectMultiwordBranchReturnsReuseOneHiddenBuffer()
	{
		using var module = new CompilationModule(
			typeof(CompilerFixtures).Assembly.Location);
		var method = module.ResolveEntryPoint(
			"CopperSharp.Compiler.Tests.CompilerFixtures::DirectMultiwordBranchReturn");
		var function = CilMachineIrBuilder.Build(method, module);

		var home = Assert.Single(function.ReusableAggregateReturnHomes);
		Assert.Equal(8, home.Key.Size);
		Assert.Equal(8, function.LocalHomes[home.Value].Size);
	}

	[Fact]
	public void AggressiveGuestReadMachineBodyUsesGuestMemoryIntrinsic()
	{
		using var module = new CompilationModule(
			typeof(CompilerFixtures).Assembly.Location);
		var method = module.ResolveEntryPoint(
			"CopperSharp.Compiler.Tests.CompilerFixtures::AggressiveGuestRead");
		var function = CilMachineIrBuilder.Build(method, module);
		var call = Assert.Single(function.Blocks.SelectMany(static block => block.Instructions)
			.Where(static instruction => instruction.Operation == M68kMachineOperation.Call));
		var source = call.Origin!.SourceInstruction!;
		var callee = module.ResolveMethodToken((int)source.Operand!,
			call.Origin.SourceMethod, source.Offset);
		var cached = module.ResolveMethodToken((int)source.Operand!,
			call.Origin.SourceMethod, source.Offset);

		Assert.Same(callee, cached);
		Assert.Equal("intrinsic:aptr-read-uint32", callee.ImportName);
		Assert.Null(callee.Definition);
		Assert.NotNull(call.LogicalCall);
		Assert.True(call.MayThrow);
		Assert.True(call.IsSafepoint);
	}

	[Fact]
	public void OriginRetainsSourceMethodAcrossInlineSiteChain()
	{
		var sourceInstruction = new CilInstruction(0, OpCodes.Ldc_I4_1, null, 1);
		var sourceMethod = CreateMethod("Source.Module", "Source::Value", [sourceInstruction]);
		var callerMethod = CreateMethod("Caller.Module", "Caller::Value", [
			new CilInstruction(5, OpCodes.Call, 0x06000001, 10)]);
		var function = new M68kMachineFunction(sourceMethod.DisplayName, 0, sourceMethod);
		var block = AddBlock(function, 0, 0);
		var value = CreateLong(function);
		var instruction = function.CreateInstruction(
			M68kMachineOperation.Constant,
			0,
			definitions: [value.Id],
			sourceInstruction: sourceInstruction,
			constantValue: M68kMachineConstant.Int32(1));
		block.Instructions.Add(instruction with
		{
			Origin = instruction.Origin!.AtInlineSite(
				callerMethod,
				callerMethod.Instructions[0])
		});
		block.Instructions.Add(function.CreateInstruction(
			M68kMachineOperation.Return,
			1,
			uses: [value.Id]));

		M68kMachineIrVerifier.Verify(function);

		var origin = block.Instructions[0].Origin!;
		Assert.Equal("Source.Module", origin.SourceMethodIdentity.ModuleName);
		Assert.Equal("Caller.Module", Assert.Single(origin.InlineSites).Caller.ModuleName);
	}

	[Fact]
	public void LibraryBasePromotionResolvesInlinedIntrinsicInItsSourceModule()
	{
		using var sourceModule = new CompilationModule(
			typeof(Amiga.AsyncFileCodec).Assembly.Location);
		var sourceMethod = sourceModule.ResolveEntryPoint(
			"Amiga.AsyncFileCodec::PacketAddress");
		var rawCall = Assert.Single(sourceMethod.Instructions.Where(instruction =>
			instruction.OpCode == OpCodes.Call &&
			sourceModule.ResolveMethodToken((int)instruction.Operand!,
				sourceMethod, instruction.Offset).ImportName == "intrinsic:aptr-raw"));
		using var callerModule = new CompilationModule(
			typeof(CompilerFixtures).Assembly.Location);
		var callerMethod = callerModule.ResolveEntryPoint(
			"CopperSharp.Compiler.Tests.CompilerFixtures::HelloAmigaPromotesDosLibraryBase");
		var inlineSite = callerMethod.Instructions.First(instruction =>
			instruction.OpCode == OpCodes.Call);
		var function = new M68kMachineFunction(callerMethod.DisplayName, 0, callerMethod);
		var block = AddBlock(function, 0, 0);
		var stored = CreateLong(function);
		var loaded = CreateLong(function);
		var memory = M68kMemoryModel.LibraryBaseObject("_DOSLibraryBase");
		var convention = new M68kExternalCallConvention(
			"dos.library", M68kExternalBaseSource.WritableSlot,
			M68kRegister.A6, -30, SlotSymbol: "_DOSLibraryBase");
		block.Instructions.Add(function.CreateInstruction(
			M68kMachineOperation.Constant, 0,
			definitions: [stored.Id],
			constantValue: M68kMachineConstant.Int32(0x5000)));
		block.Instructions.Add(function.CreateInstruction(
			M68kMachineOperation.PlatformBaseStore, 1,
			uses: [stored.Id], memoryEffect: M68kMachineMemoryEffect.Write,
			exactMemoryAccesses:
			[
				new M68kExactMemoryAccess(memory,
					M68kExactMemoryAccessKind.Write, stored.Id)
			],
			platformBaseConvention: convention));
		block.Instructions.Add(function.CreateInstruction(
			M68kMachineOperation.Call, 2,
			memoryEffect: M68kMachineMemoryEffect.Read |
				M68kMachineMemoryEffect.Write,
			sourceInstruction: rawCall,
			origin: M68kMachineInstructionOrigin.Create(sourceMethod, rawCall)
				.AtInlineSite(callerMethod, inlineSite)));
		block.Instructions.Add(function.CreateInstruction(
			M68kMachineOperation.PlatformBaseLoad, 3,
			definitions: [loaded.Id],
			memoryEffect: M68kMachineMemoryEffect.Read,
			exactMemoryAccesses:
			[
				new M68kExactMemoryAccess(memory,
					M68kExactMemoryAccessKind.Read, loaded.Id)
			],
			platformBaseConvention: convention));
		block.Instructions.Add(function.CreateInstruction(
			M68kMachineOperation.Return, 4, uses: [loaded.Id]));

		var statistics = M68kMemoryPromotionPass.Run(function,
			new M68kMemoryPromotionContext(
				callerMethod, sourceModule,
				new Dictionary<CilMethodIdentity, M68kMethodMemorySummary>(),
				new HashSet<M68kMemoryObject> { memory },
				new Dictionary<int, M68kHeapOwnerFacts>(), function));

		Assert.Equal(1, statistics.LoadsForwarded);
		Assert.Equal(1, statistics.StoresRemoved);
		Assert.DoesNotContain(block.Instructions, instruction =>
			instruction.Operation is M68kMachineOperation.PlatformBaseLoad or
				M68kMachineOperation.PlatformBaseStore);
		M68kMachineIrVerifier.Verify(function);
	}

	[Fact]
	public void VerifierRejectsMissingOriginForLoweredFunction()
	{
		var source = new CilInstruction(0, OpCodes.Ret, null, 1);
		var method = CreateMethod("Origin.Module", "Origin::Missing", [source]);
		var function = new M68kMachineFunction(method.DisplayName, 0, method);
		var block = AddBlock(function, 0, 0);
		block.Instructions.Add(function.CreateInstruction(
			M68kMachineOperation.Return,
			0,
			sourceInstruction: source) with { Origin = null });

		var exception = Assert.Throws<InvalidOperationException>(() =>
			M68kMachineIrVerifier.Verify(function));

		Assert.Contains("has no source origin", exception.Message);
	}

	[Fact]
	public void TypedExceptionEdgeDoesNotBecomeAPhiPredecessor()
	{
		var function = new M68kMachineFunction("typed-eh", 0);
		var body = AddBlock(function, 0, 0);
		var handler = AddBlock(function, 1, 10);
		handler.IsExceptionEntry = true;
		body.ActiveExceptionRegionIds.Add(0);
		function.ExceptionRegions.Add(new M68kMachineExceptionRegion(
			0,
			new CilExceptionRegion(
				ExceptionRegionKind.Catch,
				0,
				10,
				10,
				10,
				default,
				-1),
			handler.Id,
			[body.Id],
			[handler.Id],
			null));
		function.AddEdge(
			body,
			handler,
			M68kMachineEdgeKind.ExceptionDispatch,
			0);
		body.Instructions.Add(function.CreateInstruction(
			M68kMachineOperation.Throw,
			0,
			mayThrow: true));
		handler.Instructions.Add(function.CreateInstruction(
			M68kMachineOperation.Return,
			10));

		M68kMachineIrVerifier.Verify(function);

		Assert.Empty(handler.Predecessors);
		var edge = Assert.Single(body.SuccessorEdges);
		Assert.Equal(M68kMachineEdgeKind.ExceptionDispatch, edge.Kind);
	}

	[Theory]
	[InlineData(false)]
	[InlineData(true)]
	public void ModuleOptimizerHonorsNoInliningForSafeScalarCall(bool noInlining)
	{
		var callerMethod = CreateMethod(
			"Inline.Module",
			"Inline::Caller",
			[new CilInstruction(0, OpCodes.Call, 0x06000002, 5)],
			methodRow: 1);
		var targetMethod = CreateMethod(
			"Inline.Module",
			"Inline::Target",
			[new CilInstruction(0, OpCodes.Ldc_I4_7, null, 1),
			 new CilInstruction(1, OpCodes.Ret, null, 2)],
			methodRow: 2,
			implAttributes: noInlining ? MethodImplAttributes.NoInlining : 0);
		var caller = new M68kMachineFunction(callerMethod.DisplayName, 0, callerMethod);
		var callerBlock = AddBlock(caller, 0, 0);
		var fixedResult = CreateLong(caller);
		var logicalResult = CreateLong(caller);
		var callSource = callerMethod.Instructions[0];
		var origin = caller.OriginAt(0, callSource)!;
		callerBlock.Instructions.Add(caller.CreateInstruction(
			M68kMachineOperation.Call,
			0,
			definitions: [fixedResult.Id],
			clobbers: M68kRegisterSet.Data,
			memoryEffect: M68kMachineMemoryEffect.Read | M68kMachineMemoryEffect.Write,
			isSafepoint: true,
			mayThrow: true,
			sourceInstruction: callSource,
			logicalCall: new M68kMachineLogicalCall(
				M68kMachineCallDispatchKind.Direct,
				[targetMethod.Identity],
				[],
				[logicalResult.Id],
				false,
				origin)));
		callerBlock.Instructions.Add(caller.CreateInstruction(
			M68kMachineOperation.Copy,
			0,
			uses: [fixedResult.Id],
			definitions: [logicalResult.Id]));
		callerBlock.Instructions.Add(caller.CreateInstruction(
			M68kMachineOperation.Return,
			5,
			uses: [logicalResult.Id]));

		var target = new M68kMachineFunction(targetMethod.DisplayName, 0, targetMethod);
		var targetBlock = AddBlock(target, 0, 0);
		var constant = CreateLong(target);
		targetBlock.Instructions.Add(target.CreateInstruction(
			M68kMachineOperation.Constant,
			0,
			definitions: [constant.Id],
			sourceInstruction: targetMethod.Instructions[0],
			constantValue: M68kMachineConstant.Int32(7)));
		targetBlock.Instructions.Add(target.CreateInstruction(
			M68kMachineOperation.Return,
			1,
			uses: [constant.Id],
			sourceInstruction: targetMethod.Instructions[1]));

		using var module = new CompilationModule(
			typeof(M68kMachineOptimizerTests).Assembly.Location);
		var statistics = M68kMachineModuleOptimizer.Run(
			[callerMethod, targetMethod],
			new Dictionary<CilMethodIdentity, M68kMachineFunction>
			{
				[callerMethod.Identity] = caller,
				[targetMethod.Identity] = target
			},
			module,
			M68kCpuTarget.M68000);

		Assert.Equal(noInlining ? 0 : 1, statistics.InlinedCalls);
		if (noInlining)
		{
			Assert.Contains(callerBlock.Instructions, static instruction =>
				instruction.Operation == M68kMachineOperation.Call);
			return;
		}
		Assert.DoesNotContain(callerBlock.Instructions, static instruction =>
			instruction.Operation == M68kMachineOperation.Call);
		var returnValue = Assert.Single(callerBlock.Instructions[^1].Uses);
		var folded = Assert.Single(callerBlock.Instructions.Where(instruction =>
			instruction.Definitions.Contains(returnValue)));
		Assert.Equal(M68kMachineConstant.Int32(7), folded.ConstantValue);
		Assert.Equal(targetMethod.DisplayName, folded.Origin!.SourceMethod.DisplayName);
		Assert.Single(folded.Origin.InlineSites);
	}

	[Theory]
	[InlineData(false)]
	[InlineData(true)]
	public void RomPolicyCreditsRemovableSingleUseScalarBody(bool enabled)
	{
		var callSource = new CilInstruction(0, OpCodes.Call, 0x06000002, 5);
		var callerMethod = CreateMethod(
			"Inline.SingleUse",
			"Inline.SingleUse::Caller",
			[callSource],
			methodRow: 1);
		var targetInstructions = new[]
		{
			new CilInstruction(0, OpCodes.Ldc_I4_1, null, 1),
			new CilInstruction(1, OpCodes.Ldc_I4_2, null, 2),
			new CilInstruction(2, OpCodes.Add, null, 3),
			new CilInstruction(3, OpCodes.Ldc_I4_3, null, 4),
			new CilInstruction(4, OpCodes.Add, null, 5),
			new CilInstruction(5, OpCodes.Ret, null, 6)
		};
		var targetMethod = CreateMethod(
			"Inline.SingleUse",
			"Inline.SingleUse::Target",
			targetInstructions,
			methodRow: 2);

		var caller = new M68kMachineFunction(
			callerMethod.DisplayName,
			0,
			callerMethod);
		var callerBlock = AddBlock(caller, 0, 0);
		var fixedResult = CreateLong(caller);
		var logicalResult = CreateLong(caller);
		var origin = caller.OriginAt(0, callSource)!;
		callerBlock.Instructions.Add(caller.CreateInstruction(
			M68kMachineOperation.Call,
			0,
			definitions: [fixedResult.Id],
			clobbers: M68kRegisterSet.Data,
			memoryEffect: M68kMachineMemoryEffect.Read |
				M68kMachineMemoryEffect.Write,
			isSafepoint: true,
			mayThrow: true,
			sourceInstruction: callSource,
			logicalCall: new M68kMachineLogicalCall(
				M68kMachineCallDispatchKind.Direct,
				[targetMethod.Identity],
				[],
				[logicalResult.Id],
				false,
				origin)));
		callerBlock.Instructions.Add(caller.CreateInstruction(
			M68kMachineOperation.Copy,
			0,
			uses: [fixedResult.Id],
			definitions: [logicalResult.Id]));
		callerBlock.Instructions.Add(caller.CreateInstruction(
			M68kMachineOperation.Return,
			5,
			uses: [logicalResult.Id]));

		var target = new M68kMachineFunction(
			targetMethod.DisplayName,
			0,
			targetMethod);
		var targetBlock = AddBlock(target, 0, 0);
		var one = CreateLong(target);
		var two = CreateLong(target);
		var firstSum = CreateLong(target);
		var three = CreateLong(target);
		var result = CreateLong(target);
		AddConstant(target, targetBlock, one.Id, 1, 0);
		AddConstant(target, targetBlock, two.Id, 2, 1);
		targetBlock.Instructions.Add(target.CreateInstruction(
			M68kMachineOperation.Add,
			2,
			uses: [one.Id, two.Id],
			definitions: [firstSum.Id],
			sourceInstruction: targetInstructions[2]));
		AddConstant(target, targetBlock, three.Id, 3, 3);
		targetBlock.Instructions.Add(target.CreateInstruction(
			M68kMachineOperation.Add,
			4,
			uses: [firstSum.Id, three.Id],
			definitions: [result.Id],
			sourceInstruction: targetInstructions[4]));
		targetBlock.Instructions.Add(target.CreateInstruction(
			M68kMachineOperation.Return,
			5,
			uses: [result.Id],
			sourceInstruction: targetInstructions[5]));

		using var module = new CompilationModule(
			typeof(M68kMachineOptimizerTests).Assembly.Location);
		var statistics = M68kMachineModuleOptimizer.Run(
			[callerMethod, targetMethod],
			new Dictionary<CilMethodIdentity, M68kMachineFunction>
			{
				[callerMethod.Identity] = caller,
				[targetMethod.Identity] = target
			},
			module,
			M68kCpuTarget.M68000,
			roots: new HashSet<CilMethodIdentity> { callerMethod.Identity },
			inlineSingleUseMethods: enabled);

		Assert.Equal(enabled ? 1 : 0, statistics.SingleUseInlinedCalls);
		Assert.Equal(enabled ? 1 : 2, statistics.RetainedMethods);
		Assert.Equal(
			enabled,
			!callerBlock.Instructions.Any(static instruction =>
				instruction.Operation == M68kMachineOperation.Call));
		Assert.Equal(
			!enabled,
			statistics.RetainedMethodIdentities.Contains(targetMethod.Identity));
		M68kMachineIrVerifier.Verify(caller);
	}

	[Fact]
	public void ScalarInliningPreservesAbiPrefixCopyUsedAfterCall()
	{
		var callSource = new CilInstruction(0, OpCodes.Call, 0x06000002, 1);
		var callerMethod = CreateMethod("Inline.Prefix", "Inline::Caller",
			[callSource], methodRow: 1);
		var targetMethod = CreateMethod("Inline.Prefix", "Inline::Target",
			[new CilInstruction(0, OpCodes.Ret, null, 1)], methodRow: 2);
		var caller = new M68kMachineFunction(callerMethod.DisplayName, 0,
			callerMethod);
		var callerBlock = AddBlock(caller, 0, 0);
		var logicalArgument = CreateLong(caller);
		var abiArgument = CreateLong(caller);
		var returned = CreateLong(caller);
		var origin = caller.OriginAt(0, callSource)!;
		callerBlock.Instructions.Add(caller.CreateInstruction(
			M68kMachineOperation.Argument, 0,
			definitions: [logicalArgument.Id], argumentIndex: 0));
		callerBlock.Instructions.Add(caller.CreateInstruction(
			M68kMachineOperation.Copy, 0,
			uses: [logicalArgument.Id], definitions: [abiArgument.Id],
			sourceInstruction: callSource));
		callerBlock.Instructions.Add(caller.CreateInstruction(
			M68kMachineOperation.Call, 0,
			uses: [abiArgument.Id],
			clobbers: M68kRegisterSet.Data,
			memoryEffect: M68kMachineMemoryEffect.Read |
				M68kMachineMemoryEffect.Write,
			isSafepoint: true, mayThrow: true, sourceInstruction: callSource,
			logicalCall: new M68kMachineLogicalCall(
				M68kMachineCallDispatchKind.Direct,
				[targetMethod.Identity], [logicalArgument.Id], [], false, origin)));
		callerBlock.Instructions.Add(caller.CreateInstruction(
			M68kMachineOperation.Copy, 1,
			uses: [abiArgument.Id], definitions: [returned.Id]));
		callerBlock.Instructions.Add(caller.CreateInstruction(
			M68kMachineOperation.Return, 2, uses: [returned.Id]));

		var target = new M68kMachineFunction(targetMethod.DisplayName, 0,
			targetMethod);
		var targetBlock = AddBlock(target, 0, 0);
		var targetArgument = CreateLong(target);
		targetBlock.Instructions.Add(target.CreateInstruction(
			M68kMachineOperation.Argument, 0,
			definitions: [targetArgument.Id], argumentIndex: 0));
		targetBlock.Instructions.Add(target.CreateInstruction(
			M68kMachineOperation.Return, 0,
			sourceInstruction: targetMethod.Instructions[0]));

		using var module = new CompilationModule(
			typeof(M68kMachineOptimizerTests).Assembly.Location);
		var statistics = M68kMachineModuleOptimizer.Run(
			[callerMethod, targetMethod],
			new Dictionary<CilMethodIdentity, M68kMachineFunction>
			{
				[callerMethod.Identity] = caller,
				[targetMethod.Identity] = target
			},
			module,
			M68kCpuTarget.M68000);

		Assert.Equal(0, statistics.InlinedCalls);
		Assert.Contains(callerBlock.Instructions, static instruction =>
			instruction.Operation == M68kMachineOperation.Call);
		M68kMachineIrVerifier.Verify(caller);
	}

	[Fact]
	public void ScalarInliningDefinesFixedResultReusedAfterSuffixCopy()
	{
		var callSource = new CilInstruction(0, OpCodes.Call, 0x06000002, 1);
		var callerMethod = CreateMethod("Inline.Result", "Inline::Caller",
			[callSource], methodRow: 1);
		var targetMethod = CreateMethod("Inline.Result", "Inline::Target",
			[new CilInstruction(0, OpCodes.Ldc_I4_7, null, 1),
			 new CilInstruction(1, OpCodes.Ret, null, 2)], methodRow: 2);
		var caller = new M68kMachineFunction(callerMethod.DisplayName, 0,
			callerMethod);
		var callerBlock = AddBlock(caller, 0, 0);
		var fixedResult = CreateLong(caller);
		var logicalResult = CreateLong(caller);
		var reusedResult = CreateLong(caller);
		var origin = caller.OriginAt(0, callSource)!;
		callerBlock.Instructions.Add(caller.CreateInstruction(
			M68kMachineOperation.Call, 0,
			definitions: [fixedResult.Id], clobbers: M68kRegisterSet.Data,
			memoryEffect: M68kMachineMemoryEffect.Read |
				M68kMachineMemoryEffect.Write,
			isSafepoint: true, mayThrow: true, sourceInstruction: callSource,
			logicalCall: new M68kMachineLogicalCall(
				M68kMachineCallDispatchKind.Direct, [targetMethod.Identity], [],
				[logicalResult.Id], false, origin)));
		callerBlock.Instructions.Add(caller.CreateInstruction(
			M68kMachineOperation.Copy, 0,
			uses: [fixedResult.Id], definitions: [logicalResult.Id]));
		callerBlock.Instructions.Add(caller.CreateInstruction(
			M68kMachineOperation.Copy, 1,
			uses: [fixedResult.Id], definitions: [reusedResult.Id]));
		callerBlock.Instructions.Add(caller.CreateInstruction(
			M68kMachineOperation.Return, 2, uses: [reusedResult.Id]));

		var target = new M68kMachineFunction(targetMethod.DisplayName, 0,
			targetMethod);
		var targetBlock = AddBlock(target, 0, 0);
		var constant = CreateLong(target);
		targetBlock.Instructions.Add(target.CreateInstruction(
			M68kMachineOperation.Constant, 0, definitions: [constant.Id],
			sourceInstruction: targetMethod.Instructions[0],
			constantValue: M68kMachineConstant.Int32(7)));
		targetBlock.Instructions.Add(target.CreateInstruction(
			M68kMachineOperation.Return, 1, uses: [constant.Id],
			sourceInstruction: targetMethod.Instructions[1]));

		using var module = new CompilationModule(
			typeof(M68kMachineOptimizerTests).Assembly.Location);
		var statistics = M68kMachineModuleOptimizer.Run(
			[callerMethod, targetMethod],
			new Dictionary<CilMethodIdentity, M68kMachineFunction>
			{
				[callerMethod.Identity] = caller,
				[targetMethod.Identity] = target
			}, module, M68kCpuTarget.M68000);

		Assert.Equal(0, statistics.InlinedCalls);
		Assert.Contains(callerBlock.Instructions, static instruction =>
			instruction.Operation == M68kMachineOperation.Call);
		M68kMachineIrVerifier.Verify(caller);
	}

	[Fact]
	public void ZeroComparisonDoesNotEvictLiveIncomingD0ToD4()
	{
		var result = M68kCompiler.Compile(new M68kCompilationRequest
		{
			AssemblyPath = typeof(ZeroComparisonFixtures).Assembly.Location,
			EntryPoint = "CopperSharp.Compiler.Tests.ZeroComparisonFixtures::Entry",
			IncludedExportNames = [],
			Cpu = M68kCpuTarget.M68000,
			PeepholeOptimization = M68kPeepholeOptimizationMode.FixedPoint,
			OutputFormat = M68kOutputFormat.Assembly,
			ExceptionMode = M68kExceptionMode.Yolo,
			MemoryManagement = M68kMemoryManagement.None
		});
		var assembly = result.Text!;
		var wrapper = Assert.Single(result.Symbols.Where(static symbol =>
			symbol.Name.EndsWith(
				"ZeroComparisonFixtures::SignedWordAndZeroCompareForwarder",
				StringComparison.Ordinal)));
		var methodSymbols = result.Symbols
			.Where(static symbol => symbol.Name.Contains("::", StringComparison.Ordinal))
			.OrderBy(static symbol => symbol.Address)
			.ToArray();
		var methodLabels = System.Text.RegularExpressions.Regex.Matches(
			assembly,
			@"(?m)^C68K_method_003A[0-9A-F]+:\r?$");
		Assert.Equal(methodSymbols.Length, methodLabels.Count);
		var wrapperIndex = Array.FindIndex(
			methodSymbols,
			symbol => symbol.Name == wrapper.Name);
		Assert.True(wrapperIndex >= 0);
		var wrapperEnd = wrapperIndex + 1 < methodLabels.Count
			? methodLabels[wrapperIndex + 1].Index
			: assembly.Length;
		var wrapperAssembly = assembly[
			methodLabels[wrapperIndex].Index..wrapperEnd];

		Assert.Equal(18, wrapper.Size);
		// The Boolean temporary shares D2, requiring only one callee-save.
		Assert.True(wrapperAssembly.Contains(
			"\tmove.l\ta0,d2\r\n\tshi\td2", StringComparison.Ordinal), wrapperAssembly);
		Assert.Contains("\text.l\td0", wrapperAssembly, StringComparison.Ordinal);
		Assert.DoesNotContain(
			"\tmove.l\td0,d4",
			wrapperAssembly,
			StringComparison.Ordinal);
		Assert.DoesNotContain(
			"\tmove.w\td4,d0",
			wrapperAssembly,
			StringComparison.Ordinal);
		Assert.DoesNotContain(
			"\tmove.l\td4,-(a7)",
			wrapperAssembly,
			StringComparison.Ordinal);
	}

	[Fact]
	public void CanonicalizesScalarRightZeroComparisonBeforeRegisterAllocation()
	{
		var function = new M68kMachineFunction("zero-compare", 0);
		var block = AddBlock(function, 0, 0);
		var input = CreateLong(function);
		var zero = CreateLong(function);
		var result = CreateLong(function);
		block.Instructions.Add(function.CreateInstruction(
			M68kMachineOperation.Argument,
			0,
			definitions: [input.Id],
			argumentIndex: 0));
		AddConstant(function, block, zero.Id, 0, 1);
		block.Instructions.Add(function.CreateInstruction(
			M68kMachineOperation.Compare,
			2,
			uses: [input.Id, zero.Id],
			definitions: [result.Id],
			sourceInstruction: new CilInstruction(
				2,
				OpCodes.Cgt_Un,
				null,
				4)));
		block.Instructions.Add(function.CreateInstruction(
			M68kMachineOperation.Return,
			4,
			uses: [result.Id]));

		M68kMachineOptimizer.Run(function, M68kCpuTarget.M68000);

		var comparison = Assert.Single(block.Instructions.Where(static instruction =>
			instruction.Operation == M68kMachineOperation.Compare));
		Assert.Equal([input.Id], comparison.Uses);
		Assert.Equal(0, comparison.Immediate);
		Assert.DoesNotContain(zero.Id, function.Values.Keys);
		Assert.DoesNotContain(block.Instructions, instruction =>
			instruction.Definitions.Contains(zero.Id));
		M68kMachineIrVerifier.Verify(function);
	}

	[Fact]
	public void KeepsScalarLeftZeroComparisonBinary()
	{
		var function = new M68kMachineFunction("left-zero-compare", 0);
		var block = AddBlock(function, 0, 0);
		var zero = CreateLong(function);
		var input = CreateLong(function);
		var result = CreateLong(function);
		AddConstant(function, block, zero.Id, 0, 0);
		block.Instructions.Add(function.CreateInstruction(
			M68kMachineOperation.Argument,
			1,
			definitions: [input.Id],
			argumentIndex: 0));
		block.Instructions.Add(function.CreateInstruction(
			M68kMachineOperation.Compare,
			2,
			uses: [zero.Id, input.Id],
			definitions: [result.Id],
			sourceInstruction: new CilInstruction(
				2,
				OpCodes.Cgt_Un,
				null,
				4)));
		block.Instructions.Add(function.CreateInstruction(
			M68kMachineOperation.Return,
			4,
			uses: [result.Id]));

		M68kMachineOptimizer.Run(function, M68kCpuTarget.M68000);

		var comparison = Assert.Single(block.Instructions.Where(static instruction =>
			instruction.Operation == M68kMachineOperation.Compare));
		Assert.Equal([zero.Id, input.Id], comparison.Uses);
		Assert.Null(comparison.Immediate);
		Assert.Contains(zero.Id, function.Values.Keys);
		M68kMachineIrVerifier.Verify(function);
	}

	[Fact]
	public void FoldsIntegralExpressionAndRemovesItsDeadOperands()
	{
		var function = new M68kMachineFunction("constant-fold", 0);
		var block = AddBlock(function, 0, 0);
		var left = CreateLong(function);
		var right = CreateLong(function);
		var sum = CreateLong(function);
		AddConstant(function, block, left.Id, 20, 0);
		AddConstant(function, block, right.Id, 22, 1);
		block.Instructions.Add(function.CreateInstruction(
			M68kMachineOperation.Add,
			2,
			uses: [left.Id, right.Id],
			definitions: [sum.Id],
			sourceInstruction: new CilInstruction(2, OpCodes.Add, null, 3)));
		block.Instructions.Add(function.CreateInstruction(
			M68kMachineOperation.Return,
			3,
			uses: [sum.Id]));

		var statistics = M68kMachineOptimizer.Run(function, M68kCpuTarget.M68000);

		var folded = Assert.Single(block.Instructions.Where(instruction =>
			instruction.Definitions.Contains(sum.Id)));
		Assert.Equal(M68kMachineOperation.Constant, folded.Operation);
		Assert.Equal(M68kMachineConstant.Int32(42), folded.ConstantValue);
		Assert.DoesNotContain(left.Id, function.Values.Keys);
		Assert.DoesNotContain(right.Id, function.Values.Keys);
		Assert.True(statistics.ConstantsFolded > 0);
	}

	[Fact]
	public void ConstantBranchPrunesOnlyTheUntakenNormalPath()
	{
		var function = new M68kMachineFunction("constant-branch", 0);
		var entry = AddBlock(function, 0, 0);
		var taken = AddBlock(function, 1, 10);
		var discarded = AddBlock(function, 2, 20);
		Connect(entry, taken);
		Connect(entry, discarded);
		var condition = function.CreateValue(
			CilStackValueKind.BooleanByte,
			M68kMachineValueWidth.Byte,
			M68kRegisterSet.Data);
		entry.Instructions.Add(function.CreateInstruction(
			M68kMachineOperation.Constant,
			0,
			definitions: [condition.Id],
			sourceInstruction: new CilInstruction(0, OpCodes.Ldc_I4_1, null, 1),
			constantValue: M68kMachineConstant.Boolean(true)));
		entry.Instructions.Add(function.CreateInstruction(
			M68kMachineOperation.ConditionalBranch,
			1,
			uses: [condition.Id],
			sourceInstruction: new CilInstruction(1, OpCodes.Brtrue, 10, 2)));
		taken.Instructions.Add(function.CreateInstruction(
			M68kMachineOperation.Return,
			10));
		discarded.Instructions.Add(function.CreateInstruction(
			M68kMachineOperation.Return,
			20));

		var statistics = M68kMachineOptimizer.Run(function, M68kCpuTarget.M68000);

		Assert.Equal([0], function.Blocks.Select(static block => block.Id));
		Assert.Empty(entry.Successors);
		Assert.Equal(M68kMachineOperation.Return, entry.Instructions[^1].Operation);
		Assert.Equal(1, statistics.BranchesFolded);
		Assert.Equal(2, statistics.BlocksRemoved);
	}

	[Fact]
	public void ConstantSwitchRepairsEdgesAndPrunesOtherCases()
	{
		var function = new M68kMachineFunction("constant-switch", 0);
		var entry = AddBlock(function, 0, 0);
		var first = AddBlock(function, 1, 10);
		var selected = AddBlock(function, 2, 20);
		var fallback = AddBlock(function, 3, 30);
		Connect(entry, first);
		Connect(entry, selected);
		Connect(entry, fallback);
		var selector = CreateLong(function);
		AddConstant(function, entry, selector.Id, 1, 0);
		entry.Instructions.Add(function.CreateInstruction(
			M68kMachineOperation.Switch,
			1,
			uses: [selector.Id],
			sourceInstruction: new CilInstruction(
				1,
				OpCodes.Switch,
				new[] { 10, 20 },
				30)));
		foreach (var block in new[] { first, selected, fallback })
		{
			block.Instructions.Add(function.CreateInstruction(
				M68kMachineOperation.Return,
				block.StartIlOffset));
		}

		var statistics = M68kMachineOptimizer.Run(function, M68kCpuTarget.M68000);

		Assert.Equal([0], function.Blocks.Select(static block => block.Id));
		Assert.Empty(entry.Successors);
		Assert.Equal(M68kMachineOperation.Return, entry.Instructions[^1].Operation);
		Assert.Equal(1, statistics.BranchesFolded);
		Assert.Equal(3, statistics.BlocksRemoved);
	}

	[Fact]
	public void EmptyBlockThreadingRepairsSuccessorPhiInputs()
	{
		var function = new M68kMachineFunction("empty-thread", 0);
		var entry = AddBlock(function, 0, 0);
		var left = AddBlock(function, 1, 10);
		var right = AddBlock(function, 2, 20);
		var empty = AddBlock(function, 3, 30);
		var exit = AddBlock(function, 4, 40);
		Connect(entry, left);
		Connect(entry, right);
		Connect(left, empty);
		Connect(right, empty);
		Connect(empty, exit);
		var condition = CreateLong(function);
		var value = CreateLong(function);
		var merged = CreateLong(function);
		entry.Instructions.Add(function.CreateInstruction(
			M68kMachineOperation.Argument,
			0,
			definitions: [condition.Id],
			argumentIndex: 0));
		entry.Instructions.Add(function.CreateInstruction(
			M68kMachineOperation.Argument,
			0,
			definitions: [value.Id],
			argumentIndex: 1));
		entry.Instructions.Add(function.CreateInstruction(
			M68kMachineOperation.ConditionalBranch,
			1,
			uses: [condition.Id],
			sourceInstruction: new CilInstruction(1, OpCodes.Brtrue, 10, 2)));
		left.Instructions.Add(function.CreateInstruction(
			M68kMachineOperation.Branch,
			10,
			sourceInstruction: new CilInstruction(10, OpCodes.Br, 30, 11)));
		right.Instructions.Add(function.CreateInstruction(
			M68kMachineOperation.Branch,
			20,
			sourceInstruction: new CilInstruction(20, OpCodes.Br, 30, 21)));
		empty.Instructions.Add(function.CreateInstruction(
			M68kMachineOperation.Branch,
			30,
			sourceInstruction: new CilInstruction(30, OpCodes.Br, 40, 31)));
		exit.Phis.Add(new M68kMachinePhi(
			merged.Id,
			new Dictionary<int, int> { [empty.Id] = value.Id }));
		exit.Instructions.Add(function.CreateInstruction(
			M68kMachineOperation.Return,
			40,
			uses: [merged.Id]));

		var statistics = M68kMachineOptimizer.Run(function, M68kCpuTarget.M68000);

		Assert.DoesNotContain(function.Blocks, block => block.Id == empty.Id);
		Assert.True(statistics.BlocksRemoved > 0);
		Assert.Equal([exit.Id], left.Successors);
		Assert.Equal([exit.Id], right.Successors);
		Assert.Equal([value.Id], exit.Instructions[^1].Uses);
	}

	[Fact]
	public void LinearBlockMergeRemovesTrivialPhiAndBranch()
	{
		var function = new M68kMachineFunction("linear-merge", 0);
		var entry = AddBlock(function, 0, 0);
		var exit = AddBlock(function, 1, 10);
		Connect(entry, exit);
		var argument = CreateLong(function);
		var merged = CreateLong(function);
		entry.Instructions.Add(function.CreateInstruction(
			M68kMachineOperation.Argument,
			0,
			definitions: [argument.Id],
			argumentIndex: 0));
		entry.Instructions.Add(function.CreateInstruction(
			M68kMachineOperation.Branch,
			1,
			sourceInstruction: new CilInstruction(1, OpCodes.Br, 10, 2)));
		exit.Phis.Add(new M68kMachinePhi(
			merged.Id,
			new Dictionary<int, int> { [entry.Id] = argument.Id }));
		exit.Instructions.Add(function.CreateInstruction(
			M68kMachineOperation.Return,
			10,
			uses: [merged.Id]));

		var statistics = M68kMachineOptimizer.Run(function, M68kCpuTarget.M68000);

		Assert.Single(function.Blocks);
		Assert.True(statistics.BlocksRemoved > 0);
		Assert.Empty(entry.Phis);
		Assert.DoesNotContain(entry.Instructions, static instruction =>
			instruction.Operation == M68kMachineOperation.Branch);
		Assert.Equal([argument.Id], entry.Instructions[^1].Uses);
	}

	[Fact]
	public void DoesNotFoldThrowingConstantDivision()
	{
		var function = new M68kMachineFunction("division-fault", 0);
		var block = AddBlock(function, 0, 0);
		var dividend = CreateLong(function);
		var divisor = CreateLong(function);
		var quotient = CreateLong(function);
		AddConstant(function, block, dividend.Id, 1, 0);
		AddConstant(function, block, divisor.Id, 0, 1);
		block.Instructions.Add(function.CreateInstruction(
			M68kMachineOperation.Divide,
			2,
			uses: [dividend.Id, divisor.Id],
			definitions: [quotient.Id],
			mayThrow: true,
			sourceInstruction: new CilInstruction(2, OpCodes.Div, null, 3)));
		block.Instructions.Add(function.CreateInstruction(
			M68kMachineOperation.Return,
			3,
			uses: [quotient.Id]));

		M68kMachineOptimizer.Run(function, M68kCpuTarget.M68000);

		Assert.Contains(block.Instructions, static instruction =>
			instruction.Operation == M68kMachineOperation.Divide && instruction.MayThrow);
	}

	[Fact]
	public void DoesNotFoldCheckedUnsignedOverflow()
	{
		var function = new M68kMachineFunction("checked-overflow", 0);
		var block = AddBlock(function, 0, 0);
		var left = CreateLong(function);
		var right = CreateLong(function);
		var sum = CreateLong(function);
		AddConstant(function, block, left.Id, -1, 0);
		AddConstant(function, block, right.Id, 1, 1);
		block.Instructions.Add(function.CreateInstruction(
			M68kMachineOperation.Add,
			2,
			uses: [left.Id, right.Id],
			definitions: [sum.Id],
			mayThrow: true,
			sourceInstruction: new CilInstruction(2, OpCodes.Add_Ovf_Un, null, 3)));
		block.Instructions.Add(function.CreateInstruction(
			M68kMachineOperation.Return,
			3,
			uses: [sum.Id]));

		M68kMachineOptimizer.Run(function, M68kCpuTarget.M68000);

		Assert.Contains(block.Instructions, static instruction =>
			instruction.SourceInstruction?.OpCode == OpCodes.Add_Ovf_Un &&
			instruction.MayThrow);
	}

	[Fact]
	public void EliminatesDominatedCommonExpression()
	{
		var function = new M68kMachineFunction("gvn", 0);
		var block = AddBlock(function, 0, 0);
		var left = CreateLong(function);
		var right = CreateLong(function);
		var first = CreateLong(function);
		var duplicate = CreateLong(function);
		block.Instructions.Add(function.CreateInstruction(
			M68kMachineOperation.Argument,
			0,
			definitions: [left.Id],
			argumentIndex: 0));
		block.Instructions.Add(function.CreateInstruction(
			M68kMachineOperation.Argument,
			0,
			definitions: [right.Id],
			argumentIndex: 1));
		block.Instructions.Add(function.CreateInstruction(
			M68kMachineOperation.Add,
			1,
			uses: [left.Id, right.Id],
			definitions: [first.Id],
			sourceInstruction: new CilInstruction(1, OpCodes.Add, null, 2)));
		block.Instructions.Add(function.CreateInstruction(
			M68kMachineOperation.Add,
			2,
			uses: [left.Id, right.Id],
			definitions: [duplicate.Id],
			sourceInstruction: new CilInstruction(2, OpCodes.Add, null, 3)));
		block.Instructions.Add(function.CreateInstruction(
			M68kMachineOperation.Return,
			3,
			uses: [duplicate.Id]));

		var statistics = M68kMachineOptimizer.Run(function, M68kCpuTarget.M68000);

		Assert.Single(block.Instructions.Where(static instruction =>
			instruction.Operation == M68kMachineOperation.Add));
		Assert.Equal([first.Id], block.Instructions[^1].Uses);
		Assert.Equal(1, statistics.CommonExpressionsRemoved);
	}

	[Theory]
	[InlineData(-1, true, false)]
	[InlineData(int.MinValue, true, true)]
	[InlineData(0, true, true)]
	[InlineData(1, true, true)]
	[InlineData(int.MinValue, false, true)]
	[InlineData(0, false, true)]
	[InlineData(1, false, false)]
	public void SignedGuardRespectsUnsignedBoundary(int limit, bool negativePath, bool fold)
	{
		// x < 0 (signed) means x >= 0x80000000 (unsigned). On the
		// opposite path the unsigned range is [0, 0x7fffffff].
		var f = new M68kMachineFunction("signed-bound", 0);
		var entry = AddBlock(f, 0, 0);
		var test = AddBlock(f, 1, 10);
		var accept = AddBlock(f, 2, 20);
		var reject = AddBlock(f, 3, 30);
		int x = CreateLong(f).Id, zero = CreateLong(f).Id, bound = CreateLong(f).Id;
		entry.Instructions.Add(f.CreateInstruction(M68kMachineOperation.Argument, 0, definitions: [x], argumentIndex: 0));
		entry.Instructions.Add(f.CreateInstruction(M68kMachineOperation.Constant, 1, definitions: [zero],
			constantValue: M68kMachineConstant.Int32(0)));
		entry.Instructions.Add(f.CreateInstruction(M68kMachineOperation.ConditionalBranch, 2, uses: [x, zero],
			sourceInstruction: new CilInstruction(2, negativePath ? OpCodes.Bge : OpCodes.Blt, 30, 10)));
		Connect(entry, reject);
		Connect(entry, test);
		test.Instructions.Add(f.CreateInstruction(M68kMachineOperation.Constant, 10, definitions: [bound],
			constantValue: M68kMachineConstant.Int32(limit)));
		test.Instructions.Add(f.CreateInstruction(M68kMachineOperation.ConditionalBranch, 11, uses: [x, bound],
			sourceInstruction: new CilInstruction(11, OpCodes.Blt_Un, 30, 20)));
		Connect(test, reject);
		Connect(test, accept);
		accept.Instructions.Add(f.CreateInstruction(M68kMachineOperation.Return, 20, uses: [x]));
		reject.Instructions.Add(f.CreateInstruction(M68kMachineOperation.Return, 30, uses: [zero]));
		var stats = M68kMachineOptimizer.Run(f, M68kCpuTarget.M68060);
		Assert.Equal(fold, stats.BranchesFolded > 0);
	}

	[Theory]
	[InlineData(false)]
	[InlineData(true)]
	public void ThreadOnlyProvenEdgeOfSharedTest(bool effect)
	{
		var f = new M68kMachineFunction("shared-test", 0);
		var entry = AddBlock(f, 0, 0);
		var second = AddBlock(f, 1, 10);
		var shared = AddBlock(f, 2, 20);
		var zero = AddBlock(f, 3, 30);
		var nonzero = AddBlock(f, 4, 40);
		int x = CreateLong(f).Id, y = CreateLong(f).Id;
		entry.Instructions.Add(f.CreateInstruction(M68kMachineOperation.Argument, 0, definitions: [x], argumentIndex: 0));
		entry.Instructions.Add(f.CreateInstruction(M68kMachineOperation.Argument, 0, definitions: [y], argumentIndex: 1));
		void Test(M68kMachineBlock block, int value, M68kMachineBlock yes, M68kMachineBlock no)
		{
			Connect(block, yes);
			Connect(block, no);
			block.Instructions.Add(f.CreateInstruction(M68kMachineOperation.ConditionalBranch,
				block.StartIlOffset, uses: [value], sourceInstruction: new CilInstruction(
					block.StartIlOffset, OpCodes.Brtrue, yes.StartIlOffset, no.StartIlOffset)));
		}
		Test(entry, x, shared, second);
		Test(second, y, zero, shared);
		if (effect) shared.Instructions.Add(f.CreateInstruction(M68kMachineOperation.Call, 20));
		Test(shared, x, nonzero, zero);
		zero.Instructions.Add(f.CreateInstruction(M68kMachineOperation.Return, 30, uses: [y]));
		nonzero.Instructions.Add(f.CreateInstruction(M68kMachineOperation.Return, 40, uses: [x]));
		M68kMachineOptimizer.Run(f, M68kCpuTarget.M68000);
		Assert.Equal(effect ? shared.Id : nonzero.Id, entry.Successors[0]);
		Assert.Equal(effect ? 20 : 40, entry.Instructions[^1].SourceInstruction!.Operand);
		M68kMachineIrVerifier.Verify(f);
	}

	[Theory]
	[InlineData("common", true)]
	[InlineData("throw", false)]
	[InlineData("different", false)]
	[InlineData("extra-use", false)]
	public void SinkOnlyMatchingSingleUseTails(string variant, bool sink)
	{
		var f = new M68kMachineFunction("sink", 0);
		var entry = AddBlock(f, 0, 0);
		var left = AddBlock(f, 1, 10);
		var right = AddBlock(f, 2, 20);
		var join = AddBlock(f, 3, 30);
		Connect(entry, left);
		Connect(entry, right);
		Connect(left, join);
		Connect(right, join);
		int x = CreateLong(f).Id, y = CreateLong(f).Id, k = CreateLong(f).Id;
		int a = CreateLong(f).Id, b = CreateLong(f).Id, result = CreateLong(f).Id;
		foreach (int id in new[] { x, y, k })
			entry.Instructions.Add(f.CreateInstruction(M68kMachineOperation.Argument, 0,
				definitions: [id], argumentIndex: id));
		entry.Instructions.Add(f.CreateInstruction(M68kMachineOperation.ConditionalBranch, 1, uses: [k]));
		left.Instructions.Add(f.CreateInstruction(M68kMachineOperation.Subtract, 10,
			uses: [x, k], definitions: [a], mayThrow: variant == "throw"));
		if (variant == "extra-use")
			left.Instructions.Add(f.CreateInstruction(M68kMachineOperation.Store, 11,
				uses: [a], memoryEffect: M68kMachineMemoryEffect.Write));
		left.Instructions.Add(f.CreateInstruction(M68kMachineOperation.Branch, 12));
		right.Instructions.Add(f.CreateInstruction(M68kMachineOperation.Subtract, 20,
			uses: [y, variant == "different" ? x : k], definitions: [b]));
		right.Instructions.Add(f.CreateInstruction(M68kMachineOperation.Branch, 21));
		join.Phis.Add(new M68kMachinePhi(result, new Dictionary<int, int> { [1] = a, [2] = b }));
		join.Instructions.Add(f.CreateInstruction(M68kMachineOperation.Return, 30, uses: [result]));
		M68kMachineOptimizer.Run(f, M68kCpuTarget.M68000);
		var subs = f.Blocks.SelectMany(block => block.Instructions)
			.Where(op => op.Operation == M68kMachineOperation.Subtract).ToArray();
		Assert.Equal(sink ? 1 : 2, subs.Length);
		if (sink)
		{
			var phi = Assert.Single(join.Phis);
			Assert.Equal(x, phi.Inputs[1]);
			Assert.Equal(y, phi.Inputs[2]);
			Assert.Equal([phi.Definition, k], subs[0].Uses);
		}
	}

	[Theory]
	[InlineData("commuted", true)]
	[InlineData("dead", true)]
	[InlineData("missing", true)]
	[InlineData("ordered", true)]
	[InlineData("call", false)]
	[InlineData("throw", false)]
	[InlineData("other-cpu", true)]
	public void ArithmeticReuseMergesOrLiftsAvailableResults(string scenario, bool reuse)
	{
		var function = new M68kMachineFunction("arithmetic-join", 0);
		var entry = AddBlock(function, 0, 0);
		var left = AddBlock(function, 1, 10);
		var right = AddBlock(function, 2, 20);
		var join = AddBlock(function, 3, 30);
		Connect(entry, left);
		Connect(entry, right);
		Connect(left, join);
		Connect(right, join);
		int x = CreateLong(function).Id, y = CreateLong(function).Id;
		int a = CreateLong(function).Id, b = CreateLong(function).Id;
		int duplicate = CreateLong(function).Id;
		int modified = CreateLong(function).Id, selected = CreateLong(function).Id, result = CreateLong(function).Id;
		var operation = scenario == "ordered" ? M68kMachineOperation.Subtract : M68kMachineOperation.Add;
		entry.Instructions.Add(function.CreateInstruction(M68kMachineOperation.Argument, 0, definitions: [x], argumentIndex: 0));
		entry.Instructions.Add(function.CreateInstruction(M68kMachineOperation.Argument, 0, definitions: [y], argumentIndex: 1));
		entry.Instructions.Add(function.CreateInstruction(M68kMachineOperation.ConditionalBranch, 1, uses: [x]));
		left.Instructions.Add(function.CreateInstruction(operation, 10, uses: [x, y], definitions: [a]));
		left.Instructions.Add(function.CreateInstruction(M68kMachineOperation.Xor, 11, uses: [a, x], definitions: [modified]));
		left.Instructions.Add(function.CreateInstruction(M68kMachineOperation.Branch, 12));
		right.Instructions.Add(function.CreateInstruction(
			scenario == "missing" ? M68kMachineOperation.Or : operation, 20, uses: [y, x], definitions: [b]));
		if (scenario == "call") right.Instructions.Add(function.CreateInstruction(M68kMachineOperation.Call, 21));
		right.Instructions.Add(function.CreateInstruction(M68kMachineOperation.Branch, 22));
		join.Phis.Add(new M68kMachinePhi(selected, new Dictionary<int, int>
			{ [left.Id] = modified, [right.Id] = scenario == "dead" ? x : b }));
		join.Instructions.Add(function.CreateInstruction(operation, 30, uses: [x, y], definitions: [duplicate],
			mayThrow: scenario == "throw"));
		join.Instructions.Add(function.CreateInstruction(M68kMachineOperation.Xor, 31, uses: [selected, duplicate], definitions: [result]));
		join.Instructions.Add(function.CreateInstruction(M68kMachineOperation.Return, 32, uses: [result]));

		var statistics = M68kMachineOptimizer.Run(function,
			scenario == "other-cpu" ? M68kCpuTarget.M68020 : M68kCpuTarget.M68000);

		Assert.Equal(reuse ? 1 : 0, statistics.CommonExpressionsRemoved);
		if (scenario is "missing" or "ordered" or "dead")
		{
			Assert.Contains(entry.Instructions, op => op.Definitions.Contains(a) && op.Uses.SequenceEqual([x, y]));
			Assert.DoesNotContain(join.Phis, phi => phi.Definition == duplicate);
			if (scenario == "dead")
				Assert.Contains(join.Instructions, op => op.Uses.Contains(a));
			else
			{
				// The lifted value cancels on the left. Only the right
				// arm still needs the XOR, and the join returns its phi.
				Assert.DoesNotContain(left.Instructions, op => op.Operation == M68kMachineOperation.Xor);
				var phi = Assert.Single(join.Phis);
				Assert.Equal(x, phi.Inputs[left.Id]);
				var xor = Assert.Single(right.Instructions, op => op.Operation == M68kMachineOperation.Xor);
				Assert.Equal([b, a], xor.Uses);
				Assert.Equal(phi.Inputs[right.Id], Assert.Single(xor.Definitions));
				var ret = Assert.Single(join.Instructions);
				Assert.Equal(M68kMachineOperation.Return, ret.Operation);
				Assert.Equal(phi.Definition, Assert.Single(ret.Uses));
			}
		}
		else if (reuse)
		{
			var phi = Assert.Single(join.Phis, phi => phi.Definition == duplicate);
			Assert.Equal(a, phi.Inputs[left.Id]);
			Assert.Equal(b, phi.Inputs[right.Id]);
		}
		else
		{
			Assert.Contains(function.Blocks.SelectMany(block => block.Instructions),
				op => op.Operation == operation && op.Definitions.Contains(duplicate));
		}
	}

	[Fact]
	public void DeadCodeKeepsThrowSafepointAndVolatileBoundaries()
	{
		var function = new M68kMachineFunction("effect-boundaries", 0);
		var block = AddBlock(function, 0, 0);
		var throwing = CreateLong(function);
		var safepoint = CreateLong(function);
		var volatileRead = CreateLong(function);
		block.Instructions.Add(function.CreateInstruction(
			M68kMachineOperation.Other,
			0,
			definitions: [throwing.Id],
			mayThrow: true));
		block.Instructions.Add(function.CreateInstruction(
			M68kMachineOperation.Other,
			1,
			definitions: [safepoint.Id],
			isSafepoint: true));
		block.Instructions.Add(function.CreateInstruction(
			M68kMachineOperation.Load,
			2,
			definitions: [volatileRead.Id],
			memoryEffect: M68kMachineMemoryEffect.Read |
				M68kMachineMemoryEffect.Volatile));
		block.Instructions.Add(function.CreateInstruction(
			M68kMachineOperation.Return,
			3));

		M68kMachineOptimizer.Run(function, M68kCpuTarget.M68000);

		Assert.Contains(block.Instructions, instruction =>
			instruction.Definitions.Contains(throwing.Id));
		Assert.Contains(block.Instructions, instruction =>
			instruction.Definitions.Contains(safepoint.Id));
		Assert.Contains(block.Instructions, instruction =>
			instruction.Definitions.Contains(volatileRead.Id));
	}

	[Fact]
	public void ExactFrameStoreForwardsIntoLoad()
	{
		var function = new M68kMachineFunction("frame-forward", 0);
		var block = AddBlock(function, 0, 0);
		var source = CreateLong(function);
		var loaded = CreateLong(function);
		block.Instructions.Add(function.CreateInstruction(
			M68kMachineOperation.Argument,
			0,
			definitions: [source.Id],
			argumentIndex: 0));
		block.Instructions.Add(function.CreateInstruction(
			M68kMachineOperation.LocalStore,
			1,
			uses: [source.Id],
			memoryEffect: M68kMachineMemoryEffect.Write,
			argumentIndex: 0));
		block.Instructions.Add(function.CreateInstruction(
			M68kMachineOperation.LocalLoad,
			2,
			definitions: [loaded.Id],
			memoryEffect: M68kMachineMemoryEffect.Read,
			argumentIndex: 0));
		block.Instructions.Add(function.CreateInstruction(
			M68kMachineOperation.Return,
			3,
			uses: [loaded.Id]));

		var statistics = M68kMachineOptimizer.Run(function, M68kCpuTarget.M68000);

		Assert.True(statistics.LoadsForwarded > 0);
		Assert.DoesNotContain(block.Instructions, static instruction =>
			instruction.Operation == M68kMachineOperation.LocalLoad);
		Assert.Equal([source.Id], block.Instructions[^1].Uses);
	}

	[Fact]
	public void SafepointPreventsOverwrittenFrameStoreRemoval()
	{
		var function = new M68kMachineFunction("frame-barrier", 0);
		var block = AddBlock(function, 0, 0);
		var first = CreateLong(function);
		var second = CreateLong(function);
		foreach (var (value, argument) in new[] { (first, 0), (second, 1) })
		{
			block.Instructions.Add(function.CreateInstruction(
				M68kMachineOperation.Argument,
				0,
				definitions: [value.Id],
				argumentIndex: argument));
		}
		block.Instructions.Add(function.CreateInstruction(
			M68kMachineOperation.LocalStore,
			1,
			uses: [first.Id],
			memoryEffect: M68kMachineMemoryEffect.Write,
			argumentIndex: 0));
		block.Instructions.Add(function.CreateInstruction(
			M68kMachineOperation.Other,
			2,
			isSafepoint: true));
		block.Instructions.Add(function.CreateInstruction(
			M68kMachineOperation.LocalStore,
			3,
			uses: [second.Id],
			memoryEffect: M68kMachineMemoryEffect.Write,
			argumentIndex: 0));
		block.Instructions.Add(function.CreateInstruction(
			M68kMachineOperation.Return,
			4));

		var statistics = M68kMachineOptimizer.Run(function, M68kCpuTarget.M68000);

		Assert.Equal(0, statistics.StoresRemoved);
		Assert.Equal(2, block.Instructions.Count(static instruction =>
			instruction.Operation == M68kMachineOperation.LocalStore));
	}

	[Fact]
	public void MemoryPromotionForwardsFrameValueAcrossBlocks()
	{
		var function = new M68kMachineFunction("memory-cross-block", 0);
		var entry = AddBlock(function, 0, 0);
		var exit = AddBlock(function, 1, 10);
		Connect(entry, exit);
		function.LocalHomes[0] = new M68kFrameHome(0, 4, false);
		var memory = FrameMemory(0, 4);
		var source = CreateLong(function);
		var loaded = CreateLong(function);
		entry.Instructions.Add(function.CreateInstruction(
			M68kMachineOperation.Argument,
			0,
			definitions: [source.Id],
			argumentIndex: 0));
		entry.Instructions.Add(FrameStore(function, memory, source.Id, 1));
		entry.Instructions.Add(function.CreateInstruction(
			M68kMachineOperation.Branch,
			2));
		exit.Instructions.Add(FrameLoad(function, memory, loaded.Id, 10));
		exit.Instructions.Add(function.CreateInstruction(
			M68kMachineOperation.Return,
			11,
			uses: [loaded.Id]));

		var statistics = RunPromotion(function);

		Assert.Equal(1, statistics.LoadsForwarded);
		Assert.Equal(1, statistics.StoresRemoved);
		Assert.DoesNotContain(function.Blocks.SelectMany(static block =>
			block.Instructions), static instruction => instruction.Operation is
				M68kMachineOperation.LocalLoad or
				M68kMachineOperation.LocalStore);
		var alias = Assert.Single(exit.Instructions.Where(instruction =>
			instruction.Definitions.Contains(loaded.Id)));
		Assert.Equal(M68kMachineOperation.Copy, alias.Operation);
		Assert.Equal([source.Id], alias.Uses);
	}

	[Fact]
	public void MemoryPromotionBuildsPhiAtControlFlowJoin()
	{
		var function = new M68kMachineFunction("memory-join", 0);
		var entry = AddBlock(function, 0, 0);
		var left = AddBlock(function, 1, 10);
		var right = AddBlock(function, 2, 20);
		var join = AddBlock(function, 3, 30);
		Connect(entry, left);
		Connect(entry, right);
		Connect(left, join);
		Connect(right, join);
		function.LocalHomes[0] = new M68kFrameHome(0, 4, false);
		var memory = FrameMemory(0, 4);
		var condition = CreateLong(function);
		var leftValue = CreateLong(function);
		var rightValue = CreateLong(function);
		var loaded = CreateLong(function);
		entry.Instructions.Add(function.CreateInstruction(
			M68kMachineOperation.Argument,
			0,
			definitions: [condition.Id],
			argumentIndex: 0));
		entry.Instructions.Add(function.CreateInstruction(
			M68kMachineOperation.ConditionalBranch,
			1,
			uses: [condition.Id]));
		AddConstant(function, left, leftValue.Id, 11, 10);
		left.Instructions.Add(FrameStore(function, memory, leftValue.Id, 11));
		left.Instructions.Add(function.CreateInstruction(
			M68kMachineOperation.Branch,
			12));
		AddConstant(function, right, rightValue.Id, 22, 20);
		right.Instructions.Add(FrameStore(function, memory, rightValue.Id, 21));
		right.Instructions.Add(function.CreateInstruction(
			M68kMachineOperation.Branch,
			22));
		join.Instructions.Add(FrameLoad(function, memory, loaded.Id, 30));
		join.Instructions.Add(function.CreateInstruction(
			M68kMachineOperation.Return,
			31,
			uses: [loaded.Id]));

		var statistics = RunPromotion(function);

		var phi = Assert.Single(join.Phis);
		Assert.Equal(2, phi.Inputs.Count);
		Assert.Equal(leftValue.Id, phi.Inputs[left.Id]);
		Assert.Equal(rightValue.Id, phi.Inputs[right.Id]);
		var alias = Assert.Single(join.Instructions.Where(instruction =>
			instruction.Definitions.Contains(loaded.Id)));
		Assert.Equal(M68kMachineOperation.Copy, alias.Operation);
		Assert.Equal([phi.Definition], alias.Uses);
		Assert.Equal(1, statistics.PhisInserted);
		Assert.Equal(2, statistics.StoresRemoved);
	}

	[Fact]
	public void MemoryPromotionRetainsJoinLoadWhenOnePathCallsWriter()
	{
		var writerMethod = CreateMethod(
			"Memory.Barrier",
			"Memory.Barrier::Write",
			[new CilInstruction(0, OpCodes.Ret, null, 1)],
			methodRow: 1);
		var callSource = new CilInstruction(1, OpCodes.Call, 0x06000001, 2);
		var callerMethod = CreateMethod(
			"Memory.Barrier",
			"Memory.Barrier::Caller",
			[callSource],
			methodRow: 2);
		var function = new M68kMachineFunction(
			callerMethod.DisplayName,
			0,
			callerMethod);
		var entry = AddBlock(function, 0, 0);
		var transparent = AddBlock(function, 1, 10);
		var writing = AddBlock(function, 2, 20);
		var join = AddBlock(function, 3, 30);
		Connect(entry, transparent);
		Connect(entry, writing);
		Connect(transparent, join);
		Connect(writing, join);

		var memory = new M68kMemoryObject(
			M68kMemoryObjectKind.StaticField,
			"Memory.Barrier:0x04000001",
			Offset: 0,
			Size: 4);
		var condition = CreateLong(function);
		var initial = CreateLong(function);
		var loaded = CreateLong(function);
		AddArgument(function, entry, condition.Id, 0);
		AddConstant(function, entry, initial.Id, 7, 1);
		entry.Instructions.Add(function.CreateInstruction(
			M68kMachineOperation.Store,
			2,
			uses: [initial.Id],
			memoryEffect: M68kMachineMemoryEffect.Write,
			exactMemoryAccesses:
			[
				new M68kExactMemoryAccess(
					memory,
					M68kExactMemoryAccessKind.Write,
					initial.Id)
			]));
		entry.Instructions.Add(function.CreateInstruction(
			M68kMachineOperation.ConditionalBranch,
			3,
			uses: [condition.Id]));
		transparent.Instructions.Add(function.CreateInstruction(
			M68kMachineOperation.Branch,
			10));
		AddSummaryCall(function, writing, callSource, writerMethod, []);
		writing.Instructions.Add(function.CreateInstruction(
			M68kMachineOperation.Branch,
			21));
		join.Instructions.Add(function.CreateInstruction(
			M68kMachineOperation.Load,
			30,
			definitions: [loaded.Id],
			memoryEffect: M68kMachineMemoryEffect.Read,
			exactMemoryAccesses:
			[
				new M68kExactMemoryAccess(
					memory,
					M68kExactMemoryAccessKind.Read,
					loaded.Id)
			]));
		join.Instructions.Add(function.CreateInstruction(
			M68kMachineOperation.Return,
			31,
			uses: [loaded.Id]));

		var summaries = new Dictionary<CilMethodIdentity, M68kMethodMemorySummary>
		{
			[writerMethod.Identity] = M68kMethodMemorySummary.Empty with
			{
				ExactGlobalWrites = ImmutableHashSet.Create(memory)
			}
		};
		var statistics = M68kMemoryPromotionPass.Run(
			function,
			new M68kMemoryPromotionContext(
				callerMethod,
				null!,
				summaries,
				new HashSet<M68kMemoryObject> { memory },
				new Dictionary<int, M68kHeapOwnerFacts>(),
				function));

		Assert.Contains(join.Instructions, instruction =>
			instruction.Operation == M68kMachineOperation.Load &&
			instruction.Definitions.Contains(loaded.Id));
		Assert.DoesNotContain(join.Phis, static _ => true);
		Assert.Equal(0, statistics.LoadsForwarded);
		Assert.Equal(0, statistics.StoresRemoved);
	}

	[Fact]
	public void MemoryPromotionBuildsLoopCarriedPhi()
	{
		var function = new M68kMachineFunction("memory-loop", 0);
		var entry = AddBlock(function, 0, 0);
		var header = AddBlock(function, 1, 10);
		var body = AddBlock(function, 2, 20);
		var exit = AddBlock(function, 3, 30);
		Connect(entry, header);
		Connect(header, body);
		Connect(header, exit);
		Connect(body, header);
		function.LocalHomes[0] = new M68kFrameHome(0, 4, false);
		var memory = FrameMemory(0, 4);
		var initial = CreateLong(function);
		var condition = CreateLong(function);
		var current = CreateLong(function);
		var one = CreateLong(function);
		var next = CreateLong(function);
		var result = CreateLong(function);
		entry.Instructions.Add(function.CreateInstruction(
			M68kMachineOperation.Argument,
			0,
			definitions: [initial.Id],
			argumentIndex: 0));
		entry.Instructions.Add(function.CreateInstruction(
			M68kMachineOperation.Argument,
			0,
			definitions: [condition.Id],
			argumentIndex: 1));
		entry.Instructions.Add(FrameStore(function, memory, initial.Id, 1));
		entry.Instructions.Add(function.CreateInstruction(
			M68kMachineOperation.Branch,
			2));
		header.Instructions.Add(FrameLoad(function, memory, current.Id, 10));
		header.Instructions.Add(function.CreateInstruction(
			M68kMachineOperation.ConditionalBranch,
			11,
			uses: [condition.Id]));
		AddConstant(function, body, one.Id, 1, 20);
		body.Instructions.Add(function.CreateInstruction(
			M68kMachineOperation.Add,
			21,
			uses: [current.Id, one.Id],
			definitions: [next.Id]));
		body.Instructions.Add(FrameStore(function, memory, next.Id, 22));
		body.Instructions.Add(function.CreateInstruction(
			M68kMachineOperation.Branch,
			23));
		exit.Instructions.Add(FrameLoad(function, memory, result.Id, 30));
		exit.Instructions.Add(function.CreateInstruction(
			M68kMachineOperation.Return,
			31,
			uses: [result.Id]));

		var statistics = RunPromotion(function);

		var phi = Assert.Single(header.Phis);
		Assert.Equal(initial.Id, phi.Inputs[entry.Id]);
		Assert.Equal(next.Id, phi.Inputs[body.Id]);
		Assert.Equal([phi.Definition], header.Instructions[0].Uses);
		Assert.Equal(1, statistics.PhisInserted);
		Assert.Equal(2, statistics.LoadsForwarded);
	}

	[Fact]
	public void MemoryPromotionUsesLatestOverwritingStore()
	{
		var function = new M68kMachineFunction("memory-overwrite", 0);
		var block = AddBlock(function, 0, 0);
		function.LocalHomes[0] = new M68kFrameHome(0, 4, false);
		var memory = FrameMemory(0, 4);
		var first = CreateLong(function);
		var second = CreateLong(function);
		var loaded = CreateLong(function);
		AddConstant(function, block, first.Id, 1, 0);
		AddConstant(function, block, second.Id, 2, 1);
		block.Instructions.Add(FrameStore(function, memory, first.Id, 2));
		block.Instructions.Add(FrameStore(function, memory, second.Id, 3));
		block.Instructions.Add(FrameLoad(function, memory, loaded.Id, 4));
		block.Instructions.Add(function.CreateInstruction(
			M68kMachineOperation.Return,
			5,
			uses: [loaded.Id]));

		var statistics = RunPromotion(function);

		Assert.Equal(2, statistics.StoresRemoved);
		Assert.Equal(1, statistics.LoadsForwarded);
		var alias = Assert.Single(block.Instructions.Where(instruction =>
			instruction.Definitions.Contains(loaded.Id)));
		Assert.Equal(M68kMachineOperation.Copy, alias.Operation);
		Assert.Equal([second.Id], alias.Uses);
	}

	[Fact]
	public void MemoryPromotionPreservesByteTruncationAndZeroExtension()
	{
		var function = new M68kMachineFunction("memory-narrow", 0);
		var block = AddBlock(function, 0, 0);
		function.LocalHomes[0] = new M68kFrameHome(0, 1, false);
		var memory = FrameMemory(0, 1);
		var source = CreateLong(function);
		var loaded = CreateLong(function);
		AddConstant(function, block, source.Id, 0x1ff, 0);
		block.Instructions.Add(FrameStore(function, memory, source.Id, 1));
		block.Instructions.Add(FrameLoad(
			function,
			memory,
			loaded.Id,
			2,
			new CilInstruction(2, OpCodes.Ldind_U1, null, 3)));
		block.Instructions.Add(function.CreateInstruction(
			M68kMachineOperation.Return,
			3,
			uses: [loaded.Id]));

		var statistics = RunPromotion(function);

		Assert.Equal(1, statistics.NormalizationsInserted);
		var conversions = block.Instructions.Where(static instruction =>
			instruction.Operation == M68kMachineOperation.Convert).ToArray();
		Assert.Equal(2, conversions.Length);
		Assert.All(conversions, static conversion =>
			Assert.Equal(OpCodes.Conv_U1, conversion.SourceInstruction!.OpCode));
	}

	[Fact]
	public void MemoryPromotionRejectsAddressTakenAndVolatileLocations()
	{
		var function = new M68kMachineFunction("memory-address-volatile", 0);
		var block = AddBlock(function, 0, 0);
		function.LocalHomes[0] = new M68kFrameHome(0, 4, false);
		function.LocalHomes[1] = new M68kFrameHome(1, 4, false);
		var addressMemory = FrameMemory(0, 4);
		var volatileMemory = FrameMemory(1, 4);
		var address = function.CreateValue(
			CilStackValueKind.ManagedPointer,
			M68kMachineValueWidth.Long,
			M68kRegisterSet.Address);
		var value = CreateLong(function);
		var loaded = CreateLong(function);
		block.Instructions.Add(function.CreateInstruction(
			M68kMachineOperation.LocalAddress,
			0,
			definitions: [address.Id],
			argumentIndex: 0,
			exactMemoryAccesses:
			[
				new M68kExactMemoryAccess(
					addressMemory,
					M68kExactMemoryAccessKind.Address,
					address.Id)
			]));
		AddConstant(function, block, value.Id, 7, 1);
		block.Instructions.Add(FrameStore(
			function,
			volatileMemory,
			value.Id,
			2,
			M68kMachineMemoryEffect.Write |
				M68kMachineMemoryEffect.Volatile,
			localIndex: 1));
		block.Instructions.Add(FrameLoad(
			function,
			volatileMemory,
			loaded.Id,
			3,
			sourceInstruction: null,
			memoryEffect: M68kMachineMemoryEffect.Read |
				M68kMachineMemoryEffect.Volatile,
			localIndex: 1));
		block.Instructions.Add(function.CreateInstruction(
			M68kMachineOperation.Return,
			4,
			uses: [loaded.Id]));

		var statistics = RunPromotion(function);

		Assert.Equal(0, statistics.PromotedLocations);
		Assert.Contains(block.Instructions, static instruction =>
			instruction.Operation == M68kMachineOperation.LocalAddress);
		Assert.Contains(block.Instructions, static instruction =>
			instruction.Operation == M68kMachineOperation.LocalLoad);
	}

	[Fact]
	public void MemoryPromotionLeavesExceptionalObserversMaterialized()
	{
		var function = new M68kMachineFunction("memory-exception", 0)
		{
			HasExceptionHandlers = true
		};
		var block = AddBlock(function, 0, 0);
		function.LocalHomes[0] = new M68kFrameHome(0, 4, false);
		var memory = FrameMemory(0, 4);
		var value = CreateLong(function);
		var loaded = CreateLong(function);
		AddConstant(function, block, value.Id, 42, 0);
		block.Instructions.Add(FrameStore(function, memory, value.Id, 1));
		block.Instructions.Add(FrameLoad(function, memory, loaded.Id, 2));
		block.Instructions.Add(function.CreateInstruction(
			M68kMachineOperation.Return,
			3,
			uses: [loaded.Id]));

		var statistics = RunPromotion(function);

		Assert.False(statistics.Changed);
		Assert.Contains(block.Instructions, static instruction =>
			instruction.Operation == M68kMachineOperation.LocalStore);
		Assert.Contains(block.Instructions, static instruction =>
			instruction.Operation == M68kMachineOperation.LocalLoad);
	}

	[Theory]
	[InlineData(true)]
	[InlineData(false)]
	public void PromotedFixedStoreOperandSurvivesRegisterReuse(bool gcReference)
	{
		var function = new M68kMachineFunction("memory-fixed-reference", 0);
		var block = AddBlock(function, 0, 0);
		function.LocalHomes[0] = new M68kFrameHome(0, 4, false);
		var memory = FrameMemory(0, 4) with { IsManagedRoot = gcReference };
		var firstSource = gcReference ? CreateReference(function) : CreateLong(function);
		var secondSource = gcReference ? CreateReference(function) : CreateLong(function);
		var kind = gcReference ? CilStackValueKind.Reference : CilStackValueKind.Int32;
		var first = function.CreateValue(kind, M68kMachineValueWidth.Long,
			M68kRegisterSet.From(M68kRegister.A4), precoloredRegister: M68kRegister.A4, isGcReference: gcReference);
		var second = function.CreateValue(kind, M68kMachineValueWidth.Long,
			M68kRegisterSet.From(M68kRegister.A4), precoloredRegister: M68kRegister.A4, isGcReference: gcReference);
		var loaded = gcReference ? CreateReference(function) : CreateLong(function);
		AddArgument(function, block, firstSource.Id, 0);
		AddArgument(function, block, secondSource.Id, 1);
		block.Instructions.Add(function.CreateInstruction(M68kMachineOperation.Copy, 2,
			uses: [firstSource.Id], definitions: [first.Id]));
		block.Instructions.Add(FrameStore(function, memory, first.Id, 3));
		block.Instructions.Add(function.CreateInstruction(M68kMachineOperation.Other, 4, isSafepoint: true));
		block.Instructions.Add(function.CreateInstruction(M68kMachineOperation.Copy, 5,
			uses: [secondSource.Id], definitions: [second.Id]));
		block.Instructions.Add(function.CreateInstruction(M68kMachineOperation.Other, 6, uses: [second.Id]));
		block.Instructions.Add(function.CreateInstruction(M68kMachineOperation.Other, 7, isSafepoint: true));
		block.Instructions.Add(FrameLoad(function, memory, loaded.Id, 8));
		block.Instructions.Add(function.CreateInstruction(M68kMachineOperation.Return, 9, uses: [loaded.Id]));

		var statistics = RunPromotion(function);
		Assert.Equal(1, statistics.LoadsForwarded);
		Assert.Equal(1, statistics.StoresRemoved);
		var roots = block.Instructions.Where(static instruction => instruction.Operation == M68kMachineOperation.GcKeepAlive).ToArray();
		Assert.Equal(gcReference ? 2 : 0, roots.Length);
		Assert.All(roots, root => Assert.All(root.Uses, value => Assert.Null(function.Values[value].PrecoloredRegister)));
		var allocated = M68kRegisterAllocatorPipeline.Run(function);
		Assert.All(roots, root => Assert.All(root.Uses, value =>
			Assert.Contains(value, allocated.Safepoints.RootSlotByValue.Keys)));
	}

	[Fact]
	public void PromotedManagedFieldKeepsValueAndOwnerAliveAtSafepoint()
	{
		var function = new M68kMachineFunction("memory-gc-keepalive", 0);
		var block = AddBlock(function, 0, 0);
		var owner = CreateReference(function);
		var child = CreateReference(function);
		var loaded = CreateReference(function);
		var memory = new M68kMemoryObject(
			M68kMemoryObjectKind.ObjectField,
			"object:test",
			IsManagedRoot: true,
			OwnerValueId: owner.Id,
			Offset: 8,
			Size: 4);
		block.Instructions.Add(function.CreateInstruction(
			M68kMachineOperation.Argument,
			0,
			definitions: [owner.Id],
			argumentIndex: 0));
		block.Instructions.Add(function.CreateInstruction(
			M68kMachineOperation.Argument,
			0,
			definitions: [child.Id],
			argumentIndex: 1));
		block.Instructions.Add(function.CreateInstruction(
			M68kMachineOperation.Store,
			1,
			uses: [owner.Id, child.Id],
			memoryEffect: M68kMachineMemoryEffect.Write,
			exactMemoryAccesses:
			[
				new M68kExactMemoryAccess(
					memory,
					M68kExactMemoryAccessKind.Write,
					child.Id)
			]));
		block.Instructions.Add(function.CreateInstruction(
			M68kMachineOperation.Other,
			2,
			isSafepoint: true));
		block.Instructions.Add(function.CreateInstruction(
			M68kMachineOperation.Load,
			3,
			uses: [owner.Id],
			definitions: [loaded.Id],
			memoryEffect: M68kMachineMemoryEffect.Read,
			exactMemoryAccesses:
			[
				new M68kExactMemoryAccess(
					memory,
					M68kExactMemoryAccessKind.Read,
					loaded.Id)
			]));
		block.Instructions.Add(function.CreateInstruction(
			M68kMachineOperation.Return,
			4,
			uses: [loaded.Id]));
		var owners = new Dictionary<int, M68kHeapOwnerFacts>
		{
			[owner.Id] = new(
				owner.Id,
				IsArray: false,
				IsPromotable: true,
				HasFinalizer: false,
				ConstructorMayWrite: false,
				ConstantLength: null,
				ElementSize: 0,
				StorageIdentity: "object:test")
		};

		var statistics = RunPromotion(function, owners);

		var keepAlive = Assert.Single(block.Instructions.Where(static instruction =>
			instruction.Operation == M68kMachineOperation.GcKeepAlive));
		Assert.Equal([child.Id, owner.Id], keepAlive.Uses);
		Assert.Equal(1, statistics.KeepAlivesInserted);
		Assert.DoesNotContain(block.Instructions, static instruction =>
			instruction.Operation is M68kMachineOperation.Load or
				M68kMachineOperation.Store);
	}

	[Fact]
	public void MemoryPromotionRejectsFieldsOnFinalizableOwners()
	{
		var function = new M68kMachineFunction("memory-finalizable-owner", 0);
		var block = AddBlock(function, 0, 0);
		var owner = CreateReference(function);
		var stored = CreateLong(function);
		var loaded = CreateLong(function);
		var memory = new M68kMemoryObject(
			M68kMemoryObjectKind.ObjectField,
			"object:finalizable",
			OwnerValueId: owner.Id,
			Offset: 8,
			Size: 4);
		AddArgument(function, block, owner.Id, 0);
		AddConstant(function, block, stored.Id, 42, 1);
		block.Instructions.Add(function.CreateInstruction(
			M68kMachineOperation.Store,
			2,
			uses: [owner.Id, stored.Id],
			memoryEffect: M68kMachineMemoryEffect.Write,
			exactMemoryAccesses:
			[
				new M68kExactMemoryAccess(
					memory,
					M68kExactMemoryAccessKind.Write,
					stored.Id)
			]));
		block.Instructions.Add(function.CreateInstruction(
			M68kMachineOperation.Load,
			3,
			uses: [owner.Id],
			definitions: [loaded.Id],
			memoryEffect: M68kMachineMemoryEffect.Read,
			exactMemoryAccesses:
			[
				new M68kExactMemoryAccess(
					memory,
					M68kExactMemoryAccessKind.Read,
					loaded.Id)
			]));
		block.Instructions.Add(function.CreateInstruction(
			M68kMachineOperation.Return,
			4,
			uses: [loaded.Id]));
		var owners = new Dictionary<int, M68kHeapOwnerFacts>
		{
			[owner.Id] = new(
				owner.Id,
				IsArray: false,
				IsPromotable: false,
				HasFinalizer: true,
				ConstructorMayWrite: false,
				ConstantLength: null,
				ElementSize: 0,
				StorageIdentity: "object:finalizable")
		};

		var statistics = RunPromotion(function, owners);

		Assert.False(statistics.Changed);
		Assert.Contains(block.Instructions, static instruction =>
			instruction.Operation == M68kMachineOperation.Store);
		Assert.Contains(block.Instructions, static instruction =>
			instruction.Operation == M68kMachineOperation.Load);
	}

	[Fact]
	public void MethodMemorySummariesPropagateReadWriteAndCaptureThroughCalls()
	{
		var readMethod = CreateMethod(
			"Summary.Module",
			"Summary::Read",
			[new CilInstruction(0, OpCodes.Ldfld, null, 1)],
			methodRow: 1);
		var writeMethod = CreateMethod(
			"Summary.Module",
			"Summary::Write",
			[new CilInstruction(0, OpCodes.Stfld, null, 1)],
			methodRow: 2);
		var captureMethod = CreateMethod(
			"Summary.Module",
			"Summary::Capture",
			[new CilInstruction(0, OpCodes.Stfld, null, 1)],
			methodRow: 3);
		var callSources = new[]
		{
			new CilInstruction(0, OpCodes.Call, 0x06000001, 1),
			new CilInstruction(1, OpCodes.Call, 0x06000002, 2),
			new CilInstruction(2, OpCodes.Call, 0x06000003, 3)
		};
		var callerMethod = CreateMethod(
			"Summary.Module",
			"Summary::Caller",
			callSources,
			methodRow: 4);

		var read = new M68kMachineFunction(readMethod.DisplayName, 0, readMethod);
		var readBlock = AddBlock(read, 0, 0);
		var readOwner = CreateReference(read);
		var readResult = CreateLong(read);
		readBlock.Instructions.Add(read.CreateInstruction(
			M68kMachineOperation.Argument,
			0,
			definitions: [readOwner.Id],
			argumentIndex: 0));
		readBlock.Instructions.Add(read.CreateInstruction(
			M68kMachineOperation.Load,
			0,
			uses: [readOwner.Id],
			definitions: [readResult.Id],
			memoryEffect: M68kMachineMemoryEffect.Read,
			sourceInstruction: readMethod.Instructions[0],
			exactMemoryAccesses:
			[
				new M68kExactMemoryAccess(
					SummaryField(readOwner.Id, "read"),
					M68kExactMemoryAccessKind.Read,
					readResult.Id)
			]));
		readBlock.Instructions.Add(read.CreateInstruction(
			M68kMachineOperation.Return,
			1,
			uses: [readResult.Id]));

		var write = new M68kMachineFunction(writeMethod.DisplayName, 0, writeMethod);
		var writeBlock = AddBlock(write, 0, 0);
		var writeOwner = CreateReference(write);
		var writeValue = CreateLong(write);
		AddArgument(write, writeBlock, writeOwner.Id, 0);
		AddArgument(write, writeBlock, writeValue.Id, 1);
		writeBlock.Instructions.Add(write.CreateInstruction(
			M68kMachineOperation.Store,
			0,
			uses: [writeOwner.Id, writeValue.Id],
			memoryEffect: M68kMachineMemoryEffect.Write,
			sourceInstruction: writeMethod.Instructions[0],
			exactMemoryAccesses:
			[
				new M68kExactMemoryAccess(
					SummaryField(writeOwner.Id, "write"),
					M68kExactMemoryAccessKind.Write,
					writeValue.Id)
			]));
		writeBlock.Instructions.Add(write.CreateInstruction(
			M68kMachineOperation.Return,
			1));

		var capture = new M68kMachineFunction(
			captureMethod.DisplayName,
			0,
			captureMethod);
		var captureBlock = AddBlock(capture, 0, 0);
		var destination = CreateReference(capture);
		var captured = CreateReference(capture);
		AddArgument(capture, captureBlock, destination.Id, 0);
		AddArgument(capture, captureBlock, captured.Id, 1);
		captureBlock.Instructions.Add(capture.CreateInstruction(
			M68kMachineOperation.Store,
			0,
			uses: [destination.Id, captured.Id],
			memoryEffect: M68kMachineMemoryEffect.Write,
			sourceInstruction: captureMethod.Instructions[0],
			exactMemoryAccesses:
			[
				new M68kExactMemoryAccess(
					SummaryField(destination.Id, "capture", isRoot: true),
					M68kExactMemoryAccessKind.Write,
					captured.Id)
			]));
		captureBlock.Instructions.Add(capture.CreateInstruction(
			M68kMachineOperation.Return,
			1));

		var caller = new M68kMachineFunction(
			callerMethod.DisplayName,
			0,
			callerMethod);
		var callerBlock = AddBlock(caller, 0, 0);
		var value = CreateReference(caller);
		var captureDestination = CreateReference(caller);
		var scalar = CreateLong(caller);
		AddArgument(caller, callerBlock, value.Id, 0);
		AddArgument(caller, callerBlock, captureDestination.Id, 1);
		AddArgument(caller, callerBlock, scalar.Id, 2);
		AddSummaryCall(caller, callerBlock, callSources[0], readMethod, [value.Id]);
		AddSummaryCall(
			caller,
			callerBlock,
			callSources[1],
			writeMethod,
			[value.Id, scalar.Id]);
		AddSummaryCall(
			caller,
			callerBlock,
			callSources[2],
			captureMethod,
			[captureDestination.Id, value.Id]);
		callerBlock.Instructions.Add(caller.CreateInstruction(
			M68kMachineOperation.Return,
			3));

		using var module = new CompilationModule(
			typeof(M68kMachineOptimizerTests).Assembly.Location);
		var summaries = M68kMethodMemorySummaryAnalyzer.Compute(
			[readMethod, writeMethod, captureMethod, callerMethod],
			new Dictionary<CilMethodIdentity, M68kMachineFunction>
			{
				[readMethod.Identity] = read,
				[writeMethod.Identity] = write,
				[captureMethod.Identity] = capture,
				[callerMethod.Identity] = caller
			},
			module);

		Assert.Equal(
			M68kParameterMemoryEffect.Read |
			M68kParameterMemoryEffect.Write |
			M68kParameterMemoryEffect.Capture,
			summaries[callerMethod.Identity].EffectForParameter(0));
		Assert.Equal(
			M68kParameterMemoryEffect.Write,
			summaries[callerMethod.Identity].EffectForParameter(1));
		Assert.Equal(
			M68kParameterMemoryEffect.Capture,
			summaries[callerMethod.Identity].EffectForParameter(2));
	}

	[Theory]
	[InlineData((int)M68kMachineOperation.Box)]
	[InlineData((int)M68kMachineOperation.TypeTest)]
	[InlineData((int)M68kMachineOperation.Unbox)]
	[InlineData((int)M68kMachineOperation.ArgumentLoad)]
	[InlineData((int)M68kMachineOperation.ArgumentAddress)]
	public void MethodMemorySummariesRetainParametersExposedThroughCastsAndMutableHomes(int operationValue)
	{
		var operation = (M68kMachineOperation)operationValue;
		var method = CreateMethod("Summary.Module", "Summary::Expose", [new CilInstruction(0, OpCodes.Nop, null, 1)], methodRow: 1);
		var callerMethod = CreateMethod("Summary.Module", "Summary::Caller", [new CilInstruction(0, OpCodes.Nop, null, 1)], methodRow: 2);
		var function = new M68kMachineFunction(method.DisplayName, 0, method);
		var block = AddBlock(function, 0, 0);
		var parameter = CreateReference(function);
		var result = CreateReference(function);
		AddArgument(function, block, parameter.Id, 0);
		var home = operation is M68kMachineOperation.ArgumentLoad or M68kMachineOperation.ArgumentAddress;
		block.Instructions.Add(function.CreateInstruction(operation, 1,
			uses: home ? [] : [parameter.Id], definitions: [result.Id], argumentIndex: home ? 0 : null));
		block.Instructions.Add(function.CreateInstruction(M68kMachineOperation.Return, 2, uses: [result.Id]));
		var caller = new M68kMachineFunction(callerMethod.DisplayName, 0, callerMethod);
		var callerBlock = AddBlock(caller, 0, 0);
		var argument = CreateReference(caller);
		AddArgument(caller, callerBlock, argument.Id, 0);
		AddSummaryCall(caller, callerBlock, new CilInstruction(0, OpCodes.Call, 0x06000001, 1), method, [argument.Id]);
		using var module = new CompilationModule(typeof(CompilerFixtures).Assembly.Location);
		var summaries = M68kMethodMemorySummaryAnalyzer.Compute([method, callerMethod],
			new Dictionary<CilMethodIdentity, M68kMachineFunction> { [method.Identity] = function, [callerMethod.Identity] = caller }, module);
		var expected = M68kParameterMemoryEffect.Read | M68kParameterMemoryEffect.Write | M68kParameterMemoryEffect.Capture;
		Assert.Equal(expected, summaries[method.Identity].EffectForParameter(0));
		Assert.Equal(expected, summaries[callerMethod.Identity].EffectForParameter(0));
	}

	[Theory]
	[InlineData("signed", true)]
	[InlineData("unsigned", true)]
	[InlineData("pair-copy", true)]
	[InlineData("checked", false)]
	[InlineData("second-use", false)]
	[InlineData("flags", false)]
	[InlineData("float", false)]
	public void DiscardsOnlyUnobservedIntegerWidening(string variant, bool eliminate)
	{
		var function = new M68kMachineFunction("truncate-pair", 0);
		var block = AddBlock(function, 0, 0);
		int Pair() => function.CreateValue(CilStackValueKind.Int64,
			M68kMachineValueWidth.LongPair, M68kRegisterSet.DataPairStarts).Id;
		var input = variant == "float"
			? function.CreateValue(CilStackValueKind.Float32, M68kMachineValueWidth.Long, M68kRegisterSet.Data)
			: CreateLong(function);
		AddArgument(function, block, input.Id, 0);
		int pair = Pair(), result = CreateLong(function).Id;
		var widen = variant == "unsigned" ? OpCodes.Conv_U8 : OpCodes.Conv_I8;
		var narrow = variant == "checked" ? OpCodes.Conv_Ovf_I4 :
			variant == "unsigned" ? OpCodes.Conv_U4 : OpCodes.Conv_I4;
		block.Instructions.Add(function.CreateInstruction(M68kMachineOperation.Convert, 1, [input.Id], [pair],
			sourceInstruction: new CilInstruction(1, widen, null, 2)));
		if (variant == "pair-copy")
		{
			var copy = Pair();
			block.Instructions.Add(function.CreateInstruction(M68kMachineOperation.Copy, 2, [pair], [copy]));
			pair = copy;
		}
		block.Instructions.Add(function.CreateInstruction(M68kMachineOperation.Convert, 3, [pair], [result],
			sourceInstruction: new CilInstruction(3, narrow, null, 4), mayThrow: variant == "checked",
			producesConditionCodes: variant == "flags"));
		if (variant == "second-use")
			block.Instructions.Add(function.CreateInstruction(M68kMachineOperation.LocalStore, 4,
				uses: [pair], argumentIndex: 0, memoryEffect: M68kMachineMemoryEffect.Write));
		block.Instructions.Add(function.CreateInstruction(M68kMachineOperation.Return, 5, uses: [result]));

		M68kMachineOptimizer.Run(function, M68kCpuTarget.M68000);
		Assert.Equal(eliminate ? 0 : 2, block.Instructions.Count(i => i.Operation == M68kMachineOperation.Convert));
		if (eliminate)
		{
			Assert.DoesNotContain(function.Values.Values, value => value.Width == M68kMachineValueWidth.LongPair);
			Assert.Equal(input.Id, Assert.Single(block.Instructions[^1].Uses));
		}
	}

	[Fact]
	public void LicmHoistsPureInvariantFromNaturalLoop()
	{
		var function = new M68kMachineFunction("licm", 0);
		var preheader = AddBlock(function, 0, 0);
		var header = AddBlock(function, 1, 10);
		var body = AddBlock(function, 2, 20);
		var exit = AddBlock(function, 3, 30);
		Connect(preheader, header);
		Connect(header, body);
		Connect(header, exit);
		Connect(body, header);
		var left = CreateLong(function);
		var right = CreateLong(function);
		var condition = CreateLong(function);
		var invariant = CreateLong(function);
		foreach (var (value, argument) in new[]
			{
				(left, 0),
				(right, 1),
				(condition, 2)
			})
		{
			preheader.Instructions.Add(function.CreateInstruction(
				M68kMachineOperation.Argument,
				0,
				definitions: [value.Id],
				argumentIndex: argument));
		}
		preheader.Instructions.Add(function.CreateInstruction(
			M68kMachineOperation.Branch,
			1));
		header.Instructions.Add(function.CreateInstruction(
			M68kMachineOperation.ConditionalBranch,
			10,
			uses: [condition.Id],
			sourceInstruction: new CilInstruction(10, OpCodes.Brtrue, 20, 11)));
		body.Instructions.Add(function.CreateInstruction(
			M68kMachineOperation.Add,
			20,
			uses: [left.Id, right.Id],
			definitions: [invariant.Id],
			sourceInstruction: new CilInstruction(20, OpCodes.Add, null, 21)));
		body.Instructions.Add(function.CreateInstruction(
			M68kMachineOperation.LocalStore,
			21,
			uses: [invariant.Id],
			memoryEffect: M68kMachineMemoryEffect.Write,
			argumentIndex: 0));
		body.Instructions.Add(function.CreateInstruction(
			M68kMachineOperation.Branch,
			22));
		exit.Instructions.Add(function.CreateInstruction(
			M68kMachineOperation.Return,
			30));

		var statistics = M68kMachineOptimizer.Run(function, M68kCpuTarget.M68000);

		Assert.Equal(1, statistics.LoopInstructionsHoisted);
		Assert.Contains(preheader.Instructions, instruction =>
			instruction.Definitions.Contains(invariant.Id));
		Assert.DoesNotContain(body.Instructions, instruction =>
			instruction.Definitions.Contains(invariant.Id));
	}

	[Theory]
	[InlineData(false)]
	[InlineData(true)]
	public void LoopPhiCleanupPreservesCarriedValuesCopiesAndRegisterConstraints(bool differentRegisters)
	{
		var function = new M68kMachineFunction("loop-phi-cleanup", 0) { SimplifyLoopPhis = true };
		var entry = AddBlock(function, 0, 0);
		var header = AddBlock(function, 1, 10);
		var body = AddBlock(function, 2, 20);
		var exit = AddBlock(function, 3, 30);
		Connect(entry, header);
		Connect(header, body);
		Connect(header, exit);
		Connect(body, header);
		var initial = CreateLong(function);
		var condition = CreateLong(function);
		var delta = CreateLong(function);
		AddArgument(function, entry, initial.Id, 0);
		AddArgument(function, entry, condition.Id, 1);
		AddArgument(function, entry, delta.Id, 2);
		entry.Instructions.Add(function.CreateInstruction(M68kMachineOperation.Branch, 1));
		var stable = function.CreateValue(CilStackValueKind.Int32, M68kMachineValueWidth.Long,
			differentRegisters ? M68kRegisterSet.DataOrAddress : M68kRegisterSet.Data);
		var counter = CreateLong(function);
		var next = CreateLong(function);
		var copy = function.CreateValue(CilStackValueKind.Int32, M68kMachineValueWidth.Long,
			stable.AllowedRegisters);
		header.Phis.Add(new(stable.Id, new Dictionary<int, int> {
			[entry.Id] = initial.Id, [body.Id] = stable.Id }));
		header.Phis.Add(new(counter.Id, new Dictionary<int, int> {
			[entry.Id] = condition.Id, [body.Id] = next.Id }));
		header.Instructions.Add(function.CreateInstruction(M68kMachineOperation.ConditionalBranch,
			10, uses: [counter.Id], sourceInstruction: new CilInstruction(10, OpCodes.Brtrue, 20, 11)));
		body.Instructions.Add(function.CreateInstruction(M68kMachineOperation.Copy,
			20, uses: [stable.Id], definitions: [copy.Id]));
		body.Instructions.Add(function.CreateInstruction(M68kMachineOperation.LocalStore,
			21, uses: [copy.Id], memoryEffect: M68kMachineMemoryEffect.Write, argumentIndex: 0));
		body.Instructions.Add(function.CreateInstruction(M68kMachineOperation.Add,
			22, uses: [counter.Id, delta.Id], definitions: [next.Id],
			sourceInstruction: new CilInstruction(22, OpCodes.Add, null, 23)));
		body.Instructions.Add(function.CreateInstruction(M68kMachineOperation.Branch, 23));
		exit.Instructions.Add(function.CreateInstruction(M68kMachineOperation.Return, 30, uses: [counter.Id]));

		M68kControlFlowAnalysis.ComputeLoopDepths(function);
		var statistics = M68kMachineOptimizer.Run(function, M68kCpuTarget.M68000);

		Assert.Equal(differentRegisters, header.Phis.Any(phi => phi.Definition == stable.Id));
		Assert.Contains(header.Phis, phi => phi.Definition == counter.Id &&
			phi.Inputs[body.Id] == next.Id);
		Assert.Contains(body.Instructions, instruction => instruction.Operation == M68kMachineOperation.Copy &&
			instruction.Uses.SequenceEqual(new[] { differentRegisters ? stable.Id : initial.Id }));
		if (!differentRegisters) Assert.True(statistics.PhisRemoved > 0);
	}

	[Theory]
	[InlineData(false)]
	[InlineData(true)]
	public void ApplicationLoopCopySubstitutionReachesUsesInAnotherBlock(bool optimizeCopies)
	{
		var callSource = new CilInstruction(31, OpCodes.Call, 0x06000002, 32);
		var method = CreateMethod("Application.Copy", "Application.Copy::Loop",
			[callSource]);
		var origin = M68kMachineInstructionOrigin.Create(method, callSource);
		var function = new M68kMachineFunction("application-loop-copy", 0, method)
		{
			OptimizeRegisterCopies = optimizeCopies
		};
		var entry = AddBlock(function, 0, 0);
		var header = AddBlock(function, 1, 10);
		var body = AddBlock(function, 2, 20);
		var continuation = AddBlock(function, 3, 30);
		var exit = AddBlock(function, 4, 40);
		Connect(entry, header);
		Connect(header, body);
		Connect(header, exit);
		Connect(body, continuation);
		Connect(continuation, header);
		var initial = CreateLong(function);
		var increment = CreateLong(function);
		var counter = CreateLong(function);
		var produced = CreateLong(function);
		var copied = CreateLong(function);
		var next = CreateLong(function);
		AddArgument(function, entry, initial.Id, 0);
		AddArgument(function, entry, increment.Id, 1);
		entry.Instructions.Add(function.CreateInstruction(M68kMachineOperation.Branch, 1));
		header.Phis.Add(new(counter.Id, new Dictionary<int, int>
		{
			[entry.Id] = initial.Id,
			[continuation.Id] = next.Id
		}));
		header.Instructions.Add(function.CreateInstruction(M68kMachineOperation.ConditionalBranch,
			10, uses: [counter.Id], sourceInstruction: new CilInstruction(10, OpCodes.Brtrue, 20, 11)));
		body.Instructions.Add(function.CreateInstruction(M68kMachineOperation.Add,
			20, uses: [counter.Id, increment.Id], definitions: [produced.Id],
			sourceInstruction: new CilInstruction(20, OpCodes.Add, null, 21)));
		body.Instructions.Add(function.CreateInstruction(M68kMachineOperation.Copy,
			21, uses: [produced.Id], definitions: [copied.Id]));
		body.Instructions.Add(function.CreateInstruction(M68kMachineOperation.Branch, 22));
		continuation.Instructions.Add(function.CreateInstruction(M68kMachineOperation.LocalStore,
			30, uses: [copied.Id], memoryEffect: M68kMachineMemoryEffect.Write,
			argumentIndex: 0,
			exactMemoryAccesses:
			[
				new M68kExactMemoryAccess(
					FrameMemory(0, 4) with { OwnerValueId = copied.Id },
					M68kExactMemoryAccessKind.Write,
					copied.Id)
			]));
		continuation.Instructions.Add(function.CreateInstruction(M68kMachineOperation.Call,
			31, uses: [copied.Id], clobbers: M68kRegisterSet.Data,
			memoryEffect: M68kMachineMemoryEffect.Read | M68kMachineMemoryEffect.Write,
			isSafepoint: true, mayThrow: true, sourceInstruction: callSource,
			origin: origin,
			logicalCall: new M68kMachineLogicalCall(
				M68kMachineCallDispatchKind.Import, [], [copied.Id], [], false, origin)));
		continuation.Instructions.Add(function.CreateInstruction(M68kMachineOperation.Subtract,
			32, uses: [counter.Id, increment.Id], definitions: [next.Id],
			sourceInstruction: new CilInstruction(32, OpCodes.Sub, null, 33)));
		continuation.Instructions.Add(function.CreateInstruction(M68kMachineOperation.Branch, 33));
		exit.Instructions.Add(function.CreateInstruction(M68kMachineOperation.Return,
			40, uses: [counter.Id]));

		M68kControlFlowAnalysis.ComputeLoopDepths(function);
		M68kMachineOptimizer.Run(function, M68kCpuTarget.M68000);

		Assert.Equal(!optimizeCopies, body.Instructions.Any(instruction =>
			instruction.Operation == M68kMachineOperation.Copy));
		var expected = optimizeCopies ? produced.Id : copied.Id;
		var instructions = function.Blocks.SelectMany(static block => block.Instructions).ToArray();
		var store = Assert.Single(instructions, instruction =>
			instruction.Operation == M68kMachineOperation.LocalStore);
		Assert.Equal([expected], store.Uses);
		var access = Assert.Single(store.ExactMemoryAccesses);
		Assert.Equal(expected, access.ValueId);
		Assert.Equal(expected, access.Object.OwnerValueId);
		var call = Assert.Single(instructions, instruction =>
			instruction.Operation == M68kMachineOperation.Call);
		Assert.Equal([expected], call.LogicalCall!.ArgumentValueIds);
		M68kMachineIrVerifier.Verify(function);
	}


	[Theory]
	[InlineData("sum", true)]
	[InlineData("reordered", true)]
	[InlineData("wrap", true)]
	[InlineData("no-bias", true)]
	[InlineData("non-unit", false)]
	[InlineData("zero", false)]
	[InlineData("large", false)]
	[InlineData("odd", true)]
	[InlineData("composite", true)]
	[InlineData("two-shifts", true)]
	[InlineData("costly", false)]
	[InlineData("extra-use", false)]
	[InlineData("other-result", false)]
	[InlineData("checked", false)]
	[InlineData("volatile", false)]
	[InlineData("other-test", false)]
	[InlineData("other-index", false)]
	[InlineData("reserved", false)]
	[InlineData("memory", false)]
	[InlineData("call", false)]
	[InlineData("gc", false)]
	public void TerminalProgressionNeedsAPrivateScalarSum(string variant, bool folded)
	{
		var f = new M68kMachineFunction("return-progression", 0);
		var entry = AddBlock(f, 0, 0);
		var head = AddBlock(f, 1, 4);
		var body = AddBlock(f, 2, 8);
		var exit = AddBlock(f, 3, 18);
		Connect(entry, head);
		Connect(head, body);
		Connect(head, exit);
		Connect(body, head);
		int Data() => CreateLong(f).Id;
		int input = Data(), start = Data(), seed = Data(), sum = Data(), index = Data();
		int first = Data(), next = Data(), one = Data(), increment = Data(), limit = Data();
		int count = variant switch
		{
			"zero" => 0, "odd" => 7, "composite" => 9, "two-shifts" => 28,
			"costly" => 11, "large" => 512, _ => 8
		};
		int initial = variant switch { "no-bias" => -52, "wrap" => int.MaxValue, _ => 7 };
		if (variant == "reserved") f.ReservedRegisters = M68kRegisterSet.From(M68kRegister.D1);
		AddArgument(f, entry, input, 0);
		AddConstant(f, entry, start, 3, 1);
		AddConstant(f, entry, seed, initial, 2);
		head.Phis.Add(new(index, new Dictionary<int, int> { [0] = start, [2] = increment }));
		head.Phis.Add(new(sum, new Dictionary<int, int> { [0] = seed, [2] = next }));
		AddConstant(f, head, limit, 3 + count, 4);
		head.Instructions.Add(f.CreateInstruction(M68kMachineOperation.ConditionalBranch, 5, [index, limit],
			sourceInstruction: new CilInstruction(5, variant == "other-test" ? OpCodes.Ble : OpCodes.Blt_Un, 8, 18)));
		var left = variant == "reordered" ? sum : index;
		var right = variant == "reordered" ? index : sum;
		body.Instructions.Add(f.CreateInstruction(M68kMachineOperation.Add, 8, [input, left], [first],
			sourceInstruction: new CilInstruction(8, variant == "checked" ? OpCodes.Add_Ovf : OpCodes.Add, null, 9)));
		body.Instructions.Add(f.CreateInstruction(M68kMachineOperation.Add, 9,
			[first, variant == "other-index" ? index : right], [next],
			memoryEffect: variant == "volatile" ? M68kMachineMemoryEffect.Volatile : M68kMachineMemoryEffect.None));
		AddConstant(f, body, one, variant == "non-unit" ? 2 : 1, 10);
		body.Instructions.Add(f.CreateInstruction(M68kMachineOperation.Add, 11, [index, one], [increment]));
		if (variant is "memory" or "call" or "gc")
			body.Instructions.Add(f.CreateInstruction(variant switch
			{
				"call" => M68kMachineOperation.Call, "gc" => M68kMachineOperation.GcKeepAlive,
				_ => M68kMachineOperation.Store
			}, 12, [index], memoryEffect: variant == "memory" ? M68kMachineMemoryEffect.Write :
				M68kMachineMemoryEffect.None, isSafepoint: variant == "gc"));
		exit.Instructions.Add(f.CreateInstruction(M68kMachineOperation.Return, 18, variant switch
		{
			"extra-use" => [sum, index], "other-result" => [index], _ => [sum]
		}));

		Assert.Equal(folded, M68kMachineOptimizer.FoldTerminalProgression(f));
		if (!folded)
		{
			Assert.Equal(4, f.Blocks.Count);
			Assert.Equal(2, head.Phis.Count);
			return;
		}
		var code = Assert.Single(f.Blocks).Instructions;
		var shifts = code.Where(op => op.Operation == M68kMachineOperation.Shift).ToArray();
		Assert.Equal(count == 28 ? 2 : 1, shifts.Length);
		Assert.Equal(3, shifts[0].Immediate);
		if (count == 28) Assert.Equal(2, shifts[1].Immediate);
		Assert.Equal(count is 7 or 28, code.Any(op => op.Operation == M68kMachineOperation.Subtract));
		if (initial == -52) Assert.Equal(3, code.Count);
		else Assert.Equal(M68kMachineConstant.Int32(unchecked(initial + 3 * count + count * (count - 1) / 2)),
			Assert.Single(code, op => op.Operation == M68kMachineOperation.Constant).ConstantValue);
		Assert.Equal(M68kMachineOperation.Return, code[^1].Operation);
		M68kMachineIrVerifier.Verify(f);
	}

	private static void AddConstant(
		M68kMachineFunction function,
		M68kMachineBlock block,
		int definition,
		int value,
		int offset) =>
		block.Instructions.Add(function.CreateInstruction(
			M68kMachineOperation.Constant,
			offset,
			definitions: [definition],
			sourceInstruction: new CilInstruction(
				offset,
				OpCodes.Ldc_I4,
				value,
				offset + 1),
			constantValue: M68kMachineConstant.Int32(value)));

	private static M68kMachineValue CreateLong(M68kMachineFunction function) =>
		function.CreateValue(
			CilStackValueKind.Int32,
			M68kMachineValueWidth.Long,
			M68kRegisterSet.Data);

	private static M68kMachineValue CreateReference(M68kMachineFunction function) =>
		function.CreateValue(
			CilStackValueKind.Reference,
			M68kMachineValueWidth.Long,
			M68kRegisterSet.DataOrAddress,
			isGcReference: true);

	private static M68kMemoryObject SummaryField(
		int owner,
		string identity,
		bool isRoot = false) =>
		new(
			M68kMemoryObjectKind.ObjectField,
			$"summary:{identity}",
			isRoot,
			owner,
			Offset: 8,
			Size: 4);

	private static void AddArgument(
		M68kMachineFunction function,
		M68kMachineBlock block,
		int definition,
		int index) =>
		block.Instructions.Add(function.CreateInstruction(
			M68kMachineOperation.Argument,
			0,
			definitions: [definition],
			argumentIndex: index));

	private static void AddSummaryCall(
		M68kMachineFunction function,
		M68kMachineBlock block,
		CilInstruction source,
		CilMethod target,
		IReadOnlyList<int> arguments) =>
		block.Instructions.Add(function.CreateInstruction(
			M68kMachineOperation.Call,
			source.Offset,
			uses: arguments,
			memoryEffect: M68kMachineMemoryEffect.Read |
				M68kMachineMemoryEffect.Write,
			isSafepoint: true,
			mayThrow: true,
			sourceInstruction: source,
			logicalCall: new M68kMachineLogicalCall(
				M68kMachineCallDispatchKind.Direct,
				[target.Identity],
				arguments.ToImmutableArray(),
				[],
				false,
				function.OriginAt(source.Offset, source)!)));

	private static M68kMemoryObject FrameMemory(int index, int size) =>
		new(
			M68kMemoryObjectKind.FrameSlot,
			index.ToString(System.Globalization.CultureInfo.InvariantCulture),
			Offset: 0,
			Size: size);

	private static M68kMachineInstruction FrameStore(
		M68kMachineFunction function,
		M68kMemoryObject memory,
		int value,
		int offset,
		M68kMachineMemoryEffect memoryEffect = M68kMachineMemoryEffect.Write,
		int localIndex = 0) =>
		function.CreateInstruction(
			M68kMachineOperation.LocalStore,
			offset,
			uses: [value],
			memoryEffect: memoryEffect,
			argumentIndex: localIndex,
			exactMemoryAccesses:
			[
				new M68kExactMemoryAccess(
					memory,
					M68kExactMemoryAccessKind.Write,
					value)
			]);

	private static M68kMachineInstruction FrameLoad(
		M68kMachineFunction function,
		M68kMemoryObject memory,
		int value,
		int offset,
		CilInstruction? sourceInstruction = null,
		M68kMachineMemoryEffect memoryEffect = M68kMachineMemoryEffect.Read,
		int localIndex = 0) =>
		function.CreateInstruction(
			M68kMachineOperation.LocalLoad,
			offset,
			definitions: [value],
			memoryEffect: memoryEffect,
			sourceInstruction: sourceInstruction,
			argumentIndex: localIndex,
			exactMemoryAccesses:
			[
				new M68kExactMemoryAccess(
					memory,
					M68kExactMemoryAccessKind.Read,
					value)
			]);

	private static M68kMemoryPromotionStatistics RunPromotion(
		M68kMachineFunction function,
		IReadOnlyDictionary<int, M68kHeapOwnerFacts>? owners = null) =>
		M68kMemoryPromotionPass.Run(
			function,
			new M68kMemoryPromotionContext(
				null!,
				null!,
				new Dictionary<CilMethodIdentity, M68kMethodMemorySummary>(),
				new HashSet<M68kMemoryObject>(),
				owners ?? new Dictionary<int, M68kHeapOwnerFacts>(),
				function));

	private static M68kMachineBlock AddBlock(
		M68kMachineFunction function,
		int id,
		int ilOffset)
	{
		var block = new M68kMachineBlock(id, ilOffset);
		function.Blocks.Add(block);
		return block;
	}

	private static void Connect(M68kMachineBlock from, M68kMachineBlock to)
	{
		from.Successors.Add(to.Id);
		to.Predecessors.Add(from.Id);
	}

	private static CilMethod CreateMethod(
		string moduleName,
		string displayName,
		IReadOnlyList<CilInstruction> instructions,
		int methodRow = 1,
		MethodImplAttributes implAttributes = 0) =>
		new(
			MetadataTokens.MethodDefinitionHandle(methodRow),
			default,
			displayName,
			displayName.Split("::")[^1],
			default,
			[],
			instructions,
			[],
			false,
			null,
			null,
			null,
			moduleName,
			ImplAttributes: implAttributes);
}
