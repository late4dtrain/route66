using System.Text.RegularExpressions;
using Shouldly;

namespace Late4dTrain.Route66;

internal static class MessageAssertions
{
    // Match the whole message, allowing wildcards for type names and runtime-specific details.
    public static void ShouldMatchMessage(this string? actual, string pattern)
    {
        var expression = Regex.Escape(pattern).Replace(@"\*", ".*").Replace(@"\?", ".");
        actual.ShouldNotBeNull().ShouldMatch($@"(?is)\A{expression}\z");
    }
}
