using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Diagnostics;
using System.Collections.Immutable;
using System.Globalization;
using System.Reflection;

namespace _Build
{
    // Prints the aurora-code leads and compiler warnings that need types, on the given lines only.
    internal static class ReviewScan
    {
        static readonly string[] sdkRules =
        {
            "CA1001", "CA1823", "CA1831", "CA1851", "CA1854", "CA1859", "CA2000", "CA2014", "CA2022", "CA2213"
        };
        static HashSet<string>? baseNames;

        public static int Run(string[] args)
        {
            string root = Path.GetFullPath(args[1]).TrimEnd('\\', '/') + "\\";
            LineRange[] ranges = ReadRanges(args[2]);

            string[] files = CodeDocs.EnumerateUniverse(root);
            CodeDocs.Project[] projects = CodeDocs.LoadProjects(root);
            HashSet<string> own = new HashSet<string>(projects.Length, StringComparer.OrdinalIgnoreCase);
            for (int i = 0; i < projects.Length; i++) own.Add(projects[i].assemblyName);
            string[] platform = CodeDocs.PlatformAssemblies();
            ImmutableArray<DiagnosticAnalyzer> analyzers = LoadAnalyzers();

            for (int p = 0; p < projects.Length; p++)
            {
                CodeDocs.Project project = projects[p];
                string prefix = project.name + "/";
                if (!HasRangeIn(ranges, prefix)) continue;
                CodeDocs.Compile(project, projects, root, files, own, platform);
                ScanProject(project, root, files, ranges, analyzers);
            }

            for (int first = 0; first < ranges.Length; first = EndOfFile(ranges, first))
                if (!ranges[first].isScanned) Console.Out.WriteLine("NOTE no project compiles " + ranges[first].file);
            return 0;
        }

        #region Input
        static LineRange[] ReadRanges(string path)
        {
            string[] lines = File.ReadAllLines(path);
            LineRange[] ranges = new LineRange[lines.Length];
            for (int i = 0; i < lines.Length; i++)
            {
                string[] parts = lines[i].Split('\t');
                ranges[i].file = parts[0];
                ranges[i].from = int.Parse(parts[1], CultureInfo.InvariantCulture);
                ranges[i].to = int.Parse(parts[2], CultureInfo.InvariantCulture);
            }
            return ranges;
        }

        static bool HasRangeIn(LineRange[] ranges, string prefix)
        {
            for (int i = 0; i < ranges.Length; i++)
                if (ranges[i].file.StartsWith(prefix, StringComparison.Ordinal)) return true;
            return false;
        }

        static int EndOfFile(LineRange[] ranges, int first)
        {
            int end = first + 1;
            while (end < ranges.Length && ranges[end].file == ranges[first].file) end++;
            return end;
        }

        // The analyzers that ship with the SDK running this, from the highest version installed.
        static ImmutableArray<DiagnosticAnalyzer> LoadAnalyzers()
        {
            string dotnet = Path.GetFullPath(Path.Combine(Path.GetDirectoryName(typeof(object).Assembly.Location)!, "..", "..", ".."));
            string sdks = Path.Combine(dotnet, "sdk");
            string newest = "";
            Version highest = new Version(0, 0);
            if (Directory.Exists(sdks))
            {
                foreach (string dir in Directory.EnumerateDirectories(sdks))
                {
                    if (!Version.TryParse(Path.GetFileName(dir), out Version? version) || version <= highest) continue;
                    highest = version;
                    newest = dir;
                }
            }
            string folder = Path.Combine(newest, "Sdks", "Microsoft.NET.Sdk", "analyzers");
            if (newest.Length == 0 || !Directory.Exists(folder))
            {
                Console.Out.WriteLine("NOTE no SDK analyzers under " + sdks);
                return ImmutableArray<DiagnosticAnalyzer>.Empty;
            }

            ImmutableArray<DiagnosticAnalyzer>.Builder found = ImmutableArray.CreateBuilder<DiagnosticAnalyzer>(sdkRules.Length);
            foreach (string dll in Directory.EnumerateFiles(folder, "*NetAnalyzers.dll"))
            {
                Type?[] types = TypesOf(Assembly.LoadFrom(dll));
                for (int i = 0; i < types.Length; i++)
                {
                    Type? type = types[i];
                    if (type == null || type.IsAbstract || !typeof(DiagnosticAnalyzer).IsAssignableFrom(type)) continue;
                    DiagnosticAnalyzerAttribute? attribute = type.GetCustomAttribute<DiagnosticAnalyzerAttribute>();
                    if (attribute == null || Array.IndexOf(attribute.Languages, LanguageNames.CSharp) < 0) continue;
                    DiagnosticAnalyzer analyzer = (DiagnosticAnalyzer)Activator.CreateInstance(type)!;
                    if (DoesReportSdkRule(analyzer)) found.Add(analyzer);
                }
            }
            return found.ToImmutable();
        }

