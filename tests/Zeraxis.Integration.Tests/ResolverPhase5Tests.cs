using Zeraxis.Core;
using Zeraxis.Resolvers;

namespace Zeraxis.Integration.Tests;

public class ResolverPhase5Tests
{
    private readonly ResolverRegistry _registry = new();
    private static Contribution<object> Input(long z, long value) =>
        new(new(z), Amendment.Original, 0, true, false, value);

    [Theory]
    [InlineData("SUM")]
    [InlineData("AVG")]
    [InlineData("COUNT")]
    [InlineData("MIN")]
    [InlineData("MAX")]
    [InlineData("FIRST")]
    [InlineData("LATEST")]
    public void CorrectionMatchesEffectiveReplay(string name)
    {
        var resolver = _registry.GetResolver(name);
        var original = new[] { Input(0, 100), Input(1, 200), Input(2, 300) };
        IResolverState Fold(IEnumerable<Contribution<object>> inputs) =>
            inputs.Aggregate(resolver.Initialize(), resolver.Apply);
        var state = Fold(original);
        foreach (int index in new[] { 0, 2 })
        foreach (var replacement in new[] { Input(index, 150), Input(index, 0) with { IsNull = true },
                     Input(index, 0) with { IsPresent = false } })
        {
            var after = replacement with { Amendment = new(1) };
            var replay = Fold(original.Select((input, i) => i == index ? after : input));
            if (resolver.TryCorrect(state, original[index], after, out var corrected))
                Assert.Equal(replay, corrected);
            else
                Assert.Equal(state, corrected);
            Assert.Equal(Fold(original), state);
        }
    }

    [Fact]
    public void VersionsAreExactAndImmutable()
    {
        var v1 = _registry.GetResolver("sum");
        _registry.RegisterCustom("sum", new SumResolver(), "2.0");
        Assert.NotSame(v1, _registry.GetResolver("SUM", "2.0"));
        Assert.Throws<InvalidOperationException>(() => _registry.GetResolver("SUM", "3.0"));
        Assert.Throws<InvalidOperationException>(() => _registry.RegisterCustom("SUM", new SumResolver()));
    }

    [Fact]
    public void EmptyNullExtremesAndOverflow()
    {
        foreach (string name in new[] { "SUM", "AVG", "FIRST", "LATEST", "MIN", "MAX", "COUNT" })
        {
            var resolver = _registry.GetResolver(name);
            var empty = resolver.Apply(resolver.Initialize(), Input(0, 1) with { IsNull = true });
            Assert.Equal(name == "COUNT" ? (object)0 : null, resolver.GetGold(empty, default));
        }
        var sum = _registry.GetResolver("SUM");
        var max = sum.Apply(sum.Initialize(), Input(0, long.MaxValue));
        Assert.Throws<OverflowException>(() => sum.Apply(max, Input(1, 1)));
        foreach (var (name, value) in new[] { ("MIN", long.MaxValue), ("MAX", long.MinValue) })
        {
            var r = _registry.GetResolver(name);
            Assert.Equal(value, r.GetGold(r.Apply(r.Initialize(), Input(0, value)), default));
        }
    }

    [Fact]
    public void AggregateAndFirstResults()
    {
        foreach (var (name, expected) in new Dictionary<string, object>
                 { ["AVG"] = 650m / 3, ["FIRST"] = 150L, ["COUNT"] = 3, ["MIN"] = 150L, ["MAX"] = 300L })
        {
            var r = _registry.GetResolver(name);
            var state = new[] { Input(0, 150), Input(1, 200), Input(2, 300) }.Aggregate(r.Initialize(), r.Apply);
            Assert.Equal(expected, r.GetGold(state, default));
        }
    }
}
