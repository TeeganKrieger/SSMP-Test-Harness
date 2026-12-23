using System.Text.RegularExpressions;

namespace SSMPTestHarness.Shared;

/// <summary>A name without what tells copies of one thing apart: "(Clone)", "(Instance)" and a number in brackets at the end.</summary>
public static class ObjectNames {
    private static readonly Regex Suffix = new(@"(\s*\((Clone|Instance|\d+)\))+$", RegexOptions.Compiled);

    public static string WithoutSuffix(string name) => Suffix.Replace(name, "");
}