        // The code fixes beside the analyzers need an assembly the SDK does not ship; their types come back null.
        static Type?[] TypesOf(Assembly assembly)
        {
            try { return assembly.GetTypes(); }
            catch (ReflectionTypeLoadException e) { return e.Types; }
        }

        static bool DoesReportSdkRule(DiagnosticAnalyzer analyzer)
        {
            foreach (DiagnosticDescriptor descriptor in analyzer.SupportedDiagnostics)
                if (Array.IndexOf(sdkRules, descriptor.Id) >= 0) return true;
            return false;
        }
        #endregion

        #region Scan
        static void ScanProject(CodeDocs.Project project, string root, string[] files, LineRange[] ranges, ImmutableArray<DiagnosticAnalyzer> analyzers)
        {
            Dictionary<string, ReportDiagnostic> severities = new Dictionary<string, ReportDiagnostic>(sdkRules.Length);
            for (int i = 0; i < sdkRules.Length; i++) severities[sdkRules[i]] = ReportDiagnostic.Warn;
            CSharpCompilation compilation = project.compilation!;
            compilation = compilation.WithOptions(compilation.Options
                .WithNullableContextOptions(NullableContextOptions.Enable)
                .WithSpecificDiagnosticOptions(severities));
            CompilationWithAnalyzers? analyzed = analyzers.IsEmpty ? null : compilation.WithAnalyzers(analyzers);

            for (int t = 0; t < project.sourceTrees.Count; t++)
            {
                SyntaxTree tree = project.sourceTrees[t];
                string file = tree.FilePath.Substring(root.Length).Replace('\\', '/');
                int first = 0;
                while (first < ranges.Length && ranges[first].file != file) first++;
                if (first == ranges.Length) continue;

                Span<LineRange> lines = ranges.AsSpan(first, EndOfFile(ranges, first) - first);
                for (int i = 0; i < lines.Length; i++) lines[i].isScanned = true;
                SemanticModel model = compilation.GetSemanticModel(tree);
                ReportCompiler(model, file, lines, analyzed);
                Report report = new Report(file, lines.ToArray(), tree);
                foreach (SyntaxNode node in tree.GetRoot().DescendantNodes()) Check(node, model, files, root, report);
            }
        }

        static void ReportCompiler(SemanticModel model, string file, ReadOnlySpan<LineRange> lines, CompilationWithAnalyzers? analyzed)
        {
            int errors = 0;
            foreach (Diagnostic diagnostic in model.GetDiagnostics())
            {
                if (diagnostic.Severity == DiagnosticSeverity.Error) errors++;
                if (diagnostic.Severity >= DiagnosticSeverity.Warning) PrintDiagnostic(diagnostic, file, lines);
            }
            if (errors > 0) Console.Out.WriteLine("NOTE " + file + " has " + errors + " compile errors; leads that need types may be missing");
            if (analyzed == null) return;
            foreach (Diagnostic diagnostic in analyzed.GetAnalyzerSemanticDiagnosticsAsync(model, null, CancellationToken.None).GetAwaiter().GetResult())
                if (Array.IndexOf(sdkRules, diagnostic.Id) >= 0) PrintDiagnostic(diagnostic, file, lines);
        }

