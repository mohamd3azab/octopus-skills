using System.IO;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Operations;
using Microsoft.CodeAnalysis.Text;

namespace RevitProjectBrain.Scripts;

public sealed record ScriptPolicyViolation(string Rule, string Symbol, int Line, int Column);

public static class ScriptPolicy
{
    public static IReadOnlyList<ScriptPolicyViolation> Check(SemanticModel model, TextSpan body)
    {
        var root = model.SyntaxTree.GetRoot();
        var violations = new List<ScriptPolicyViolation>();
        foreach (var token in root.DescendantTokens().Where(t => body.Contains(t.Span)))
        {
            if (token.IsKind(SyntaxKind.UnsafeKeyword))
                Add("UnsafeCode", "unsafe", token.SpanStart);
            if (token.IsKind(SyntaxKind.ExternKeyword))
                Add("NativeInterop", "extern", token.SpanStart);
            // async work continues after the script returned, outside Revit's API context.
            if (token.IsKind(SyntaxKind.AsyncKeyword) || token.IsKind(SyntaxKind.AwaitKeyword))
                Add("BackgroundExecution", token.Text, token.SpanStart);
        }

        foreach (var node in root.DescendantNodes(n => n.FullSpan.IntersectsWith(body)))
        {
            if (!body.Contains(node.Span)) continue;
            // A local function may call itself (owner, 2026-11-29): ScriptCompiler stops it before the stack runs out.
            var (symbol, position) = node switch
            {
                SimpleNameSyntax name => (model.GetSymbolInfo(name).Symbol, name.SpanStart),
                ImplicitObjectCreationExpressionSyntax creation => (model.GetSymbolInfo(creation).Symbol, creation.NewKeyword.SpanStart),
                ObjectCreationExpressionSyntax creation => (model.GetSymbolInfo(creation).Symbol, creation.Type.SpanStart),
                _ => (null, 0)
            };
            if (symbol is null) continue;
            var type = symbol as ITypeSymbol ?? symbol.ContainingType;
            if (type is null) continue;
            var rule = Rule(symbol, type, node, model);
            if (rule is not null)
            {
                // A construction may bind both its type name and its constructor.
                var display = symbol is IMethodSymbol { MethodKind: MethodKind.Constructor }
                    ? type.ToDisplayString() : symbol.ToDisplayString();
                Add(rule, display, position);
            }
        }

        return violations.Distinct().OrderBy(v => v.Line).ThenBy(v => v.Column).ThenBy(v => v.Rule).ToArray();

        void Add(string rule, string symbol, int position)
        {
            var (line, column) = ScriptCompiler.BodyPosition(model.SyntaxTree, body, position);
            violations.Add(new(rule, symbol, line, column));
        }
    }

