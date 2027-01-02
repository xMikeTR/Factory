using System.Text.RegularExpressions;
using Factory.Core;
using Microsoft.FSharp.Core;

namespace Factory.Harness.Registry;

public sealed partial class DesigncHandoverReader
{
    /// `property_tests` (designc PR #61, Slice 3a): `[{element, property, operation, key?}]`, or for an arrow `[{element, property: retry|timeout,
    /// operation, rel: {from, to}, retries|timeout_ms}]`, one line after `p_tests`, absent when empty. Only `idempotent`, `retry` and `timeout` are
    /// known; an entry for another property is ignored (a newer designc may carry more), so an old reader never fails on a new property. The element
    /// must be one of elements.json, and so must both ends of an arrow; `key` is the request header carrying the idempotency key and is left out when
    /// the design names none. An entry is a duplicate when element, property, operation and arrow all match.
    private static List<PropertyTest> PropertyTests(Dictionary<string, object?> manifest, List<ElementSpec> elements, List<string> errors)
    {
        var tests = new List<PropertyTest>();
        var known = elements.Select(e => e.Id.Value).ToHashSet(StringComparer.Ordinal);
        foreach (var entry in List(manifest, "property_tests").OfType<Dictionary<object, object?>>())
        {
            var (test, error) = PropertyEntry(entry, known);
            if (error is not null) errors.Add(error);
            else if (test is not null && tests.Any(t => SameProperty(t, test))) errors.Add($"handover.yaml: property test {test.Property} of {test.Element} {test.Operation} is listed twice");
            else if (test is not null) tests.Add(test);
        }
        return tests;
    }

    private static bool SameProperty(PropertyTest a, PropertyTest b) =>
        a.Element == b.Element && a.Operation == b.Operation && a.Property == b.Property && Equals(a.Rel, b.Rel);

    private static FSharpOption<T> Some<T>(T? v) where T : struct => v.HasValue ? FSharpOption<T>.Some(v.Value) : FSharpOption<T>.None;

    private static (PropertyTest? Test, string? Error) PropertyEntry(Dictionary<object, object?> entry, HashSet<string> known)
    {
        var element = entry.GetValueOrDefault("element")?.ToString();
        var property = entry.GetValueOrDefault("property")?.ToString();
        var operation = entry.GetValueOrDefault("operation")?.ToString();
        if (property is not ("idempotent" or "retry" or "timeout")) return (null, null);
        if (string.IsNullOrWhiteSpace(element) || string.IsNullOrWhiteSpace(operation)) return (null, "handover.yaml: every property test needs element, property and operation");
        if (!known.Contains(element)) return (null, $"handover.yaml: property test element '{element}' is not an element of elements.json");
        return property == "idempotent" ? IdempotentEntry(entry, element, operation) : ArrowEntry(entry, element, property, operation, known);
    }

    private static (PropertyTest? Test, string? Error) IdempotentEntry(Dictionary<object, object?> entry, string element, string operation)
    {
        var key = entry.GetValueOrDefault("key")?.ToString();
        if (!string.IsNullOrEmpty(key) && !Regex.IsMatch(key, "^[A-Za-z0-9-]+$")) return (null, $"handover.yaml: property test key '{key}' is not a header name");
        var keyOption = string.IsNullOrEmpty(key) ? FSharpOption<string>.None : FSharpOption<string>.Some(key);
        return (new PropertyTest(element, "idempotent", operation, keyOption, FSharpOption<Tuple<string, string>>.None, FSharpOption<int>.None, FSharpOption<int>.None), null);
    }

    private static (PropertyTest? Test, string? Error) ArrowEntry(Dictionary<object, object?> entry, string element, string property, string operation, HashSet<string> known)
    {
        var rel = entry.GetValueOrDefault("rel") as Dictionary<object, object?>;
        var from = rel?.GetValueOrDefault("from")?.ToString();
        var to = rel?.GetValueOrDefault("to")?.ToString();
        if (string.IsNullOrWhiteSpace(from) || string.IsNullOrWhiteSpace(to)) return (null, $"handover.yaml: property test {property} of {element} {operation} needs rel {{from, to}}");
        if (!known.Contains(from) || !known.Contains(to)) return (null, $"handover.yaml: property test {property} of {element} {operation}: the arrow {from} -> {to} is not between elements of elements.json");
        var number = Count(entry.GetValueOrDefault(property == "retry" ? "retries" : "timeout_ms"));
        if (number is null) return (null, $"handover.yaml: property test {property} of {element} {operation} needs a whole number ({(property == "retry" ? "retries" : "timeout_ms")})");
        var retries = property == "retry" ? number : null;
        var timeout = property == "timeout" ? number : null;
        return (new PropertyTest(element, property, operation, FSharpOption<string>.None, FSharpOption<Tuple<string, string>>.Some(Tuple.Create(from, to)), Some(retries), Some(timeout)), null);
    }

    private static int? Count(object? v) => v is not null && int.TryParse(v.ToString(), out var n) && n >= 0 ? n : null;
}
