namespace ImageFormatter.Tests;

[TestClass]
public sealed class MemoryBudgetTests
{
    private sealed class Clock : TimeProvider
    {
        internal long Now;
        public override long TimestampFrequency => 1000;
        public override long GetTimestamp() => Now;
    }

    private static Task<MemoryBudget.Share> Take(MemoryBudget budget, long size, CancellationToken token = default) => budget.TakeAsync(size, token);

    [TestMethod]
    public async Task SharesStayWithinTheTotalAndSmallerOnesGoAhead()
    {
        var clock = new Clock();
        var budget = new MemoryBudget(100, clock);
        var first = await Take(budget, 60);
        var large = Take(budget, 60);
        var small = await Take(budget, 30);
        Assert.IsFalse(large.IsCompleted);
        var medium = Take(budget, 20);
        Assert.IsFalse(medium.IsCompleted);
        Assert.AreEqual(90, budget.Used);
        small.Dispose();
        small.Dispose();
        using var _ = await medium.WaitAsync(TimeSpan.FromSeconds(30));
        Assert.IsFalse(large.IsCompleted);
        Assert.AreEqual(80, budget.Used);
        first.Dispose();
        (await large.WaitAsync(TimeSpan.FromSeconds(30))).Dispose();
        Assert.AreEqual(20, budget.Used);
    }

    [TestMethod]
    public async Task FirstInTheQueueIsPassedOnlyForATime()
    {
        var clock = new Clock();
        var budget = new MemoryBudget(100, clock);
        var running = await Take(budget, 50);
        var large = Take(budget, 80);
        var second = Take(budget, 70);
        for (; clock.Now < 1000; clock.Now += 100)
        {
            var next = await Take(budget, 50);
            running.Dispose();
            running = next;
        }
        var late = Take(budget, 10);
        Assert.IsFalse(large.IsCompleted || second.IsCompleted || late.IsCompleted);
        using (var none = await Take(budget, 0))
        {
            Assert.IsFalse(none.TryResize(1));
        }
        running.Dispose();
        var share = await large.WaitAsync(TimeSpan.FromSeconds(30));
        // The next one in the queue is now passed for a time of its own.
        using var small = await late.WaitAsync(TimeSpan.FromSeconds(30));
        Assert.IsFalse(second.IsCompleted);
        clock.Now += 999;
        (await Take(budget, 10)).Dispose();
        clock.Now += 1;
        var refused = Take(budget, 10);
        Assert.IsFalse(refused.IsCompleted);
        share.Dispose();
        (await second.WaitAsync(TimeSpan.FromSeconds(30))).Dispose();
        (await refused.WaitAsync(TimeSpan.FromSeconds(30))).Dispose();
        Assert.AreEqual(10, budget.Used);
    }

    [TestMethod]
    public async Task LargerThanTheTotalRunsAlone()
    {
        var budget = new MemoryBudget(100, new Clock());
        var small = await Take(budget, 1);
        var huge = Take(budget, long.MaxValue);
        Assert.IsFalse(huge.IsCompleted);
        small.Dispose();
        var share = await huge.WaitAsync(TimeSpan.FromSeconds(30));
        Assert.AreEqual(100, share.Size);
        var next = Take(budget, 1);
        Assert.IsFalse(next.IsCompleted);
        Assert.IsTrue(share.TryResize(1000));
        Assert.IsTrue(share.TryResize(40));
        (await next.WaitAsync(TimeSpan.FromSeconds(30))).Dispose();
        Assert.IsFalse((await Take(budget, 50)).TryResize(70));
        share.Dispose();
        Assert.AreEqual(50, budget.Used);
    }

    [TestMethod]
    public async Task SmallOneWaitsForOneLargeJobAndNotForAll()
    {
        var clock = new Clock();
        var budget = new MemoryBudget(100, clock);
        var running = await Take(budget, 100);
        var large = Enumerable.Range(0, 3).Select(_ => Take(budget, 100)).ToArray();
        var small = Take(budget, 10);
        foreach (var next in large)
        {
            clock.Now += 5000;
            Assert.IsFalse(small.IsCompleted || next.IsCompleted);
            running.Dispose();
            var share = await small.WaitAsync(TimeSpan.FromSeconds(30));
            Assert.IsFalse(next.IsCompleted);
            clock.Now += 999;
            (await Take(budget, 90)).Dispose();
            clock.Now += 1;
            small = Take(budget, 10);
            Assert.IsFalse(small.IsCompleted);
            share.Dispose();
            running = await next.WaitAsync(TimeSpan.FromSeconds(30));
            Assert.IsFalse(small.IsCompleted);
        }
        running.Dispose();
        (await small.WaitAsync(TimeSpan.FromSeconds(30))).Dispose();
        Assert.AreEqual(0, budget.Used);
    }

    [TestMethod]
    public async Task EqualJobsKeepTheirOrder()
    {
        var budget = new MemoryBudget(100, new Clock());
        var running = await Take(budget, 60);
        var others = Enumerable.Range(0, 5).Select(i => Take(budget, 60 - i)).ToArray();
        foreach (var next in others)
        {
            Assert.IsFalse(next.IsCompleted);
            running.Dispose();
            running = await next.WaitAsync(TimeSpan.FromSeconds(30));
        }
        running.Dispose();
        Assert.AreEqual(0, budget.Used);
    }

    [TestMethod]
    public async Task DepartureLetsOthersIn()
    {
        var clock = new Clock();
        var budget = new MemoryBudget(100, clock);
        using var running = await Take(budget, 60);
        using var visitor = new CancellationTokenSource();
        var large = Take(budget, 90, visitor.Token);
        (await Take(budget, 40)).Dispose();
        clock.Now = 1000;
        var small = Take(budget, 40);
        Assert.IsFalse(small.IsCompleted);
        await visitor.CancelAsync();
        await Assert.ThrowsAsync<OperationCanceledException>(() => large);
        (await small.WaitAsync(TimeSpan.FromSeconds(30))).Dispose();
        Assert.AreEqual(60, budget.Used);
        await Assert.ThrowsAsync<OperationCanceledException>(() => Take(budget, 1, visitor.Token));
        Assert.AreEqual(60, budget.Used);
    }

    [TestMethod]
    public async Task ManyJobsLeaveNothingBehind()
    {
        var budget = new MemoryBudget(1000) { Patience = TimeSpan.FromMilliseconds(5) };
        long held = 0;
        var jobs = Enumerable.Range(0, 200).Select(i => Task.Run(async () =>
        {
            var random = new Random(i);
            for (int round = 0; round < 20; round++)
            {
                using var visitor = new CancellationTokenSource();
                if (random.Next(3) == 0)
                {
                    visitor.CancelAfter(random.Next(3));
                }
                try
                {
                    using var share = await budget.TakeAsync(random.Next(1500), visitor.Token);
                    Assert.IsLessThanOrEqualTo(1000, Interlocked.Add(ref held, share.Size));
                    await Task.Yield();
                    Interlocked.Add(ref held, -share.Size);
                }
                catch (OperationCanceledException)
                {
                }
            }
        }));
        await Task.WhenAll(jobs).WaitAsync(TimeSpan.FromSeconds(60));
        Assert.AreEqual(0, budget.Used);
    }
}
