using System.IO;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Text;

namespace RevitProjectBrain.Scripts;

public sealed record ScriptDiagnostic(DiagnosticSeverity Severity, string Id, string Message, int Line, int Column);

public sealed record ScriptCompilationResult(
    byte[]? AssemblyImage,
    IReadOnlyList<ScriptDiagnostic> Diagnostics,
    IReadOnlyList<ScriptPolicyViolation> Violations)
{
    /// <summary>What the script can do beyond the model (ScriptScan); filled when it compiles and passes the policy.</summary>
    public IReadOnlyList<ScriptFinding> Findings { get; init; } = Array.Empty<ScriptFinding>();
    /// <summary>What Octopus rewrote so code written in another Revit year compiles in this one (ScriptPortability).</summary>
    public IReadOnlyList<string> Adapted { get; init; } = Array.Empty<string>();
    /// <summary>Lines known to hold Revit for minutes on a large model, with the faster way (ScriptCostCheck).</summary>
    public IReadOnlyList<ScriptCost> Costs { get; init; } = Array.Empty<ScriptCost>();
}

public static class ScriptCompiler
{
    private static readonly CSharpParseOptions ParseOptions = new(LanguageVersion.CSharp12);

    /// <summary>
    /// How long a script may run before Octopus stops it (its changes are rolled back), unless Octopus sets another limit
    /// for the run (__OctopusSetLimit, from the person's setting). Owner 2026-11-27: 5 minutes, because a sound script on
    /// a large model can need more than one minute. Set lower in tests.
    /// </summary>
    public static int TimeLimitMilliseconds { get; set; } = 300_000;

    /// <summary>How often the loop check asks Octopus whether the run grew too large (the size limit). Set lower in tests.</summary>
    public static int SizeCheckMilliseconds { get; set; } = 1_000;

    /// <summary>
    /// Adds a check at the start of every loop body (and of every local function and lambda block) that stops the script
    /// once its time is up, so an endless or huge loop never freezes Revit. The person's code is not changed otherwise;
    /// the check is not shown to the policy (it runs after it).
    /// </summary>
    private sealed class TimeLimit : CSharpSyntaxRewriter
    {
        private static readonly StatementSyntax Tick = SyntaxFactory.ParseStatement("global::OctopusScript.__OctopusTick();");
        private static BlockSyntax Guard(StatementSyntax body) => body is BlockSyntax block ? block.WithStatements(block.Statements.Insert(0, Tick)) : SyntaxFactory.Block(Tick, body);
        public override SyntaxNode? VisitWhileStatement(WhileStatementSyntax node) { var v = (WhileStatementSyntax)base.VisitWhileStatement(node)!; return v.WithStatement(Guard(v.Statement)); }
        public override SyntaxNode? VisitDoStatement(DoStatementSyntax node) { var v = (DoStatementSyntax)base.VisitDoStatement(node)!; return v.WithStatement(Guard(v.Statement)); }
        public override SyntaxNode? VisitForStatement(ForStatementSyntax node) { var v = (ForStatementSyntax)base.VisitForStatement(node)!; return v.WithStatement(Guard(v.Statement)); }
        public override SyntaxNode? VisitForEachStatement(ForEachStatementSyntax node) { var v = (ForEachStatementSyntax)base.VisitForEachStatement(node)!; return v.WithStatement(Guard(v.Statement)); }
        public override SyntaxNode? VisitForEachVariableStatement(ForEachVariableStatementSyntax node) { var v = (ForEachVariableStatementSyntax)base.VisitForEachVariableStatement(node)!; return v.WithStatement(Guard(v.Statement)); }
        // A local function may call itself (owner, 2026-11-29). Its first statement checks that enough stack is left, so
        // runaway recursion stops with a message instead of overflowing the stack, which would end Revit at once.
        private static readonly StatementSyntax Depth = SyntaxFactory.ParseStatement("global::OctopusScript.__OctopusDepth();");
        public override SyntaxNode? VisitLocalFunctionStatement(LocalFunctionStatementSyntax node)
        {
            var v = (LocalFunctionStatementSyntax)base.VisitLocalFunctionStatement(node)!;
            var body = v.Body ?? (v.ExpressionBody is { } arrow
                ? SyntaxFactory.Block(v.ReturnType is PredefinedTypeSyntax { Keyword.RawKind: (int)SyntaxKind.VoidKeyword }
                    ? SyntaxFactory.ExpressionStatement(arrow.Expression) : SyntaxFactory.ReturnStatement(arrow.Expression))
                : null);
            if (body is null) return v;
            return v.WithExpressionBody(null).WithSemicolonToken(default).WithBody(body.WithStatements(body.Statements.InsertRange(0, new[] { Tick, Depth })));
        }

