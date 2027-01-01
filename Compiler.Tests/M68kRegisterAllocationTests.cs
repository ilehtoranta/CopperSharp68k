using System.Reflection.Emit;
using CopperSharp.Compiler.Backend;
using CopperSharp.Compiler.Metadata;

namespace CopperSharp.Compiler.Tests;

public sealed class M68kRegisterAllocationTests
{
	[Theory]
	[InlineData(1, false, false, true)]
	[InlineData(-8, false, false, true)]
	[InlineData(9, false, false, false)]
	[InlineData(0, false, false, false)]
	[InlineData(1, true, false, false)]
	[InlineData(1, false, true, false)]
	public void LoopQuickConstantsYieldVolatileRegistersToLiveValues(
		int delta, bool reused, bool mayThrow, bool deferred)
	{
		var function = new M68kMachineFunction("loop-add", 0) { DeferLoopQuickConstants = true };
		var block = AddBlock(function, 0, 0);
		block.LoopDepth = 1;
		var counter = CreateLong(function);
		var source = CreateLong(function);
		var constant = CreateLong(function);
		var result = CreateLong(function);
		block.Instructions.Add(function.CreateInstruction(M68kMachineOperation.Other, 0, definitions: [counter.Id]));
		block.Instructions.Add(function.CreateInstruction(M68kMachineOperation.Other, 1, definitions: [source.Id]));
		block.Instructions.Add(function.CreateInstruction(M68kMachineOperation.Constant, 2,
			definitions: [constant.Id], constantValue: M68kMachineConstant.Int32(delta)));
		block.Instructions.Add(function.CreateInstruction(M68kMachineOperation.Add, 3,
			uses: [source.Id, constant.Id], definitions: [result.Id], mayThrow: mayThrow));
		block.Instructions.Add(function.CreateInstruction(M68kMachineOperation.Return, 4,
			uses: reused ? [counter.Id, result.Id, constant.Id] : [counter.Id, result.Id]));

		var allocation = Allocate(function, out var graph);
		Assert.Equal(deferred, graph.LoopQuickConstants.Contains(constant.Id));
		Assert.Empty(allocation.SpilledValues);
		if (deferred)
		{
			Assert.True(allocation.Registers[counter.Id].Register <= M68kRegister.D1);
			Assert.True(allocation.Registers[source.Id].Register <= M68kRegister.D1);
		}
		M68kGraphColoringAllocator.VerifyAllocation(function, graph, allocation);
	}

	[Theory]
	[InlineData(true, false, false)]
	[InlineData(true, false, true)]
	[InlineData(true, true, false)]
	[InlineData(false, false, false)]
	public void ImmediateShiftAffinityRequiresADyingLoopInput(bool enabled, bool live, bool rotate)
	{
		var function = new M68kMachineFunction("shift", 0) { PreferInPlaceImmediateShifts = enabled };
		var block = AddBlock(function, 0, 0);
		block.LoopDepth = 1;
		var source = CreateLong(function);
		var result = CreateLong(function);
		block.Instructions.Add(function.CreateInstruction(M68kMachineOperation.Constant, 0, definitions: [source.Id]));
		block.Instructions.Add(function.CreateInstruction(
			rotate ? M68kMachineOperation.RotateImmediate : M68kMachineOperation.Shift,
			1, uses: [source.Id], definitions: [result.Id], immediate: 3));
		block.Instructions.Add(function.CreateInstruction(M68kMachineOperation.Return, 2,
			uses: live ? [source.Id, result.Id] : [result.Id]));
		var allocation = Allocate(function, out var graph);
		Assert.Equal(enabled && !live, graph.CopyPreferenceWeight(source.Id, result.Id) != 0);
		if (enabled)
			Assert.Equal(!live, allocation.Registers[source.Id] == allocation.Registers[result.Id]);
		M68kGraphColoringAllocator.VerifyAllocation(function, graph, allocation);
	}

	[Theory]
	[InlineData((int)M68kMachineOperation.Add)]
	[InlineData((int)M68kMachineOperation.And)]
	[InlineData((int)M68kMachineOperation.Or)]
	[InlineData((int)M68kMachineOperation.Xor)]
	public void CommutativePairResultCannotPartiallyOverwriteTheRightOperand(int operationId)
	{
		var operation = (M68kMachineOperation)operationId;
		var function = new M68kMachineFunction("pair-binary-overlap", 0);
		var block = AddBlock(function, 0, 0);
		var left = function.CreateValue(CilStackValueKind.Int64, M68kMachineValueWidth.LongPair,
			M68kRegisterSet.DataPairStarts, precoloredRegister: M68kRegister.D4);
		var right = function.CreateValue(CilStackValueKind.Int64, M68kMachineValueWidth.LongPair,
			M68kRegisterSet.From(M68kRegister.D1, M68kRegister.D2));
		var result = function.CreateValue(CilStackValueKind.Int64, M68kMachineValueWidth.LongPair,
			M68kRegisterSet.DataPairStarts, precoloredRegister: M68kRegister.D0);
		block.Instructions.Add(function.CreateInstruction(M68kMachineOperation.Constant, 0, definitions: [left.Id]));
		block.Instructions.Add(function.CreateInstruction(M68kMachineOperation.Constant, 1, definitions: [right.Id]));
		block.Instructions.Add(function.CreateInstruction(operation, 2, uses: [left.Id, right.Id], definitions: [result.Id]));
		block.Instructions.Add(function.CreateInstruction(M68kMachineOperation.Return, 3, uses: [result.Id]));
		var allocation = Allocate(function, out var graph);
		Assert.Empty(allocation.SpilledValues);
		Assert.Equal(M68kRegister.D2, allocation.Registers[right.Id].Register);
		M68kGraphColoringAllocator.VerifyAllocation(function, graph, allocation);
		var corrupt = new M68kAllocationResult(new Dictionary<int, M68kAllocatedLocation> {
			[left.Id] = new(M68kRegister.D4, true), [right.Id] = new(M68kRegister.D1, true), [result.Id] = new(M68kRegister.D0, true)
		}, new HashSet<int>());
		Assert.Throws<InvalidOperationException>(() => M68kGraphColoringAllocator.VerifyAllocation(function, graph, corrupt));
	}

	[Theory]
	[InlineData(false)]
	[InlineData(true)]
	public void PairReloadEvictsOrdinaryValuesButPreservesFixedLocations(bool fixedNeighbors)
	{
		var function = new M68kMachineFunction("fragmented-pair-reload", 0);
		var block = AddBlock(function, 0, 0);
		var reload = function.CreateValue(CilStackValueKind.Int64, M68kMachineValueWidth.LongPair,
			M68kRegisterSet.DataPairStarts, isSpillTemporary: true);
		var neighbors = new[] { M68kRegister.D0, M68kRegister.D2, M68kRegister.D4, M68kRegister.D6 }
			.Select(register => function.CreateValue(CilStackValueKind.Int32, M68kMachineValueWidth.Long,
				M68kRegisterSet.From(register), precoloredRegister: fixedNeighbors ? register : null)).ToArray();
		foreach (var value in neighbors.Append(reload))
			block.Instructions.Add(function.CreateInstruction(M68kMachineOperation.Other, 0, definitions: [value.Id]));
		block.Instructions.Add(function.CreateInstruction(M68kMachineOperation.Return, 1));
		var graph = new M68kInterferenceGraph(function.Values.Keys);
		foreach (var neighbor in neighbors) graph.AddEdge(reload.Id, neighbor.Id);
		var allocation = M68kGraphColoringAllocator.Allocate(function, graph);
		if (fixedNeighbors)
		{
			Assert.Equal(new[] { reload.Id }, allocation.SpilledValues);
			Assert.All(neighbors, neighbor => Assert.Equal(neighbor.PrecoloredRegister, allocation.Registers[neighbor.Id].Register));
		}
		else
		{
			Assert.Contains(reload.Id, allocation.Registers.Keys);
			Assert.Single(allocation.SpilledValues);
			Assert.DoesNotContain(reload.Id, allocation.SpilledValues);
		}
		M68kGraphColoringAllocator.VerifyAllocation(function, graph, allocation);
	}

	[Theory]
	[InlineData(false)]
	[InlineData(true)]
	public void EquivalentLongPairsUseIdenticalOrDisjointRegisters(bool optimizeRegisterCopies)
	{
		var function = new M68kMachineFunction("pair-copy-overlap", 0)
		{
			OptimizeRegisterCopies = optimizeRegisterCopies
		};
		var block = AddBlock(function, 0, 0);
		var source = function.CreateValue(CilStackValueKind.Int64, M68kMachineValueWidth.LongPair,
			M68kRegisterSet.From(M68kRegister.D1, M68kRegister.D2));
		var copy = function.CreateValue(CilStackValueKind.Int64, M68kMachineValueWidth.LongPair,
			M68kRegisterSet.DataPairStarts, precoloredRegister: M68kRegister.D0);
		block.Instructions.Add(function.CreateInstruction(M68kMachineOperation.Constant, 0, definitions: [source.Id]));
		block.Instructions.Add(function.CreateInstruction(M68kMachineOperation.Copy, 1, uses: [source.Id], definitions: [copy.Id]));
		block.Instructions.Add(function.CreateInstruction(M68kMachineOperation.OutgoingArgumentPush, 2,
			uses: [copy.Id], memoryEffect: M68kMachineMemoryEffect.Write, argumentIndex: 4));
		block.Instructions.Add(function.CreateInstruction(M68kMachineOperation.Return, 3, uses: [source.Id]));
		var allocation = Allocate(function, out var graph);
		Assert.Empty(allocation.SpilledValues);
		Assert.Equal(M68kRegister.D2, allocation.Registers[source.Id].Register);
		M68kGraphColoringAllocator.VerifyAllocation(function, graph, allocation);
		var corrupt = new M68kAllocationResult(new Dictionary<int, M68kAllocatedLocation>
		{
			[source.Id] = new(M68kRegister.D1, true), [copy.Id] = new(M68kRegister.D0, true)
		}, new HashSet<int>());
		Assert.Throws<InvalidOperationException>(() => M68kGraphColoringAllocator.VerifyAllocation(function, graph, corrupt));
	}

	[Fact]
	public void LoopFootprintDetectsInstructionCacheIndexConflicts()
	{
		var layouts = new[]
		{
			new M68kLoopLayout(
				"cache-conflict",
				12,
				"header",
				new[]
				{
					new M68kLoopBlockLayout("header", "first-end"),
					new M68kLoopBlockLayout("second", "second-end")
				})
		};
		var labels = new Dictionary<string, int>
		{
			["header"] = 0,
			["second"] = 256
		};
		var anchors = new Dictionary<string, int>
		{
			["first-end"] = 128,
			["second-end"] = 384
		};

		var footprint = Assert.Single(
			M68kLoopFootprintAnalysis.Measure(layouts, labels, anchors, 0x1000));

		Assert.Equal(0x1000u, footprint.HeaderAddress);
		Assert.Equal(256, footprint.InstructionBytes);
		Assert.Equal(384, footprint.SpanBytes);
		Assert.Equal(64, footprint.CacheLineCount);
		Assert.False(footprint.FitsIn256ByteInstructionCache);
	}

	[Fact]
	public void CompactBlockLayoutKeepsShortTargetsBesideDispatch()
	{
		var function = new M68kMachineFunction("compact-switch", 0);
		var entry = AddBlock(function, 0, 0);
		var large = AddBlock(function, 1, 10);
		var next = AddBlock(function, 2, 20);
		var left = AddBlock(function, 3, 30);
		var right = AddBlock(function, 4, 40);
		entry.Instructions.Add(function.CreateInstruction(M68kMachineOperation.Switch, 0));
		Connect(entry, large);
		Connect(entry, left);
		Connect(entry, right);
		Connect(large, next);
		for (int i = 0; i < 80; i++)
			large.Instructions.Add(function.CreateInstruction(M68kMachineOperation.Constant, 10));
		Assert.Equal(large.Id, CreateIdentityLayout(function).BlockIds[1]);

		function.OptimizeCopyChains = true;
		var order = CreateIdentityLayout(function).BlockIds;
		Assert.Equal(entry.Id, order[0]);
		Assert.Equal(large.Id, order[^2]);
		Assert.Equal(next.Id, order[^1]);
		Assert.Equal(order, CreateIdentityLayout(function).BlockIds);
	}

	[Fact]
	public void BlockLayoutUsesOriginalFalseSuccessorAsDiamondFallthrough()
	{
		var function = new M68kMachineFunction("layout-diamond", 0);
		var entry = AddBlock(function, 0, 0);
		var taken = AddBlock(function, 1, 10);
		var fallthrough = AddBlock(function, 2, 20);
		var join = AddBlock(function, 3, 30);
		Connect(entry, taken);
		Connect(entry, fallthrough);
		Connect(taken, join);
		Connect(fallthrough, join);

		var layout = CreateIdentityLayout(function);

		Assert.Equal(entry.Id, layout.BlockIds[0]);
		Assert.Equal(fallthrough.Id, layout.BlockIds[1]);
		Assert.Equal(layout.BlockIds, CreateIdentityLayout(function).BlockIds);
	}

	[Fact]
	public void BlockLayoutKeepsLoopBodyAheadOfExit()
	{
		var function = new M68kMachineFunction("layout-loop", 0);
		var entry = AddBlock(function, 0, 0);
		var header = AddBlock(function, 1, 10);
		var exit = AddBlock(function, 2, 20);
		var body = AddBlock(function, 3, 30);
		Connect(entry, header);
		Connect(header, exit);
		Connect(header, body);
		Connect(body, header);
		M68kControlFlowAnalysis.ComputeLoopDepths(function);

		var layout = CreateIdentityLayout(function);
		var order = layout.BlockIds.ToList();

		Assert.True(
			order.IndexOf(body.Id) < order.IndexOf(exit.Id));
	}

