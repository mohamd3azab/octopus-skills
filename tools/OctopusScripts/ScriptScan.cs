using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Text;

namespace RevitProjectBrain.Scripts;

/// <summary>One thing the scan found in a script: a plain sentence for the person and the first body line where it is.</summary>
public sealed record ScriptFinding(string Kind, string Text, int Line);

/// <summary>
/// Reads what a script can do beyond the model, for skills that come from someone else (docs/AI_SCRIPTS.md#review-before-first-use)
/// and for the one-line note with every run (internet, programs, files; owner 2026-11-29). It refuses nothing (owner,
/// 2026-11-26: agents are not restricted); the person and the reviewing agent see the findings before the first run. Deletions and type changes are measured at run time by the scope guard instead.
/// </summary>
public static class ScriptScan
{
    public static readonly IReadOnlyDictionary<string, string> Sentences = new Dictionary<string, string>
    {
        ["Network"] = "It can reach the internet or another computer.",
        ["Programs"] = "It can start other programs.",
        ["Registry"] = "It reads or writes the Windows registry.",
        ["Files"] = "It reads or writes files or folders on this computer.",
        ["Export"] = "It exports model data to a file.",
        ["Clipboard"] = "It uses the clipboard.",
        ["Identity"] = "It checks who is using Revit or which computer it runs on.",
        ["Date"] = "It behaves differently depending on the date or time.",
        ["Hidden"] = "It contains encoded or hidden text.",
        ["Deletes"] = "It deletes elements.",
        ["FamilyCreate"] = "Document.Create is the project factory. Use f.Create (the FamilyItemFactory) inside a family callback.",
        ["ImportDelete"] = "Deleting an ImportInstance can fail. Use its Id in its owning document's transaction. " +
            "If the import is temporary, close the scratch document or family without saving instead.",
    };

    public static IReadOnlyList<ScriptFinding> Find(SemanticModel model, TextSpan body)
    {
        var root = model.SyntaxTree.GetRoot();
        var first = new Dictionary<string, int>();
        var charCasts = 0; var charCastAt = 0;
        foreach (var node in root.DescendantNodes(n => n.FullSpan.IntersectsWith(body)))
        {
            if (!body.Contains(node.Span)) continue;
            if (node is LiteralExpressionSyntax { RawKind: (int)SyntaxKind.StringLiteralExpression } literal && literal.Token.ValueText.Length > 300)
                Add("Hidden", node.SpanStart);
            if (node is CastExpressionSyntax cast && model.GetTypeInfo(cast.Type).Type?.SpecialType == SpecialType.System_Char && ++charCasts == 1)
                charCastAt = node.SpanStart;
            var symbol = node switch
            {
                SimpleNameSyntax name => model.GetSymbolInfo(name).Symbol,
                ObjectCreationExpressionSyntax creation => model.GetSymbolInfo(creation).Symbol,
                ImplicitObjectCreationExpressionSyntax creation => model.GetSymbolInfo(creation).Symbol,
                _ => null,
            };
            if (symbol is null) continue;
            var type = symbol as ITypeSymbol ?? symbol.ContainingType;
            if (type is null) continue;
            if (Kind(symbol, type, node) is { } kind)
                Add(kind, node.SpanStart);
            if (node is SimpleNameSyntax { Parent: MemberAccessExpressionSyntax access } && access.Name == node)
            {
                if (FamilyFactory(model, access))
                    Add("FamilyCreate", node.SpanStart);
                if (access.Parent is InvocationExpressionSyntax call && ImportDelete(model, call))
                    Add("ImportDelete", node.SpanStart);
            }
        }
        // Many character casts usually build a word (a path, an address) that should not be read at a glance.
        if (charCasts >= 8) Add("Hidden", charCastAt);
        return first.OrderBy(f => f.Value).Select(f => new ScriptFinding(f.Key, Sentences[f.Key], ScriptCompiler.BodyPosition(model.SyntaxTree, body, f.Value).Line)).ToArray();

        void Add(string kind, int position) { if (!first.ContainsKey(kind)) first[kind] = position; }
    }

    internal static bool FamilyFactory(SemanticModel model, MemberAccessExpressionSyntax access) =>
        access.Name.Identifier.ValueText == "Create" &&
        model.GetSymbolInfo(access).Symbol is IPropertySymbol { ContainingType: var type } &&
        type.ToDisplayString() == "Autodesk.Revit.DB.Document" &&
        access.Expression is not MemberAccessExpressionSyntax
            { Expression: IdentifierNameSyntax { Identifier.ValueText: "ctx" }, Name.Identifier.ValueText: "Doc" } &&
        ScriptCostCheck.InFamilyBuild(model, access);