        static void PrintDiagnostic(Diagnostic diagnostic, string file, ReadOnlySpan<LineRange> lines)
        {
            int line = diagnostic.Location.GetLineSpan().StartLinePosition.Line + 1;
            if (!IsChanged(lines, line)) return;
            Console.Out.WriteLine(file + ":" + line + "  " + diagnostic.Id.PadRight(8) + " " + diagnostic.GetMessage(CultureInfo.InvariantCulture));
        }

        static void Check(SyntaxNode node, SemanticModel model, string[] files, string root, Report report)
        {
            if (!report.HasChange(node)) return;
            switch (node)
            {
                case QueryExpressionSyntax:
                    report.Add(node, 29, "LINQ query");
                    break;
                case ForEachStatementSyntax loop:
                    ITypeSymbol? source = model.GetTypeInfo(loop.Expression).Type;
                    if (source != null && source.TypeKind == TypeKind.Interface) report.Add(loop, 1, "foreach over " + source.Name);
                    break;
                case ClassDeclarationSyntax type:
                    if (model.GetDeclaredSymbol(type) is INamedTypeSymbol { IsSealed: false, IsStatic: false, IsAbstract: false } declared && !HasDerivedType(files, root, declared.Name))
                        report.Add(type, 34, "unsealed, nothing derives from " + declared.Name);
                    break;
                case StructDeclarationSyntax type:
                    if (model.GetDeclaredSymbol(type) is INamedTypeSymbol { IsReadOnly: false } value && AreAllFieldsReadonly(value))
                        report.Add(type, 31, "every field is readonly, the struct is not");
                    break;
                case AnonymousFunctionExpressionSyntax lambda:
                    string captured = CapturedBy(lambda, model);
                    if (captured.Length > 0) report.Add(lambda, 1, "lambda captures " + captured);
                    break;
                case IdentifierNameSyntax { IsVar: true } name:
                    if (name.Parent is VariableDeclarationSyntax or DeclarationExpressionSyntax or ForEachStatementSyntax or RefTypeSyntax) report.Add(name, 51, "var");
                    break;
            }
            if (node is ExpressionSyntax expression) CheckExpression(expression, model, report);
        }

        static void CheckExpression(ExpressionSyntax expression, SemanticModel model, Report report)
        {
            if (expression is InvocationExpressionSyntax call && model.GetSymbolInfo(call).Symbol is IMethodSymbol called && IsLinq(called))
                report.Add(call.Expression is MemberAccessExpressionSyntax access ? access.Name : call, 29, "LINQ " + called.Name);
            if (expression is MemberAccessExpressionSyntax member) CheckDefensiveCopy(member, model, report);
            if (expression is ImplicitObjectCreationExpressionSyntax) report.Add(expression, 51, "target-typed new");
            if (IsEmptyList(expression, model)) report.Add(expression, 7, "List without capacity");

            Conversion conversion = model.GetConversion(expression);
            if (conversion.IsBoxing && !IsConcatenated(expression, model) && expression.FirstAncestorOrSelf<AttributeSyntax>() == null)
            {
                Microsoft.CodeAnalysis.TypeInfo info = model.GetTypeInfo(expression);
                report.Add(expression, 35, "boxes " + info.Type?.Name + " as " + info.ConvertedType?.Name);
            }
            if (conversion.IsMethodGroup && model.GetSymbolInfo(expression).Symbol is IMethodSymbol { IsStatic: false } method)
                report.Add(expression, 1, "new delegate for " + method.Name);
        }