	[Theory]
	[InlineData(false)]
	[InlineData(true)]
	public void BlockLayoutKeepsSmallRejoiningSidePathNearLoopChainHead(bool switchIncoming)
	{
		var function = new M68kMachineFunction("layout-rejoining-side-path", 0);
		var entry = AddBlock(function, 0, 0);
		var fallback = AddBlock(function, 1, 10);
		var acquire = AddBlock(function, 2, 20);
		var setup = AddBlock(function, 3, 30);
		var loop = AddBlock(function, 4, 40);
		var done = AddBlock(function, 5, 50);
		var side = AddBlock(function, 6, 60);
		var closed = AddBlock(function, 7, 70);
		Connect(entry, acquire); Connect(entry, fallback);
		Connect(acquire, side); Connect(acquire, setup);
		Connect(setup, loop); Connect(loop, loop); Connect(loop, done);
		Connect(side, setup); Connect(side, closed);
		loop.LoopDepth = 1;
		if (switchIncoming)
		{
			entry.Instructions.Add(function.CreateInstruction(M68kMachineOperation.Switch, 0));
			Connect(entry, side);
		}

		var order = CreateIdentityLayout(function).BlockIds.ToList();

		Assert.Equal(entry.Id, order[0]);
		Assert.Equal(order.IndexOf(acquire.Id) + 1, order.IndexOf(setup.Id));
		Assert.Equal(order.IndexOf(setup.Id) + 1, order.IndexOf(loop.Id));
		if (switchIncoming) Assert.True(order.IndexOf(side.Id) > order.IndexOf(loop.Id));
		else Assert.Equal(order.IndexOf(acquire.Id) - 1, order.IndexOf(closed.Id));
	}

	[Fact]
	public void BlockLayoutSinksTransitiveColdFailureChain()
	{
		var function = new M68kMachineFunction("layout-cold-chain", 0);
		var entry = AddBlock(function, 0, 0);
		var hot = AddBlock(function, 1, 10);
		var coldForwarder = AddBlock(function, 2, 20);
		var coldThrow = AddBlock(function, 3, 30);
		Connect(entry, hot);
		Connect(entry, coldForwarder);
		Connect(coldForwarder, coldThrow);
		coldForwarder.Instructions.Add(function.CreateInstruction(
			M68kMachineOperation.Branch,
			20));
		coldThrow.Instructions.Add(function.CreateInstruction(
			M68kMachineOperation.Throw,
			30));

		var layout = CreateIdentityLayout(function);

		Assert.Equal(entry.Id, layout.BlockIds[0]);
		Assert.Equal(hot.Id, layout.BlockIds[1]);
		Assert.Contains(coldForwarder.Id, layout.ColdBlockIds);
		Assert.Contains(coldThrow.Id, layout.ColdBlockIds);
		Assert.DoesNotContain(hot.Id, layout.ColdBlockIds);
		Assert.True(
			layout.BlockIds.ToList().IndexOf(coldForwarder.Id) >
			layout.BlockIds.ToList().IndexOf(hot.Id));
	}

	[Fact]
	public void BlockLayoutPlacesConditionalHeaderBeforeReciprocalLoopBody()
	{
		var function = new M68kMachineFunction("layout-loop-fallthrough", 0);
		var entry = AddBlock(function, 0, 0);
		var header = AddBlock(function, 1, 10);
		var body = AddBlock(function, 2, 20);
		var exit = AddBlock(function, 3, 30);
		Connect(entry, header);
		Connect(header, body);
		Connect(header, exit);
		Connect(body, header);
		M68kControlFlowAnalysis.ComputeLoopDepths(function);

		var layout = CreateIdentityLayout(function);
		var order = layout.BlockIds.ToList();

		var headerIndex = order.IndexOf(header.Id);
		Assert.True(headerIndex < order.IndexOf(body.Id));
		Assert.Contains(order[headerIndex + 1], new[] { body.Id, exit.Id });
	}

	[Fact]
	public void BlockLayoutPlacesSelectedCriticalEdgeBlockAfterConditional()
	{
		var function = new M68kMachineFunction("layout-critical-edge", 0);
		var entry = AddBlock(function, 0, 0);
		var alternate = AddBlock(function, 1, 10);
		var join = AddBlock(function, 2, 20);
		var split = AddBlock(function, 3, 20);
		Connect(entry, alternate);
		Connect(entry, split);
		Connect(alternate, join);
		Connect(split, join);
		split.Instructions.Add(function.CreateInstruction(
			M68kMachineOperation.Branch,
			20));

		var layout = CreateIdentityLayout(function);
		var order = layout.BlockIds.ToList();

		var entryIndex = order.IndexOf(entry.Id);
		Assert.Equal(split.Id, layout.BlockIds[entryIndex + 1]);
	}

	[Fact]
	public void BlockLayoutCanSelectTrueEdgeBlockAsFallthrough()
	{
		var function = new M68kMachineFunction("layout-true-edge", 0);
		var entry = AddBlock(function, 0, 0);
		var falseBlock = AddBlock(function, 1, 10);
		var join = AddBlock(function, 2, 20);
		var trueEdge = AddBlock(function, 3, 20);
		Connect(entry, trueEdge);
		Connect(entry, falseBlock);
		Connect(trueEdge, join);
		trueEdge.Instructions.Add(function.CreateInstruction(
			M68kMachineOperation.Branch,
			20));

		var layout = CreateIdentityLayout(function);

		Assert.Equal([entry.Id, trueEdge.Id], layout.BlockIds.Take(2));
	}

	[Fact]
	public void BlockLayoutPrefersLoopBodyOverSplitExitEdge()
	{
		var function = new M68kMachineFunction("layout-split-loop-exit", 0);
		var entry = AddBlock(function, 0, 0);
		var header = AddBlock(function, 1, 10);
		var body = AddBlock(function, 2, 20);
		var exit = AddBlock(function, 3, 30);
		var splitExit = AddBlock(function, 4, 30);
		Connect(entry, header);
		Connect(header, body);
		Connect(header, splitExit);
		Connect(body, header);
		Connect(splitExit, exit);
		AddPlainBranch(function, splitExit);
		M68kControlFlowAnalysis.ComputeLoopDepths(function);

		var layout = CreateIdentityLayout(function);

		Assert.Equal(body.Id, layout.BlockIds[layout.BlockIds.ToList().IndexOf(header.Id) + 1]);
	}

	[Fact]
	public void BlockLayoutPrefersNormalPathOverSplitColdEdge()
	{
		var function = new M68kMachineFunction("layout-split-cold", 0);
		var entry = AddBlock(function, 0, 0);
		var normal = AddBlock(function, 1, 10);
		var failure = AddBlock(function, 2, 20);
		var splitFailure = AddBlock(function, 3, 20);
		Connect(entry, normal);
		Connect(entry, splitFailure);
		Connect(splitFailure, failure);
		AddPlainBranch(function, splitFailure);
		failure.Instructions.Add(function.CreateInstruction(M68kMachineOperation.Throw, 20));

		var layout = CreateIdentityLayout(function);

		Assert.Equal(normal.Id, layout.BlockIds[1]);
	}

	[Fact]
	public void BlockLayoutKeepsEntryAndExceptionBlocksAsChainRoots()
	{
		var function = new M68kMachineFunction("layout-roots", 0);
		var entry = AddBlock(function, 0, 0);
		var normal = AddBlock(function, 1, 10);
		var handler = AddBlock(function, 2, 20);
		handler.IsExceptionEntry = true;
		Connect(entry, normal);
		Connect(normal, handler);

		var layout = CreateIdentityLayout(function);

		Assert.Equal(entry.Id, layout.BlockIds[0]);
		Assert.Equal(handler.Id, layout.BlockIds[^1]);
	}

	[Fact]
	public void FinalDestinationsCollapseForwardingChainsAndPreserveAliases()
	{
		var function = new M68kMachineFunction("final-destinations-chain", 0);
		var entry = AddBlock(function, 0, 0);
		var first = AddBlock(function, 1, 10);
		var second = AddBlock(function, 2, 20);
		var merge = AddBlock(function, 3, 30);
		var target = AddBlock(function, 4, 40);
		Connect(entry, first);
		Connect(entry, second);
		Connect(first, merge);
		Connect(second, merge);
		Connect(merge, target);
		AddPlainBranch(function, first);
		AddPlainBranch(function, second);
		AddPlainBranch(function, merge);

		var plan = M68kFinalDestinationPlan.Create(
			function,
			CreateEmptyParallelCopies());

		Assert.Equal(target.Id, plan.Resolve(first.Id));
		Assert.Equal(target.Id, plan.Resolve(second.Id));
		Assert.Equal(target.Id, plan.Resolve(merge.Id));
		Assert.Equal([entry.Id, target.Id], plan.EmittedBlockIds);
		Assert.Equal([first.Id, second.Id, merge.Id], plan.AliasesByDestination[target.Id]);
		var repeated = M68kFinalDestinationPlan.Create(
			function,
			CreateEmptyParallelCopies());
		Assert.Equal(
			plan.FinalDestinationByBlock.OrderBy(static item => item.Key),
			repeated.FinalDestinationByBlock.OrderBy(static item => item.Key));
	}

	[Fact]
	public void FinalDestinationsRetainCyclesAndCollapseTheirAcyclicPrefix()
	{
		var function = new M68kMachineFunction("final-destinations-cycle", 0);
		var entry = AddBlock(function, 0, 0);
		var prefix = AddBlock(function, 1, 10);
		var firstCycle = AddBlock(function, 2, 20);
		var secondCycle = AddBlock(function, 3, 30);
		Connect(entry, prefix);
		Connect(prefix, firstCycle);
		Connect(firstCycle, secondCycle);
		Connect(secondCycle, firstCycle);
		AddPlainBranch(function, prefix);
		AddPlainBranch(function, firstCycle);
		AddPlainBranch(function, secondCycle);

		var plan = M68kFinalDestinationPlan.Create(
			function,
			CreateEmptyParallelCopies());

		Assert.Equal(firstCycle.Id, plan.Resolve(prefix.Id));
		Assert.Equal(firstCycle.Id, plan.Resolve(firstCycle.Id));
		Assert.Equal(secondCycle.Id, plan.Resolve(secondCycle.Id));
		Assert.Equal([entry.Id, firstCycle.Id, secondCycle.Id], plan.EmittedBlockIds);
		Assert.Equal([prefix.Id], plan.AliasesByDestination[firstCycle.Id]);
	}

	[Fact]
	public void FrameOmitsAllocatedCalleeSavedValueRemovedFromFinalIr()
	{
		var function = new M68kMachineFunction("dead-callee-save", 0);
		var block = AddBlock(function, 0, 0);
		var live = CreateLong(function);
		var removed = CreateLong(function);
		block.Instructions.Add(function.CreateInstruction(
			M68kMachineOperation.Other,
			0,
			definitions: [live.Id]));
		block.Instructions.Add(function.CreateInstruction(
			M68kMachineOperation.Return,
			1,
			uses: [live.Id]));
		var allocation = new M68kAllocationResult(
			new Dictionary<int, M68kAllocatedLocation>
			{
				[live.Id] = new(M68kRegister.D2, IsPair: false),
				[removed.Id] = new(M68kRegister.D3, IsPair: false)
			},
			new HashSet<int>());

		var frame = M68kAllocatedFramePlanner.Create(
			function,
			allocation,
			new M68kSpillLayout(
				new Dictionary<int, M68kSpillSlot>(),
				new HashSet<int>(),
				FrameBytes: 0),
			new M68kSafepointPlan(
				[],
				new Dictionary<int, int>(),
				FirstRootSlot: 0,
				RootSlotCount: 0),
			new M68kParallelCopyPlan(
				new Dictionary<
					(int From, int To),
					IReadOnlyList<M68kParallelCopy>>(),
				NeedsTemporarySlot: false));

		Assert.Equal([M68kRegister.D2], frame.CalleeSavedRegisters);
	}

	[Theory]
	[InlineData(false)]
	[InlineData(true)]
	public void ZeroSizedHomesCannotResetFrameAllocation(bool argument)
	{
		var function = new M68kMachineFunction("zero-home", 0);
		function.LocalHomes.Add(0, new M68kFrameHome(0, 12, false, false));
		var homes = argument ? function.ArgumentHomes : function.LocalHomes;
		homes.Add(1, new M68kFrameHome(1, 0, false, false));
		Assert.Throws<InvalidOperationException>(() => M68kAllocatedFramePlanner.Create(function,
			new M68kAllocationResult(new Dictionary<int, M68kAllocatedLocation>(), new HashSet<int>()),
			new M68kSpillLayout(new Dictionary<int, M68kSpillSlot>(), new HashSet<int>(), 0),
			new M68kSafepointPlan([], new Dictionary<int, int>(), 0, 0),
			new M68kParallelCopyPlan(new Dictionary<(int From, int To), IReadOnlyList<M68kParallelCopy>>(), false)));
	}

	[Fact]
	public void ExceptionFrameReservesOnlyActiveExceptionAndPendingActionSlots()
	{
		var function = new M68kMachineFunction("exception-frame", 0)
		{
			HasExceptionHandlers = true
		};

		var frame = M68kAllocatedFramePlanner.Create(
			function,
			new M68kAllocationResult(
				new Dictionary<int, M68kAllocatedLocation>(),
				new HashSet<int>()),
			new M68kSpillLayout(
				new Dictionary<int, M68kSpillSlot>(),
				new HashSet<int>(),
				FrameBytes: 0),
			new M68kSafepointPlan(
				[],
				new Dictionary<int, int>(),
				FirstRootSlot: 0,
				RootSlotCount: 0),
			new M68kParallelCopyPlan(
				new Dictionary<
					(int From, int To),
					IReadOnlyList<M68kParallelCopy>>(),
				NeedsTemporarySlot: false));

		Assert.Equal(0, frame.ActiveExceptionOffset);
		Assert.Equal(4, frame.PendingActionOffset);
		Assert.Equal(8, frame.FrameBytes);
	}

