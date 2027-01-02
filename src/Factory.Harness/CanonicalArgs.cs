using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Factory.Harness;

/// The digest of a tool call's arguments, so the ledger can prove which arguments a call had without
/// holding their content. The rule, for anything that later re-computes it (a `verify`):
/// each value is serialised with System.Text.Json to a JSON tree; every object, at every nesting level,
/// has its keys sorted ordinally (StringComparer.Ordinal); arrays keep their order; the tree is written
/// compact (no whitespace) as UTF-8, with System.Text.Json's default escaping (non-ASCII and HTML-sensitive
/// characters such as angle brackets, ampersand, apostrophe and plus are written as \uXXXX); the digest is the lowercase hex SHA-256 of those bytes.
/// A verifier outside .NET must reproduce that escaping, or call this helper.
public static class CanonicalArgs
{
    public static string Sha256(IDictionary<string, object?> args)
    {
        var root = new JsonObject();
        foreach (var kv in args) root[kv.Key] = JsonSerializer.SerializeToNode(kv.Value);
        var bytes = Encoding.UTF8.GetBytes(Canonical(root)!.ToJsonString());
        return Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
    }

    private static JsonNode? Canonical(JsonNode? node) => node switch
    {
        JsonObject o => new JsonObject(o.OrderBy(p => p.Key, StringComparer.Ordinal)
            .Select(p => KeyValuePair.Create(p.Key, Canonical(p.Value?.DeepClone())))),
        JsonArray a => new JsonArray(a.Select(n => Canonical(n?.DeepClone())).ToArray()),
        _ => node?.DeepClone(),
    };
}