        // A non-readonly member called through an in parameter, a readonly field or a ref readonly local copies the struct.
        static void CheckDefensiveCopy(MemberAccessExpressionSyntax access, SemanticModel model, Report report)
        {
            IMethodSymbol? run = model.GetSymbolInfo(access).Symbol switch
            {
                IMethodSymbol { ReducedFrom: null } method => method,
                IPropertySymbol property => property.GetMethod,
                _ => null
            };
            if (run == null || run.IsStatic || run.IsReadOnly) return;
            if (run.ContainingType.TypeKind != TypeKind.Struct || run.ContainingType.IsReadOnly) return;
            bool isReadonlyPlace = model.GetSymbolInfo(access.Expression).Symbol switch
            {
                IParameterSymbol parameter => parameter.RefKind is RefKind.In or RefKind.RefReadOnlyParameter,
                IFieldSymbol field => field.IsReadOnly && !IsInConstructorOf(access, field, model),
                ILocalSymbol local => local.RefKind == RefKind.RefReadOnly,
                _ => false
            };
            if (isReadonlyPlace) report.Add(access, 31, "copies " + run.ContainingType.Name + " to call " + run.Name);
        }
        #endregion

        #region Questions
        static bool IsLinq(IMethodSymbol method)
        {
            INamedTypeSymbol? type = (method.ReducedFrom ?? method).ContainingType;
            return type != null && type.IsStatic && type.ContainingNamespace.ToDisplayString() == "System.Linq";
        }

        // The compiler calls ToString on a value joined to a string, so it is never boxed.
        static bool IsConcatenated(ExpressionSyntax expression, SemanticModel model) =>
            expression.Parent is BinaryExpressionSyntax { RawKind: (int)SyntaxKind.AddExpression } sum
            && model.GetTypeInfo(sum).Type?.SpecialType == SpecialType.System_String;

        static bool IsEmptyList(ExpressionSyntax expression, SemanticModel model)
        {
            if (expression is BaseObjectCreationExpressionSyntax creation)
            {
                if (creation.Initializer != null || (creation.ArgumentList != null && creation.ArgumentList.Arguments.Count > 0)) return false;
                return IsList(model.GetTypeInfo(creation).Type);
            }
            return expression is CollectionExpressionSyntax { Elements.Count: 0 } && IsList(model.GetTypeInfo(expression).ConvertedType);
        }

        static bool IsList(ITypeSymbol? type) =>
            type is INamedTypeSymbol { Name: "List", Arity: 1 } && type.ContainingNamespace.ToDisplayString() == "System.Collections.Generic";

        static bool AreAllFieldsReadonly(INamedTypeSymbol type)
        {
            int count = 0;
            foreach (ISymbol member in type.GetMembers())
            {
                if (member is not IFieldSymbol { IsStatic: false } field) continue;
                if (!field.IsReadOnly) return false;
                count++;
            }
            return count > 0;
        }

        static bool IsInConstructorOf(SyntaxNode node, IFieldSymbol field, SemanticModel model) =>
            model.GetEnclosingSymbol(node.SpanStart) is IMethodSymbol { MethodKind: MethodKind.Constructor or MethodKind.StaticConstructor } constructor
            && SymbolEqualityComparer.Default.Equals(constructor.ContainingType, field.ContainingType);

        // Compares simple names, so a class sharing its name with a derived-from one is not reported.
        static bool HasDerivedType(string[] files, string root, string name)
        {
            if (baseNames == null)
            {
                baseNames = new HashSet<string>(1024, StringComparer.Ordinal);
                for (int f = 0; f < files.Length; f++)
                {
                    SyntaxNode source = CSharpSyntaxTree.ParseText(File.ReadAllText(CodeDocs.ToFull(root, files[f]))).GetRoot();
                    foreach (SyntaxNode node in source.DescendantNodes())
                        if (node is BaseTypeSyntax type) baseNames.Add(SimpleNameOf(type.Type));
                }
            }
            return baseNames.Contains(name);
        }

