using System.Text.Json;

/// Confirms a booking: `POST /bookings/confirm {"booking": 1}` answers `{"booking": 1, "receipt": n}`. With `dedupe` (what the app wires) the
/// same Idempotency-Key gets the first answer again and confirms nothing twice; without it every call confirms again, which is the
/// deliberately non-idempotent variant the property-test integration test runs the generated tests against. Made-up code, no I/O.
public sealed class Confirmations(bool dedupe = true)
{
    private readonly Dictionary<string, (int Status, string Body)> _answers = new(StringComparer.Ordinal);
    private readonly Dictionary<int, (string Status, int Confirmations)> _bookings = [];
    private int _receipt;

    public void Seed(int booking, string status) => _bookings[booking] = (status, 0);

    /// Every booking as the rows the scenario reads back.
    public IEnumerable<(int Id, string Status, int Confirmations)> Rows() => _bookings.Select(b => (b.Key, b.Value.Status, b.Value.Confirmations));

    public (int Status, string Body) Handle(string? idempotencyKey, string bodyJson)
    {
        if (dedupe && idempotencyKey is not null && _answers.TryGetValue(idempotencyKey, out var seen)) return seen;
        int booking;
        try { booking = JsonDocument.Parse(bodyJson).RootElement.GetProperty("booking").GetInt32(); }
        catch (Exception e) when (e is JsonException or KeyNotFoundException or InvalidOperationException) { return (400, "{\"error\":\"booking required\"}"); }
        if (!_bookings.TryGetValue(booking, out var current)) return (404, "{\"error\":\"unknown booking\"}");
        _bookings[booking] = ("Confirmed", current.Confirmations + 1);
        var answer = (200, $"{{\"booking\":{booking},\"receipt\":{++_receipt}}}");
        if (dedupe && idempotencyKey is not null) _answers[idempotencyKey] = answer;
        return answer;
    }
}
