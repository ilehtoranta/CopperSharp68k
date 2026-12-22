using CopperSharp.Compiler.Backend;
using CopperSharp.Compiler.Metadata;

namespace CopperSharp.Compiler.Tests;

public sealed class FrameSliceForwardingTests
{
    [Fact]
    public void AdjacentFieldsForwardTheirOwnValues()
    {
        var f = new Fixture();
        f.Store(f.First, 0, 4);
        f.Store(f.Second, 4, 4);
        f.Load(0, 4);
        f.Optimize();
        Assert.Equal(M68kMachineOperation.Copy, f.Block.Instructions[^1].Operation);
        Assert.Equal([f.First.Id], f.Block.Instructions[^1].Uses);
    }

    [Fact]
    public void PartialOverwriteInvalidatesAFullWidthValue()
    {
        var f = new Fixture();
        f.Store(f.First, 0, 4);
        f.Store(f.Second, 2, 2);
        f.Load(0, 4);
        f.Optimize();
        Assert.Equal(M68kMachineOperation.LocalLoad, f.Block.Instructions[^1].Operation);
    }

    [Fact]
    public void TakingAHomeAddressEscapesEveryField()
    {
        var f = new Fixture();
        f.Store(f.First, 4, 4);
        var address = f.Function.CreateValue(CilStackValueKind.ManagedPointer,
            M68kMachineValueWidth.Long, M68kRegisterSet.Address);
        f.Block.Instructions.Add(f.Function.CreateInstruction(M68kMachineOperation.LocalAddress,
            0, definitions: [address.Id], argumentIndex: 0));
        f.Load(4, 4);
        f.Optimize();
        Assert.Equal(M68kMachineOperation.LocalLoad, f.Block.Instructions[^1].Operation);
    }

    [Fact]
    public void NarrowStoredBitsCannotBypassLoadNormalization()
    {
        var f = new Fixture();
        f.Store(f.First, 0, 2);
        f.Load(0, 2);
        f.Optimize();
        Assert.Equal(M68kMachineOperation.LocalLoad, f.Block.Instructions[^1].Operation);
    }

    [Fact]
    public void PartialReadPreservesTheEarlierFullWidthStore()
    {
        var f = new Fixture();
        f.Store(f.First, 0, 4);
        f.Load(2, 2);
        f.Store(f.Second, 0, 4);
        f.Optimize();
        Assert.Equal(2, f.Block.Instructions.Count(i => i.Operation == M68kMachineOperation.LocalStore));
    }

    [Theory]
    [InlineData("same", true)]
    [InlineData("next", true)]
    [InlineData("overlap", false)]
    [InlineData("disjoint", true)]
    [InlineData("call", false)]
    [InlineData("volatile", false)]
    [InlineData("escape", false)]
    [InlineData("header", false)]
    [InlineData("unknown-write", false)]
    [InlineData("gc", false)]
    [InlineData("narrow", false)]
    [InlineData("argument", true)]
    public void LoopForwardingRequiresAnUninterruptedStore(string scenario, bool forward)
    {
        var f = new Fixture();
        f.Block.LoopDepth = 1;
        int size = scenario == "narrow" ? 2 : 4;
        if (scenario == "gc") f.Function.LocalHomes[0] = new M68kFrameHome(0, 4, true);
        f.Store(f.First, 0, size);
        if (scenario == "unknown-write") f.Block.Instructions.Add(f.Function.CreateInstruction(
            M68kMachineOperation.Store, 1, memoryEffect: M68kMachineMemoryEffect.Write));
        if (scenario == "overlap") f.Store(f.Second, 2, 2);
        if (scenario == "disjoint") f.Store(f.Second, 4, 4);
        if (scenario == "call") f.Block.Instructions.Add(f.Function.CreateInstruction(M68kMachineOperation.Call, 1));
        if (scenario == "volatile") f.Block.Instructions[0] = f.Block.Instructions[0] with
            { MemoryEffect = M68kMachineMemoryEffect.Write | M68kMachineMemoryEffect.Volatile };
        f.Load(0, size);
        if (scenario == "argument")
        {
            f.Function.ArgumentHomes[0] = new M68kFrameHome(0, 4, false);
            f.Block.Instructions[0] = f.Block.Instructions[0] with { Operation = M68kMachineOperation.ArgumentStore };
            f.Block.Instructions[1] = f.Block.Instructions[1] with { Operation = M68kMachineOperation.ArgumentLoad };
        }
        var body = f.Block;
        if (scenario is "next" or "header")
        {
            body = new M68kMachineBlock(1, 1) { LoopDepth = 1 };
            f.Function.Blocks.Add(body);
            body.Instructions.Add(f.Block.Instructions[^1]);
            f.Block.Instructions.RemoveAt(f.Block.Instructions.Count - 1);
            f.Block.Successors.Add(1);
            body.Predecessors.Add(0);
            body.Successors.Add(0);
            f.Block.Predecessors.Add(1);
            if (scenario == "header") (body.Instructions[0], f.Block.Instructions[0]) =
                (f.Block.Instructions[0], body.Instructions[0]);
        }
        if (scenario == "escape") body.Instructions.Add(f.Function.CreateInstruction(
            M68kMachineOperation.LocalAddress, 2, argumentIndex: 0));
        f.Optimize();
        var read = Assert.Single(f.Function.Blocks.SelectMany(b => b.Instructions),
            op => op.Operation is M68kMachineOperation.LocalLoad or M68kMachineOperation.ArgumentLoad or M68kMachineOperation.Copy);
        Assert.Equal(forward, read.Operation == M68kMachineOperation.Copy);
        if (forward) Assert.Equal([f.First.Id], read.Uses);
    }