	[Fact]
	public void FinalDestinationsRetainSemanticForwarders()
	{
		var function = new M68kMachineFunction("final-destinations-effects", 0);
		var entry = AddBlock(function, 0, 0);
		var exceptionEntry = AddBlock(function, 1, 10);
		var phiBlock = AddBlock(function, 2, 20);
		var copiedEdge = AddBlock(function, 3, 30);
		var leave = AddBlock(function, 4, 40);
		var effectful = AddBlock(function, 5, 50);
		var target = AddBlock(function, 6, 60);
		exceptionEntry.IsExceptionEntry = true;
		foreach (var block in new[]
			{
				exceptionEntry,
				phiBlock,
				copiedEdge,
				leave,
				effectful
			})
		{
			Connect(entry, block);
			Connect(block, target);
		}
		var source = CreateLong(function);
		var result = CreateLong(function);
		entry.Instructions.Add(function.CreateInstruction(
			M68kMachineOperation.Other,
			0,
			definitions: [source.Id]));
		phiBlock.Phis.Add(new M68kMachinePhi(
			result.Id,
			new Dictionary<int, int> { [entry.Id] = source.Id }));
		AddPlainBranch(function, exceptionEntry);
		AddPlainBranch(function, phiBlock);
		AddPlainBranch(function, copiedEdge);
		leave.Instructions.Add(function.CreateInstruction(
			M68kMachineOperation.Branch,
			leave.StartIlOffset,
			sourceInstruction: new CilInstruction(
				leave.StartIlOffset,
				OpCodes.Leave,
				target.StartIlOffset,
				leave.StartIlOffset + 5)));
		effectful.Instructions.Add(function.CreateInstruction(
			M68kMachineOperation.Branch,
			effectful.StartIlOffset,
			memoryEffect: M68kMachineMemoryEffect.Write));
		var edgeCopies = new Dictionary<
			(int From, int To),
			IReadOnlyList<M68kParallelCopy>>
		{
			[(entry.Id, copiedEdge.Id)] =
			[
				new M68kParallelCopy(
					M68kStorageLocation.Register(M68kRegister.D0),
					M68kStorageLocation.Register(M68kRegister.D1))
			]
		};

		var plan = M68kFinalDestinationPlan.Create(
			function,
			new M68kParallelCopyPlan(edgeCopies, NeedsTemporarySlot: false));

		foreach (var block in new[]
			{
				entry,
				exceptionEntry,
				phiBlock,
				copiedEdge,
				leave,
				effectful
			})
		{
			Assert.Equal(block.Id, plan.Resolve(block.Id));
		}
	}

	[Fact]
	public void BlockLayoutUsesFinalDestinationsAndOmitsForwarders()
	{
		var function = new M68kMachineFunction("layout-final-destinations", 0);
		var entry = AddBlock(function, 0, 0);
		var forwarding = AddBlock(function, 1, 10);
		var target = AddBlock(function, 2, 20);
		Connect(entry, forwarding);
		Connect(forwarding, target);
		AddPlainBranch(function, forwarding);
		var finalDestinations = M68kFinalDestinationPlan.Create(
			function,
			CreateEmptyParallelCopies());

		var layout = M68kBlockLayoutPlan.Create(function, finalDestinations);

		Assert.Equal([entry.Id, target.Id], layout.BlockIds);
	}

	[Fact]
	public void VerifierRejectsByteValueInAddressRegisterClass()
	{
		var function = new M68kMachineFunction("invalid-byte", 0);
		var block = new M68kMachineBlock(0, 0);
		function.Blocks.Add(block);
		var value = function.CreateValue(
			CilStackValueKind.UnsignedByte,
			M68kMachineValueWidth.Byte,
			M68kRegisterSet.Address);
		block.Instructions.Add(function.CreateInstruction(
			M68kMachineOperation.Constant,
			0,
			definitions: [value.Id]));

		var exception = Assert.Throws<InvalidOperationException>(
			() => M68kMachineIrVerifier.Verify(function));

		Assert.Contains("allows an address register", exception.Message);
	}

	[Fact]
	public void LivenessUsesPhiInputOnlyOnItsIncomingEdge()
	{
		var function = new M68kMachineFunction("diamond", 0);
		var entry = AddBlock(function, 0, 0);
		var left = AddBlock(function, 1, 10);
		var right = AddBlock(function, 2, 20);
		var join = AddBlock(function, 3, 30);
		Connect(entry, left);
		Connect(entry, right);
		Connect(left, join);
		Connect(right, join);

		var condition = CreateLong(function);
		var leftValue = CreateLong(function);
		var rightValue = CreateLong(function);
		var result = CreateLong(function);
		entry.Instructions.Add(function.CreateInstruction(
			M68kMachineOperation.Constant,
			0,
			definitions: [condition.Id]));
		entry.Instructions.Add(function.CreateInstruction(
			M68kMachineOperation.ConditionalBranch,
			1,
			uses: [condition.Id]));
		left.Instructions.Add(function.CreateInstruction(
			M68kMachineOperation.Constant,
			10,
			definitions: [leftValue.Id]));
		right.Instructions.Add(function.CreateInstruction(
			M68kMachineOperation.Constant,
			20,
			definitions: [rightValue.Id]));
		join.Phis.Add(new M68kMachinePhi(
			result.Id,
			new Dictionary<int, int>
			{
				[left.Id] = leftValue.Id,
				[right.Id] = rightValue.Id
			}));
		join.Instructions.Add(function.CreateInstruction(
			M68kMachineOperation.Return,
			30,
			uses: [result.Id]));

		var liveness = M68kLivenessAnalysis.Analyze(function);

		Assert.Contains(leftValue.Id, liveness.LiveOut[left.Id]);
		Assert.DoesNotContain(rightValue.Id, liveness.LiveOut[left.Id]);
		Assert.Contains(rightValue.Id, liveness.LiveOut[right.Id]);
		Assert.DoesNotContain(leftValue.Id, liveness.LiveOut[right.Id]);
		Assert.Empty(liveness.LiveIn[join.Id]);
	}

	[Fact]
	public void ApplicationAllocationPrefersThePhiSourceUsedByMoreIncomingEdges()
	{
		var function = new M68kMachineFunction("repeated-phi-source", 0);
		var entry = AddBlock(function, 0, 0);
		var first = AddBlock(function, 1, 10);
		var second = AddBlock(function, 2, 20);
		var third = AddBlock(function, 3, 30);
		var join = AddBlock(function, 4, 40);
		Connect(entry, first);
		Connect(entry, second);
		Connect(first, join);
		Connect(second, join);
		Connect(second, third);
		Connect(third, join);
		var rare = CreateFixedLong(function, M68kRegister.D1);
		var common = CreateFixedLong(function, M68kRegister.D0);
		var result = CreateLong(function);
		entry.Instructions.Add(function.CreateInstruction(
			M68kMachineOperation.Other, 0, definitions: [rare.Id]));
		entry.Instructions.Add(function.CreateInstruction(
			M68kMachineOperation.Other, 0, definitions: [common.Id]));
		entry.Instructions.Add(function.CreateInstruction(
			M68kMachineOperation.ConditionalBranch, 1, uses: [rare.Id]));
		AddPlainBranch(function, first);
		second.Instructions.Add(function.CreateInstruction(
			M68kMachineOperation.ConditionalBranch, 20, uses: [rare.Id]));
		AddPlainBranch(function, third);
		join.Phis.Add(new M68kMachinePhi(result.Id,
			new Dictionary<int, int>
			{
				[first.Id] = common.Id,
				[second.Id] = rare.Id,
				[third.Id] = common.Id
			}));
		join.Instructions.Add(function.CreateInstruction(
			M68kMachineOperation.Return, 40, uses: [result.Id]));

		function.OptimizeRegisterCopies = false;
		var legacy = Allocate(function, out var legacyGraph);
		function.OptimizeRegisterCopies = true;
		var optimized = Allocate(function, out var graph);
		var liveness = M68kLivenessAnalysis.Analyze(function);
		var legacyCopies = M68kParallelCopyPlanner.Create(function, liveness, legacy);
		var optimizedCopies = M68kParallelCopyPlanner.Create(function, liveness, optimized);
		Assert.Equal(M68kRegister.D1, legacy.Registers[result.Id].Register);
		Assert.Equal(M68kRegister.D0, optimized.Registers[result.Id].Register);
		Assert.Equal(2, legacyCopies.EdgeCopies.Values.Sum(static copies => copies.Count));
		Assert.Equal(1, optimizedCopies.EdgeCopies.Values.Sum(static copies => copies.Count));
		M68kGraphColoringAllocator.VerifyAllocation(function, legacyGraph, legacy,
			M68kLivenessAnalysis.AnalyzeInstructions(function, liveness));
		M68kGraphColoringAllocator.VerifyAllocation(function, graph, optimized,
			M68kLivenessAnalysis.AnalyzeInstructions(function, liveness));
	}

	[Fact]
	public void AllocatorSeparatesInterferingValues()
	{
		var function = new M68kMachineFunction("interference", 0);
		var block = AddBlock(function, 0, 0);
		var left = CreateLong(function);
		var right = CreateLong(function);
		var result = CreateLong(function);
		block.Instructions.Add(function.CreateInstruction(
			M68kMachineOperation.Constant,
			0,
			definitions: [left.Id]));
		block.Instructions.Add(function.CreateInstruction(
			M68kMachineOperation.Constant,
			1,
			definitions: [right.Id]));
		block.Instructions.Add(function.CreateInstruction(
			M68kMachineOperation.Add,
			2,
			uses: [left.Id, right.Id],
			definitions: [result.Id]));
		block.Instructions.Add(function.CreateInstruction(
			M68kMachineOperation.Return,
			3,
			uses: [result.Id]));

		var allocation = Allocate(function, out var graph);

		Assert.NotEqual(
			allocation.Registers[left.Id].Register,
			allocation.Registers[right.Id].Register);
		M68kGraphColoringAllocator.VerifyAllocation(function, graph, allocation);
	}

	[Fact]
	public void AllocatorCoalescesNonInterferingCopies()
	{
		var function = new M68kMachineFunction("copy", 0);
		var block = AddBlock(function, 0, 0);
		var source = CreateLong(function);
		var copy = CreateLong(function);
		block.Instructions.Add(function.CreateInstruction(
			M68kMachineOperation.Constant,
			0,
			definitions: [source.Id]));
		block.Instructions.Add(function.CreateInstruction(
			M68kMachineOperation.Copy,
			1,
			uses: [source.Id],
			definitions: [copy.Id]));
		block.Instructions.Add(function.CreateInstruction(
			M68kMachineOperation.Return,
			2,
			uses: [copy.Id]));

		var allocation = Allocate(function, out var graph);

		Assert.Equal(
			allocation.Registers[source.Id],
			allocation.Registers[copy.Id]);
		M68kGraphColoringAllocator.VerifyAllocation(function, graph, allocation);
	}

	[Fact]
	public void AllocationVerifierRejectsClobberedPendingOutgoingArgument()
	{
		var function = new M68kMachineFunction("pending-outgoing-argument", 0);
		var block = AddBlock(function, 0, 0);
		var terminal = CreateLong(function);
		var lateAddress = CreateLong(function);
		block.Instructions.Add(function.CreateInstruction(
			M68kMachineOperation.Constant,
			0,
			definitions: [terminal.Id]));
		block.Instructions.Add(function.CreateInstruction(
			M68kMachineOperation.Address,
			1,
			definitions: [lateAddress.Id]));
		block.Instructions.Add(function.CreateInstruction(
			M68kMachineOperation.OutgoingArgumentPush,
			2,
			uses: [terminal.Id],
			memoryEffect: M68kMachineMemoryEffect.Write,
			argumentIndex: 4));
		block.Instructions.Add(function.CreateInstruction(
			M68kMachineOperation.OutgoingArgumentPush,
			3,
			uses: [lateAddress.Id],
			memoryEffect: M68kMachineMemoryEffect.Write,
			argumentIndex: 4));

		var liveness = M68kLivenessAnalysis.Analyze(function);
		var graph = M68kInterferenceBuilder.Build(function, liveness);
		// Simulate an independently corrupted interference graph. The verifier
		// must derive simultaneous liveness from the instruction stream itself.
		graph.AddCoalescableCopy(terminal.Id, lateAddress.Id);
		graph.FinalizeCoalescableCopies();
		var allocation = new M68kAllocationResult(
			new Dictionary<int, M68kAllocatedLocation>
			{
				[terminal.Id] = new(M68kRegister.D0, IsPair: false),
				[lateAddress.Id] = new(M68kRegister.D0, IsPair: false)
			},
			new HashSet<int>());

		var exception = Assert.Throws<InvalidOperationException>(() =>
			M68kGraphColoringAllocator.VerifyAllocation(function, graph, allocation));
		Assert.Contains("simultaneously live", exception.Message, StringComparison.Ordinal);
	}

	[Fact]
	public void SpillReloadForOutgoingArgumentDoesNotCycle()
	{
		var function = new M68kMachineFunction("outgoing-argument-reload", 0);
		var block = AddBlock(function, 0, 0);
		var values = Enumerable.Range(0, 9)
			.Select(_ => CreateLong(function))
			.ToArray();
		foreach (var value in values)
		{
			block.Instructions.Add(function.CreateInstruction(
				M68kMachineOperation.Other,
				0,
				definitions: [value.Id]));
		}
		block.Instructions.Add(function.CreateInstruction(
			M68kMachineOperation.OutgoingArgumentPush,
			1,
			uses: [values[0].Id],
			memoryEffect: M68kMachineMemoryEffect.Write,
			argumentIndex: 4));
		for (var repetition = 0; repetition < 3; repetition++)
		{
			foreach (var value in values.Skip(1))
			{
				block.Instructions.Add(function.CreateInstruction(
					M68kMachineOperation.Other,
					2 + repetition,
					uses: [value.Id]));
			}
		}
		block.Instructions.Add(function.CreateInstruction(
			M68kMachineOperation.Return,
			5,
			uses: [values[1].Id]));

		var allocated = M68kRegisterAllocatorPipeline.Run(function);

		Assert.True(allocated.Statistics.AllocationIterations > 1);
		Assert.NotEmpty(allocated.Spills.Slots);
	}

