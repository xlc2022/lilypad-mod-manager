using System.ComponentModel;
using FluentAssertions;
using NexusMods.Abstractions.Games;
using NexusMods.App.UI.Pages.Sorting;
using Xunit;

namespace NexusMods.UI.Tests;

public class LoadOrderWinnerTests
{
    [Theory]
    [InlineData(ListSortDirection.Ascending, IndexOverrideBehavior.SmallerIndexWins, true)]
    [InlineData(ListSortDirection.Descending, IndexOverrideBehavior.SmallerIndexWins, false)]
    [InlineData(ListSortDirection.Ascending, IndexOverrideBehavior.GreaterIndexWins, false)]
    [InlineData(ListSortDirection.Descending, IndexOverrideBehavior.GreaterIndexWins, true)]
    public void TheTrophyIsAtTheEndOfTheWinner(ListSortDirection direction, IndexOverrideBehavior behavior, bool isAtTop)
    {
        LoadOrderViewModel.IsWinnerAtTop(direction, behavior).Should().Be(isAtTop);
    }
}
