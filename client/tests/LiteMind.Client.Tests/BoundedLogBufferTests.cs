using LiteMind.Client.Core;
using Xunit;

namespace LiteMind.Client.Tests;

public sealed class BoundedLogBufferTests
{
    [Fact]
    public void Add_WhenCapacityIsFull_KeepsNewestLinesAndCountsDropped()
    {
        var buffer = new BoundedLogBuffer(3);
        for (var i = 1; i <= 5; i++)
        {
            buffer.Add($"line-{i}");
        }

        Assert.Equal(3, buffer.PendingCount);
        Assert.Equal(2, buffer.DroppedCount);

        var destination = new Queue<string>();
        var dropped = buffer.DrainTo(destination, out var drained);

        Assert.Equal(3, drained);
        Assert.Equal(2, dropped);
        Assert.Equal(new[] { "line-3", "line-4", "line-5" }, destination.ToArray());
        Assert.Equal(0, buffer.PendingCount);
        Assert.Equal(0, buffer.DroppedCount);
    }

    [Fact]
    public void DrainTo_AfterPreviousDrain_ResetsDropCounterAndReturnsEmptyBatch()
    {
        var buffer = new BoundedLogBuffer(1);
        buffer.Add("old");
        buffer.Add("new");

        var first = new Queue<string>();
        Assert.Equal(1, buffer.DrainTo(first, out var firstCount));
        Assert.Equal(1, firstCount);
        Assert.Equal("new", first.Dequeue());

        var second = new Queue<string>();
        Assert.Equal(0, buffer.DrainTo(second, out var secondCount));
        Assert.Equal(0, secondCount);
        Assert.Empty(second);
    }

    [Fact]
    public void ConcurrentAdds_KeepMemoryBoundedAndConserveLineCount()
    {
        const int capacity = 64;
        const int total = 4000;
        var buffer = new BoundedLogBuffer(capacity);

        Parallel.For(0, total, i => buffer.Add($"line-{i}"));

        Assert.Equal(capacity, buffer.PendingCount);
        Assert.Equal(total - capacity, buffer.DroppedCount);

        var destination = new Queue<string>();
        var dropped = buffer.DrainTo(destination, out var drained);
        Assert.Equal(capacity, drained);
        Assert.Equal(total, drained + dropped);
        Assert.Equal(capacity, destination.Distinct().Count());
    }

    [Fact]
    public void Constructor_RejectsNonPositiveCapacity()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new BoundedLogBuffer(0));
        Assert.Throws<ArgumentOutOfRangeException>(() => new BoundedLogBuffer(-1));
    }
}
