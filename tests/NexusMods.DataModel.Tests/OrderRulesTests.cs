using FluentAssertions;
using NexusMods.DataModel.Sorting;

namespace NexusMods.DataModel.Tests;

public class OrderRulesTests
{
    [Fact]
    public void RulesWithoutLoopsAreAllUsable()
    {
        (string, string)[] rules = [("A", "B"), ("B", "C"), ("A", "C"), ("D", "C")];

        var (usable, contradicting) = OrderRules.WithoutLoops(rules);

        usable.Should().Equal(rules);
        contradicting.Should().BeEmpty();
    }

    [Fact]
    public void OnlyTheRuleThatClosesALoopIsLeftOut()
    {
        var (usable, contradicting) = OrderRules.WithoutLoops([("A", "B"), ("B", "C"), ("C", "A"), ("C", "D")]);

        usable.Should().Equal(("A", "B"), ("B", "C"), ("C", "D"));
        contradicting.Should().Equal(("C", "A"));
    }

    [Fact]
    public void ALeftOutRuleDoesNotRuleOutOthers()
    {
        var (usable, contradicting) = OrderRules.WithoutLoops([("A", "B"), ("B", "A"), ("C", "A"), ("B", "D")]);

        usable.Should().Equal(("A", "B"), ("C", "A"), ("B", "D"));
        contradicting.Should().Equal(("B", "A"));
    }

    [Fact]
    public void AnItemCannotComeBeforeItself()
    {
        var (usable, contradicting) = OrderRules.WithoutLoops([("A", "A"), ("A", "B")]);

        usable.Should().Equal(("A", "B"));
        contradicting.Should().Equal(("A", "A"));
    }

    [Fact]
    public void RepeatedRulesCountOnce()
    {
        var (usable, contradicting) = OrderRules.WithoutLoops([("A", "B"), ("A", "B")]);

        usable.Should().Equal(("A", "B"));
        contradicting.Should().BeEmpty();
    }
}
