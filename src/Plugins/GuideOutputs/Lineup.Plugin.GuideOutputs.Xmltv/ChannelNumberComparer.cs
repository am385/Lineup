using System.Globalization;

namespace Lineup.Plugin.GuideOutputs.Xmltv;

/// <summary>
/// Compares dotted channel numbers by their numeric components.
/// </summary>
internal sealed class ChannelNumberComparer : IComparer<string?>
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

        if (TryCompareParts(left.AsSpan(), right.AsSpan(), out var comparison) && comparison != 0)
        {
            return comparison;
        }

        return StringComparer.OrdinalIgnoreCase.Compare(left, right);
    }

    private static bool TryCompareParts(ReadOnlySpan<char> left, ReadOnlySpan<char> right, out int comparison)
    {
        var leftParts = left.Split('.');
        var rightParts = right.Split('.');
        var hasLeft = leftParts.MoveNext();
        var hasRight = rightParts.MoveNext();
        comparison = 0;
        while (hasLeft || hasRight)
        {
            var leftNumber = 0;
            var rightNumber = 0;
            if ((hasLeft && !int.TryParse(left[leftParts.Current], NumberStyles.None, CultureInfo.InvariantCulture, out leftNumber)) ||
                (hasRight && !int.TryParse(right[rightParts.Current], NumberStyles.None, CultureInfo.InvariantCulture, out rightNumber)))
            {
                return false;
            }

            // Validate both complete identifiers before using their first numeric difference.
            if (comparison == 0)
            {
                comparison = hasLeft == hasRight ? leftNumber.CompareTo(rightNumber) : hasLeft ? 1 : -1;
            }

            hasLeft = leftParts.MoveNext();
            hasRight = rightParts.MoveNext();
        }

        return true;
    }
}
