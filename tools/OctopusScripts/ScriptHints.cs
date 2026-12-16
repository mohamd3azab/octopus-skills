using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace RevitProjectBrain.Scripts;

/// <summary>
/// What an agent probably meant when its script does not compile (docs/SPEED.md): the closest real names on that type, the
/// full name of a type whose namespace is missing, or the ways a method can be called. Read from the very assemblies the
/// script compiles against, so it never suggests what this Revit does not have. Runs only for a script with errors.
/// </summary>
internal static class ScriptHints
{
    /// <summary>One mistake often gives many errors; the first ones are enough to fix it.</summary>
    private const int MaxHints = 12;
    private const int Suggestions = 3;

    private static readonly SymbolDisplayFormat Signature = new(
        memberOptions: SymbolDisplayMemberOptions.IncludeParameters | SymbolDisplayMemberOptions.IncludeType | SymbolDisplayMemberOptions.IncludeContainingType,
        parameterOptions: SymbolDisplayParameterOptions.IncludeType | SymbolDisplayParameterOptions.IncludeName | SymbolDisplayParameterOptions.IncludeParamsRefOut | SymbolDisplayParameterOptions.IncludeDefaultValue,
        genericsOptions: SymbolDisplayGenericsOptions.IncludeTypeParameters,
        miscellaneousOptions: SymbolDisplayMiscellaneousOptions.UseSpecialTypes);

    /// <summary>The same diagnostics, with a hint after the message of those that have one.</summary>
    public static IReadOnlyList<ScriptDiagnostic> Add(IReadOnlyList<ScriptDiagnostic> diagnostics, IReadOnlyList<Diagnostic> compiled, SemanticModel model)
    {
        var told = 0; var types = new Lazy<ILookup<string, INamedTypeSymbol>>(() => Types(model.Compilation));
        return diagnostics.Select((shown, i) =>
        {
            if (shown.Severity != DiagnosticSeverity.Error || told >= MaxHints || For(compiled[i], model, types) is not { Length: > 0 } hint) return shown;
            told++; return shown with { Message = shown.Message.TrimEnd('.') + ". " + hint };
        }).ToArray();
    }

    private static string For(Diagnostic error, SemanticModel model, Lazy<ILookup<string, INamedTypeSymbol>> types)
    {
        if (error.Location.SourceTree != model.SyntaxTree) return "";
        var node = model.SyntaxTree.GetRoot().FindNode(error.Location.SourceSpan, getInnermostNodeForTie: true);
        var at = error.Location.SourceSpan.Start;
        var access = node.FirstAncestorOrSelf<MemberAccessExpressionSyntax>();
        if (access is not null && access.DescendantNodesAndSelf().OfType<MemberAccessExpressionSyntax>()
            .Any(member => ScriptScan.FamilyFactory(model, member)))
            return ScriptScan.Sentences["FamilyCreate"];
        if (node.FirstAncestorOrSelf<InvocationExpressionSyntax>() is { } call && ScriptScan.ImportDelete(model, call))
            return ScriptScan.Sentences["ImportDelete"];
        return error.Id switch
        {
            "CS1061" or "CS0117" => Member(node, model, at),
            "CS0103" => Name(node, model, at, types),
            "CS0246" or "CS0234" => node.DescendantNodesAndSelf().OfType<SimpleNameSyntax>().LastOrDefault() is { } type ? Type(type.Identifier.ValueText, types) : "",
            "CS1501" or "CS7036" or "CS1503" or "CS1729" or "CS1739" => Calls(node, model),
            _ => "",
        };
    }