	[Fact]
	public void SpillRematerializationForOutgoingArgumentDoesNotCycle()
	{
		var function = new M68kMachineFunction("outgoing-argument-rematerialization", 0);
		var block = AddBlock(function, 0, 0);
		var values = Enumerable.Range(0, 9)
			.Select(_ => CreateLong(function))
			.ToArray();
		block.Instructions.Add(function.CreateInstruction(
			M68kMachineOperation.Constant,
			0,
			definitions: [values[0].Id]));
		foreach (var value in values.Skip(1))
		{
			block.Instructions.Add(function.CreateInstruction(
				M68kMachineOperation.Other,
				0,
				definitions: [value.Id]));
		}
		block.Instructions.Add(function.CreateInstruction(
			M68kMachineOperation.OutgoingArgumentPush,
			1,
			uses: [values[0].Id],
			memoryEffect: M68kMachineMemoryEffect.Write,
			argumentIndex: 4));
		for (var repetition = 0; repetition < 3; repetition++)
		{
			foreach (var value in values.Skip(1))
			{
				block.Instructions.Add(function.CreateInstruction(
					M68kMachineOperation.Other,
					2 + repetition,
					uses: [value.Id]));
			}
		}
		block.Instructions.Add(function.CreateInstruction(
			M68kMachineOperation.Return,
			5,
			uses: [values[1].Id]));

		var allocated = M68kRegisterAllocatorPipeline.Run(function);

		Assert.True(allocated.Statistics.AllocationIterations > 1);
		Assert.NotEmpty(allocated.Spills.RematerializedValues);
	}

	[Fact]
	public void AddressConstraintCoalescesAnExistingAddressValue()
	{
		var function = new M68kMachineFunction("address-copy", 0);
		var block = AddBlock(function, 0, 0);
		var source = function.CreateValue(
			CilStackValueKind.ManagedPointer,
			M68kMachineValueWidth.Long,
			M68kRegisterSet.Address);
		var constrained = function.CreateValue(
			CilStackValueKind.ManagedPointer,
			M68kMachineValueWidth.Long,
			M68kRegisterSet.Address);
		block.Instructions.Add(function.CreateInstruction(
			M68kMachineOperation.Other,
			0,
			definitions: [source.Id]));
		block.Instructions.Add(function.CreateInstruction(
			M68kMachineOperation.Copy,
			1,
			uses: [source.Id],
			definitions: [constrained.Id]));
		block.Instructions.Add(function.CreateInstruction(
			M68kMachineOperation.Return,
			2,
			uses: [constrained.Id]));

		var allocation = Allocate(function, out var graph);

		Assert.Equal(allocation.Registers[source.Id], allocation.Registers[constrained.Id]);
		M68kGraphColoringAllocator.VerifyAllocation(function, graph, allocation);
	}

	[Fact]
	public void AddressConstraintCoalescesAFlexiblePointerIntoItsAddressRegister()
	{
		var function = new M68kMachineFunction("flexible-address-copy", 0);
		var block = AddBlock(function, 0, 0);
		var source = function.CreateValue(
			CilStackValueKind.ManagedPointer,
			M68kMachineValueWidth.Long,
			M68kRegisterSet.DataOrAddress);
		var constrained = function.CreateValue(
			CilStackValueKind.ManagedPointer,
			M68kMachineValueWidth.Long,
			M68kRegisterSet.Address);
		block.Instructions.Add(function.CreateInstruction(
			M68kMachineOperation.Other,
			0,
			definitions: [source.Id]));
		block.Instructions.Add(function.CreateInstruction(
			M68kMachineOperation.Copy,
			1,
			uses: [source.Id],
			definitions: [constrained.Id]));
		block.Instructions.Add(function.CreateInstruction(
			M68kMachineOperation.Other,
			2,
			uses: [constrained.Id, source.Id]));

		var allocation = Allocate(function, out var graph);

		Assert.InRange(
			allocation.Registers[source.Id].Register,
			M68kRegister.A0,
			M68kRegister.A6);
		Assert.Equal(
			allocation.Registers[source.Id],
			allocation.Registers[constrained.Id]);
		M68kGraphColoringAllocator.VerifyAllocation(function, graph, allocation);
	}

	[Fact]
	public void AddressConstraintPropagatesThroughFlexibleCopyChain()
	{
		var function = new M68kMachineFunction("transitive-address-copy", 0);
		var block = AddBlock(function, 0, 0);
		var source = function.CreateValue(
			CilStackValueKind.ManagedPointer,
			M68kMachineValueWidth.Long,
			M68kRegisterSet.DataOrAddress);
		var localLoad = function.CreateValue(
			CilStackValueKind.ManagedPointer,
			M68kMachineValueWidth.Long,
			M68kRegisterSet.DataOrAddress);
		var constrained = function.CreateValue(
			CilStackValueKind.ManagedPointer,
			M68kMachineValueWidth.Long,
			M68kRegisterSet.Address);
		block.Instructions.Add(function.CreateInstruction(
			M68kMachineOperation.Other,
			0,
			definitions: [source.Id]));
		block.Instructions.Add(function.CreateInstruction(
			M68kMachineOperation.Copy,
			1,
			uses: [source.Id],
			definitions: [localLoad.Id]));
		block.Instructions.Add(function.CreateInstruction(
			M68kMachineOperation.Copy,
			2,
			uses: [localLoad.Id],
			definitions: [constrained.Id]));
		block.Instructions.Add(function.CreateInstruction(
			M68kMachineOperation.Other,
			3,
			uses: [constrained.Id, localLoad.Id, source.Id]));

		var allocation = Allocate(function, out var graph);

		Assert.InRange(
			allocation.Registers[source.Id].Register,
			M68kRegister.A0,
			M68kRegister.A6);
		Assert.Equal(
			allocation.Registers[source.Id],
			allocation.Registers[localLoad.Id]);
		Assert.Equal(
			allocation.Registers[source.Id],
			allocation.Registers[constrained.Id]);
		M68kGraphColoringAllocator.VerifyAllocation(function, graph, allocation);
	}

	[Fact]
	public void AddressConstraintMovesADataRegisterPointerToAnAddressRegister()
	{
		var function = new M68kMachineFunction("data-address-copy", 0);
		var block = AddBlock(function, 0, 0);
		var source = function.CreateValue(
			CilStackValueKind.ManagedPointer,
			M68kMachineValueWidth.Long,
			M68kRegisterSet.From(M68kRegister.D2),
			precoloredRegister: M68kRegister.D2);
		var constrained = function.CreateValue(
			CilStackValueKind.ManagedPointer,
			M68kMachineValueWidth.Long,
			M68kRegisterSet.Address);
		block.Instructions.Add(function.CreateInstruction(
			M68kMachineOperation.Other,
			0,
			definitions: [source.Id]));
		block.Instructions.Add(function.CreateInstruction(
			M68kMachineOperation.Copy,
			1,
			uses: [source.Id],
			definitions: [constrained.Id]));
		block.Instructions.Add(function.CreateInstruction(
			M68kMachineOperation.Return,
			2,
			uses: [constrained.Id]));

		var allocation = Allocate(function, out var graph);

		Assert.Equal(M68kRegister.D2, allocation.Registers[source.Id].Register);
		Assert.InRange(
			allocation.Registers[constrained.Id].Register,
			M68kRegister.A0,
			M68kRegister.A6);
		M68kGraphColoringAllocator.VerifyAllocation(function, graph, allocation);
	}

	[Fact]
	public void NonCoalescingCopySeparatesALiveSourceButReusesADeadSource()
	{
		static (M68kAllocationResult Allocation, M68kInterferenceGraph Graph, int Source, int Copy)
			Build(bool sourceRemainsLive)
		{
			var function = new M68kMachineFunction("destructive-copy", 0);
			var block = AddBlock(function, 0, 0);
			var source = CreateLong(function);
			var copy = CreateLong(function);
			block.Instructions.Add(function.CreateInstruction(
				M68kMachineOperation.Constant,
				0,
				definitions: [source.Id]));
			block.Instructions.Add(function.CreateInstruction(
				M68kMachineOperation.Copy,
				1,
				uses: [source.Id],
				definitions: [copy.Id],
				allowCopyCoalescing: false));
			block.Instructions.Add(function.CreateInstruction(
				M68kMachineOperation.Other,
				2,
				uses: sourceRemainsLive ? [copy.Id, source.Id] : [copy.Id]));
			var allocation = Allocate(function, out var graph);
			return (allocation, graph, source.Id, copy.Id);
		}

		var live = Build(sourceRemainsLive: true);
		var dead = Build(sourceRemainsLive: false);

		Assert.NotEqual(
			live.Allocation.Registers[live.Source],
			live.Allocation.Registers[live.Copy]);
		Assert.Equal(
			dead.Allocation.Registers[dead.Source],
			dead.Allocation.Registers[dead.Copy]);
	}

	[Fact]
	public void CopyIntoFixedAbiRegisterCoalescesWhenSafe()
	{
		var function = new M68kMachineFunction("fixed-copy", 0);
		var block = AddBlock(function, 0, 0);
		var source = CreateLong(function);
		var fixedArgument = function.CreateValue(
			CilStackValueKind.Int32,
			M68kMachineValueWidth.Long,
			M68kRegisterSet.From(M68kRegister.D0),
			precoloredRegister: M68kRegister.D0);
		block.Instructions.Add(function.CreateInstruction(
			M68kMachineOperation.Constant,
			0,
			definitions: [source.Id]));
		block.Instructions.Add(function.CreateInstruction(
			M68kMachineOperation.Copy,
			1,
			uses: [source.Id],
			definitions: [fixedArgument.Id]));
		block.Instructions.Add(function.CreateInstruction(
			M68kMachineOperation.Call,
			2,
			uses: [fixedArgument.Id]));

		var allocation = Allocate(function, out var graph);

		Assert.Equal(M68kRegister.D0, allocation.Registers[source.Id].Register);
		Assert.Equal(
			allocation.Registers[source.Id],
			allocation.Registers[fixedArgument.Id]);
		M68kGraphColoringAllocator.VerifyAllocation(function, graph, allocation);
	}

	[Fact]
	public void TransparentRawCopyCoalescesIntoFixedDataAbiRegister()
	{
		var function = new M68kMachineFunction("transparent-fixed-copy", 0);
		var block = AddBlock(function, 0, 0);
		var source = function.CreateValue(
			CilStackValueKind.ManagedPointer,
			M68kMachineValueWidth.Long,
			M68kRegisterSet.DataOrAddress);
		var raw = function.CreateValue(
			CilStackValueKind.Int32,
			M68kMachineValueWidth.Long,
			M68kRegisterSet.Data);
		var fixedArgument = function.CreateValue(
			CilStackValueKind.Int32,
			M68kMachineValueWidth.Long,
			M68kRegisterSet.From(M68kRegister.D1),
			precoloredRegister: M68kRegister.D1);
		block.Instructions.Add(function.CreateInstruction(
			M68kMachineOperation.Other,
			0,
			definitions: [source.Id]));
		block.Instructions.Add(function.CreateInstruction(
			M68kMachineOperation.Copy,
			1,
			uses: [source.Id],
			definitions: [raw.Id]));
		block.Instructions.Add(function.CreateInstruction(
			M68kMachineOperation.Copy,
			2,
			uses: [raw.Id],
			definitions: [fixedArgument.Id]));
		block.Instructions.Add(function.CreateInstruction(
			M68kMachineOperation.Call,
			3,
			uses: [fixedArgument.Id]));

		var allocation = Allocate(function, out var graph);

		Assert.Equal(M68kRegister.D1, allocation.Registers[source.Id].Register);
		Assert.Equal(allocation.Registers[source.Id], allocation.Registers[raw.Id]);
		Assert.Equal(
			allocation.Registers[source.Id],
			allocation.Registers[fixedArgument.Id]);
		M68kGraphColoringAllocator.VerifyAllocation(function, graph, allocation);
	}

	[Fact]
	public void FlagDeadLongCounterAdmitsAddressRegisterAllocation()
	{
		var function = new M68kMachineFunction("address-counter", 0);
		var block = AddBlock(function, 0, 0);
		var incoming = function.CreateValue(
			CilStackValueKind.Int32,
			M68kMachineValueWidth.Long,
			M68kRegisterSet.From(M68kRegister.D0),
			precoloredRegister: M68kRegister.D0);
		var counter = CreateLong(function);
		var one = CreateLong(function);
		var updated = CreateLong(function);
		block.Instructions.Add(function.CreateInstruction(
			M68kMachineOperation.Copy,
			0,
			uses: [incoming.Id],
			definitions: [counter.Id]));
		block.Instructions.Add(function.CreateInstruction(
			M68kMachineOperation.Constant,
			1,
			definitions: [one.Id],
			sourceInstruction: new CilInstruction(1, OpCodes.Ldc_I4_1, null, 2)));
		block.Instructions.Add(function.CreateInstruction(
			M68kMachineOperation.Add,
			2,
			uses: [counter.Id, one.Id],
			definitions: [updated.Id],
			sourceInstruction: new CilInstruction(2, OpCodes.Add, null, 3)));

		M68kAddressRegisterEligibility.Apply(function);

		Assert.Equal(M68kRegisterSet.DataOrAddress, function.Values[counter.Id].AllowedRegisters);
		Assert.Equal(M68kRegisterSet.DataOrAddress, function.Values[updated.Id].AllowedRegisters);
		Assert.Equal(M68kRegisterSet.Data, function.Values[one.Id].AllowedRegisters);
	}

