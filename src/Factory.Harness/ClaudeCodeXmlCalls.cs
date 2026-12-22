using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Extensions.AI;

namespace Factory.Harness;

/// Reads XML-style tool calls from a claude-code reply, for when the model drops the JSON form:
///   <invoke name="X"><parameter name="p">value</parameter></invoke>
/// with or without a surrounding function_calls wrapper and a namespace prefix on the tags. This is a plain scanner, not an XML parser:
/// parameter values are taken exactly as written (no entity decoding, no whitespace trimming), so file content with <, & or code stays intact.
///
/// Rules, each chosen so that a call is never guessed:
///  - An invoke that starts inside a ``` fence is a quoted example and is skipped (never run, never retried), unless the whole reply is just one fenced block:
///    then the model meant it as its call, so it is unreadable (never run, but it gets the one corrective retry).
///  - Prose before the first call is fine; anything but whitespace and the wrapper tags between calls or after the last one makes the reply unreadable.
///  - A parameter value ends at the first closing parameter tag, which must be followed by another parameter or the closing invoke tag. A value that itself
///    contains a parameter or invoke tag is ambiguous and makes the reply unreadable.
///  - A tool name that was not offered makes the whole reply unreadable (JSON replies skip unknown names; this form is new, so it is strict).
///  - An invoke, parameter or tag that is not closed before the text ends is cut off, and nothing in the reply runs.
///  - A string-typed parameter (per the tool's JSON schema) stays the raw string; other types are parsed as JSON; no declared type tries JSON, then the string.
internal static class ClaudeCodeXmlCalls
{
    internal enum Kind { None, Calls, Unreadable, CutOff }

    internal sealed record Result(Kind Kind, List<(string Name, Dictionary<string, object?> Args)> Calls, string? Why = null);

    private const string Ns = @"(?:[A-Za-z_][\w.\-]*:)?";
    private static readonly Regex InvokeOpen = new(@"\G<" + Ns + @"invoke\s+name\s*=\s*(?:""(?<n>[^""]*)""|'(?<n>[^']*)')\s*>", RegexOptions.CultureInvariant);
    private static readonly Regex InvokeClose = new(@"\G</" + Ns + @"invoke\s*>", RegexOptions.CultureInvariant);
    private static readonly Regex ParamOpen = new(@"\G<" + Ns + @"parameter\s+name\s*=\s*(?:""(?<n>[^""]*)""|'(?<n>[^']*)')\s*>", RegexOptions.CultureInvariant);
    private static readonly Regex ParamClose = new(@"</" + Ns + @"parameter\s*>", RegexOptions.CultureInvariant);
    private static readonly Regex InvokeStart = new(@"<" + Ns + @"invoke\b", RegexOptions.CultureInvariant);
    private static readonly Regex Wrapper = new(@"</?" + Ns + @"function_calls\s*>", RegexOptions.CultureInvariant);
    private static readonly Regex TagInValue = new(@"<" + Ns + @"(?:invoke\b|parameter\b)|</" + Ns + @"invoke\s*>", RegexOptions.CultureInvariant);

    /// A reply that is nothing but one ``` block: the model put its real calls in a code fence, so it is not a quoted example.
    private static bool OnlyAFencedBlock(string text, out string body)
    {
        body = "";
        var lines = text.Trim().Split('\n').Select(l => l.TrimEnd('\r')).ToList();
        if (lines.Count < 3 || !lines[0].StartsWith("```") || lines[^1].Trim() != "```") return false;
        var inner = lines.Skip(1).Take(lines.Count - 2).ToList();
        if (inner.Any(l => l.TrimStart().StartsWith("```"))) return false;
        body = string.Join("\n", inner);
        return true;
    }