        // Reference.ParseFromStableRepresentation (tile pattern lines, references kept as text) goes through Octopus's
        // helper, which counts failed parses: a script that keeps guessing stops before it places anything on a bad one.
        public bool UsesParse { get; private set; }
        public override SyntaxNode? VisitInvocationExpression(InvocationExpressionSyntax node)
        {
            var v = (InvocationExpressionSyntax)base.VisitInvocationExpression(node)!;
            if (v.Expression is not MemberAccessExpressionSyntax { Name.Identifier.ValueText: "ParseFromStableRepresentation" }) return v;
            UsesParse = true;
            return v.WithExpression(SyntaxFactory.ParseExpression("global::OctopusScript.__OctopusParse"));
        }
    }

#if NETFRAMEWORK
    // Revit 2023 and 2024 (.NET Framework 4.8, docs/REVIT_VERSIONS.md) have neither Environment.TickCount64 nor
    // RuntimeHelpers.TryEnsureSufficientExecutionStack: the same checks, from what .NET Framework has.
    private const string Clock = "(global::System.Diagnostics.Stopwatch.GetTimestamp() / (global::System.Diagnostics.Stopwatch.Frequency / 1000))";
    private const string StackLeft = "__OctopusStackLeft()";
    private const string StackMember = "private static bool __OctopusStackLeft() { try { global::System.Runtime.CompilerServices.RuntimeHelpers.EnsureSufficientExecutionStack(); return true; } catch (global::System.InsufficientExecutionStackException) { return false; } }";
#else
    private const string Clock = "global::System.Environment.TickCount64";
    private const string StackLeft = "global::System.Runtime.CompilerServices.RuntimeHelpers.TryEnsureSufficientExecutionStack()";
    private const string StackMember = "";
#endif

    /// <summary>How many failed reference parses a script may have before Octopus stops it as guessing.</summary>
    public const int MaxFailedParses = 25;

    public static ScriptCompilationResult Compile(string body, string contextTypeName,
        IEnumerable<string> extraUsings, IEnumerable<MetadataReference> references) =>
        Compile(body, contextTypeName, extraUsings.ToArray(), references.ToArray(), round: 0);

    /// <summary>Rounds of adapting code from another Revit year: an id read inside new ElementId(...) needs more than one.</summary>
    private const int AdaptRounds = 4;

    private static ScriptCompilationResult Compile(string body, string contextTypeName,
        string[] extraUsings, MetadataReference[] references, int round)
    {
        ArgumentNullException.ThrowIfNull(body);
        ArgumentException.ThrowIfNullOrWhiteSpace(contextTypeName);
        var context = SyntaxFactory.ParseName(contextTypeName);
        if (context.ContainsDiagnostics || context.ContainsDirectives || context.DescendantTrivia().Any())
            throw new ArgumentException("Supply a C# context type name.", nameof(contextTypeName));

        var usings = new List<string> { "System", "System.Linq", "System.Collections.Generic" };
        foreach (var name in extraUsings)
        {
            var syntax = SyntaxFactory.ParseName(name);
            if (syntax.ContainsDiagnostics || syntax.ContainsDirectives || syntax.DescendantTrivia().Any())
                throw new ArgumentException("Supply namespace names for extra usings.", nameof(extraUsings));
            if (!usings.Contains(name, StringComparer.Ordinal)) usings.Add(name);
        }

        var header = string.Concat(usings.Select(name => $"using {name};\n")) +
            $"public static class OctopusScript\n{{\n    public static object? Run({context} ctx)\n    {{\n";
        var bodySpan = new TextSpan(header.Length, body.Length);
        var tree = CSharpSyntaxTree.ParseText(header + body + "\n    }\n}\n", ParseOptions);
        var compilation = CSharpCompilation.Create($"OctopusScript_{Guid.NewGuid():N}", new[] { tree }, references,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, nullableContextOptions: NullableContextOptions.Enable));
        var compiled = compilation.GetDiagnostics();
        var diagnostics = compiled.Select(d => ToDiagnostic(d, tree, bodySpan)).ToArray();
        var root = tree.GetCompilationUnitRoot();

