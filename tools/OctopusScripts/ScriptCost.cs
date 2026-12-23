using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Text;

namespace RevitProjectBrain.Scripts;

/// <summary>
/// A line of a script that is known to hold Revit for a long time on a large model, and the faster way. WritesOneByOne
/// matters only in a workshared model (ScriptCostGate). <paramref name="Target"/>, for WholeCategory, is what the
/// collector reads, so the gate can count it in the open model: parts joined by ';', "category:OST_Walls",
/// "class:Autodesk.Revit.DB.Wall", and "types" when it reads element types; null when the code does not say it plainly.
/// </summary>
public sealed record ScriptCost(string Kind, string Text, int Line, string? Target = null);

/// <summary>
/// Finds the ways of writing a script that are known to freeze Revit on a large model (docs/SPEED.md, "Large models"),
/// before Revit is asked. Owner, 2026-12-06: Octopus is the fastest environment there is; a step inside Revit cannot be
/// stopped once it started, so the only cure is to not start it. It refuses nothing itself: the runner decides from the
/// model's size (ScriptCostGate), and the agent gets the faster way. Read by Roslyn in the same pass as the policy:
/// milliseconds, outside Revit's thread.
/// </summary>
public static class ScriptCostCheck
{
    public static readonly IReadOnlyDictionary<string, string> Ways = new Dictionary<string, string>
    {
        ["ViewByView"] = "a FilteredElementCollector on a view, repeated for many views. Revit computes every view it is asked about (the status bar shows them loading one after another), " +
            "which takes minutes on a large model and cannot be stopped. For the views on a sheet use ctx.SheetViews() (or sheet.GetAllViewports() and each Viewport's ViewId) and read only those; " +
            "for view-specific elements in many views use one collector over the document (OfCategory or OfClass) and group by OwnerViewId; for saved rooms and contents use ctx.Brain. " +
            "Which views are on which sheets, each view's level, template and the rooms it shows: the model_map tool answers it without a script.",
        ["RegenerateInLoop"] = "Regenerate (or RefreshActiveView) inside a loop. Each call recomputes the whole model, which takes minutes on a large one. " +
            "Revit regenerates by itself when the script ends: call it at most once, after the loop, and only when a later line reads geometry that changed.",
        ["WholeModel"] = "a FilteredElementCollector over the whole model without OfClass or OfCategory, so Revit reads every element before your conditions run. " +
            "Put OfCategory or OfClass first (fast filters), or ask query_elements or ctx.Brain.",
        // Owner, 2026-12-06: an agent's script read every element of a category to answer about a few, and Revit hung
        // while it loaded them. Octopus cannot tell from the code whether the person asked about all of them; the agent can.
        ["WholeCategory"] = "every element of a category (or class) read one by one: Revit opens each of them before your conditions run, also when the question is about a few. " +
            "If the person asked about some of them (a room, a view, a level, the selection, a value), collect only those before reading: " +
            "new FilteredElementCollector(doc, viewId) for one view; WherePasses(new ElementLevelFilter(levelId)) for one level; WherePasses(new BoundingBoxIntersectsFilter(new Outline(min, max))) for one place, such as a room's box; " +
            "WherePasses(new ElementParameterFilter(ParameterFilterRuleFactory.CreateEqualsRule(...))) for a value; ctx.UiDoc.Selection.GetElementIds() for the selection; " +
            "ctx.Brain for saved rooms and their contents; GetElementCount() to count. If the person asked about all of them, send the same code again.",
        ["WritesOneByOne"] = "Parameter.Set inside a loop without borrowing first. In a workshared model Revit borrows each changed element from central in its own request " +
            "(on the cloud, a trip over the internet each), and an element a colleague holds fails the whole run at the end, after all that waiting. " +
            "Borrow them all first in one request (Revit's own advice): var b = ctx.Borrow(ids); leave out b.HeldByOthers; and set a value only where it differs from the current one.",
    };