    private static string? Rule(ISymbol symbol, ITypeSymbol type, SyntaxNode node, SemanticModel model)
    {
        // dynamic is bound at run time, so the checks below cannot see what it calls (for example Document.Save).
        if (type.TypeKind == TypeKind.Dynamic) return "Dynamic";
        var owner = type.OriginalDefinition.ToDisplayString();
        var ns = type.ContainingNamespace?.ToDisplayString() ?? "";
        // Reflection reaches any member by name, past every rule here. Reading names (Type.Name) stays allowed;
        // calling through reflection (Invoke, SetValue, Assembly.Load...) does not.
        if (InNamespace(ns, "System.Reflection") && symbol is IMethodSymbol { MethodKind: not MethodKind.PropertyGet } ||
            InNamespace(ns, "System.Reflection.Emit") || owner is "System.Activator" or "System.AppDomain" ||
            owner == "System.Delegate" && symbol.Name == "DynamicInvoke" ||
            owner == "System.Type" && symbol.Name is "GetType" or "InvokeMember" or "GetMethod" or "GetMethods" or "GetProperty" or
                "GetProperties" or "GetField" or "GetFields" or "GetMember" or "GetMembers" or "GetConstructor" or "GetConstructors" or "GetEvent")
            return "Reflection";
        // The internet, other programs and files are allowed (owner, 2026-11-29); ScriptScan names them and the person
        // reads a notice with the run. Nothing about them is refused.
        if (InNamespace(ns, "System.Reflection.Emit") ||
            owner == "System.Reflection.Assembly" && symbol.Name.StartsWith("Load", StringComparison.Ordinal))
            return "Reflection";
        if (InNamespace(ns, "System.Runtime.InteropServices")) return "NativeInterop";
        if (owner is "System.Threading.Thread" or "System.Threading.ThreadPool" ||
            owner == "System.Threading.Tasks.Task" && symbol.Name == "Run")
            return "BackgroundExecution";
        if (owner == "System.Environment" && symbol.Name is "Exit" or "SetEnvironmentVariable")
            return "Environment";
        // Revit's transactions are Octopus's to open. Other programs' own (AutoCAD's, docs/AUTOCAD_BRIDGE.md) are their API.
        if (InNamespace(ns, "Autodesk.Revit") && type.Name is "Transaction" or "TransactionGroup" or "SubTransaction")
            return "Transaction";
        // Saving, syncing, closing and opening are allowed when the person asks (owner, 2026-11-29), through ctx.Save,
        // ctx.Sync, ctx.Close and ctx.Open: Revit refuses them while the script's changes are open, so Octopus does them
        // right after the changes are kept. The raw calls are pointed there (the refusal says how), never silently dropped.
        if (type.Name is "Document" or "UIDocument" && symbol.Name is "Save" or "SaveAs" or "SaveAndClose" or "Close" or "SynchronizeWithCentral" ||
            owner == "Autodesk.Revit.UI.UIApplication" && symbol.Name == "OpenAndActivateDocument" ||
            owner == "Autodesk.Revit.ApplicationServices.Application" && symbol.Name is "OpenDocumentFile" or "NewProjectDocument" or "NewFamilyDocument" or "NewProjectTemplateDocument")
            return "DocumentLifecycle";
        // Octopus opens, builds, flexes, loads and closes family documents itself (ctx.NewFamily, ctx.EditFamily). Raw
        // EditFamily opens a document nobody closes; LoadFamily into another document skips the flexing check.
        if (owner == "Autodesk.Revit.DB.Document" && (symbol.Name == "EditFamily" ||
                symbol.Name == "LoadFamily" && symbol is IMethodSymbol load && load.Parameters.Length > 0 && load.Parameters[0].Type.Name == "Document"))
            return "FamilyDocument";
        // PostCommand is allowed (owner, 2026-11-29): Revit runs the command after the script, as if the person clicked it.
        // A reference rebuilt from text (ParseFromStableRepresentation, for tile pattern lines) is allowed too; ScriptCompiler
        // stops a script that keeps failing to parse (guessing), the cause of the 2026-11-25 office crash.
        // A handler left on a Revit event runs later, outside the script and its transaction.
        if (symbol is IEventSymbol && InNamespace(ns, "Autodesk.Revit"))
            return "EventSubscription";
        // Work that runs later, outside Revit's API context: external events, timers, dispatcher queues, task chains.
        if (owner is "Autodesk.Revit.UI.ExternalEvent" or "System.Threading.Timer" or "System.Timers.Timer" or "System.Windows.Threading.DispatcherTimer" or "System.Threading.Tasks.TaskFactory" ||
            owner == "System.Windows.Threading.Dispatcher" && symbol.Name is "BeginInvoke" or "InvokeAsync" ||
            owner == "System.Threading.Tasks.Task" && symbol.Name is "ContinueWith" or "Delay" or "Factory" or "Start")
            return "BackgroundExecution";
        // A window left open after the script ends would call Revit from its buttons, outside the API context.
        if (symbol.Name == "Show" && symbol is IMethodSymbol && owner is "System.Windows.Window" or "System.Windows.Forms.Form" or "System.Windows.Forms.Control")
            return "ModelessWindow";
        return null;
    }

    private static bool InNamespace(string actual, string root) =>
        actual == root || actual.StartsWith(root + ".", StringComparison.Ordinal);
}