    /// <summary>a.Wrong: the closest names on a's type; for a small type, everything it has.</summary>
    private static string Member(SyntaxNode node, SemanticModel model, int at)
    {
        var name = node.FirstAncestorOrSelf<SimpleNameSyntax>(); if (name is null) return "";
        var owner = name.Parent switch
        {
            MemberAccessExpressionSyntax access => access.Expression,
            MemberBindingExpressionSyntax binding => binding.FirstAncestorOrSelf<ConditionalAccessExpressionSyntax>()?.Expression,
            _ => null,
        };
        if (owner is null) return "";
        var isType = model.GetSymbolInfo(owner).Symbol is INamedTypeSymbol;
        if ((model.GetSymbolInfo(owner).Symbol as INamedTypeSymbol ?? model.GetTypeInfo(owner).Type) is not { TypeKind: not TypeKind.Error } type) return "";
        var members = Members(model, at, type).Where(m => m.IsStatic == isType || m is IMethodSymbol { MethodKind: MethodKind.ReducedExtension }).ToArray();
        var close = Close(name.Identifier.ValueText, members, m => m.Name);
        if (close.Length > 0) return "Did you mean " + string.Join(" or ", close.Select(Show)) + "?";
        var names = members.Where(m => m.ContainingType?.SpecialType != SpecialType.System_Object && m is not IMethodSymbol { MethodKind: MethodKind.ReducedExtension }).Select(m => m.Name).Distinct().Order(StringComparer.Ordinal).ToArray();
        if (names.Length is > 0 and <= 40) return $"{type.Name} has: {string.Join(", ", names)}.";
        // Most of what a person calls a property of a wall or a door is a parameter in Revit.
        return !isType && Bases(type).Any(b => b.ToDisplayString() == "Autodesk.Revit.DB.Element") ? $"{type.Name} has no such property; values shown in Revit's Properties are parameters: LookupParameter(\"name\"), or get_Parameter(BuiltInParameter.…) which works in every language of Revit." : "";
    }

    /// <summary>A name that is nothing here: on ctx, a variable written otherwise, or a type without its namespace.</summary>
    private static string Name(SyntaxNode node, SemanticModel model, int at, Lazy<ILookup<string, INamedTypeSymbol>> types)
    {
        if (node.FirstAncestorOrSelf<SimpleNameSyntax>()?.Identifier.ValueText is not { Length: > 0 } wanted) return "";
        if (model.LookupSymbols(at, name: "ctx").OfType<IParameterSymbol>().FirstOrDefault()?.Type is { } context
            && Members(model, at, context).FirstOrDefault(m => m.Name.Equals(wanted, StringComparison.OrdinalIgnoreCase)) is { } own) return $"It is on ctx: {Show(own)}; write ctx.{own.Name}.";
        var here = model.LookupSymbols(at).Where(s => s is ILocalSymbol or IParameterSymbol || s is IMethodSymbol { MethodKind: MethodKind.LocalFunction }).ToArray();
        if (here.FirstOrDefault(s => s.Name.Equals(wanted, StringComparison.OrdinalIgnoreCase)) is { } same) return $"Did you mean {same.Name}?";
        if (Type(wanted, types) is { Length: > 0 } full) return full;
        var close = Close(wanted, here, s => s.Name);
        return close.Length > 0 ? "Did you mean " + string.Join(" or ", close.Select(s => s.Name)) + "?" : "";
    }

    /// <summary>A type that exists with a namespace the script does not have (a body has no using lines), or a close Revit type.</summary>
    private static string Type(string wanted, Lazy<ILookup<string, INamedTypeSymbol>> types)
    {
        static int Order(INamedTypeSymbol t) => t.ToDisplayString() is var n && n.StartsWith("Autodesk.Revit", StringComparison.Ordinal) ? 0 : n.StartsWith("RevitProjectBrain", StringComparison.Ordinal) ? 1 : n.StartsWith("System", StringComparison.Ordinal) ? 2 : 3;
        var exact = types.Value[wanted].OrderBy(Order).ThenBy(t => t.ToDisplayString().Length).Take(Suggestions).Select(t => t.ToDisplayString()).ToArray();
        if (exact.Length > 0) return "Write it with its namespace: " + string.Join(" or ", exact) + ".";
        var close = Close(wanted, types.Value.Select(g => g.OrderBy(Order).First()).Where(t => Order(t) < 2), t => t.Name);
        return close.Length > 0 ? "Did you mean " + string.Join(" or ", close.Select(t => t.ToDisplayString())) + "?" : "";
    }

    /// <summary>The method exists but not with these arguments: the ways to call it.</summary>
    private static string Calls(SyntaxNode node, SemanticModel model)
    {
        SyntaxNode? call = (node.FirstAncestorOrSelf<ArgumentSyntax>()?.Parent?.Parent) ?? node.AncestorsAndSelf().FirstOrDefault(n => n is InvocationExpressionSyntax or BaseObjectCreationExpressionSyntax);
        IEnumerable<ISymbol> ways = call switch
        {
            InvocationExpressionSyntax invoked => model.GetMemberGroup(invoked.Expression),
            BaseObjectCreationExpressionSyntax made => (model.GetTypeInfo(made).Type as INamedTypeSymbol)?.InstanceConstructors.Where(c => c.DeclaredAccessibility == Accessibility.Public) ?? [],
            _ => [],
        };
        var all = ways.Select(Show).Distinct().ToArray();
        return all.Length == 0 ? "" : "It is called as: " + string.Join("; ", all.Take(6)) + (all.Length > 6 ? $"; and {all.Length - 6} more" : "") + ".";
    }