    internal static bool ImportDelete(SemanticModel model, InvocationExpressionSyntax call)
    {
        if (call.Expression is not MemberAccessExpressionSyntax { Name.Identifier.ValueText: "Delete" } access ||
            model.GetTypeInfo(access.Expression).Type?.ToDisplayString() != "Autodesk.Revit.DB.Document")
            return false;
        return call.ArgumentList.Arguments.Any(a => IsImport(a.Expression, 0));

        bool IsImport(ExpressionSyntax expression, int depth)
        {
            if (depth > 4)
                return false;
            if (model.GetTypeInfo(expression).Type?.ToDisplayString() == "Autodesk.Revit.DB.ImportInstance")
                return true;
            return expression switch
            {
                MemberAccessExpressionSyntax { Name.Identifier.ValueText: "Id" } member => IsImport(member.Expression, depth + 1),
                ParenthesizedExpressionSyntax parens => IsImport(parens.Expression, depth + 1),
                IdentifierNameSyntax name when model.GetSymbolInfo(name).Symbol is ILocalSymbol local &&
                    local.DeclaringSyntaxReferences.FirstOrDefault()?.GetSyntax() is VariableDeclaratorSyntax
                    { Initializer.Value: { } value } => IsImport(value, depth + 1),
                _ => false,
            };
        }
    }

    private static string? Kind(ISymbol symbol, ITypeSymbol type, SyntaxNode node)
    {
        var owner = type.OriginalDefinition.ToDisplayString();
        var ns = type.ContainingNamespace?.ToDisplayString() ?? "";
        var name = symbol.Name;
        if (In(ns, "System.Net") || In(ns, "System.IO.Pipes") || owner == "System.Uri" ||
            owner is "System.Xml.XmlDocument" or "System.Xml.Linq.XDocument" or "System.Xml.Linq.XElement" && name == "Load" ||
            owner is "System.Xml.XmlReader" && name == "Create" || owner == "System.Xml.XmlTextReader" ||
            owner is "System.Windows.Controls.WebBrowser" or "System.Windows.Forms.WebBrowser" or "System.Windows.Controls.Frame" or
                "System.Windows.Documents.Hyperlink" or "System.Windows.Forms.Help" or "System.Windows.Navigation.NavigationService")
            return "Network";
        if (In(ns, "Microsoft.VisualBasic") || owner is "System.Diagnostics.Process" or "System.Diagnostics.ProcessStartInfo") return "Programs";
        if (owner is "Microsoft.Win32.Registry" or "Microsoft.Win32.RegistryKey") return "Registry";
        if (owner is "System.IO.File" or "System.IO.Directory" or "System.IO.FileInfo" or "System.IO.DirectoryInfo" or "System.IO.StreamReader" or
            "System.IO.FileStream" or "System.IO.DriveInfo" or "System.IO.FileSystemWatcher" or "System.IO.StreamWriter")
            return "Files";
        if (owner == "Autodesk.Revit.DB.Document" && name is "Export" or "ExportImage" or "Print" or "SubmitPrint" ||
            owner == "Autodesk.Revit.DB.ViewSchedule" && name == "Export" ||
            owner == "Autodesk.Revit.DB.PrintManager" && name is "PrintToFileName" or "SubmitPrint" ||
            owner == "Autodesk.Revit.ApplicationServices.Application" && name == "SharedParametersFilename" ||
            owner == "Autodesk.Revit.DB.TransmissionData" && name == "WriteTransmissionData")
            return "Export";
        if (owner is "System.Windows.Clipboard" or "System.Windows.Forms.Clipboard") return "Clipboard";
        if (owner == "System.Environment" && name is "UserName" or "MachineName" or "UserDomainName" ||
            owner == "Autodesk.Revit.ApplicationServices.Application" && name is "Username" or "LoginUserId" ||
            owner == "System.Security.Principal.WindowsIdentity")
            return "Identity";
        if (owner is "System.DateTime" or "System.DateTimeOffset" && name is "Now" or "UtcNow" or "Today" && InCondition(node)) return "Date";
        if (owner == "System.Convert" && name.Contains("Base64", StringComparison.Ordinal) ||
            In(ns, "System.Text") && owner.EndsWith("Encoding", StringComparison.Ordinal) && name == "GetString")
            return "Hidden";
        if (owner == "Autodesk.Revit.DB.Document" && name == "Delete") return "Deletes";
        return null;
    }

    /// <summary>True when the value is compared or decides a branch (a date that switches behaviour), not just written to a log.</summary>
    private static bool InCondition(SyntaxNode node) =>
        node.Ancestors().TakeWhile(a => a is not StatementSyntax || a is IfStatementSyntax or WhileStatementSyntax).Any(a =>
            a is BinaryExpressionSyntax binary && binary.Kind() is SyntaxKind.LessThanExpression or SyntaxKind.GreaterThanExpression or
                SyntaxKind.LessThanOrEqualExpression or SyntaxKind.GreaterThanOrEqualExpression or SyntaxKind.EqualsExpression or SyntaxKind.NotEqualsExpression ||
            a is ConditionalExpressionSyntax || a is IfStatementSyntax iff && iff.Condition.Span.Contains(node.Span));

    private static bool In(string actual, string root) => actual == root || actual.StartsWith(root + ".", StringComparison.Ordinal);
}