        static string SimpleNameOf(TypeSyntax type) => type switch
        {
            QualifiedNameSyntax qualified => qualified.Right.Identifier.Text,
            SimpleNameSyntax simple => simple.Identifier.Text,
            _ => type.ToString()
        };

        // The first local, parameter or this the lambda closes over, or an empty string.
        static string CapturedBy(AnonymousFunctionExpressionSyntax lambda, SemanticModel model)
        {
            foreach (SyntaxNode node in lambda.Body.DescendantNodesAndSelf())
            {
                if (node is ThisExpressionSyntax or BaseExpressionSyntax) return "this";
                if (node is not SimpleNameSyntax name) continue;
                switch (model.GetSymbolInfo(name).Symbol)
                {
                    case ILocalSymbol { IsConst: false } local when IsDeclaredOutside(local, lambda):
                        return local.Name;
                    case IParameterSymbol parameter when IsDeclaredOutside(parameter, lambda):
                        return parameter.Name;
                    case IFieldSymbol or IPropertySymbol or IEventSymbol or IMethodSymbol { MethodKind: MethodKind.Ordinary }
                        when IsImplicitThis(name, model):
                        return "this";
                }
            }
            return "";
        }

        static bool IsDeclaredOutside(ISymbol symbol, SyntaxNode lambda)
        {
            ImmutableArray<SyntaxReference> references = symbol.DeclaringSyntaxReferences;
            return !references.IsEmpty && !lambda.Span.Contains(references[0].Span);
        }

        static bool IsImplicitThis(SimpleNameSyntax name, SemanticModel model)
        {
            if (model.GetSymbolInfo(name).Symbol!.IsStatic) return false;
            return name.Parent switch
            {
                MemberAccessExpressionSyntax access => access.Name != name,
                MemberBindingExpressionSyntax or NameColonSyntax or ExpressionColonSyntax or QualifiedNameSyntax => false,
                AssignmentExpressionSyntax { Parent: InitializerExpressionSyntax } assignment => assignment.Left != name,
                _ => true
            };
        }

        static bool IsChanged(ReadOnlySpan<LineRange> lines, int line)
        {
            for (int i = 0; i < lines.Length; i++)
                if (line >= lines[i].from && line <= lines[i].to) return true;
            return false;
        }
        #endregion

        struct LineRange
        {
            public string file;
            public int from;
            public int to;
            public bool isScanned;
        }

        // Prints one file's leads, one per rule and line.
        sealed class Report
        {
            readonly string file;
            readonly LineRange[] lines;
            readonly SyntaxTree tree;
            readonly HashSet<long> printed = new HashSet<long>(64);

            public Report(string file, LineRange[] lines, SyntaxTree tree)
            {
                this.file = file;
                this.lines = lines;
                this.tree = tree;
            }

            public bool HasChange(SyntaxNode node) => IsChanged(lines, LineOf(node));

            public void Add(SyntaxNode node, int rule, string what)
            {
                int line = LineOf(node);
                if (!IsChanged(lines, line) || !printed.Add((long)line << 8 | (uint)rule)) return;
                string code = tree.GetText().Lines[line - 1].ToString().Trim();
                if (code.Length > 100) code = code.Substring(0, 100);
                Console.Out.WriteLine(file + ":" + line + "  rule " + rule.ToString(CultureInfo.InvariantCulture).PadRight(3) + " " + what + MemberOf(node) + " | " + code);
            }

            int LineOf(SyntaxNode node) => tree.GetLineSpan(node.Span).StartLinePosition.Line + 1;

            static string MemberOf(SyntaxNode node) => node.FirstAncestorOrSelf<MemberDeclarationSyntax>() switch
            {
                MethodDeclarationSyntax method => ", in " + method.Identifier.Text,
                ConstructorDeclarationSyntax => ", in the constructor",
                PropertyDeclarationSyntax property => ", in " + property.Identifier.Text,
                _ => ""
            };
        }
    }
}