        // Keep the generated type and method fixed even if a body attempts to close and reopen them.
        if (root.Members is not [ClassDeclarationSyntax type] ||
            type.Members is not [MethodDeclarationSyntax { Body: { } block }] ||
            block.OpenBraceToken.SpanStart != header.Length - 2 ||
            block.CloseBraceToken.SpanStart != bodySpan.End + 5 ||
            type.CloseBraceToken.SpanStart != bodySpan.End + 7 ||
            block.CloseBraceToken.IsMissing || type.CloseBraceToken.IsMissing)
        {
            if (diagnostics.Any(d => d.Severity == DiagnosticSeverity.Error))
                return new(null, diagnostics, Array.Empty<ScriptPolicyViolation>());
            var diagnostic = new ScriptDiagnostic(DiagnosticSeverity.Error, "OCT001", "Supply only the Run method body.", 1, 1);
            return new(null, diagnostics.Append(diagnostic).ToArray(), Array.Empty<ScriptPolicyViolation>());
        }

        var semantic = compilation.GetSemanticModel(tree);
        // Code from another Revit year (a saved tool moved to this Revit): rewrite what changed between years, compile
        // again, and keep that only when it has fewer errors. The person and the agent are told what was rewritten.
        var errors = compiled.Where(d => d.Severity == DiagnosticSeverity.Error).ToArray();
        if (errors.Length > 0 && round < AdaptRounds && ScriptPortability.Adapt(semantic, bodySpan, errors) is { } adapted)
        {
            var again = Compile(adapted.Body, contextTypeName, extraUsings, references, round + 1);
            if (again.Diagnostics.Count(d => d.Severity == DiagnosticSeverity.Error) < errors.Length)
                return again with { Adapted = adapted.Changes.Concat(again.Adapted).Distinct().ToArray() };
        }
        var violations = ScriptPolicy.Check(semantic, bodySpan);
        if (violations.Count > 0 || diagnostics.Any(d => d.Severity == DiagnosticSeverity.Error))
            return new(null, ScriptHints.Add(diagnostics, compiled, semantic), violations);
        var findings = ScriptScan.Find(semantic, bodySpan);
        var costs = ScriptCostCheck.Find(semantic, bodySpan);

