using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Text;

namespace RevitProjectBrain.Scripts;

/// <summary>
/// A saved skill or tool keeps its C# and is compiled in the Revit it runs in, so code written in one Revit year meets
/// another year's API and .NET (docs/REVIT_VERSIONS.md, "Skills and tools in another Revit"). Two changes break working
/// code. Element ids: Revit 2023 has only <c>IntegerValue</c> and <c>new ElementId(int)</c>; 2024 and 2025 have both;
/// 2026 and later only <c>Value</c> and <c>new ElementId(long)</c>. And .NET: Revit 2023 and 2024 run .NET Framework 4.8,
/// which lacks .NET 8 static members such as <c>Math.Clamp</c> or <c>string.Join(',', ...)</c>; their copies are in
/// <c>RevitProjectBrain.Compat.ScriptStatics</c> in those years' Octopus.dll. When code fails to compile on these, this
/// rewrites them to what this Revit has and says so. Code that compiles is never touched, and the rewrite is driven by
/// the compiler's own reading of the code (a Revit ElementId, a System type), never by text search.
/// </summary>
internal static class ScriptPortability
{
    private const string ElementId = "Autodesk.Revit.DB.ElementId";
    private const string Statics = "RevitProjectBrain.Compat.ScriptStatics";

    /// <summary>The body rewritten for this Revit and one line per kind of change, or null when nothing here applies.</summary>
    public static (string Body, IReadOnlyList<string> Changes)? Adapt(SemanticModel model, TextSpan body, IEnumerable<Diagnostic> errors)
    {
        var id = model.Compilation.GetTypeByMetadataName(ElementId);
        bool Has(string property) => id!.GetMembers(property).OfType<IPropertySymbol>().Any(p => p.DeclaredAccessibility == Accessibility.Public);
        var takesLong = id?.InstanceConstructors.Any(c => c.DeclaredAccessibility == Accessibility.Public && c.Parameters is [{ Type.SpecialType: SpecialType.System_Int64 }]) == true;
        var takesInt = id?.InstanceConstructors.Any(c => c.DeclaredAccessibility == Accessibility.Public && c.Parameters is [{ Type.SpecialType: SpecialType.System_Int32 }]) == true;
        // The .NET 8 copies exist only in the Octopus.dll of Revit 2023 and 2024.
        bool HasCopy(string type, string member) => model.Compilation.GetTypeByMetadataName(Statics + "+" + type) is { } copy
            && copy.GetMembers(member).Any(m => m.DeclaredAccessibility == Accessibility.Public);
        var root = model.SyntaxTree.GetRoot();
        var edits = new List<(TextChange Edit, string Why)>();
        bool IsId(ExpressionSyntax receiver) => id is not null && SymbolEqualityComparer.Default.Equals(model.GetTypeInfo(receiver).Type, id);

        foreach (var error in errors)
        {
            if (error.Severity != DiagnosticSeverity.Error || error.Location.SourceTree != model.SyntaxTree || !body.Contains(error.Location.SourceSpan)) continue;
            var node = root.FindNode(error.Location.SourceSpan, getInnermostNodeForTie: true);
            // id.IntegerValue in Revit 2026 and later, id.Value in Revit 2023: the error is on the member name.
            if (error.Id == "CS1061" && node.FirstAncestorOrSelf<MemberAccessExpressionSyntax>() is { } access && access.Name.Span.Contains(error.Location.SourceSpan)
                && access.Name is IdentifierNameSyntax { Identifier.ValueText: var name } && IsId(access.Expression))
            {
                var receiver = access.Expression.WithoutTrivia().ToString();
                if (name == "IntegerValue" && Has("Value"))
                {
                    edits.Add((new(access.Span, $"((int)({receiver}).Value)"),
                        "ElementId.IntegerValue is read as (int)ElementId.Value: this Revit has no IntegerValue (removed in Revit 2026)."));
                }
                else if (name == "Value" && Has("IntegerValue"))
                {
                    edits.Add((new(access.Span, $"((long)({receiver}).IntegerValue)"),
                        "ElementId.Value is read as ElementId.IntegerValue: Revit 2023 has no ElementId.Value (it came in 2024)."));
                }
                continue;
            }
            // new ElementId(aLong) in Revit 2023, which takes only an int: the id is passed as an int.
            if (error.Id == "CS1503" && !takesLong && takesInt && node.FirstAncestorOrSelf<ObjectCreationExpressionSyntax>() is { ArgumentList.Arguments: [var argument] } creation
                && SymbolEqualityComparer.Default.Equals(model.GetTypeInfo(creation).Type, id) && argument.Span.Contains(error.Location.SourceSpan)
                && model.GetTypeInfo(argument.Expression).Type?.SpecialType == SpecialType.System_Int64)
            {
                edits.Add((new(argument.Expression.Span, $"(int)({argument.Expression.WithoutTrivia()})"),
                    "new ElementId(long) is made with an int: Revit 2023 ids are 32-bit."));
                continue;
            }
            // A .NET 8 static member in Revit 2023 or 2024: Math.Clamp (missing), string.Join(',', ...) (no char overload),
            // HashCode.Combine (no such type). The type is pointed at Octopus's copy of the same name.
            var call = error.Id is "CS0117" or "CS0103" ? node.FirstAncestorOrSelf<MemberAccessExpressionSyntax>()
                : error.Id is "CS1503" or "CS1501" ? (node.FirstAncestorOrSelf<InvocationExpressionSyntax>()?.Expression as MemberAccessExpressionSyntax) : null;
            // The member's own error is inside the call; a wrong argument (string.Join's char) is in the argument list after it.
            if (call is { Name: IdentifierNameSyntax { Identifier.ValueText: var member } } && (error.Id is "CS1503" or "CS1501" || call.Span.Contains(error.Location.SourceSpan)))
            {
                // A name .NET Framework does not have at all (HashCode) binds to an error type: no symbol.
                var symbol = model.GetSymbolInfo(call.Expression).Symbol as INamedTypeSymbol ?? model.GetTypeInfo(call.Expression).Type as INamedTypeSymbol;
                if (symbol is IErrorTypeSymbol) symbol = null;
                var type = symbol is not null ? (symbol.ContainingNamespace.ToDisplayString() is "System" or "System.IO" ? symbol.MetadataName : null)
                    : error.Id == "CS0103" && call.Expression is IdentifierNameSyntax { Identifier.ValueText: var missing } && call.Expression.Span == error.Location.SourceSpan ? missing
                    : null;
                if (type is not null && HasCopy(type, member))
                    edits.Add((new(call.Expression.Span, "global::" + Statics + "." + type),
                        $".NET 8's {type}.{member} is used through Octopus's copy: Revit 2023 and 2024 run .NET Framework 4.8."));
            }
        }
        // One edit per place (an error can be reported twice). Where one id is read inside another (new ElementId(id.Value)
        // .Value), the inner one is fixed now and the outer one in the next round, when the compiler sees the fixed code.
        var distinct = edits.GroupBy(e => e.Edit.Span).Select(g => g.First()).ToArray();
        var applied = distinct.Where(e => !distinct.Any(o => o.Edit.Span != e.Edit.Span && e.Edit.Span.Contains(o.Edit.Span))).OrderBy(e => e.Edit.Span.Start).ToArray();
        if (applied.Length == 0) return null;
        var changed = model.SyntaxTree.GetText().WithChanges(applied.Select(e => e.Edit));
        var shift = applied.Sum(e => e.Edit.NewText!.Length - e.Edit.Span.Length);
        return (changed.ToString(new TextSpan(body.Start, body.Length + shift)), applied.Select(e => e.Why).Distinct().OrderBy(w => w, StringComparer.Ordinal).ToArray());
    }
}
