using Factory.Core;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.FSharp.Collections;

namespace Factory.S2.Quality;

/// The C# depth adapter: syntax only, like CSharpMetrics. Counts the public surface, the body lines (non-blank,
/// non-comment) and the pass-through methods: a method whose whole body is one call (an expression body, a single
/// statement, or a `return` of it) whose arguments are exactly its own parameters, possibly reordered.
public static class CSharpDepth
{
    public static DepthMetrics Measure(string file, string source)
    {
        var root = CSharpSyntaxTree.ParseText(source).GetRoot();
        var methods = root.DescendantNodes().OfType<BaseMethodDeclarationSyntax>().Where(m => m.Body is not null || m.ExpressionBody is not null).ToList();
        var bodyLines = BodyLines(root);
        var passes = methods.OfType<MethodDeclarationSyntax>().Where(IsPassThrough)
            .Select(m => new PassThrough(m.Identifier.Text, m.GetLocation().GetLineSpan().StartLinePosition.Line + 1));
        return new DepthMetrics(file, root.DescendantNodes().Sum(PublicMembers) + root.DescendantNodes().OfType<TypeDeclarationSyntax>().Count(HasPublicPrimaryConstructor) + root.DescendantNodes().OfType<RecordDeclarationSyntax>().Sum(RecordProperties),
            root.DescendantNodes().Where(IsContractMember).Sum(PublicMembers) + root.DescendantNodes().OfType<RecordDeclarationSyntax>().Sum(RecordProperties), bodyLines.All, bodyLines.Contract, methods.OfType<MethodDeclarationSyntax>().Count(), ListModule.OfSeq(passes));
    }

    /// Members declared directly in an interface or a record (including a record struct): contracts and data shapes.
    private static bool IsContractMember(SyntaxNode n) => n.Parent is InterfaceDeclarationSyntax or RecordDeclarationSyntax;

    /// `public class Service(IDependency d)`: one public constructor. A record's positional parameters are properties instead (RecordProperties).
    private static bool HasPublicPrimaryConstructor(TypeDeclarationSyntax t) =>
        t is ClassDeclarationSyntax or StructDeclarationSyntax && t.ParameterList is not null && t.Modifiers.Any(SyntaxKind.PublicKeyword);

    /// A positional record's parameters are public properties; one the record also declares explicitly is already counted as that property.
    private static int RecordProperties(RecordDeclarationSyntax r) => r.ParameterList is null ? 0
        : r.ParameterList.Parameters.Count(p => !r.Members.OfType<PropertyDeclarationSyntax>().Any(x => x.Identifier.Text == p.Identifier.Text));

    /// Public members a node declares: one per declarator for `public int A, B;` and event fields, one for any other member.
    /// A member of an interface is public when it carries no accessibility modifier at all.
    private static int PublicMembers(SyntaxNode n)
    {
        if (n is not (MethodDeclarationSyntax or PropertyDeclarationSyntax or IndexerDeclarationSyntax or ConstructorDeclarationSyntax
            or EventDeclarationSyntax or EventFieldDeclarationSyntax or FieldDeclarationSyntax or OperatorDeclarationSyntax
            or ConversionOperatorDeclarationSyntax)) return 0;
        var m = (MemberDeclarationSyntax)n;
        var implicitlyPublic = n.Parent is InterfaceDeclarationSyntax && !m.Modifiers.Any(k =>
            k.IsKind(SyntaxKind.PrivateKeyword) || k.IsKind(SyntaxKind.InternalKeyword) || k.IsKind(SyntaxKind.ProtectedKeyword) || k.IsKind(SyntaxKind.PublicKeyword));
        if (!m.Modifiers.Any(SyntaxKind.PublicKeyword) && !implicitlyPublic) return 0;
        return n switch
        {
            FieldDeclarationSyntax f => f.Declaration.Variables.Count,
            EventFieldDeclarationSyntax e => e.Declaration.Variables.Count,
            _ => 1,
        };
    }

    /// Lines holding at least one token that is not part of a using directive (comments are trivia, so they never count).
    /// `Contract` = the ones held only by interface and record declarations (a line shared with other code is not contract).
    private static (int All, int Contract) BodyLines(SyntaxNode root)
    {
        var code = new HashSet<int>();
        var contract = new HashSet<int>();
        foreach (var t in root.DescendantTokens().Where(t => !t.IsKind(SyntaxKind.EndOfFileToken) && t.FullSpan.Length > 0 && t.Span.Length > 0 && t.Parent?.AncestorsAndSelf().OfType<UsingDirectiveSyntax>().Any() != true))
        {
            var span = t.GetLocation().GetLineSpan();
            // the nearest enclosing type decides: a class nested in a record is code (its members count on the surface side too)
            var into = t.Parent?.AncestorsAndSelf().FirstOrDefault(a => a is TypeDeclarationSyntax) is InterfaceDeclarationSyntax or RecordDeclarationSyntax ? contract : code;
            for (var l = span.StartLinePosition.Line; l <= span.EndLinePosition.Line; l++) into.Add(l);
        }
        contract.ExceptWith(code);
        return (code.Count + contract.Count, contract.Count);
    }

    private static bool IsPassThrough(MethodDeclarationSyntax m)
    {
        var names = m.ParameterList.Parameters.Select(p => p.Identifier.ValueText).OrderBy(x => x, StringComparer.Ordinal).ToList();
        if (names.Count == 0) return false; // a call with no arguments forwards nothing
        var expr = m.ExpressionBody?.Expression ?? SingleExpression(m.Body);
        expr = Unwrap(expr);
        while (expr is AwaitExpressionSyntax a) expr = Unwrap(a.Expression);
        // `nameof(x)` parses as a call but is a compile-time constant, not a forward; `@nameof(x)` (Text keeps the @) is a real method call (typeof, sizeof and default are not calls at all)
        if (expr is not InvocationExpressionSyntax call || call.Expression is IdentifierNameSyntax { Identifier.Text: "nameof" } || !SimpleTarget(call.Expression)) return false;
        var args = new List<string>();
        foreach (var arg in call.ArgumentList.Arguments)
        {
            if (Unwrap(arg.Expression) is not IdentifierNameSyntax id) return false; // a literal, a member access or a computed value adds logic
            args.Add(id.Identifier.ValueText);
        }
        return args.OrderBy(x => x, StringComparer.Ordinal).SequenceEqual(names);
    }

    private static ExpressionSyntax? Unwrap(ExpressionSyntax? e)
    {
        while (e is ParenthesizedExpressionSyntax p) e = p.Expression;
        return e;
    }

    /// A bare name, or a chain of names and member accesses (`_field.M`, `Type.M`, `this.M`): no invocation, indexer, conditional or other expression.
    private static bool SimpleTarget(ExpressionSyntax e) => e switch
    {
        SimpleNameSyntax => true,
        ThisExpressionSyntax or BaseExpressionSyntax => true,
        MemberAccessExpressionSyntax { RawKind: (int)SyntaxKind.SimpleMemberAccessExpression } m => SimpleTarget(m.Expression) && m.Name is SimpleNameSyntax,
        _ => false,
    };

    /// The expression of a body that is exactly one statement: `Call(...);` or `return Call(...);`.
    private static ExpressionSyntax? SingleExpression(BlockSyntax? body) => body?.Statements is [var only]
        ? only switch { ExpressionStatementSyntax e => e.Expression, ReturnStatementSyntax r => r.Expression, _ => null }
        : null;
}