        // The checked code is compiled with the time limit added: a deadline set when Run starts, checked in every loop.
        var rewriter = new TimeLimit();
        var guarded = (CompilationUnitSyntax)rewriter.Visit(root);
        var script = guarded.Members.OfType<ClassDeclarationSyntax>().Single();
        var run = script.Members.OfType<MethodDeclarationSyntax>().Single();
        var start = SyntaxFactory.ParseStatement($"__octopusDeadline = {Clock} + __octopusLimitMs;");
        var limited = script.ReplaceNode(run, run.WithBody(run.Body!.WithStatements(run.Body.Statements.Insert(0, start))))
            .AddMembers(
                (MemberDeclarationSyntax)SyntaxFactory.ParseMemberDeclaration("private static long __octopusDeadline;")!,
                (MemberDeclarationSyntax)SyntaxFactory.ParseMemberDeclaration($"private static long __octopusLimitMs = {Math.Max(1, TimeLimitMilliseconds)};")!,
                // Octopus sets the person's limit before the run starts (Settings: how long an AI script may run).
                (MemberDeclarationSyntax)SyntaxFactory.ParseMemberDeclaration("public static void __OctopusSetLimit(long milliseconds) { if (milliseconds > 0) __octopusLimitMs = milliseconds; }")!,
                // Octopus (not the script: these names do not exist when the policy checks the script) moves the deadline
                // by the time it spent opening a model for the script, so opening is not counted in the limit.
                (MemberDeclarationSyntax)SyntaxFactory.ParseMemberDeclaration("public static void __OctopusExtend(long milliseconds) { if (milliseconds > 0) __octopusDeadline += milliseconds; }")!,
                // The size limit: Octopus sets __octopusLimit to a check that says why the run must stop (too many elements
                // added), asked at most once per SizeCheckMilliseconds from the same loop check.
                (MemberDeclarationSyntax)SyntaxFactory.ParseMemberDeclaration("public static global::System.Func<string?>? __octopusLimit;")!,
                (MemberDeclarationSyntax)SyntaxFactory.ParseMemberDeclaration("private static long __octopusNextSizeCheck;")!,
                (MemberDeclarationSyntax)SyntaxFactory.ParseMemberDeclaration(
                    $"public static void __OctopusTick() {{ var now = {Clock}; if (now > __octopusDeadline) throw new global::System.TimeoutException(" +
                    "\"Octopus stopped the script: it ran longer than its time limit of \" + (__octopusLimitMs >= 60000 ? (__octopusLimitMs / 60000.0).ToString(\"0.#\", global::System.Globalization.CultureInfo.InvariantCulture) + \" minutes\" : (__octopusLimitMs / 1000).ToString(global::System.Globalization.CultureInfo.InvariantCulture) + \" seconds\") + " +
                    "\", so nothing it did was kept. Make it do less in one run (fewer elements, a narrower search, no endless loop), or raise the limit in Octopus settings.\"); " +
                    $"if (__octopusLimit is not null && now >= __octopusNextSizeCheck) {{ __octopusNextSizeCheck = now + {Math.Max(1, SizeCheckMilliseconds)}; var why = __octopusLimit(); if (why is not null) throw new global::System.InvalidOperationException(why); }} }}")!,
                (MemberDeclarationSyntax)SyntaxFactory.ParseMemberDeclaration(
                    $"public static void __OctopusDepth() {{ if (!{StackLeft}) throw new global::System.InvalidOperationException(" +
                    "\"Octopus stopped the script: a function in it called itself too many times (it would have closed Revit). Give it a stopping condition, or use a loop with a Stack<T>.\"); }")!);
        if (StackMember.Length > 0) limited = limited.AddMembers((MemberDeclarationSyntax)SyntaxFactory.ParseMemberDeclaration(StackMember)!);
        if (rewriter.UsesParse)
            limited = limited.AddMembers(
                (MemberDeclarationSyntax)SyntaxFactory.ParseMemberDeclaration("private static int __octopusFailedParses;")!,
                (MemberDeclarationSyntax)SyntaxFactory.ParseMemberDeclaration(
                    "private const string __octopusGuessing = " +
                    $"\"Octopus stopped the script: more than {MaxFailedParses} references could not be built from text, so it is guessing, and a guessed reference can close Revit when it is used. " +
                    "Build the text only from a reference Revit gave (ConvertToStableRepresentation of a face read with ComputeReferences = true), adding a pattern line index below the pattern's grid count.\";")!,
                // Once the limit is passed every later call is refused too, so a script that catches the stop cannot keep guessing.
                (MemberDeclarationSyntax)SyntaxFactory.ParseMemberDeclaration(
                    "public static global::Autodesk.Revit.DB.Reference __OctopusParse(global::Autodesk.Revit.DB.Document document, string text) { " +
                    $"if (__octopusFailedParses > {MaxFailedParses}) throw new global::System.InvalidOperationException(__octopusGuessing); " +
                    "try { return global::Autodesk.Revit.DB.Reference.ParseFromStableRepresentation(document, text); } " +
                    $"catch (global::System.Exception) when (++__octopusFailedParses <= {MaxFailedParses}) {{ throw; }} " +
                    "catch (global::System.Exception) { throw new global::System.InvalidOperationException(__octopusGuessing); } }")!);
        var limitedTree = CSharpSyntaxTree.Create(guarded.ReplaceNode(script, limited), ParseOptions);
        compilation = compilation.ReplaceSyntaxTree(tree, limitedTree);

        using var stream = new MemoryStream();
        var emit = compilation.Emit(stream);
        var emittedDiagnostics = emit.Diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error).Select(d => new ScriptDiagnostic(d.Severity, d.Id, d.GetMessage(), 1, 1));
        return new(emit.Success ? stream.ToArray() : null,
            diagnostics.Concat(emittedDiagnostics).Distinct().ToArray(), violations) { Findings = findings, Costs = costs };
    }

    internal static (int Line, int Column) BodyPosition(SyntaxTree tree, TextSpan body, int position)
    {
        var lines = tree.GetText().Lines;
        var start = lines.GetLinePosition(body.Start);
        var point = lines.GetLinePosition(Math.Clamp(position, body.Start, body.End));
        return (point.Line - start.Line + 1, point.Character + 1);
    }

    private static ScriptDiagnostic ToDiagnostic(Diagnostic diagnostic, SyntaxTree tree, TextSpan body)
    {
        var (line, column) = diagnostic.Location.SourceTree == tree
            ? BodyPosition(tree, body, diagnostic.Location.SourceSpan.Start) : (1, 1);
        // Without the compiler's advice about using lines and extension methods: a script body has no using lines.
        var message = System.Text.RegularExpressions.Regex.Replace(diagnostic.GetMessage(), @" and no accessible extension method .* could be found \(are you missing a using directive or an assembly reference\?\)| \(are you missing a using directive or an assembly reference\?\)", "");
        return new(diagnostic.Severity, diagnostic.Id, message, line, column);
    }
}