    /// `tools` null: only the structure is checked (names are not), which is all LooksCutOff needs.
    internal static Result Parse(string text, IReadOnlyList<AIFunctionDeclaration>? tools)
    {
        if (OnlyAFencedBlock(text, out var fencedBody) && InvokeStart.IsMatch(fencedBody))
            return new(Kind.Unreadable, [], "the whole reply is a fenced block holding tool calls");
        var calls = new List<(string, Dictionary<string, object?>)>();
        var pos = 0; var fenceFrom = 0; var inFence = false; var lastEnd = -1;
        while (true)
        {
            var m = InvokeStart.Match(text, pos);
            if (!m.Success) break;
            inFence = FenceOpenAt(text, fenceFrom, m.Index, inFence); fenceFrom = m.Index;
            if (inFence) { pos = m.Index + m.Length; continue; }   // a quoted example

            var gap = text[(lastEnd < 0 ? m.Index : lastEnd)..m.Index];
            if (lastEnd >= 0 && Wrapper.Replace(gap, "").Trim().Length > 0) return new(Kind.Unreadable, [], "text between tool calls");

            var open = InvokeOpen.Match(text, m.Index);
            if (!open.Success)
                return text.IndexOf('>', m.Index) < 0 ? new(Kind.CutOff, [], "tool call cut off in its opening tag") : new(Kind.Unreadable, [], "invoke tag without a name");
            var name = open.Groups["n"].Value;
            var tool = tools?.FirstOrDefault(t => t.Name == name);

            var args = new Dictionary<string, object?>();
            var p = open.Index + open.Length;
            while (true)
            {
                var ws = SkipWs(text, p);
                if (ws >= text.Length) return new(Kind.CutOff, [], $"{name} has no closing invoke tag");
                var close = InvokeClose.Match(text, ws);
                if (close.Success) { p = close.Index + close.Length; break; }
                var po = ParamOpen.Match(text, ws);
                if (!po.Success)
                    return IsPrefixOfTag(text[ws..]) ? new(Kind.CutOff, [], $"{name} cut off inside a tag") : new(Kind.Unreadable, [], $"unexpected text inside the call to {name}");
                var cl = ParamClose.Match(text, po.Index + po.Length);
                if (!cl.Success) return new(Kind.CutOff, [], $"parameter {po.Groups["n"].Value} of {name} is not closed");
                var value = text[(po.Index + po.Length)..cl.Index];
                if (TagInValue.IsMatch(value)) return new(Kind.Unreadable, [], $"parameter {po.Groups["n"].Value} of {name} contains tag text, so where it ends is ambiguous");
                var next = SkipWs(text, cl.Index + cl.Length);
                if (next < text.Length && !ParamOpen.IsMatch(text, next) && !InvokeClose.IsMatch(text, next))
                    return IsPrefixOfTag(text[next..]) ? new(Kind.CutOff, [], $"{name} cut off inside a tag") : new(Kind.Unreadable, [], $"parameter {po.Groups["n"].Value} of {name} is followed by unexpected text");
                var pname = po.Groups["n"].Value;
                if (args.ContainsKey(pname)) return new(Kind.Unreadable, [], $"parameter {pname} given twice in {name}");
                object? parsed = value;
                if (tool is not null && !TryValue(tool, pname, value, out parsed)) return new(Kind.Unreadable, [], $"parameter {pname} of {name} is not valid JSON for its type");
                args[pname] = parsed;
                p = cl.Index + cl.Length;
            }
            if (tools is not null && tool is null) return new(Kind.Unreadable, [], $"unknown tool {name}");
            calls.Add((name, args));
            lastEnd = p; pos = p; fenceFrom = p;
        }
        if (calls.Count == 0) return new(Kind.None, []);
        if (Wrapper.Replace(text[lastEnd..], "").Trim().Length > 0) return new(Kind.Unreadable, [], "text after the tool calls");
        return new(Kind.Calls, Dedupe(calls));
    }

    /// The same finishing call repeated in one reply is run once; any other repeat is left as the model wrote it.
    private static List<(string, Dictionary<string, object?>)> Dedupe(List<(string Name, Dictionary<string, object?> Args)> calls)
    {
        var seen = new HashSet<string>(); var list = new List<(string, Dictionary<string, object?>)>();
        foreach (var c in calls)
        {
            if (c.Name == "declare_done" && !seen.Add(JsonSerializer.Serialize(c.Args))) continue;
            list.Add(c);
        }
        return list;
    }

    private static bool TryValue(AIFunctionDeclaration tool, string name, string raw, out object? value)
    {
        value = raw;
        if (!tool.JsonSchema.TryGetProperty("properties", out var props) || !props.TryGetProperty(name, out var prop)) return true;   // not in the schema: the raw string
        string? type = null; var hasString = false;
        if (prop.TryGetProperty("type", out var t))
        {
            if (t.ValueKind == JsonValueKind.String) { type = t.GetString(); hasString = type == "string"; }
            else if (t.ValueKind == JsonValueKind.Array) { hasString = t.EnumerateArray().Any(x => x.ValueKind == JsonValueKind.String && x.GetString() == "string"); type = hasString ? "string" : "multi"; }
        }
        if (type == "string") return true;
        try { value = JsonSerializer.Deserialize<JsonElement>(raw.Trim()); return true; }
        catch (JsonException) { return type is null || hasString; }   // untyped (or may be a string): keep the raw string; a typed parameter that does not parse is unreadable
    }

    private static int SkipWs(string s, int i) { while (i < s.Length && char.IsWhiteSpace(s[i])) i++; return i; }

    /// What is left of the text is the start of a closing or parameter tag that the output limit cut.
    private static bool IsPrefixOfTag(string rest)
    {
        var r = rest.TrimEnd();
        return r.Length > 0 && r.Length < 40 && !r.Contains('>') && (r.StartsWith('<') && (("</invoke".StartsWith(r, StringComparison.Ordinal)) || ("<parameter".StartsWith(r, StringComparison.Ordinal)) || r.StartsWith("<parameter", StringComparison.Ordinal) || r.StartsWith("</invoke", StringComparison.Ordinal)));
    }

    /// Whether `to` is inside a ``` fence, given the state at `from` (fence lines are lines that start with three backticks).
    private static bool FenceOpenAt(string text, int from, int to, bool inFence)
    {
        var i = from;
        while (i < to)
        {
            var lineStart = i == 0 || text[i - 1] == '\n';
            if (lineStart)
            {
                var j = i; while (j < to && (text[j] == ' ' || text[j] == '\t')) j++;
                if (j + 3 <= text.Length && text.AsSpan(j, 3).SequenceEqual("```")) inFence = !inFence;
            }
            var nl = text.IndexOf('\n', i, to - i);
            if (nl < 0) break;
            i = nl + 1;
        }
        return inFence;
    }
}