	[Fact]
	public void CheckedLongCounterRemainsInDataRegistersForOverflowFlags()
	{
		var function = new M68kMachineFunction("checked-address-counter", 0);
		var block = AddBlock(function, 0, 0);
		var counter = CreateLong(function);
		var one = CreateLong(function);
		var updated = CreateLong(function);
		block.Instructions.Add(function.CreateInstruction(
			M68kMachineOperation.Add,
			0,
			uses: [counter.Id, one.Id],
			definitions: [updated.Id],
			sourceInstruction: new CilInstruction(0, OpCodes.Add_Ovf, null, 1)));

		M68kAddressRegisterEligibility.Apply(function);

		Assert.Equal(M68kRegisterSet.Data, function.Values[counter.Id].AllowedRegisters);
		Assert.Equal(M68kRegisterSet.Data, function.Values[updated.Id].AllowedRegisters);
	}

	[Fact]
	public void FixedA5CallTemporaryDoesNotAllocateOrdinaryValueToRuntimeFrameRegister()
	{
		var function = new M68kMachineFunction("fixed-a5", 0)
		{
			ReservedRegisters = M68kRegisterSet.From(M68kRegister.A5)
		};
		var block = AddBlock(function, 0, 0);
		var source = function.CreateValue(
			CilStackValueKind.ManagedPointer,
			M68kMachineValueWidth.Long,
			M68kRegisterSet.Address);
		var fixedArgument = function.CreateValue(
			CilStackValueKind.ManagedPointer,
			M68kMachineValueWidth.Long,
			M68kRegisterSet.From(M68kRegister.A5),
			precoloredRegister: M68kRegister.A5);
		block.Instructions.Add(function.CreateInstruction(
			M68kMachineOperation.Other,
			0,
			definitions: [source.Id]));
		block.Instructions.Add(function.CreateInstruction(
			M68kMachineOperation.Copy,
			1,
			uses: [source.Id],
			definitions: [fixedArgument.Id]));
		block.Instructions.Add(function.CreateInstruction(
			M68kMachineOperation.Call,
			2,
			uses: [fixedArgument.Id]));

		var allocation = Allocate(function, out var graph);

		Assert.Equal(M68kRegister.A5, allocation.Registers[fixedArgument.Id].Register);
		Assert.NotEqual(M68kRegister.A5, allocation.Registers[source.Id].Register);
		M68kGraphColoringAllocator.VerifyAllocation(function, graph, allocation);
	}

	[Theory]
	[InlineData(false)]
	[InlineData(true)]
	public void ValueLiveAcrossCallAvoidsCallerSavedRegisters(bool optimizeRegisterCopies)
	{
		var function = new M68kMachineFunction("call-clobber", 0)
		{
			OptimizeRegisterCopies = optimizeRegisterCopies
		};
		var block = AddBlock(function, 0, 0);
		var value = CreateLong(function);
		var returned = CreateFixedLong(function, M68kRegister.D0);
		block.Instructions.Add(function.CreateInstruction(
			M68kMachineOperation.Constant,
			0,
			definitions: [value.Id]));
		block.Instructions.Add(function.CreateInstruction(
			M68kMachineOperation.Call,
			1,
			clobbers: M68kRegisterSet.From(
				M68kRegister.D0,
				M68kRegister.D1,
				M68kRegister.A0,
				M68kRegister.A1)));
		block.Instructions.Add(function.CreateInstruction(
			M68kMachineOperation.Copy,
			2,
			uses: [value.Id],
			definitions: [returned.Id]));
		block.Instructions.Add(function.CreateInstruction(
			M68kMachineOperation.Return,
			3,
			uses: [returned.Id]));

		var allocation = Allocate(function, out var graph);

		Assert.Equal(M68kRegister.D2, allocation.Registers[value.Id].Register);
		Assert.Equal(M68kRegister.D0, allocation.Registers[returned.Id].Register);
		M68kGraphColoringAllocator.VerifyAllocation(function, graph, allocation);
	}

	[Fact]
	public void RegisterPairOccupiesBothDataRegisters()
	{
		var function = new M68kMachineFunction("pair", 0);
		var block = AddBlock(function, 0, 0);
		var pair = function.CreateValue(
			CilStackValueKind.Int64,
			M68kMachineValueWidth.LongPair,
			M68kRegisterSet.DataPairStarts);
		var scalar = CreateLong(function);
		var result = CreateLong(function);
		block.Instructions.Add(function.CreateInstruction(
			M68kMachineOperation.Constant,
			0,
			definitions: [pair.Id]));
		block.Instructions.Add(function.CreateInstruction(
			M68kMachineOperation.Constant,
			1,
			definitions: [scalar.Id]));
		block.Instructions.Add(function.CreateInstruction(
			M68kMachineOperation.Add,
			2,
			uses: [pair.Id, scalar.Id],
			definitions: [result.Id]));
		block.Instructions.Add(function.CreateInstruction(
			M68kMachineOperation.Return,
			3,
			uses: [result.Id]));

		var allocation = Allocate(function, out var graph);
		var pairLocation = allocation.Registers[pair.Id];
		var scalarLocation = allocation.Registers[scalar.Id];

		Assert.False(
			pairLocation.OccupiedRegisters.Overlaps(
				scalarLocation.OccupiedRegisters));
		M68kGraphColoringAllocator.VerifyAllocation(function, graph, allocation);
	}

	[Fact]
	public void SpilledIncomingLongPairsHaveDistinctParallelPrologueHomes()
	{
		var function = new M68kMachineFunction("incoming-spilled-pairs", 0);
		var block = AddBlock(function, 0, 0);
		var first = function.CreateValue(
			CilStackValueKind.Int64,
			M68kMachineValueWidth.LongPair,
			M68kRegisterSet.DataPairStarts,
			isSpillTemporary: true);
		var second = function.CreateValue(
			CilStackValueKind.Int64,
			M68kMachineValueWidth.LongPair,
			M68kRegisterSet.DataPairStarts,
			isSpillTemporary: true);
		block.Instructions.Add(function.CreateInstruction(
			M68kMachineOperation.Argument,
			0,
			definitions: [first.Id],
			argumentIndex: 2));
		block.Instructions.Add(function.CreateInstruction(
			M68kMachineOperation.SpillStore,
			0,
			uses: [first.Id],
			memoryEffect: M68kMachineMemoryEffect.Write,
			spillSlotIndex: 0));
		block.Instructions.Add(function.CreateInstruction(
			M68kMachineOperation.Argument,
			0,
			definitions: [second.Id],
			argumentIndex: 3));
		block.Instructions.Add(function.CreateInstruction(
			M68kMachineOperation.SpillStore,
			0,
			uses: [second.Id],
			memoryEffect: M68kMachineMemoryEffect.Write,
			spillSlotIndex: 1));
		block.Instructions.Add(function.CreateInstruction(
			M68kMachineOperation.Return,
			1));

		var allocation = Allocate(function, out var graph);

		Assert.False(allocation.Registers[first.Id].OccupiedRegisters.Overlaps(
			allocation.Registers[second.Id].OccupiedRegisters));
		M68kGraphColoringAllocator.VerifyAllocation(function, graph, allocation);
	}

	[Theory]
	[InlineData((int)M68kMachineValueWidth.Byte)]
	[InlineData((int)M68kMachineValueWidth.Word)]
	[InlineData((int)M68kMachineValueWidth.Long)]
	public void ManyIncomingScalarArgumentsConvergeWithDirectAndCopiedSpills(int widthValue)
	{
		var width = (M68kMachineValueWidth)widthValue;
		var kind = width == M68kMachineValueWidth.Byte ? CilStackValueKind.UnsignedByte :
			width == M68kMachineValueWidth.Word ? CilStackValueKind.UnsignedWord : CilStackValueKind.Int32;
		var function = new M68kMachineFunction("incoming-many-scalars", 0);
		var block = AddBlock(function, 0, 0);
		var values = new List<int>();
		var registers = new[] { M68kRegister.D0, M68kRegister.D1, M68kRegister.A0, M68kRegister.A1 };
		for (var index = 0; index < 12; index++)
		{
			var value = function.CreateValue(kind, width, M68kRegisterSet.Data);
			values.Add(value.Id);
			if (index < registers.Length)
			{
				var register = registers[index];
				var sourceWidth = register >= M68kRegister.A0 ? M68kMachineValueWidth.Long : width;
				var incoming = function.CreateValue(sourceWidth == width ? kind : CilStackValueKind.Int32, sourceWidth,
					M68kRegisterSet.From(register), precoloredRegister: register);
				block.Instructions.Add(function.CreateInstruction(M68kMachineOperation.Argument, 0, definitions: [incoming.Id], argumentIndex: index));
				block.Instructions.Add(function.CreateInstruction(M68kMachineOperation.Copy, 0, uses: [incoming.Id], definitions: [value.Id], allowCopyCoalescing: sourceWidth == width));
			}
			else block.Instructions.Add(function.CreateInstruction(M68kMachineOperation.Argument, 0, definitions: [value.Id], argumentIndex: index));
		}
		foreach (var value in values) block.Instructions.Add(function.CreateInstruction(M68kMachineOperation.Other, 1, uses: [value]));
		block.Instructions.Add(function.CreateInstruction(M68kMachineOperation.Return, 2));
		var allocated = M68kRegisterAllocatorPipeline.Run(function);
		Assert.InRange(allocated.Statistics.AllocationIterations, 2, 8);
		Assert.NotEmpty(allocated.Spills.Slots);
		Assert.NotEmpty(M68kIncomingArgumentSpills.FindScalarSpills(allocated.Function));
	}

	[Theory]
	[InlineData(false)]
	[InlineData(true)]
	public void PrologueSpillHasNoRegisterUntilAnExplicitReload(bool clobber)
	{
		var function = new M68kMachineFunction("incoming-stack-address", 0) { OptimizeCopyChains = true };
		var block = AddBlock(function, 0, 0);
		int Pointer() => function.CreateValue(CilStackValueKind.ManagedPointer, M68kMachineValueWidth.Long,
			M68kRegisterSet.Address, isSpillTemporary: true).Id;
		int input = Pointer(), first = Pointer(), second = Pointer();
		block.Instructions.Add(function.CreateInstruction(M68kMachineOperation.Argument, 0,
			definitions: [input], argumentIndex: 6));
		block.Instructions.Add(function.CreateInstruction(M68kMachineOperation.SpillStore, 0,
			uses: [input], memoryEffect: M68kMachineMemoryEffect.Write, spillSlotIndex: 1));
		block.Instructions.Add(function.CreateInstruction(M68kMachineOperation.SpillLoad, 1,
			definitions: [first], memoryEffect: M68kMachineMemoryEffect.Read, spillSlotIndex: 1));
		if (clobber)
			block.Instructions.Add(function.CreateInstruction(M68kMachineOperation.Call, 2,
				clobbers: M68kRegisterSet.From(M68kRegister.A1)));
		block.Instructions.Add(function.CreateInstruction(M68kMachineOperation.SpillLoad, 3,
			definitions: [second], memoryEffect: M68kMachineMemoryEffect.Read, spillSlotIndex: 1));
		block.Instructions.Add(function.CreateInstruction(M68kMachineOperation.Return, 4, uses: [second]));
		var allocation = new M68kAllocationResult(new Dictionary<int, M68kAllocatedLocation>
		{
			[input] = new(M68kRegister.A0, false), [first] = new(M68kRegister.A1, false),
			[second] = new(M68kRegister.A2, false)
		}, new HashSet<int>());

		Assert.Equal(!clobber, M68kRegisterAllocatorPipeline.ReuseSpillValues(function, allocation));
		Assert.Single(M68kIncomingArgumentSpills.FindScalarSpills(function));
		Assert.Equal(M68kMachineOperation.SpillLoad, block.Instructions[2].Operation);
		Assert.Equal(clobber ? M68kMachineOperation.SpillLoad : M68kMachineOperation.Copy,
			block.Instructions[^2].Operation);
		if (!clobber) Assert.Equal(first, Assert.Single(block.Instructions[^2].Uses));
	}

	[Fact]
	public void IncomingSpillWithOtherUsesRetainsItsRegisterHome()
	{
		var function = new M68kMachineFunction("incoming-observed-spill", 0);
		var block = AddBlock(function, 0, 0);
		var value = function.CreateValue(CilStackValueKind.Int32, M68kMachineValueWidth.Long, M68kRegisterSet.Data, isSpillTemporary: true);
		block.Instructions.Add(function.CreateInstruction(M68kMachineOperation.Argument, 0, definitions: [value.Id], argumentIndex: 0));
		block.Instructions.Add(function.CreateInstruction(M68kMachineOperation.SpillStore, 0, uses: [value.Id], memoryEffect: M68kMachineMemoryEffect.Write, spillSlotIndex: 0));
		block.Instructions.Add(function.CreateInstruction(M68kMachineOperation.Return, 1, uses: [value.Id]));
		Assert.Empty(M68kIncomingArgumentSpills.FindScalarSpills(function));
	}

	[Fact]
	public void AllocatorSpillsWhenDataRegisterPressureExceedsEight()
	{
		var function = new M68kMachineFunction("pressure", 0);
		var block = AddBlock(function, 0, 0);
		var values = Enumerable.Range(0, 9)
			.Select(_ => CreateLong(function))
			.ToArray();
		foreach (var value in values)
		{
			block.Instructions.Add(function.CreateInstruction(
				M68kMachineOperation.Constant,
				block.Instructions.Count,
				definitions: [value.Id]));
		}
		block.Instructions.Add(function.CreateInstruction(
			M68kMachineOperation.Return,
			20,
			uses: values.Select(static value => value.Id)));

		var allocation = Allocate(function, out var graph);

		Assert.Single(allocation.SpilledValues);
		M68kGraphColoringAllocator.VerifyAllocation(function, graph, allocation);
	}

