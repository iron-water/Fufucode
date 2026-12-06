using System.Collections.Concurrent;
using System.Diagnostics;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Fufucode.Core.Backend;

public interface ICSharpTool { string Run(string input, IScriptServices services); }
public sealed record CompiledTool(string AssemblyName, Type Implementation);

/// <summary>输入是一个方法体。用户代码先按语义验证，通过后才由内核插入计数器；不接收程序集、指令或任意类型声明。</summary>
public sealed class DynamicCSharp
{
    private static readonly ConcurrentDictionary<string, Lazy<CompiledTool>> Cache = new(StringComparer.Ordinal);
    private static int _version;
    public static int LoadedVersions => Volatile.Read(ref _version);
    private static readonly Lazy<MetadataReference[]> References = new(() =>
    {
        var names = new HashSet<string>(["System.Private.CoreLib", "System.Runtime", "System.Text.Json", "System.Memory", "System.Collections", "netstandard"], StringComparer.Ordinal);
        var paths = ((string?)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES") ?? "").Split(Path.PathSeparator)
            .Where(p => names.Contains(Path.GetFileNameWithoutExtension(p)))
            .Append(typeof(ICSharpTool).Assembly.Location)
            .Append(typeof(KernelEventLog).Assembly.Location)
            .Where(p => !string.IsNullOrWhiteSpace(p));
        return paths.Distinct(StringComparer.OrdinalIgnoreCase).Select(p => (MetadataReference)MetadataReference.CreateFromFile(p)).ToArray();
    });

    public CompiledTool Compile(ScriptTool tool, long generation)
    {
        if (tool.Source.Length > 32_768 || tool.Name.Length > 64 || tool.Name.Any(c => !char.IsAsciiLetterOrDigit(c) && c != '_')) throw new InvalidDataException("C# 工具过大或名称无效。");
        var key = $"{generation}:{tool.Name}:{Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(tool.Source)))}";
        return Cache.GetOrAdd(key, _ => new(() => Build(tool, generation), LazyThreadSafetyMode.ExecutionAndPublication)).Value;
    }
    public string Run(ScriptTool tool, long generation, string input, IScriptServices services, ScriptLimits limits, CancellationToken ct)
    {
        var candidate = Compile(tool, generation);
        using var run = CSharpBudget.Begin(limits, ct);
        return ((ICSharpTool)Activator.CreateInstance(candidate.Implementation)!).Run(input, services);
    }
    private static CompiledTool Build(ScriptTool tool, long generation)
    {
        var source = "using System; using System.Text.Json; using Fufucode.Core.Backend;\npublic sealed class Tool : ICSharpTool { public string Run(string input, IScriptServices services) {\n" + tool.Source + "\n} }";
        var tree = CSharpSyntaxTree.ParseText(source, new CSharpParseOptions(LanguageVersion.CSharp15));
        var root = tree.GetCompilationUnitRoot();
        if (root.ContainsDirectives || root.Usings.Count != 3 || root.Members.Count != 1 || root.Members[0] is not ClassDeclarationSyntax { Members.Count: 1 } cls ||
            cls.Members[0] is not MethodDeclarationSyntax { Identifier.ValueText: "Run", Body: { } body }) throw new InvalidDataException("只允许工具方法体，不能声明跨插件类型、字段或 using 别名。");
        var assembly = $"fumo.dyn.{tool.Name}.g{generation}.v{Interlocked.Increment(ref _attempt)}";
        var compilation = CSharpCompilation.Create(assembly, [tree], References.Value,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, optimizationLevel: OptimizationLevel.Release, allowUnsafe: false));
        var diagnostics = compilation.GetDiagnostics().Where(d => d.Severity == DiagnosticSeverity.Error).Take(5).ToArray();
        if (diagnostics.Length != 0) throw new InvalidDataException(string.Join("\n", diagnostics.Select(d => d.GetMessage())));
        Check(body, compilation.GetSemanticModel(tree));
        var rewritten = (CompilationUnitSyntax)new BudgetRewriter().Visit(root)!;
        var guarded = tree.WithRootAndOptions(rewritten, tree.Options);
        using var image = new MemoryStream();
        var emit = compilation.ReplaceSyntaxTree(tree, guarded).Emit(image);
        if (!emit.Success) throw new InvalidDataException(string.Join("\n", emit.Diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error).Select(d => d.GetMessage())));
        var loaded = Assembly.Load(image.ToArray()); // 按代命名，默认加载上下文；旧版本仅在进程退出时回收。
        Interlocked.Increment(ref _version);
        return new(assembly, loaded.GetType("Tool", throwOnError: true)!);
    }
    private static int _attempt;
    private static void Check(BlockSyntax body, SemanticModel model)
    {
        foreach (var node in body.DescendantNodesAndSelf())
        {
            if (node is AnonymousFunctionExpressionSyntax or TypeOfExpressionSyntax or LockStatementSyntax or UnsafeStatementSyntax or
                GotoStatementSyntax or TryStatementSyntax or YieldStatementSyntax or StackAllocArrayCreationExpressionSyntax or
                AwaitExpressionSyntax or AnonymousObjectCreationExpressionSyntax || node is IdentifierNameSyntax { Identifier.ValueText: "dynamic" } ||
                node is LocalFunctionStatementSyntax { Body: null }) Reject(node);
            if (node is not (ExpressionSyntax or TypeSyntax)) continue;
            var symbol = model.GetSymbolInfo(node).Symbol;
            if (symbol is null || symbol.Kind is SymbolKind.Local or SymbolKind.Parameter or SymbolKind.Namespace or SymbolKind.Label) continue;
            if (symbol is IMethodSymbol { MethodKind: MethodKind.LocalFunction }) continue;
            var type = symbol as ITypeSymbol ?? symbol.ContainingType;
            if (type is null || type.TypeKind == TypeKind.Array) continue;
            var name = type.ToDisplayString();
            if (symbol.Name is "GetType" or "GetTypeFromHandle" or "MemberwiseClone" || symbol is IEventSymbol ||
                !(type.SpecialType is SpecialType.System_String or SpecialType.System_Boolean or SpecialType.System_Char or SpecialType.System_Int32 or
                      SpecialType.System_Int64 or SpecialType.System_Double or SpecialType.System_Decimal or SpecialType.System_Void ||
                  name is "System.Math" or "System.Text.Json.JsonDocument" or "System.Text.Json.JsonElement" or "System.Text.Json.JsonValueKind" or
                      "Fufucode.Core.Backend.IScriptServices")) Reject(node);
        }
        static void Reject(SyntaxNode n) => throw new InvalidDataException("C# 方言不允许：" + n.ToString()[..Math.Min(90, n.ToString().Length)]);
    }

    private sealed class BudgetRewriter : CSharpSyntaxRewriter
    {
        private int _counter;
        private static BlockSyntax Guard(StatementSyntax statement) => (statement as BlockSyntax ?? SyntaxFactory.Block(statement)).WithStatements(
            (statement as BlockSyntax ?? SyntaxFactory.Block(statement)).Statements.Insert(0, SyntaxFactory.ParseStatement("global::Fufucode.Core.Backend.CSharpBudget.Step();")));
        private BlockSyntax Enter(BlockSyntax block) => block.WithStatements(block.Statements.Insert(0,
            SyntaxFactory.ParseStatement($"using var __fumo_frame_{++_counter} = global::Fufucode.Core.Backend.CSharpBudget.Enter();")));
        public override SyntaxNode? VisitMethodDeclaration(MethodDeclarationSyntax n) { var v = (MethodDeclarationSyntax)base.VisitMethodDeclaration(n)!; return v.WithBody(Enter(v.Body!)); }
        public override SyntaxNode? VisitLocalFunctionStatement(LocalFunctionStatementSyntax n) { var v = (LocalFunctionStatementSyntax)base.VisitLocalFunctionStatement(n)!; return v.WithBody(Enter(v.Body!)); }
        public override SyntaxNode? VisitWhileStatement(WhileStatementSyntax n) { var v = (WhileStatementSyntax)base.VisitWhileStatement(n)!; return v.WithStatement(Guard(v.Statement)); }
        public override SyntaxNode? VisitDoStatement(DoStatementSyntax n) { var v = (DoStatementSyntax)base.VisitDoStatement(n)!; return v.WithStatement(Guard(v.Statement)); }
        public override SyntaxNode? VisitForStatement(ForStatementSyntax n) { var v = (ForStatementSyntax)base.VisitForStatement(n)!; return v.WithStatement(Guard(v.Statement)); }
        public override SyntaxNode? VisitForEachStatement(ForEachStatementSyntax n) { var v = (ForEachStatementSyntax)base.VisitForEachStatement(n)!; return v.WithStatement(Guard(v.Statement)); }
        public override SyntaxNode? VisitForEachVariableStatement(ForEachVariableStatementSyntax n) { var v = (ForEachVariableStatementSyntax)base.VisitForEachVariableStatement(n)!; return v.WithStatement(Guard(v.Statement)); }
    }
}
