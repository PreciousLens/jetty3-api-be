using System.Text.RegularExpressions;

namespace Jetty3.Api.Services;

/// <summary>
/// Names from the company directory come as "Arinze, Oliver (NPO/231) NLNGBNY": last name, first name, the position code
/// (Ref Indicator) in brackets, then the site code. Tidy gives the name as people say it ("Oliver Arinze") and the code
/// separately, so each shows in its own place. Names in any other form are returned as they are (spaces tidied).
/// </summary>
public static partial class PersonName
{
    [GeneratedRegex(@"^(?<last>[^,()]+?)\s*,\s*(?<first>[^,()]+?)(?:\s*\((?<ref>[^()]*)\)(?:\s+[A-Za-z0-9]+)?)?$")]
    private static partial Regex Directory();

    [GeneratedRegex(@"^(?<name>[^,()]+?)\s*\((?<ref>[^()]*)\)(?:\s+[A-Za-z0-9]+)?$")]
    private static partial Regex Bracketed();

    [GeneratedRegex(@"\s+")]
    private static partial Regex Spaces();

    public static (string Name, string Ref) Tidy(string? raw)
    {
        var s = Spaces().Replace((raw ?? "").Trim(), " ");
        if (s.Length == 0) return ("", "");
        var m = Directory().Match(s);
        if (m.Success) return ($"{m.Groups["first"].Value} {m.Groups["last"].Value}", Code(m.Groups["ref"].Value));
        m = Bracketed().Match(s);
        if (m.Success) return (m.Groups["name"].Value, Code(m.Groups["ref"].Value));
        return (s, "");
    }

    /// <summary>The name to show ("" stays "").</summary>
    public static string Clean(string? raw) => Tidy(raw).Name;

    /// <summary>The position code: the one on the profile, else the one in the directory name.</summary>
    public static string RefOf(string? refInd, string? displayName)
    {
        var r = (refInd ?? "").Trim();
        return r.Length > 0 ? r : Tidy(displayName).Ref;
    }

    /// <summary>only something that looks like a position code (NPO/231), not any bracketed note</summary>
    private static string Code(string s)
    {
        s = s.Trim().ToUpperInvariant();
        return s.Length is > 0 and <= 40 && s.Contains('/') && !s.Contains(' ') ? s : "";
    }
}