	[Fact]
	public void AllocationPipelineRewritesSpillsAndConverges()
	{
		var function = new M68kMachineFunction("rewrite-pressure", 0);
		var block = AddBlock(function, 0, 0);
		var values = Enumerable.Range(0, 9)
			.Select(_ => CreateLong(function))
			.ToArray();
		foreach (var value in values)
		{
			block.Instructions.Add(function.CreateInstruction(
				M68kMachineOperation.Other,
				block.Instructions.Count,
				definitions: [value.Id]));
		}
		foreach (var value in values)
		{
			block.Instructions.Add(function.CreateInstruction(
				M68kMachineOperation.Other,
				block.Instructions.Count,
				uses: [value.Id]));
		}
		block.Instructions.Add(function.CreateInstruction(
			M68kMachineOperation.Return,
			block.Instructions.Count));

		var allocated = M68kRegisterAllocatorPipeline.Run(function);
		var instructions = function.Blocks
			.SelectMany(static item => item.Instructions)
			.ToArray();

		Assert.Empty(allocated.Allocation.SpilledValues);
		Assert.True(allocated.Statistics.AllocationIterations > 1);
		Assert.True(allocated.Statistics.SpilledValues > 0);
		Assert.Contains(
			instructions,
			static instruction =>
				instruction.Operation == M68kMachineOperation.SpillLoad);
		Assert.Contains(
			instructions,
			static instruction =>
				instruction.Operation == M68kMachineOperation.SpillStore);
		Assert.All(
			instructions.Where(static instruction =>
				instruction.Operation is
					M68kMachineOperation.SpillLoad or
					M68kMachineOperation.SpillStore),
			static instruction => Assert.NotNull(instruction.SpillSlotIndex));
		M68kMachineIrVerifier.Verify(function);
	}

	[Theory]
	[InlineData(false, false)]
	[InlineData(true, false)]
	[InlineData(true, true)]
	public void SameSlotSpilledCopyKeepsValueAndGcRoot(bool optimizeCopies, bool gcReference)
	{
		var function = new M68kMachineFunction("same-slot-copy", 0)
		{
			OptimizeRegisterCopies = optimizeCopies
		};
		var block = AddBlock(function, 0, 0);
		var source = gcReference ? CreateReference(function) : CreateLong(function);
		var destination = gcReference ? CreateReference(function) : CreateLong(function);
		block.Instructions.Add(function.CreateInstruction(
			M68kMachineOperation.Argument, 0,
			definitions: [source.Id], argumentIndex: 0));
		block.Instructions.Add(function.CreateInstruction(
			M68kMachineOperation.Copy, 1,
			uses: [source.Id], definitions: [destination.Id]));
		block.Instructions.Add(function.CreateInstruction(
			M68kMachineOperation.Return, 2,
			uses: [destination.Id]));
		var blockLiveness = M68kLivenessAnalysis.Analyze(function);
		var instructionLiveness = M68kLivenessAnalysis.AnalyzeInstructions(function, blockLiveness);
		var graph = M68kInterferenceBuilder.Build(function, blockLiveness);
		var spilled = new HashSet<int> { source.Id, destination.Id };
		var layout = M68kSpillSlotAllocator.Allocate(function, graph, spilled);
		Assert.Equal(layout.Slots[source.Id], layout.Slots[destination.Id]);

		M68kSpillRewriter.Rewrite(function, layout, instructionLiveness);

		var instructions = block.Instructions;
		var elideScalarCopy = optimizeCopies && !gcReference;
		Assert.Equal(elideScalarCopy ? 1 : 2, instructions.Count(instruction =>
			instruction.Operation == M68kMachineOperation.SpillLoad));
		Assert.Equal(elideScalarCopy ? 1 : 2, instructions.Count(instruction =>
			instruction.Operation == M68kMachineOperation.SpillStore));
		Assert.Equal(gcReference, function.GcSpillSlots.Contains(layout.Slots[source.Id].Index));
		M68kMachineIrVerifier.Verify(function);
	}

	[Fact]
	public void SpilledLongReloadsDirectlyIntoAFixedAddressRegister()
	{
		var function = new M68kMachineFunction("spill-to-address-register", 0);
		var block = AddBlock(function, 0, 0);
		var source = CreateLong(function);
		var destination = function.CreateValue(CilStackValueKind.Int32, M68kMachineValueWidth.Long,
			M68kRegisterSet.From(M68kRegister.A0), precoloredRegister: M68kRegister.A0);
		block.Instructions.Add(function.CreateInstruction(M68kMachineOperation.Argument, 0,
			definitions: [source.Id], argumentIndex: 0));
		block.Instructions.Add(function.CreateInstruction(M68kMachineOperation.Copy, 1,
			uses: [source.Id], definitions: [destination.Id]));
		block.Instructions.Add(function.CreateInstruction(M68kMachineOperation.Return, 2,
			uses: [destination.Id]));
		var slot = new M68kSpillSlot(0, 0, 4, false);
		var layout = new M68kSpillLayout(new Dictionary<int, M68kSpillSlot> { [source.Id] = slot }, new HashSet<int>(), 4);

		M68kSpillRewriter.Rewrite(function, layout);

		var reload = Assert.Single(block.Instructions, instruction => instruction.Operation == M68kMachineOperation.SpillLoad);
		Assert.Equal(destination.Id, Assert.Single(reload.Definitions));
		Assert.Equal(slot.Index, reload.SpillSlotIndex);
	}

	[Fact]
	public void AllocationPipelineRematerializesConstantsWithoutSpillStorage()
	{
		var function = new M68kMachineFunction("rematerialize-pressure", 0);
		var block = AddBlock(function, 0, 0);
		var values = Enumerable.Range(0, 9)
			.Select(_ => CreateLong(function))
			.ToArray();
		foreach (var value in values)
		{
			block.Instructions.Add(function.CreateInstruction(
				M68kMachineOperation.Constant,
				block.Instructions.Count,
				definitions: [value.Id]));
		}
		foreach (var value in values)
		{
			block.Instructions.Add(function.CreateInstruction(
				M68kMachineOperation.Other,
				block.Instructions.Count,
				uses: [value.Id]));
		}
		block.Instructions.Add(function.CreateInstruction(
			M68kMachineOperation.Return,
			block.Instructions.Count));

		var allocated = M68kRegisterAllocatorPipeline.Run(function);

		Assert.True(allocated.Statistics.RematerializedValues > 0);
		Assert.DoesNotContain(
			function.Blocks.SelectMany(static item => item.Instructions),
			static instruction =>
				instruction.Operation is
					M68kMachineOperation.SpillLoad or
					M68kMachineOperation.SpillStore);
		Assert.Equal(0, allocated.Spills.FrameBytes);
	}

	[Fact]
	public void SpilledPhiDefinitionSplitsCriticalIncomingEdge()
	{
		var function = new M68kMachineFunction("critical-phi", 0);
		var entry = AddBlock(function, 0, 0);
		var alternate = AddBlock(function, 1, 10);
		var join = AddBlock(function, 2, 20);
		Connect(entry, alternate);
		Connect(entry, join);
		Connect(alternate, join);
		var entryValue = CreateLong(function);
		var alternateValue = CreateLong(function);
		var result = CreateLong(function);
		entry.Instructions.Add(function.CreateInstruction(
			M68kMachineOperation.Other,
			0,
			definitions: [entryValue.Id]));
		entry.Instructions.Add(function.CreateInstruction(
			M68kMachineOperation.ConditionalBranch,
			1));
		alternate.Instructions.Add(function.CreateInstruction(
			M68kMachineOperation.Other,
			10,
			definitions: [alternateValue.Id]));
		alternate.Instructions.Add(function.CreateInstruction(
			M68kMachineOperation.Branch,
			11));
		join.Phis.Add(new M68kMachinePhi(
			result.Id,
			new Dictionary<int, int>
			{
				[entry.Id] = entryValue.Id,
				[alternate.Id] = alternateValue.Id
			}));
		join.Instructions.Add(function.CreateInstruction(
			M68kMachineOperation.Return,
			20,
			uses: [result.Id]));
		var layout = new M68kSpillLayout(
			new Dictionary<int, M68kSpillSlot>
			{
				[result.Id] = new(0, 0, 4, false)
			},
			new HashSet<int>(),
			4);

		M68kSpillRewriter.Rewrite(function, layout);

		var split = Assert.Single(function.Blocks.Where(static block =>
			block.Id > 2));
		Assert.Equal([entry.Id], split.Predecessors);
		Assert.Equal([join.Id], split.Successors);
		Assert.Contains(
			split.Instructions,
			static instruction =>
				instruction.Operation == M68kMachineOperation.SpillStore);
		Assert.Empty(join.Phis);
		Assert.Contains(split.Id, join.Predecessors);
		Assert.DoesNotContain(entry.Id, join.Predecessors);
		M68kMachineIrVerifier.Verify(function);
	}

	[Fact]
	public void SpillSlotsReuseStorageOnlyForNonInterferingValues()
	{
		var function = new M68kMachineFunction("spill-slots", 0);
		var block = AddBlock(function, 0, 0);
		var first = CreateLong(function);
		var second = CreateLong(function);
		var third = CreateLong(function);
		block.Instructions.Add(function.CreateInstruction(
			M68kMachineOperation.Constant,
			0,
			definitions: [first.Id]));
		block.Instructions.Add(function.CreateInstruction(
			M68kMachineOperation.Other,
			1,
			uses: [first.Id]));
		block.Instructions.Add(function.CreateInstruction(
			M68kMachineOperation.Constant,
			2,
			definitions: [second.Id]));
		block.Instructions.Add(function.CreateInstruction(
			M68kMachineOperation.Constant,
			3,
			definitions: [third.Id]));
		block.Instructions.Add(function.CreateInstruction(
			M68kMachineOperation.Return,
			4,
			uses: [second.Id, third.Id]));
		var liveness = M68kLivenessAnalysis.Analyze(function);
		var graph = M68kInterferenceBuilder.Build(function, liveness);

		var layout = M68kSpillSlotAllocator.Allocate(
			function,
			graph,
			new HashSet<int> { first.Id, second.Id, third.Id });

		Assert.Equal(layout.Slots[first.Id], layout.Slots[second.Id]);
		Assert.NotEqual(layout.Slots[second.Id], layout.Slots[third.Id]);
	}

	[Fact]
	public void SpilledPhiWebSharesOneSlotSoEdgesNeedNoCopies()
	{
		// entry: decoy = ...; first = ...; use(decoy); branch -> alternate | join
		// alternate: second = ...; -> join
		// join: result = phi(first, second); return result
		// The decoy is placed first and interferes only with 'first'. Plain
		// first-fit would put 'second' and 'result' in the decoy's slot and
		// 'first' elsewhere, forcing a slot-to-slot copy on the entry edge.
		var function = new M68kMachineFunction("phi-web-slots", 0);
		var entry = AddBlock(function, 0, 0);
		var alternate = AddBlock(function, 1, 10);
		var join = AddBlock(function, 2, 20);
		Connect(entry, alternate);
		Connect(entry, join);
		Connect(alternate, join);
		var decoy = CreateLong(function);
		var first = CreateLong(function);
		var second = CreateLong(function);
		var result = CreateLong(function);
		entry.Instructions.Add(function.CreateInstruction(
			M68kMachineOperation.Other, 0, definitions: [decoy.Id]));
		entry.Instructions.Add(function.CreateInstruction(
			M68kMachineOperation.Other, 1, definitions: [first.Id]));
		entry.Instructions.Add(function.CreateInstruction(
			M68kMachineOperation.Other, 2, uses: [decoy.Id]));
		entry.Instructions.Add(function.CreateInstruction(
			M68kMachineOperation.ConditionalBranch, 3));
		alternate.Instructions.Add(function.CreateInstruction(
			M68kMachineOperation.Other, 10, definitions: [second.Id]));
		alternate.Instructions.Add(function.CreateInstruction(
			M68kMachineOperation.Branch, 11));
		join.Phis.Add(new M68kMachinePhi(
			result.Id,
			new Dictionary<int, int>
			{
				[entry.Id] = first.Id,
				[alternate.Id] = second.Id
			}));
		join.Instructions.Add(function.CreateInstruction(
			M68kMachineOperation.Return, 20, uses: [result.Id]));
		M68kCriticalEdgeSplitter.SplitPhiEdges(function);
		var graph = M68kInterferenceBuilder.Build(
			function, M68kLivenessAnalysis.Analyze(function));
		var spilled = new HashSet<int> { decoy.Id, first.Id, second.Id, result.Id };

		var layout = M68kSpillSlotAllocator.Allocate(function, graph, spilled);
		M68kSpillSlotAllocator.Verify(function, graph, spilled, layout);

		Assert.Equal(layout.Slots[first.Id], layout.Slots[result.Id]);
		Assert.Equal(layout.Slots[second.Id], layout.Slots[result.Id]);
		Assert.NotEqual(layout.Slots[decoy.Id], layout.Slots[first.Id]);

		M68kSpillRewriter.Rewrite(function, layout);

		var instructions = function.Blocks.SelectMany(static block => block.Instructions).ToArray();
		// One store per definition (decoy, first, second) and one load per use
		// (decoy, result); the phi itself costs nothing on either edge.
		Assert.Equal(3, instructions.Count(static instruction =>
			instruction.Operation == M68kMachineOperation.SpillStore));
		Assert.Equal(2, instructions.Count(static instruction =>
			instruction.Operation == M68kMachineOperation.SpillLoad));
		Assert.Empty(join.Phis);
		M68kMachineIrVerifier.Verify(function);
	}