    private static IEnumerable<ITypeSymbol> Bases(ITypeSymbol type) { for (ITypeSymbol? t = type; t is not null; t = t.BaseType) yield return t; }

    private static string Show(ISymbol symbol) => symbol.ToDisplayString(Signature);

    private static IEnumerable<ISymbol> Members(SemanticModel model, int at, ITypeSymbol type) =>
        model.LookupSymbols(at, type, includeReducedExtensionMethods: true).Where(m => m is IPropertySymbol { IsIndexer: false } or IFieldSymbol or IMethodSymbol { MethodKind: MethodKind.Ordinary or MethodKind.ReducedExtension });

    private static ILookup<string, INamedTypeSymbol> Types(Compilation compilation)
    {
        var found = new List<INamedTypeSymbol>(20000);
        void Walk(INamespaceSymbol space)
        {
            foreach (var type in space.GetTypeMembers()) if (type.DeclaredAccessibility == Accessibility.Public) found.Add(type);
            foreach (var inner in space.GetNamespaceMembers()) Walk(inner);
        }
        Walk(compilation.GlobalNamespace);
        return found.ToLookup(t => t.Name, StringComparer.Ordinal);
    }

    /// <summary>The closest few by name: the same letters in another case, one inside the other, small typing mistakes, shared words.</summary>
    internal static T[] Close<T>(string wanted, IEnumerable<T> all, Func<T, string> name) =>
        all.GroupBy(name, StringComparer.Ordinal).Select(g => (Item: g.First(), Score: Distance(wanted, g.Key))).Where(c => c.Score < 100)
            .OrderBy(c => c.Score).ThenBy(c => name(c.Item).Length).ThenBy(c => name(c.Item), StringComparer.Ordinal).Take(Suggestions).Select(c => c.Item).ToArray();

    internal static int Distance(string wanted, string name)
    {
        string a = wanted.ToLowerInvariant(), b = name.ToLowerInvariant();
        if (a == b) return 0;
        var edits = Edits(a, b); if (edits <= Math.Max(1, Math.Min(a.Length, b.Length) / 4)) return edits;
        if (Math.Min(a.Length, b.Length) >= 3 && (a.StartsWith(b, StringComparison.Ordinal) || b.StartsWith(a, StringComparison.Ordinal))) return 5 + Math.Abs(a.Length - b.Length);
        if (Math.Min(a.Length, b.Length) >= 4 && (b.Contains(a, StringComparison.Ordinal) || a.Contains(b, StringComparison.Ordinal))) return 10 + Math.Abs(a.Length - b.Length);
        var mine = Words(wanted); var theirs = Words(name); var shared = mine.Intersect(theirs).Count(w => w.Length > 2 && w is not ("get" or "set"));
        return shared == 0 || shared * 2 < Math.Max(mine.Count, theirs.Count) ? 100 : 50 - 10 * Math.Min(shared, 3) + Math.Abs(mine.Count - theirs.Count);
    }

    /// <summary>GetParameterValues → get, parameter, value.</summary>
    private static HashSet<string> Words(string name) => System.Text.RegularExpressions.Regex.Matches(name, "[A-Z]+(?![a-z])|[A-Z]?[a-z]+").Select(m => m.Value.ToLowerInvariant()).Select(w => w.Length > 3 ? w.TrimEnd('s') : w).ToHashSet(StringComparer.Ordinal);

    private static int Edits(string a, string b)
    {
        if (Math.Abs(a.Length - b.Length) > 4) return 100;
        var row = Enumerable.Range(0, b.Length + 1).ToArray();
        for (var i = 1; i <= a.Length; i++)
        {
            var corner = row[0]; row[0] = i;
            for (var j = 1; j <= b.Length; j++) (corner, row[j]) = (row[j], Math.Min(Math.Min(row[j], row[j - 1]) + 1, corner + (a[i - 1] == b[j - 1] ? 0 : 1)));
        }
        return row[b.Length];
    }
}
