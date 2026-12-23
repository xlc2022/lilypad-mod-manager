namespace NexusMods.DataModel.Sorting;

/// <summary>
/// Order rules of the form "this item comes before that one".
/// </summary>
internal static class OrderRules
{
    /// <summary>
    /// Splits <paramref name="rules"/> into rules that can all be followed at once and rules that contradict the ones
    /// before them, because following them too would put an item before itself.
    /// </summary>
    public static (List<(T Before, T After)> Usable, List<(T Before, T After)> Contradicting) WithoutLoops<T>(IEnumerable<(T Before, T After)> rules)
        where T : IEquatable<T>
    {
        var usable = new List<(T Before, T After)>();
        var contradicting = new List<(T Before, T After)>();
        var followers = new Dictionary<T, HashSet<T>>();

        foreach (var rule in rules.Distinct())
        {
            if (ComesBefore(rule.After, rule.Before))
            {
                contradicting.Add(rule);
                continue;
            }

            usable.Add(rule);
            if (!followers.TryGetValue(rule.Before, out var set)) followers[rule.Before] = set = [];
            set.Add(rule.After);
        }

        return (usable, contradicting);

        // Also true when both are the same item
        bool ComesBefore(T first, T second)
        {
            var visited = new HashSet<T> { first };
            var stack = new Stack<T>(visited);
            while (stack.TryPop(out var current))
            {
                if (current.Equals(second)) return true;
                if (!followers.TryGetValue(current, out var next)) continue;
                foreach (var item in next)
                {
                    if (visited.Add(item)) stack.Push(item);
                }
            }

            return false;
        }
    }
}
