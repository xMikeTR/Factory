namespace Factory.Integration.Tests.Support;

/// Shapes of `az repos policy list` and `az repos pr policy list` output (as documented; checked against real ADO at work).
public static class AzdoFixtures
{
    public const string RequiredReviewers = "fd2167ab-b0be-447a-8ec8-39368250530e";
    public const string MinimumReviewers = "fa4e907d-c16b-4a4c-9dfa-4906e5d171dd";

    public static string Policies(bool reset, bool blocking = true) =>
        "[{\"isEnabled\": true, \"isBlocking\": " + (blocking ? "true" : "false") + ", \"type\": {\"id\": \"" + MinimumReviewers
        + "\", \"displayName\": \"Minimum number of reviewers\"}, \"settings\": {\"minimumApproverCount\": 1, \"resetOnSourcePush\": " + (reset ? "true" : "false") + "}}]";

    /// One evaluation of a policy of `typeId` with `status`.
    public static string Evaluation(string typeId, string status, string name = "Minimum number of reviewers", bool blocking = true) =>
        "{\"status\": \"" + status + "\", \"configuration\": {\"isEnabled\": true, \"isBlocking\": " + (blocking ? "true" : "false")
        + ", \"type\": {\"id\": \"" + typeId + "\", \"displayName\": \"" + name + "\"}}}";

    public static string Evaluations(params string[] items) => "[" + string.Join(",", items) + "]";
}
