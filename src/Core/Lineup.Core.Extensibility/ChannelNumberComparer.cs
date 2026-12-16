using System.Globalization;

namespace Lineup.Core.Extensibility.Guides;

/// <summary>
/// Compares dotted channel numbers by their numeric components.
/// </summary>
public sealed class ChannelNumberComparer : IComparer<string?>
{
    /// <summary>
    /// Shared channel-number comparer.
    /// </summary>
    public static ChannelNumberComparer Instance { get; } = new();

    private ChannelNumberComparer()
    {
    }

    /// <summary>Executes compare.</summary>
    /// <param name="left">The left value.</param>
    /// <param name="right">The right value.</param>
    /// <returns>The operation's result.</returns>
    public int Compare(string? left, string? right)
    {
        if (ReferenceEquals(left, right))
        {
            return 0;
        }

        var leftIsEmpty = string.IsNullOrWhiteSpace(left);
        var rightIsEmpty = string.IsNullOrWhiteSpace(right);
        if (leftIsEmpty && rightIsEmpty)
        {
            return StringComparer.OrdinalIgnoreCase.Compare(left, right);
        }

        if (leftIsEmpty)
        {
            return 1;
        }

        if (rightIsEmpty)
        {
            return -1;
        }

        var comparison = CompareParts(left.AsSpan(), right.AsSpan(), out var leftIsNumeric, out var rightIsNumeric);
        if (leftIsNumeric != rightIsNumeric)
        {
            return leftIsNumeric ? -1 : 1;
        }
        if (leftIsNumeric && comparison != 0)
        {
            return comparison;
        }

        return StringComparer.OrdinalIgnoreCase.Compare(left, right);
    }

    private static int CompareParts(ReadOnlySpan<char> left, ReadOnlySpan<char> right, out bool leftIsNumeric, out bool rightIsNumeric)
    {
        var leftParts = left.Split('.');
        var rightParts = right.Split('.');
        var hasLeft = leftParts.MoveNext();
        var hasRight = rightParts.MoveNext();
        leftIsNumeric = true;
        rightIsNumeric = true;
        var comparison = 0;
        while (hasLeft || hasRight)
        {
            var leftNumber = 0;
            var rightNumber = 0;
            if (hasLeft)
            {
                leftIsNumeric = int.TryParse(left[leftParts.Current], NumberStyles.None, CultureInfo.InvariantCulture, out leftNumber);
            }
            if (hasRight)
            {
                rightIsNumeric = int.TryParse(right[rightParts.Current], NumberStyles.None, CultureInfo.InvariantCulture, out rightNumber);
            }

            // A late invalid component overrides an earlier numeric difference.
            if (comparison == 0)
            {
                comparison = hasLeft == hasRight ? leftNumber.CompareTo(rightNumber) : hasLeft ? 1 : -1;
            }

            hasLeft = leftIsNumeric && leftParts.MoveNext();
            hasRight = rightIsNumeric && rightParts.MoveNext();
        }

        return comparison;
    }
}
