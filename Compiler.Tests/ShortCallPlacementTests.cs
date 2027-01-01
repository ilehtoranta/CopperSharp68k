using CopperSharp.Compiler.Backend;

namespace CopperSharp.Compiler.Tests;

public sealed class ShortCallPlacementTests
{
    [Fact]
    public void IsolatedVerticesAndEqualCostsRetainTheirOrder()
    {
        int[] order = [1, 0, 3, 2];
        int[] sizes = [8, 8, 8, 8];
        M68kCallGraphLayoutEdge[] calls = [new(0, 3), new(3, 0), new(2, 0)];
        Assert.Equal(order, M68kCallGraphLayout.PackShortCalls(order, sizes, calls));
        Assert.Equal(order, M68kCallGraphLayout.PackShortCalls(order, sizes, []));
    }

    [Fact]
    public void ShortCallsStayTogetherAcrossLargeBodies()
    {
        int[] order = [0, 1, 2, 3, 4, 5];
        int[] sizes = [16, 200_000, 20, 32, 200_000, 24];
        M68kCallGraphLayoutEdge[] calls = [new(0, 2), new(0, 2), new(5, 3), new(3, 5)];
        var actual = M68kCallGraphLayout.PackShortCalls(order, sizes, calls).ToArray();
        Assert.Equal(order, actual.Order());
        Assert.Equal(1, Math.Abs(Array.IndexOf(actual, 0) - Array.IndexOf(actual, 2)));
        Assert.Equal(1, Math.Abs(Array.IndexOf(actual, 5) - Array.IndexOf(actual, 3)));
        Assert.Equal(actual, M68kCallGraphLayout.PackShortCalls(order, sizes, calls));
    }
}