    public static IReadOnlyList<ScriptCost> Find(SemanticModel model, TextSpan body)
    {
        var root = model.SyntaxTree.GetRoot();
        // By kind, and for WholeCategory by kind and what it reads, so walls and doors are both named.
        var first = new Dictionary<string, (string Kind, int Position, string? Target)>();
        var borrows = false;
        var writeAt = -1;
        foreach (var node in root.DescendantNodes(n => n.FullSpan.IntersectsWith(body)))
        {
            if (!body.Contains(node.Span)) continue;
            // Borrowing in one request first (ctx.Borrow or Revit's own CheckoutElements) makes writes in a loop fine.
            if (node is InvocationExpressionSyntax { Expression: MemberAccessExpressionSyntax { Name.Identifier.ValueText: "Borrow" or "CheckoutElements" } }) borrows = true;
            if (node is BaseObjectCreationExpressionSyntax creation &&
                model.GetSymbolInfo(creation).Symbol is IMethodSymbol { MethodKind: MethodKind.Constructor } constructor &&
                constructor.ContainingType.ToDisplayString() == "Autodesk.Revit.DB.FilteredElementCollector")
            {
                // A collector over a new family or a file the script opened reads a small document, not the project.
                if (creation.ArgumentList?.Arguments.FirstOrDefault()?.Expression is { } document && OffProject(model, document, creation))
                    continue;
                // (Document, ElementId viewId) and (Document, ElementId viewId, ElementId linkId) read what a view shows.
                if (constructor.Parameters.Any(p => p.Type.Name == "ElementId" && p.Name.Contains("view", StringComparison.OrdinalIgnoreCase)))
                {
                    if (Repeated(creation)) Add("ViewByView", creation.SpanStart);
                }
                else if (constructor.Parameters.Length == 1 && Read(model, root, body, creation) is { Reads: true, Narrowed: false } use)
                {
                    if (use.Targets.Count == 0) Add("WholeModel", creation.SpanStart);
                    else Add("WholeCategory", creation.SpanStart, use.Target);
                }
            }
            else if (node is InvocationExpressionSyntax call && model.GetSymbolInfo(call).Symbol is IMethodSymbol method &&
                     (method.ContainingType.ToDisplayString() == "Autodesk.Revit.DB.Document" && method.Name == "Regenerate" ||
                      method.ContainingType.ToDisplayString() == "Autodesk.Revit.UI.UIDocument" && method.Name == "RefreshActiveView") &&
                     Repeated(call) && !OffProject(model, Receiver(call), call))
                Add("RegenerateInLoop", call.SpanStart);
            else if (writeAt < 0 && node is InvocationExpressionSyntax write && model.GetSymbolInfo(write).Symbol is IMethodSymbol set &&
                     set.Name == "Set" && set.ContainingType.ToDisplayString() == "Autodesk.Revit.DB.Parameter" && Repeated(write) &&
                     !OffProject(model, Receiver(write), write))
                writeAt = write.SpanStart;
        }
        if (writeAt >= 0 && !borrows) Add("WritesOneByOne", writeAt);
        return first.Values.OrderBy(f => f.Position)
            .Select(f => new ScriptCost(f.Kind, Ways[f.Kind], ScriptCompiler.BodyPosition(model.SyntaxTree, body, f.Position).Line, f.Target)).ToArray();

        void Add(string kind, int position, string? target = null)
        {
            var key = kind == "WholeCategory" ? kind + "|" + (target ?? "?") : kind;
            if (!first.ContainsKey(key)) first[key] = (kind, position, target);
        }
    }