    [Theory]
    [InlineData("both", true)]
    [InlineData("annotated", true)]
    [InlineData("argument", true)]
    [InlineData("disjoint", true)]
    [InlineData("missing", false)]
    [InlineData("partial", false)]
    [InlineData("read", false)]
    [InlineData("escape", false)]
    [InlineData("gc", false)]
    [InlineData("volatile", false)]
    [InlineData("call", false)]
    [InlineData("throw", false)]
    [InlineData("cycle", false)]
    public void OverwriteMustReachEveryPathBeforeAnObservation(string variant, bool removed)
    {
        var f = new Fixture();
        var function = f.Function;
        bool argument = variant == "argument";
        var kind = argument ? M68kMachineOperation.ArgumentStore : M68kMachineOperation.LocalStore;
        var home = new M68kFrameHome(0, 8, variant == "gc");
        (argument ? function.ArgumentHomes : function.LocalHomes)[0] = home;
        var left = new M68kMachineBlock(1, 10);
        var right = new M68kMachineBlock(2, 20);
        var tail = new M68kMachineBlock(3, 30);
        function.Blocks.AddRange([tail, right, left]);
        void Edge(M68kMachineBlock from, M68kMachineBlock to)
        {
            from.Successors.Add(to.Id);
            to.Predecessors.Add(from.Id);
        }
        Edge(f.Block, left);
        Edge(f.Block, right);
        Edge(left, tail);
        Edge(right, tail);
        if (variant == "cycle") Edge(right, right);
        M68kMachineInstruction Write(int value, int width = 4) => function.CreateInstruction(kind, 0,
            uses: [value], argumentIndex: 0, memoryEffect: M68kMachineMemoryEffect.Write, memorySize: width,
            exactMemoryAccesses: variant == "annotated" ? [new M68kExactMemoryAccess(
                M68kMemoryModel.FrameObject(M68kMemoryObjectKind.FrameSlot, 0, home, 0, 4),
                M68kExactMemoryAccessKind.Write, value)] : []);
        var first = Write(f.First.Id);
        f.Block.Instructions.Add(first);
        left.Instructions.Add(Write(f.Second.Id));
        if (variant is "read" or "disjoint")
            right.Instructions.Add(function.CreateInstruction(M68kMachineOperation.LocalLoad, 20,
                memoryEffect: M68kMachineMemoryEffect.Read, argumentIndex: 0,
                memoryOffset: variant == "read" ? 2 : 4, memorySize: 2));
        if (variant == "call") right.Instructions.Add(function.CreateInstruction(M68kMachineOperation.Call, 20));
        if (variant == "throw") right.Instructions.Add(function.CreateInstruction(M68kMachineOperation.Other, 20, mayThrow: true));
        if (variant == "escape") tail.Instructions.Add(function.CreateInstruction(
            M68kMachineOperation.LocalAddress, 30, argumentIndex: 0));
        if (variant != "missing")
        {
            var final = Write(f.Second.Id, variant == "partial" ? 2 : 4);
            tail.Instructions.Add(variant == "volatile" ? final with
                { MemoryEffect = final.MemoryEffect | M68kMachineMemoryEffect.Volatile } : final);
        }
        f.Optimize();
        Assert.Equal(removed, !f.Block.Instructions.Contains(first));
        Assert.Equal(variant == "missing" ? 0 : 1, tail.Instructions.Count(i => i.Operation == kind));
    }

    private sealed class Fixture
    {
        public readonly M68kMachineFunction Function = new("frame-slices", 0);
        public readonly M68kMachineBlock Block = new(0, 0);
        public readonly M68kMachineValue First;
        public readonly M68kMachineValue Second;

        public Fixture()
        {
            Function.Blocks.Add(Block);
            Function.LocalHomes[0] = new M68kFrameHome(0, 8, false);
            First = Value(); Second = Value();
        }

        private M68kMachineValue Value() => Function.CreateValue(CilStackValueKind.Int32,
            M68kMachineValueWidth.Long, M68kRegisterSet.Data);

        public void Store(M68kMachineValue value, int offset, int size) =>
            Block.Instructions.Add(Function.CreateInstruction(M68kMachineOperation.LocalStore, 0,
                uses: [value.Id], memoryEffect: M68kMachineMemoryEffect.Write,
                argumentIndex: 0, memoryOffset: offset, memorySize: size));

        public void Load(int offset, int size) =>
            Block.Instructions.Add(Function.CreateInstruction(M68kMachineOperation.LocalLoad, 0,
                definitions: [Value().Id], memoryEffect: M68kMachineMemoryEffect.Read,
                argumentIndex: 0, memoryOffset: offset, memorySize: size));

        public void Optimize() => M68kMachineMemoryAnalysis.Optimize(Function,
            new M68kMachineOptimizer.MutableStatistics(), M68kControlFlowAnalysis.ComputeDominators(Function));
    }
}
