using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Numerics;
using System.Text.RegularExpressions;

namespace BuildPane.Core.Models;

/// <summary>A version of BuildPane by the rules of SemVer 2.0. Build metadata is dropped.</summary>
public sealed partial record ReleaseVersion : IComparable<ReleaseVersion>
{
    private readonly BigInteger[] numbers;
    private readonly string[] pre;

    private ReleaseVersion(string text, BigInteger[] numbers, string[] pre) { Text = text; this.numbers = numbers; this.pre = pre; }

    public string Text { get; }
    public bool IsPrerelease => pre.Length > 0;
    public override string ToString() => Text;
    public bool Equals(ReleaseVersion? other) => other is not null && Text == other.Text;
    public override int GetHashCode() => Text.GetHashCode(StringComparison.Ordinal);

    /// <summary>Accepts a tag, too, which has a <c>v</c> in front.</summary>
    public static bool TryParse(string? text, [NotNullWhen(true)] out ReleaseVersion? version)
    {
        version = null;
        Match match = Pattern().Match(text ?? "");
        if (!match.Success || text!.Length > 100) return false;
        string pre = match.Groups["pre"].Value;
        version = new(match.Groups["text"].Value, [.. match.Groups["core"].Value.Split('.').Select(part => BigInteger.Parse(part, CultureInfo.InvariantCulture))], pre.Length == 0 ? [] : pre.Split('.'));
        return true;
    }

    public int CompareTo(ReleaseVersion? other)
    {
        if (other is null) return 1;
        for (int index = 0; index < 3; index++)
            if (numbers[index].CompareTo(other.numbers[index]) is not 0 and var order) return order;
        // A prerelease comes before its release.
        if (!IsPrerelease || !other.IsPrerelease) return other.IsPrerelease.CompareTo(IsPrerelease);
        for (int index = 0; index < Math.Min(pre.Length, other.pre.Length); index++)
        {
            bool number = BigInteger.TryParse(pre[index], NumberStyles.None, CultureInfo.InvariantCulture, out BigInteger left);
            bool otherNumber = BigInteger.TryParse(other.pre[index], NumberStyles.None, CultureInfo.InvariantCulture, out BigInteger right);
            int order = number && otherNumber ? left.CompareTo(right) : number != otherNumber ? (number ? -1 : 1) : string.CompareOrdinal(pre[index], other.pre[index]);
            if (order != 0) return order;
        }
        return pre.Length.CompareTo(other.pre.Length);
    }

    public static bool operator <(ReleaseVersion? left, ReleaseVersion? right) => Comparer<ReleaseVersion>.Default.Compare(left, right) < 0;
    public static bool operator >(ReleaseVersion? left, ReleaseVersion? right) => right < left;
    public static bool operator <=(ReleaseVersion? left, ReleaseVersion? right) => !(right < left);
    public static bool operator >=(ReleaseVersion? left, ReleaseVersion? right) => !(left < right);

    [GeneratedRegex(@"\Av?(?<text>(?<core>[0-9]+\.[0-9]+\.[0-9]+)(?:-(?<pre>[0-9A-Za-z-]+(?:\.[0-9A-Za-z-]+)*))?)(?:\+[0-9A-Za-z.-]+)?\z", RegexOptions.CultureInvariant)]
    private static partial Regex Pattern();
}