    /// <summary>
    /// True when the node runs again and again: in a loop's body or condition, or in a lambda (Select, ForEach, Where...).
    /// The callback of NewFamily, NewFamilyFile or EditFamily runs once.
    /// </summary>
    private static bool Repeated(SyntaxNode node)
    {
        for (var child = node; child.Parent is { } parent; child = parent)
        {
            switch (parent)
            {
                case AnonymousFunctionExpressionSyntax lambda when !BuildsFamily(lambda):
                    return true;
                case ForEachStatementSyntax each when each.Statement == child:
                case ForEachVariableStatementSyntax pair when pair.Statement == child:
                case ForStatementSyntax loop when loop.Statement == child || loop.Condition == child || loop.Incrementors.Contains(child):
                case WhileStatementSyntax:
                case DoStatementSyntax:
                    return true;
                case MemberDeclarationSyntax:
                    return false;
            }
        }
        return false;
    }

    // Calls that give a document other than the open project: a file the script opened, a new family, a family opened to edit.
    private static readonly HashSet<string> OtherDocuments = new(StringComparer.Ordinal)
        { "OpenModel", "Scratch", "OpenDocumentFile", "NewFamilyDocument", "NewProjectDocument", "EditFamily" };
    // ScriptContext methods whose callback builds a family in its own small document (FamilyBuild).
    private static readonly HashSet<string> FamilyBuilders = new(StringComparer.Ordinal) { "NewFamily", "NewFamilyFile", "EditFamily" };

    /// <summary>
    /// True when the line works on a document other than the open project, so its cost is that of a small document: the
    /// Doc of a family being built (f.Doc), a file the script opened (ctx.OpenModel), or any line inside a NewFamily,
    /// NewFamilyFile or EditFamily callback that does not name the project itself. When the code does not show it, the
    /// line counts as the project's, as before. <paramref name="on"/> is what the call works on (the collector's document,
    /// Regenerate's receiver, the parameter being set).
    /// </summary>
    private static bool OffProject(SemanticModel model, ExpressionSyntax? on, SyntaxNode at)
    {
        var document = on is null ? null : DocumentOf(model, on, 0);
        if (document is not null && Other(model, document, 0)) return true;
        return InFamilyBuild(model, at) && !(document is not null && Project(model, document));
    }

    /// <summary>The document an expression comes from: the first Document in it, following locals and foreach variables back to where they were set.</summary>
    private static ExpressionSyntax? DocumentOf(SemanticModel model, ExpressionSyntax expression, int depth)
    {
        if (depth > 4) return null;
        foreach (var node in expression.DescendantNodesAndSelf().OfType<ExpressionSyntax>())
        {
            if (model.GetTypeInfo(node).Type is { Name: "Document" } type && type.ContainingNamespace?.ToDisplayString() == "Autodesk.Revit.DB")
                return node;
            if (node is IdentifierNameSyntax name && Source(model, name) is { } source && DocumentOf(model, source, depth + 1) is { } found)
                return found;
        }
        return null;
    }

    /// <summary>True when a document expression is plainly not the project: f.Doc of a FamilyBuild, or a call that opens or makes another document.</summary>
    private static bool Other(SemanticModel model, ExpressionSyntax document, int depth)
    {
        if (depth > 4) return false;
        var bare = Bare(document);
        if (bare is MemberAccessExpressionSyntax { Name.Identifier.ValueText: "Doc" or "Document" } member &&
            model.GetTypeInfo(member.Expression).Type?.Name == "FamilyBuild")
            return true;
        if (bare is InvocationExpressionSyntax call && model.GetSymbolInfo(call).Symbol is IMethodSymbol method && OtherDocuments.Contains(method.Name))
            return true;
        if (bare is not IdentifierNameSyntax name)
            return false;
        if (model.GetSymbolInfo(name).Symbol is IParameterSymbol parameter &&
            parameter.DeclaringSyntaxReferences.FirstOrDefault()?.GetSyntax().FirstAncestorOrSelf<AnonymousFunctionExpressionSyntax>()
                is { Parent: ArgumentSyntax { Parent: ArgumentListSyntax { Parent: InvocationExpressionSyntax trial } } } &&
            model.GetSymbolInfo(trial).Symbol is IMethodSymbol { Name: "Scratch", ContainingType.Name: "ScriptContext" })
            return true;
        return Source(model, name) is { } source && Other(model, source, depth + 1);
    }