	[Fact]
	public void GcAndScalarSpillsNeverShareAFrameSlot()
	{
		var function = new M68kMachineFunction("gc-spills", 0);
		var block = AddBlock(function, 0, 0);
		var scalar = CreateLong(function);
		var reference = function.CreateValue(
			CilStackValueKind.Reference,
			M68kMachineValueWidth.Long,
			M68kRegisterSet.DataOrAddress,
			isGcReference: true);
		block.Instructions.Add(function.CreateInstruction(
			M68kMachineOperation.Other,
			0,
			definitions: [scalar.Id]));
		block.Instructions.Add(function.CreateInstruction(
			M68kMachineOperation.Other,
			1,
			uses: [scalar.Id]));
		block.Instructions.Add(function.CreateInstruction(
			M68kMachineOperation.Other,
			2,
			definitions: [reference.Id]));
		block.Instructions.Add(function.CreateInstruction(
			M68kMachineOperation.Return,
			3,
			uses: [reference.Id]));
		var liveness = M68kLivenessAnalysis.Analyze(function);
		var graph = M68kInterferenceBuilder.Build(function, liveness);

		var layout = M68kSpillSlotAllocator.Allocate(
			function,
			graph,
			new HashSet<int> { scalar.Id, reference.Id });

		Assert.NotEqual(layout.Slots[scalar.Id], layout.Slots[reference.Id]);
		Assert.False(layout.Slots[scalar.Id].IsGcRoot);
		Assert.True(layout.Slots[reference.Id].IsGcRoot);
	}

	[Fact]
	public void ParallelCopyResolverBreaksRegisterCycles()
	{
		var d0 = M68kStorageLocation.Register(M68kRegister.D0);
		var d1 = M68kStorageLocation.Register(M68kRegister.D1);
		var temporary = M68kStorageLocation.Temporary();

		var resolved = M68kParallelCopyResolver.Resolve(
			[
				new M68kParallelCopy(d0, d1),
				new M68kParallelCopy(d1, d0)
			],
			temporary);

		Assert.Equal(new M68kParallelCopy(d0, d1, Exchange: true), Assert.Single(resolved));
	}

	[Fact]
	public void ParallelCopyReadsFanOutBeforeExchangingAndPreservesLongCycleFallback()
	{
		var r = Enumerable.Range(0, 6).Select(i => M68kStorageLocation.Register((M68kRegister)i)).ToArray();
		var scratch = M68kStorageLocation.Temporary();
		var plan = M68kParallelCopyResolver.Resolve(
			[new(r[0], r[1]), new(r[1], r[0]), new(r[2], r[0]), new(r[3], r[4]), new(r[4], r[3])],
			scratch);
		Assert.Equal(new M68kParallelCopy(r[2], r[0]), plan[0]);
		Assert.Equal(3, plan.Count);
		Assert.All(plan.Skip(1), step => Assert.True(step.Exchange));

		var longer = M68kParallelCopyResolver.Resolve(
			Enumerable.Range(0, 5).Select(i => new M68kParallelCopy(r[i], r[(i + 1) % 5])), scratch);
		Assert.Equal(6, longer.Count);
		Assert.Equal(scratch, longer[0].Destination);
		Assert.Equal(scratch, longer[^1].Source);
	}

	[Fact]
	public void PhiCopyPlannerAvoidsScratchRegisterAndSaveForSwapCycle()
	{
		var function = new M68kMachineFunction("phi-swap", 0);
		var predecessor = AddBlock(function, 0, 0);
		var target = AddBlock(function, 1, 10);
		Connect(predecessor, target);
		var sourceD0 = CreateFixedLong(function, M68kRegister.D0);
		var sourceD1 = CreateFixedLong(function, M68kRegister.D1);
		var resultD1 = CreateFixedLong(function, M68kRegister.D1);
		var resultD0 = CreateFixedLong(function, M68kRegister.D0);
		predecessor.Instructions.Add(function.CreateInstruction(
			M68kMachineOperation.Other,
			0,
			definitions: [sourceD0.Id]));
		predecessor.Instructions.Add(function.CreateInstruction(
			M68kMachineOperation.Other,
			1,
			definitions: [sourceD1.Id]));
		predecessor.Instructions.Add(function.CreateInstruction(
			M68kMachineOperation.Branch,
			2));
		target.Phis.Add(new M68kMachinePhi(
			resultD1.Id,
			new Dictionary<int, int> { [predecessor.Id] = sourceD0.Id }));
		target.Phis.Add(new M68kMachinePhi(
			resultD0.Id,
			new Dictionary<int, int> { [predecessor.Id] = sourceD1.Id }));
		target.Instructions.Add(function.CreateInstruction(
			M68kMachineOperation.Return,
			10,
			uses: [resultD0.Id, resultD1.Id]));
		var liveness = M68kLivenessAnalysis.Analyze(function);
		var graph = M68kInterferenceBuilder.Build(function, liveness);
		var allocation = M68kGraphColoringAllocator.Allocate(function, graph);

		var plan = M68kParallelCopyPlanner.Create(
			function,
			liveness,
			allocation);
		var copies = Assert.Single(plan.EdgeCopies).Value;

		Assert.True(Assert.Single(copies).Exchange);
		Assert.False(plan.NeedsTemporarySlot);
		Assert.DoesNotContain(M68kRegister.D2, plan.ReferencedRegisters);

		var frame = M68kAllocatedFramePlanner.Create(
			function,
			allocation,
			new M68kSpillLayout(
				new Dictionary<int, M68kSpillSlot>(),
				new HashSet<int>(),
				FrameBytes: 0),
			new M68kSafepointPlan(
				[],
				new Dictionary<int, int>(),
				FirstRootSlot: 0,
				RootSlotCount: 0),
			plan);
		Assert.Empty(frame.CalleeSavedRegisters);
	}

	[Fact]
	public void SafepointRootsReuseSlotsWhenReferencesAreNeverLiveTogether()
	{
		var function = new M68kMachineFunction("root-reuse", 0);
		var block = AddBlock(function, 0, 0);
		var first = CreateReference(function);
		var second = CreateReference(function);
		block.Instructions.Add(function.CreateInstruction(
			M68kMachineOperation.Other,
			0,
			definitions: [first.Id]));
		block.Instructions.Add(function.CreateInstruction(
			M68kMachineOperation.Call,
			1,
			uses: [first.Id],
			isSafepoint: true));
		block.Instructions.Add(function.CreateInstruction(
			M68kMachineOperation.Other,
			2,
			definitions: [second.Id]));
		block.Instructions.Add(function.CreateInstruction(
			M68kMachineOperation.Call,
			3,
			uses: [second.Id],
			isSafepoint: true));
		var blockLiveness = M68kLivenessAnalysis.Analyze(function);
		var instructionLiveness = M68kLivenessAnalysis.AnalyzeInstructions(
			function,
			blockLiveness);

		var plan = M68kSafepointPlanner.Create(function, instructionLiveness);

		Assert.Equal(
			plan.RootSlotByValue[first.Id],
			plan.RootSlotByValue[second.Id]);
		Assert.Equal(1, plan.RootSlotCount);
	}

	[Fact]
	public void SafepointRootsSeparateSimultaneouslyLiveReferences()
	{
		var function = new M68kMachineFunction("root-pressure", 0);
		var block = AddBlock(function, 0, 0);
		var first = CreateReference(function);
		var second = CreateReference(function);
		block.Instructions.Add(function.CreateInstruction(
			M68kMachineOperation.Other,
			0,
			definitions: [first.Id]));
		block.Instructions.Add(function.CreateInstruction(
			M68kMachineOperation.Other,
			1,
			definitions: [second.Id]));
		block.Instructions.Add(function.CreateInstruction(
			M68kMachineOperation.Call,
			2,
			uses: [first.Id, second.Id],
			isSafepoint: true));
		var blockLiveness = M68kLivenessAnalysis.Analyze(function);
		var instructionLiveness = M68kLivenessAnalysis.AnalyzeInstructions(
			function,
			blockLiveness);

		var plan = M68kSafepointPlanner.Create(function, instructionLiveness);

		Assert.NotEqual(
			plan.RootSlotByValue[first.Id],
			plan.RootSlotByValue[second.Id]);
		Assert.Equal(2, plan.RootSlotCount);
	}

	[Theory]
	[InlineData(false, false)]
	[InlineData(false, true)]
	[InlineData(true, false)]
	[InlineData(true, true)]
	public void SafepointCoversOnlyReferencesWithALiveSource(bool copyLivesLonger, bool throughIntermediate)
	{
		var function = new M68kMachineFunction("root-copies", 0);
		var block = AddBlock(function, 0, 0);
		var source = CreateReference(function);
		var intermediate = throughIntermediate ? CreateReference(function) : source;
		var copy = CreateReference(function);
		var other = CreateReference(function);
		block.Instructions.Add(function.CreateInstruction(
			M68kMachineOperation.Other, 0, definitions: [source.Id]));
		if (throughIntermediate)
			block.Instructions.Add(function.CreateInstruction(
				M68kMachineOperation.Copy, 1, uses: [source.Id], definitions: [intermediate.Id]));
		block.Instructions.Add(function.CreateInstruction(
			M68kMachineOperation.Copy, 2, uses: [intermediate.Id], definitions: [copy.Id]));
		block.Instructions.Add(function.CreateInstruction(
			M68kMachineOperation.Other, 3, definitions: [other.Id]));
		block.Instructions.Add(function.CreateInstruction(
			M68kMachineOperation.Call, 4, uses: [source.Id, copy.Id, other.Id], isSafepoint: true));
		block.Instructions.Add(function.CreateInstruction(
			M68kMachineOperation.Call, 5, uses: [copyLivesLonger ? copy.Id : source.Id], isSafepoint: true));
		block.Instructions.Add(function.CreateInstruction(M68kMachineOperation.Return, 6));

		var live = M68kLivenessAnalysis.AnalyzeInstructions(function, M68kLivenessAnalysis.Analyze(function));
		var plan = M68kSafepointPlanner.Create(function, live, firstRootSlot: 2);
		Assert.Equal(copyLivesLonger ? 3 : 2, plan.RootSlotCount);
		Assert.Equal(Enumerable.Range(2, plan.RootSlotCount), plan.RootSlotByValue.Values.Order());
		Assert.Contains(source.Id, plan.Safepoints[0].LiveReferences);
		Assert.Contains(other.Id, plan.Safepoints[0].LiveReferences);
		Assert.Equal(copyLivesLonger, plan.RootSlotByValue.ContainsKey(copy.Id));
		Assert.Equal(copyLivesLonger ? copy.Id : source.Id, Assert.Single(plan.Safepoints[1].LiveReferences));
		M68kRootSynchronizer.Insert(function, plan, live);
		Assert.Equal(copyLivesLonger, block.Instructions.Any(op =>
			op.Operation == M68kMachineOperation.RootStore && op.Uses[0] == copy.Id));
	}

	[Fact]
	public void SafepointOmitsImmortalLiteralButKeepsHeapReference()
	{
		var function = new M68kMachineFunction("literal-root", 0);
		var block = AddBlock(function, 0, 0);
		var literal = CreateReference(function);
		var literalCopy = CreateReference(function);
		var heap = CreateReference(function);
		block.Instructions.Add(function.CreateInstruction(
			M68kMachineOperation.Address,
			0,
			definitions: [literal.Id]));
		block.Instructions.Add(function.CreateInstruction(
			M68kMachineOperation.Copy,
			1,
			uses: [literal.Id],
			definitions: [literalCopy.Id]));
		block.Instructions.Add(function.CreateInstruction(
			M68kMachineOperation.Other,
			2,
			definitions: [heap.Id]));
		block.Instructions.Add(function.CreateInstruction(
			M68kMachineOperation.Call,
			3,
			uses: [literalCopy.Id, heap.Id],
			isSafepoint: true));
		var blockLiveness = M68kLivenessAnalysis.Analyze(function);
		var instructionLiveness = M68kLivenessAnalysis.AnalyzeInstructions(
			function,
			blockLiveness);

		var plan = M68kSafepointPlanner.Create(function, instructionLiveness);
		var safepoint = Assert.Single(plan.Safepoints);

		Assert.DoesNotContain(literal.Id, safepoint.LiveReferences);
		Assert.DoesNotContain(literalCopy.Id, safepoint.LiveReferences);
		Assert.Contains(heap.Id, safepoint.LiveReferences);
		Assert.Equal(heap.Id, Assert.Single(plan.RootSlotByValue).Key);
		Assert.Equal(1, plan.RootSlotCount);
	}

	[Fact]
	public void AddressCoalescingRespectsNeighborGroupsThatAcquireFixedRegisters()
	{
		var function = new M68kMachineFunction("transitive-fixed-address", 0);
		AddBlock(function, 0, 0);
		M68kMachineValue Address(M68kRegister? fixedRegister = null) => function.CreateValue(
			CilStackValueKind.ManagedPointer, M68kMachineValueWidth.Long,
			fixedRegister is { } register ? M68kRegisterSet.From(register) : M68kRegisterSet.Address,
			precoloredRegister: fixedRegister);
		var first = Address();
		var firstAbi = Address(M68kRegister.A0);
		var second = Address();
		var secondAbi = Address(M68kRegister.A0);
		var graph = new M68kInterferenceGraph(function.Values.Keys);
		graph.AddEdge(first.Id, second.Id);
		graph.AddCopyPreference(first.Id, firstAbi.Id);
		graph.AddCopyPreference(second.Id, secondAbi.Id);

		var allocation = M68kGraphColoringAllocator.Allocate(function, graph);

		Assert.Equal(M68kRegister.A0, allocation.Registers[firstAbi.Id].Register);
		Assert.Equal(M68kRegister.A0, allocation.Registers[secondAbi.Id].Register);
		Assert.NotEqual(allocation.Registers[first.Id], allocation.Registers[second.Id]);
	}