    /// <summary>True when a document expression names the project: ctx.Doc, uiDoc.Document and the like, not a FamilyBuild's Doc.</summary>
    private static bool Project(SemanticModel model, ExpressionSyntax document) =>
        Bare(document) is MemberAccessExpressionSyntax { Name.Identifier.ValueText: "Doc" or "Document" } member &&
        model.GetTypeInfo(member.Expression).Type?.Name != "FamilyBuild";

    /// <summary>True when the node is inside a callback that builds a family: a lambda given to NewFamily, NewFamilyFile or EditFamily, or one that takes a FamilyBuild.</summary>
    internal static bool InFamilyBuild(SemanticModel model, SyntaxNode node)
    {
        foreach (var lambda in node.Ancestors().OfType<AnonymousFunctionExpressionSyntax>())
        {
            if (model.GetSymbolInfo(lambda).Symbol is IMethodSymbol { Parameters: var parameters } && parameters.Any(p => p.Type.Name == "FamilyBuild"))
                return true;
            if (BuildsFamily(lambda))
                return true;
        }
        return false;
    }

    /// <summary>True when the lambda is the callback given to ctx.NewFamily, NewFamilyFile or EditFamily.</summary>
    private static bool BuildsFamily(AnonymousFunctionExpressionSyntax lambda) =>
        lambda.Parent is ArgumentSyntax { Parent: ArgumentListSyntax { Parent: InvocationExpressionSyntax { Expression: MemberAccessExpressionSyntax member } } } &&
        FamilyBuilders.Contains(member.Name.Identifier.ValueText);

    /// <summary>Where a local was set: its initializer, or the collection of the foreach that declares it.</summary>
    private static ExpressionSyntax? Source(SemanticModel model, IdentifierNameSyntax name)
    {
        if (model.GetSymbolInfo(name).Symbol is not ILocalSymbol local) return null;
        return local.DeclaringSyntaxReferences.FirstOrDefault()?.GetSyntax() switch
        {
            VariableDeclaratorSyntax { Initializer.Value: var value } => value,
            ForEachStatementSyntax each => each.Expression,
            _ => null,
        };
    }

    private static ExpressionSyntax Bare(ExpressionSyntax expression)
    {
        while (true)
        {
            switch (expression)
            {
                case ParenthesizedExpressionSyntax parenthesized:
                    expression = parenthesized.Expression;
                    break;
                case CastExpressionSyntax cast:
                    expression = cast.Expression;
                    break;
                case PostfixUnaryExpressionSyntax { RawKind: (int)SyntaxKind.SuppressNullableWarningExpression } suppressed:
                    expression = suppressed.Operand;
                    break;
                default:
                    return expression;
            }
        }
    }

    private static ExpressionSyntax? Receiver(InvocationExpressionSyntax call) => call.Expression is MemberAccessExpressionSyntax member ? member.Expression : null;

    /// <summary>What a collector over the document does: what it is narrowed to, whether a filter takes it to a few, and whether its elements are read.</summary>
    private sealed class CollectorUse
    {
        public readonly List<string> Targets = new();
        public bool Unknown, Types, Narrowed, Reads;
        public string? Target => Unknown || Targets.Count == 0 ? null : string.Join(";", Targets.Distinct().Concat(Types ? new[] { "types" } : Array.Empty<string>()));
    }

    // Filters that keep a collector as wide as its category or class.
    private static readonly HashSet<string> Wide = new(StringComparer.Ordinal) { "WhereElementIsNotElementType", "WhereElementIsViewIndependent", "WhereElementIsCurveDriven", "Excluding" };
    // Filters that may take it to a few elements: a view, a level, a place, a value, a design option, another set.
    private static readonly HashSet<string> Narrowing = new(StringComparer.Ordinal) { "OwnedByView", "WherePasses", "ContainedInDesignOption", "IntersectWith", "UnionWith" };
    // Answers that do not open every element: counts, the first one, ids only.
    private static readonly HashSet<string> Cheap = new(StringComparer.Ordinal) { "GetElementCount", "FirstElement", "FirstElementId", "ToElementIds", "GetElementIdIterator" };
    // The same from LINQ when called without a condition.
    private static readonly HashSet<string> CheapWithoutCondition = new(StringComparer.Ordinal) { "Any", "Count", "LongCount", "First", "FirstOrDefault" };

    /// <summary>
    /// Follows a collector over the document: along its chain of calls, and when it is kept in a local variable, along each
    /// use of that variable (filters often come on later lines).
    /// </summary>
    private static CollectorUse Read(SemanticModel model, SyntaxNode root, TextSpan body, SyntaxNode creation)
    {
        var use = new CollectorUse();
        var end = Follow(model, creation, use);
        if (use.Reads || use.Narrowed || end.Parent is not EqualsValueClauseSyntax { Parent: VariableDeclaratorSyntax declarator } ||
            model.GetDeclaredSymbol(declarator) is not ILocalSymbol local) return use;
        foreach (var name in root.DescendantNodes(n => n.FullSpan.IntersectsWith(body)).OfType<IdentifierNameSyntax>())
            if (body.Contains(name.Span) && name.Identifier.ValueText == local.Name && SymbolEqualityComparer.Default.Equals(model.GetSymbolInfo(name).Symbol, local))
                Follow(model, name, use);
        if (use.Narrowed) use.Reads = false;
        return use;
    }

    /// <summary>Walks up one chain of calls on a collector; returns the last expression of the chain.</summary>
    private static SyntaxNode Follow(SemanticModel model, SyntaxNode start, CollectorUse use)
    {
        var current = start;
        while (current.Parent is ParenthesizedExpressionSyntax) current = current.Parent;
        while (current.Parent is MemberAccessExpressionSyntax access && access.Expression == current && access.Parent is InvocationExpressionSyntax invocation)
        {
            var name = access.Name.Identifier.ValueText;
            var arguments = invocation.ArgumentList.Arguments;
            if (name == "OfCategory" && arguments.Count == 1) Target(CategoryOf(model, arguments[0].Expression), "category:");
            else if (name == "OfClass" && arguments.Count == 1)
                Target(arguments[0].Expression is TypeOfExpressionSyntax type ? model.GetTypeInfo(type.Type).Type?.ToDisplayString() : null, "class:");
            else if (name == "OfCategoryId") { use.Targets.Add("?"); use.Unknown = true; }
            else if (name == "WhereElementIsElementType") use.Types = true;
            else if (Wide.Contains(name)) { }
            else if (Narrowing.Contains(name)) { use.Narrowed = true; return invocation; }
            else
            {
                if (!Cheap.Contains(name) && !(CheapWithoutCondition.Contains(name) && arguments.Count == 0)) use.Reads = true;
                return invocation;
            }
            current = invocation;
        }
        // foreach (var e in collector) and return collector read it too.
        if (current.Parent is ForEachStatementSyntax each && each.Expression == current || current.Parent is ReturnStatementSyntax) use.Reads = true;
        return current;

        void Target(string? value, string prefix)
        {
            if (value is null) { use.Targets.Add("?"); use.Unknown = true; }
            else use.Targets.Add(prefix + value);
        }
    }

    /// <summary>The category a script names: BuiltInCategory.OST_Walls, or a constant number; null when it comes from a variable.</summary>
    private static string? CategoryOf(SemanticModel model, ExpressionSyntax argument)
    {
        if (model.GetSymbolInfo(argument).Symbol is IFieldSymbol { ContainingType.TypeKind: TypeKind.Enum } member) return member.Name;
        return model.GetConstantValue(argument) is { HasValue: true, Value: { } value } ? Convert.ToString(value, System.Globalization.CultureInfo.InvariantCulture) : null;
    }
}