	[Theory]
	[InlineData(false)]
	[InlineData(true)]
	public void SpillClearPreservesLiveCopyInReusedRootSlot(bool sourceHasLaterUse)
	{
		var function = new M68kMachineFunction("spill-copy-root", 0);
		var block = AddBlock(function, 0, 0);
		var source = CreateReference(function);
		var copy = CreateReference(function);
		block.Instructions.Add(function.CreateInstruction(M68kMachineOperation.Other, 0, definitions: [source.Id]));
		block.Instructions.Add(function.CreateInstruction(M68kMachineOperation.Copy, 1, uses: [source.Id], definitions: [copy.Id]));
		if (sourceHasLaterUse)
			block.Instructions.Add(function.CreateInstruction(M68kMachineOperation.Other, 2, uses: [source.Id]));
		var consume = function.CreateInstruction(M68kMachineOperation.Other, 3, uses: [copy.Id]);
		block.Instructions.Add(consume);
		block.Instructions.Add(function.CreateInstruction(M68kMachineOperation.Return, 4));
		var liveness = M68kLivenessAnalysis.AnalyzeInstructions(function, M68kLivenessAnalysis.Analyze(function));
		var slot = new M68kSpillSlot(0, 0, 4, true);
		var layout = new M68kSpillLayout(new Dictionary<int, M68kSpillSlot> { [source.Id] = slot, [copy.Id] = slot }, new HashSet<int>(), 4);

		M68kSpillRewriter.Rewrite(function, layout, liveness);

		var clear = Assert.Single(block.Instructions.Where(instruction => instruction.Operation == M68kMachineOperation.SpillClear));
		Assert.True(block.Instructions.IndexOf(clear) > block.Instructions.FindIndex(instruction => instruction.Id == consume.Id));
	}

	[Fact]
	public void SpillClearPreservesPhiDestinationInReusedRootSlot()
	{
		var function = new M68kMachineFunction("spill-phi-root", 0);
		var predecessor = AddBlock(function, 0, 0);
		var successor = AddBlock(function, 1, 10);
		Connect(predecessor, successor);
		var source = CreateReference(function);
		var destination = CreateReference(function);
		predecessor.Instructions.Add(function.CreateInstruction(M68kMachineOperation.Other, 0, definitions: [source.Id]));
		predecessor.Instructions.Add(function.CreateInstruction(M68kMachineOperation.Branch, 1));
		successor.Phis.Add(new M68kMachinePhi(destination.Id, new Dictionary<int, int> { [predecessor.Id] = source.Id }));
		successor.Instructions.Add(function.CreateInstruction(M68kMachineOperation.Other, 10, uses: [destination.Id]));
		successor.Instructions.Add(function.CreateInstruction(M68kMachineOperation.Return, 11));
		var liveness = M68kLivenessAnalysis.AnalyzeInstructions(function, M68kLivenessAnalysis.Analyze(function));
		var slot = new M68kSpillSlot(0, 0, 4, true);
		var layout = new M68kSpillLayout(new Dictionary<int, M68kSpillSlot> { [source.Id] = slot, [destination.Id] = slot }, new HashSet<int>(), 4);

		M68kSpillRewriter.Rewrite(function, layout, liveness);

		Assert.DoesNotContain(predecessor.Instructions, instruction => instruction.Operation == M68kMachineOperation.SpillClear);
		Assert.Contains(successor.Instructions, instruction => instruction.Operation == M68kMachineOperation.SpillClear);
	}

	[Fact]
	public void RootSynchronizerStoresLiveRegisterReferenceAndClearsItAfterDeath()
	{
		var function = new M68kMachineFunction("root-sync", 0);
		var block = AddBlock(function, 0, 0);
		var reference = CreateReference(function);
		block.Instructions.Add(function.CreateInstruction(
			M68kMachineOperation.Other,
			0,
			definitions: [reference.Id]));
		var call = function.CreateInstruction(
			M68kMachineOperation.Call,
			1,
			uses: [reference.Id],
			isSafepoint: true);
		block.Instructions.Add(call);
		block.Instructions.Add(function.CreateInstruction(
			M68kMachineOperation.Return,
			2));

		var allocated = M68kRegisterAllocatorPipeline.Run(function);
		var instructions = block.Instructions;
		var callIndex = instructions.FindIndex(item => item.Id == call.Id);

		Assert.Equal(
			M68kMachineOperation.RootStore,
			instructions[callIndex - 1].Operation);
		Assert.Equal(
			M68kMachineOperation.RootClear,
			instructions[callIndex + 1].Operation);
		Assert.Equal(
			instructions[callIndex - 1].SpillSlotIndex,
			instructions[callIndex + 1].SpillSlotIndex);
		Assert.Equal(1, allocated.Safepoints.RootSlotCount);
		Assert.Single(allocated.Frame.RootOffsets);
		Assert.Equal(4, allocated.Frame.FrameBytes);
	}

	[Fact]
	public void RootSynchronizerDoesNotRepublishUnchangedReferenceInSameBlock()
	{
		var function = new M68kMachineFunction("root-state", 0);
		var block = AddBlock(function, 0, 0);
		var reference = CreateReference(function);
		block.Instructions.Add(function.CreateInstruction(
			M68kMachineOperation.Other,
			0,
			definitions: [reference.Id]));
		block.Instructions.Add(function.CreateInstruction(
			M68kMachineOperation.Call,
			1,
			uses: [reference.Id],
			isSafepoint: true));
		block.Instructions.Add(function.CreateInstruction(
			M68kMachineOperation.Call,
			2,
			uses: [reference.Id],
			isSafepoint: true));
		block.Instructions.Add(function.CreateInstruction(
			M68kMachineOperation.Return,
			3));

		M68kRegisterAllocatorPipeline.Run(function);

		Assert.Single(block.Instructions.Where(
			static item => item.Operation == M68kMachineOperation.RootStore));
		Assert.Single(block.Instructions.Where(
			static item => item.Operation == M68kMachineOperation.RootClear));
	}

	[Theory]
	[InlineData(false)]
	[InlineData(true)]
	public void RootSynchronizerCarriesProvenRootStateAcrossCfgEdge(bool successorFirst)
	{
		var function = new M68kMachineFunction("root-edge-state", 0);
		var predecessor = AddBlock(function, 0, 0);
		var successor = AddBlock(function, 1, 10);
		Connect(predecessor, successor);
		var reference = CreateReference(function);
		predecessor.Instructions.Add(function.CreateInstruction(
			M68kMachineOperation.Other,
			0,
			definitions: [reference.Id]));
		predecessor.Instructions.Add(function.CreateInstruction(
			M68kMachineOperation.Call,
			1,
			uses: [reference.Id],
			isSafepoint: true));
		predecessor.Instructions.Add(function.CreateInstruction(
			M68kMachineOperation.Branch,
			2));
		successor.Instructions.Add(function.CreateInstruction(
			M68kMachineOperation.Call,
			10,
			uses: [reference.Id],
			isSafepoint: true));
		successor.Instructions.Add(function.CreateInstruction(
			M68kMachineOperation.Return,
			11));
		if (successorFirst) function.Blocks.Reverse();

		M68kRegisterAllocatorPipeline.Run(function);

		Assert.Equal(
			1,
			function.Blocks.Sum(block => block.Instructions.Count(
				static item => item.Operation == M68kMachineOperation.RootStore)));
		Assert.Equal(
			1,
			function.Blocks.Sum(block => block.Instructions.Count(
				static item => item.Operation == M68kMachineOperation.RootClear)));
	}

	[Theory]
	[InlineData(false, false)]
	[InlineData(false, true)]
	[InlineData(true, false)]
	[InlineData(true, true)]
	public void RootStoreNeedsAnEmptySlotOnEveryPredecessor(bool clearRight, bool reverse)
	{
		var function = new M68kMachineFunction("root-state-join", 0);
		var entry = AddBlock(function, 0, 0);
		var left = AddBlock(function, 1, 10);
		var right = AddBlock(function, 2, 20);
		var join = AddBlock(function, 3, 30);
		Connect(entry, left);
		Connect(entry, right);
		Connect(left, join);
		Connect(right, join);
		var test = CreateLong(function);
		entry.Instructions.Add(function.CreateInstruction(
			M68kMachineOperation.Other, 0, definitions: [test.Id]));
		entry.Instructions.Add(function.CreateInstruction(
			M68kMachineOperation.ConditionalBranch, 1, uses: [test.Id]));

		PublishAndRetire(left, 10);
		if (clearRight) PublishAndRetire(right, 20);
		left.Instructions.Add(function.CreateInstruction(M68kMachineOperation.Branch, 12));
		right.Instructions.Add(function.CreateInstruction(M68kMachineOperation.Branch, 22));
		PublishAndRetire(join, 30);
		join.Instructions.Add(function.CreateInstruction(M68kMachineOperation.Return, 32));
		if (reverse) function.Blocks.Reverse();

		var result = M68kRegisterAllocatorPipeline.Run(function);
		Assert.Equal(1, result.Safepoints.RootSlotCount);
		Assert.False(Store(left).RootSlotWasClear);
		Assert.Equal(clearRight, Store(join).RootSlotWasClear);

		void PublishAndRetire(M68kMachineBlock block, int offset)
		{
			var value = CreateReference(function);
			block.Instructions.Add(function.CreateInstruction(
				M68kMachineOperation.Other, offset, definitions: [value.Id]));
			block.Instructions.Add(function.CreateInstruction(
				M68kMachineOperation.Call, offset + 1, uses: [value.Id], isSafepoint: true));
		}

		static M68kMachineInstruction Store(M68kMachineBlock block) =>
			Assert.Single(block.Instructions, op => op.Operation == M68kMachineOperation.RootStore);
	}

	[Fact]
	public void SafepointTracksGcReferenceHeldInSpillSlot()
	{
		var function = new M68kMachineFunction("spilled-root", 0);
		var block = AddBlock(function, 0, 0);
		var reference = CreateReference(function);
		block.Instructions.Add(function.CreateInstruction(
			M68kMachineOperation.Other,
			0,
			definitions: [reference.Id]));
		block.Instructions.Add(function.CreateInstruction(
			M68kMachineOperation.SpillStore,
			1,
			uses: [reference.Id],
			memoryEffect: M68kMachineMemoryEffect.Write,
			spillSlotIndex: 3));
		var call = function.CreateInstruction(
			M68kMachineOperation.Call,
			2,
			isSafepoint: true);
		block.Instructions.Add(call);
		block.Instructions.Add(function.CreateInstruction(
			M68kMachineOperation.SpillClear,
			3,
			memoryEffect: M68kMachineMemoryEffect.Write,
			spillSlotIndex: 3));
		block.Instructions.Add(function.CreateInstruction(
			M68kMachineOperation.Return,
			4));
		function.GcSpillSlots.Add(3);
		var blockLiveness = M68kLivenessAnalysis.Analyze(function);
		var instructionLiveness = M68kLivenessAnalysis.AnalyzeInstructions(
			function,
			blockLiveness);

		var plan = M68kSafepointPlanner.Create(
			function,
			instructionLiveness,
			firstRootSlot: 4);

		Assert.Equal(
			new HashSet<int> { 3 },
			Assert.Single(plan.Safepoints).LiveSpillRootSlots);
		Assert.Empty(plan.RootSlotByValue);
	}

	private static M68kAllocationResult Allocate(
		M68kMachineFunction function,
		out M68kInterferenceGraph graph)
	{
		var liveness = M68kLivenessAnalysis.Analyze(function);
		graph = M68kInterferenceBuilder.Build(function, liveness);
		return M68kGraphColoringAllocator.Allocate(function, graph);
	}

	private static M68kMachineValue CreateLong(M68kMachineFunction function) =>
		function.CreateValue(
			CilStackValueKind.Int32,
			M68kMachineValueWidth.Long,
			M68kRegisterSet.Data);

	private static M68kMachineValue CreateReference(
		M68kMachineFunction function) =>
		function.CreateValue(
			CilStackValueKind.Reference,
			M68kMachineValueWidth.Long,
			M68kRegisterSet.DataOrAddress,
			isGcReference: true);

	private static M68kMachineValue CreateFixedLong(
		M68kMachineFunction function,
		M68kRegister register) =>
		function.CreateValue(
			CilStackValueKind.Int32,
			M68kMachineValueWidth.Long,
			M68kRegisterSet.From(register),
			precoloredRegister: register);

	private static M68kMachineBlock AddBlock(
		M68kMachineFunction function,
		int id,
		int ilOffset)
	{
		var block = new M68kMachineBlock(id, ilOffset);
		function.Blocks.Add(block);
		return block;
	}

	private static void AddPlainBranch(
		M68kMachineFunction function,
		M68kMachineBlock block) =>
		block.Instructions.Add(function.CreateInstruction(
			M68kMachineOperation.Branch,
			block.StartIlOffset));

	private static M68kParallelCopyPlan CreateEmptyParallelCopies() =>
		new(
			new Dictionary<
				(int From, int To),
				IReadOnlyList<M68kParallelCopy>>(),
			NeedsTemporarySlot: false);

	private static M68kBlockLayoutPlan CreateIdentityLayout(
		M68kMachineFunction function)
	{
		var blockIds = function.Blocks.Select(static block => block.Id).ToArray();
		var finalDestinations = new M68kFinalDestinationPlan(
			blockIds.ToDictionary(static blockId => blockId),
			blockIds,
			new Dictionary<int, IReadOnlyList<int>>());
		return M68kBlockLayoutPlan.Create(function, finalDestinations);
	}

	private static void Connect(M68kMachineBlock from, M68kMachineBlock to)
	{
		from.Successors.Add(to.Id);
		to.Predecessors.Add(from.Id);
	}
}
