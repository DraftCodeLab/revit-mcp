using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Emit;
using Microsoft.CodeAnalysis.Text;

#if NET8_0_OR_GREATER
using System.Runtime.CompilerServices;
using System.Runtime.Loader;
#endif

namespace RevitMCP.Shared.Scripting
{
    public class RoslynScriptEngine
    {
        private static readonly CSharpParseOptions ScriptParseOptions =
            CSharpParseOptions.Default.WithLanguageVersion(LanguageVersion.Latest);

        private static readonly ConcurrentDictionary<string, MetadataReference> _metadataReferenceCache =
            new ConcurrentDictionary<string, MetadataReference>(StringComparer.OrdinalIgnoreCase);

#if !NET8_0_OR_GREATER
        private static readonly ConcurrentDictionary<string, MethodInfo> _cachedMethods = new ConcurrentDictionary<string, MethodInfo>();
#endif

        public ExecuteScriptResult Execute(
            string rawCode,
            IScriptExecutionContext context,
            Dictionary<string, object>? arguments = null,
            string? sourcePath = null)
        {
            var sw = Stopwatch.StartNew();
            var result = new ExecuteScriptResult
            {
                ScriptPath = string.IsNullOrWhiteSpace(sourcePath) ? null : sourcePath
            };

            try
            {
                if (rawCode == null)
                {
                    throw new RoslynCompilationException("Compilation failed:\nScript code cannot be null.");
                }

                if (context == null)
                {
                    throw new ArgumentNullException(nameof(context));
                }

                string completeCode = PrepareSourceCode(rawCode, sourcePath);
                object? returnValue = ExecutePreparedCode(completeCode, sourcePath, context, arguments);

                sw.Stop();
                result.Success = true;
                result.ReturnValue = returnValue;
                result.ExecutionTimeMs = sw.ElapsedMilliseconds;
                AttachContextDiagnostics(result, context, includeAffectedElements: true);
            }
            catch (TargetInvocationException ex)
            {
                sw.Stop();
                Exception inner = ex.InnerException ?? ex;
                result.Success = false;
                result.ErrorCode = "SCRIPT_EXECUTION_ERROR";
                result.ErrorMessage = $"{inner.GetType().Name}: {inner.Message}\n{inner.StackTrace}";
                result.ExecutionTimeMs = sw.ElapsedMilliseconds;
                AttachContextDiagnostics(result, context, includeAffectedElements: false);
            }
            catch (RoslynCompilationException ex)
            {
                sw.Stop();
                result.Success = false;
                result.ErrorCode = "SCRIPT_COMPILATION_ERROR";
                result.ErrorMessage = ex.Message;
                result.ExecutionTimeMs = sw.ElapsedMilliseconds;
            }
            catch (Exception ex)
            {
                sw.Stop();
                result.Success = false;
                result.ErrorCode = "SCRIPT_INTERNAL_ERROR";
                result.ErrorMessage = $"{ex.GetType().Name}: {ex.Message}\n{ex.StackTrace}";
                result.ExecutionTimeMs = sw.ElapsedMilliseconds;
            }

            return result;
        }

        private static void AttachContextDiagnostics(
            ExecuteScriptResult result,
            IScriptExecutionContext context,
            bool includeAffectedElements)
        {
            result.ConsoleOutput = string.Join(Environment.NewLine, context.GetLogs());

            if (includeAffectedElements)
            {
                result.AffectedElementIds = new List<long>(context.GetAffectedElementIds());
            }

            var warnings = context.GetWarnings();
            if (warnings.Count > 0) result.Warnings = new List<WarningRecord>(warnings);

            var dialogs = context.GetCapturedDialogs();
            if (dialogs.Count > 0) result.CapturedDialogs = new List<CapturedDialogRecord>(dialogs);

            if (context is IScriptToolAwareContext toolAware)
            {
                var toolCalls = toolAware.GetToolCalls();
                if (toolCalls.Count > 0)
                {
                    result.ToolCalls = new List<ScriptToolCallRecord>(toolCalls);
                }

                var images = toolAware.GetImages();
                if (images.Count > 0)
                {
                    result.Images = new List<ScriptImageRecord>(images);
                }
            }
        }

        private static string PrepareSourceCode(string rawCode, string? sourcePath = null)
        {
            string normalizedCode = rawCode.Length > 0 && rawCode[0] == '\uFEFF'
                ? rawCode.Substring(1)
                : rawCode;

            SyntaxTree parsedTree = CSharpSyntaxTree.ParseText(normalizedCode, options: ScriptParseOptions);
            CompilationUnitSyntax root = parsedTree.GetCompilationUnitRoot();

            if (IsFullClassScript(root))
            {
                return normalizedCode;
            }

            string lineLabel = SanitizeLineLabel(sourcePath);

            var loadedAssemblies = AppDomain.CurrentDomain.GetAssemblies();
            bool hasRevitApi = loadedAssemblies.Any(a => string.Equals(a.GetName().Name, "RevitAPI", StringComparison.OrdinalIgnoreCase));
            bool hasPluginContext = hasRevitApi && loadedAssemblies.Any(a => string.Equals(a.GetName().Name, "RevitMCP.Plugin", StringComparison.OrdinalIgnoreCase));
            string contextTypeName = hasPluginContext ? "IRevitScriptContext" : "IScriptExecutionContext";

            var spansToBlank = new List<TextSpan>();
            var defineDirectives = new List<(int LineNumber, string Text)>();
            var globalUsings = new List<(int LineNumber, string Text)>();
            var regularUsings = new List<(int LineNumber, string Text)>();
            var hoistedTypes = new List<(int LineNumber, string Text)>();

            // 1. Collect leading #define / #undef directives so they remain before the first token in the file.
            int firstTokenPos = root.GetFirstToken().SpanStart;
            foreach (SyntaxTrivia trivia in root.DescendantTrivia(descendIntoTrivia: true))
            {
                if (trivia.SpanStart > firstTokenPos)
                {
                    break;
                }

                if (trivia.IsKind(SyntaxKind.DefineDirectiveTrivia) || trivia.IsKind(SyntaxKind.UndefDirectiveTrivia))
                {
                    SyntaxNode? structure = trivia.GetStructure();
                    if (structure != null)
                    {
                        TextSpan span = structure.Span;
                        int lineNumber = parsedTree.GetLineSpan(span).StartLinePosition.Line + 1;
                        defineDirectives.Add((lineNumber, normalizedCode.Substring(span.Start, span.Length)));
                        spansToBlank.Add(span);
                    }
                }
            }

            // 2. Collect genuine top-level using directives (aliases, static, global, multiline, with comments).
            //    Anything inside strings, comments, or inactive #if blocks is not in root.Usings.
            foreach (UsingDirectiveSyntax usingDirective in root.Usings)
            {
                TextSpan span = usingDirective.Span;
                int lineNumber = parsedTree.GetLineSpan(span).StartLinePosition.Line + 1;
                string directiveText = normalizedCode.Substring(span.Start, span.Length);

                if (usingDirective.GlobalKeyword.IsKind(SyntaxKind.GlobalKeyword))
                {
                    globalUsings.Add((lineNumber, directiveText));
                }
                else
                {
                    regularUsings.Add((lineNumber, directiveText));
                }

                spansToBlank.Add(span);
            }

            // 3. Collect top-level helper type/delegate declarations in a top-level script
            //    (e.g. record/class/static class extension methods) so they can live in RevitMCP.Dynamic.
            foreach (MemberDeclarationSyntax member in root.Members)
            {
                if (member is BaseTypeDeclarationSyntax || member is DelegateDeclarationSyntax)
                {
                    TextSpan span = member.Span;
                    int lineNumber = parsedTree.GetLineSpan(span).StartLinePosition.Line + 1;
                    hoistedTypes.Add((lineNumber, normalizedCode.Substring(span.Start, span.Length)));
                    spansToBlank.Add(span);
                }
            }

            string bodyCode = BlankSpansPreservingLineEndings(normalizedCode, spansToBlank);

            var sb = new StringBuilder(normalizedCode.Length + 1024);

            foreach (var def in defineDirectives)
            {
                sb.AppendLine(def.Text);
            }

            if (globalUsings.Count > 0)
            {
                foreach (var u in globalUsings)
                {
                    sb.AppendLine($"#line {u.LineNumber} \"{lineLabel}\"");
                    sb.AppendLine(u.Text);
                }
                sb.AppendLine("#line default");
            }

            sb.AppendLine("using System;");
            sb.AppendLine("using System.IO;");
            sb.AppendLine("using System.Linq;");
            sb.AppendLine("using System.Collections;");
            sb.AppendLine("using System.Collections.Generic;");
            sb.AppendLine("using System.Text;");
            sb.AppendLine("using System.Diagnostics;");
            sb.AppendLine("using System.Text.Json;");
            sb.AppendLine("using RevitMCP.Shared.Commands;");
            sb.AppendLine("using RevitMCP.Shared.Scripting;");

            if (hasRevitApi)
            {
                sb.AppendLine("using Autodesk.Revit.DB;");
                sb.AppendLine("using Autodesk.Revit.UI;");
                sb.AppendLine("using Autodesk.Revit.ApplicationServices;");
                sb.AppendLine("using Autodesk.Revit.DB.Architecture;");
                sb.AppendLine("using Autodesk.Revit.DB.Structure;");
                sb.AppendLine("using Autodesk.Revit.DB.Mechanical;");
                sb.AppendLine("using Autodesk.Revit.DB.Plumbing;");
                sb.AppendLine("using Autodesk.Revit.DB.Electrical;");
                if (hasPluginContext)
                {
                    sb.AppendLine("using RevitMCP.Plugin.Scripting;");
                }
            }

            if (regularUsings.Count > 0)
            {
                foreach (var u in regularUsings)
                {
                    sb.AppendLine($"#line {u.LineNumber} \"{lineLabel}\"");
                    sb.AppendLine(u.Text);
                }
                sb.AppendLine("#line default");
            }

            sb.AppendLine();
            sb.AppendLine("namespace RevitMCP.Dynamic");
            sb.AppendLine("{");
            sb.AppendLine("    public class ScriptHost");
            sb.AppendLine("    {");
            sb.AppendLine($"        public {contextTypeName} Context {{ get; set; }} = null!;");
            sb.AppendLine("        public Dictionary<string, object>? Args { get; set; }");
            sb.AppendLine($"        public {contextTypeName} context => Context;");
            sb.AppendLine("        public Dictionary<string, object>? args => Args;");
            sb.AppendLine("        public IRevitToolsFacade Tools => (Context as IScriptToolAwareContext)?.Tools");
            sb.AppendLine("            ?? throw new InvalidOperationException(\"Tools facade is not available in this script context.\");");
            sb.AppendLine();
            if (hasPluginContext)
            {
                sb.AppendLine("        public UIApplication App => Context.App;");
                sb.AppendLine("        public UIApplication UIApplication => Context.App;");
                sb.AppendLine("        public UIDocument? UIDoc => Context.UIDoc;");
                sb.AppendLine("        public UIDocument? UIDocument => Context.UIDoc;");
                sb.AppendLine("        public Document? Doc => Context.Doc;");
                sb.AppendLine("        public Document? Document => Context.Doc;");
                sb.AppendLine("        public void UseDocument(Document? doc) => Context.UseDocument(doc);");
                sb.AppendLine("        public void AddAffectedElements(IEnumerable<long> elementIds) => Context.AddAffectedElements(elementIds);");
                sb.AppendLine("        public void AddAffectedElements(IEnumerable<ElementId> elementIds) => Context.AddAffectedElements(elementIds);");
                sb.AppendLine("        public T WithTransaction<T>(string name, Func<T> action) => Context.WithTransaction(name, action);");
                sb.AppendLine("        public void WithTransaction(string name, Action action) => Context.WithTransaction(name, action);");
                sb.AppendLine("        public T WithTransaction<T>(Func<T> action) => Context.WithTransaction(action);");
                sb.AppendLine("        public void WithTransaction(Action action) => Context.WithTransaction(action);");
                sb.AppendLine("        public T WithTransactionGroup<T>(string name, Func<T> action) => Context.WithTransactionGroup(name, action);");
                sb.AppendLine("        public void WithTransactionGroup(string name, Action action) => Context.WithTransactionGroup(name, action);");
            }
            sb.AppendLine("        public void Print(object? msg) => Context.Print(msg?.ToString() ?? \"\");");
            sb.AppendLine("        public void Log(object? msg) => Context.Print(msg?.ToString() ?? \"\");");
            sb.AppendLine();
            sb.AppendLine("        public object? Execute()");
            sb.AppendLine("        {");
            sb.AppendLine($"#line 1 \"{lineLabel}\"");
            sb.Append(bodyCode);
            if (bodyCode.Length == 0 || (bodyCode[bodyCode.Length - 1] != '\n' && bodyCode[bodyCode.Length - 1] != '\r'))
            {
                sb.AppendLine();
            }
            sb.AppendLine("#line default");
            sb.AppendLine("#line hidden");
            sb.AppendLine("            return null;");
            sb.AppendLine("        }");
            sb.AppendLine("    }");
            sb.AppendLine();
            sb.AppendLine("    public static class DynamicScript");
            sb.AppendLine("    {");
            sb.AppendLine($"        public static object? Run({contextTypeName} context, Dictionary<string, object>? args)");
            sb.AppendLine("        {");
            sb.AppendLine("            var host = new ScriptHost { Context = context, Args = args };");
            sb.AppendLine("            return host.Execute();");
            sb.AppendLine("        }");
            sb.AppendLine("    }");

            if (hoistedTypes.Count > 0)
            {
                sb.AppendLine();
                foreach (var typeDecl in hoistedTypes)
                {
                    sb.AppendLine($"#line {typeDecl.LineNumber} \"{lineLabel}\"");
                    sb.AppendLine(typeDecl.Text);
                }
                sb.AppendLine("#line default");
            }

            sb.AppendLine("}");

            return sb.ToString();
        }

        private static bool IsFullClassScript(CompilationUnitSyntax root)
        {
            if (root.Members.OfType<GlobalStatementSyntax>().Any())
            {
                return false;
            }

            return root.Members.Any(m =>
                m is BaseNamespaceDeclarationSyntax ||
                m is BaseTypeDeclarationSyntax);
        }

        private static string SanitizeLineLabel(string? sourcePath)
        {
            if (string.IsNullOrWhiteSpace(sourcePath))
            {
                return "script.cs";
            }

            string cleaned = sourcePath!
                .Replace("\"", string.Empty)
                .Replace("\r", string.Empty)
                .Replace("\n", string.Empty)
                .Trim();

            return cleaned.Length == 0 ? "script.cs" : cleaned;
        }

        /// <summary>
        /// Replaces only the specified hoisted syntax spans with spaces while preserving every
        /// original line ending (\r / \n) and leaving every other character (including string literals)
        /// byte-for-byte untouched.
        /// </summary>
        private static string BlankSpansPreservingLineEndings(string source, List<TextSpan> spans)
        {
            if (spans.Count == 0 || source.Length == 0)
            {
                return source;
            }

            char[] chars = source.ToCharArray();
            foreach (TextSpan span in spans)
            {
                int start = Math.Max(0, span.Start);
                int end = Math.Min(chars.Length, span.End);
                for (int i = start; i < end; i++)
                {
                    if (chars[i] != '\r' && chars[i] != '\n')
                    {
                        chars[i] = ' ';
                    }
                }
            }

            return new string(chars);
        }

        private static object? ExecutePreparedCode(
            string sourceCode,
            string? sourcePath,
            IScriptExecutionContext context,
            Dictionary<string, object>? arguments)
        {
#if NET8_0_OR_GREATER
            var (peBytes, pdbBytes, assemblyName) = EmitScript(sourceCode, sourcePath);
            return ExecuteInCollectibleContext(assemblyName, peBytes, pdbBytes, context, arguments);
#else
            MethodInfo runMethod = CompileOrGetMethod(sourceCode, context.GetType(), sourcePath);
            return InvokeRunMethod(runMethod, context, arguments);
#endif
        }

#if NET8_0_OR_GREATER
        [MethodImpl(MethodImplOptions.NoInlining)]
        private static object? ExecuteInCollectibleContext(
            string assemblyName,
            byte[] peBytes,
            byte[] pdbBytes,
            IScriptExecutionContext context,
            Dictionary<string, object>? arguments)
        {
            var alc = new CollectibleAssemblyLoadContext(assemblyName);
            try
            {
                Assembly loadedAssembly;
                using (var peStream = new MemoryStream(peBytes))
                using (var pdbStream = new MemoryStream(pdbBytes))
                {
                    loadedAssembly = alc.LoadFromStream(peStream, pdbStream);
                }

                MethodInfo runMethod = ResolveRunMethod(loadedAssembly, context.GetType());
                return InvokeRunMethod(runMethod, context, arguments);
            }
            finally
            {
                alc.Unload();
            }
        }
#else
        private static MethodInfo CompileOrGetMethod(string sourceCode, Type contextType, string? sourcePath = null)
        {
            string hash = ComputeSha256((contextType.FullName ?? string.Empty) + "\0" + sourceCode);
            if (_cachedMethods.TryGetValue(hash, out var cachedMethod))
            {
                return cachedMethod;
            }

            var (peBytes, pdbBytes, _) = EmitScript(sourceCode, sourcePath);
            Assembly loadedAssembly;
            try
            {
                loadedAssembly = Assembly.Load(peBytes, pdbBytes);
            }
            catch (Exception caughtEx)
            {
                RevitMCP.Shared.Diagnostics.ExceptionTrace.Log("RoslynScriptEngine", caughtEx);
                loadedAssembly = Assembly.Load(peBytes);
            }

            MethodInfo runMethod = ResolveRunMethod(loadedAssembly, contextType);
            _cachedMethods.TryAdd(hash, runMethod);
            return runMethod;
        }
#endif

        private static MethodInfo ResolveRunMethod(Assembly loadedAssembly, Type contextType)
        {
            Type? dynamicScriptType = loadedAssembly.GetType("RevitMCP.Dynamic.DynamicScript");
            if (dynamicScriptType != null)
            {
                MethodInfo? dynamicRun = SelectSingleRunMethod(new[] { dynamicScriptType }, contextType);
                if (dynamicRun != null)
                {
                    return dynamicRun;
                }
            }

            Type[] allTypes = GetLoadableTypes(loadedAssembly);
            MethodInfo? resolved = SelectSingleRunMethod(allTypes, contextType);
            if (resolved == null)
            {
                throw new InvalidOperationException(
                    "Could not find a public static 'Run' entry point matching " +
                    "(IScriptExecutionContext context, Dictionary<string, object>? args) or (IScriptExecutionContext context).");
            }

            return resolved;
        }

        private static MethodInfo? SelectSingleRunMethod(IEnumerable<Type> types, Type contextType)
        {
            var twoArgMatches = new List<MethodInfo>();
            var oneArgMatches = new List<MethodInfo>();

            foreach (Type type in types)
            {
                if (type == null) continue;

                MethodInfo[] methods;
                try
                {
                    methods = type.GetMethods(BindingFlags.Public | BindingFlags.Static | BindingFlags.DeclaredOnly);
                }
                catch (Exception caughtEx)
                {
                    RevitMCP.Shared.Diagnostics.ExceptionTrace.Log("RoslynScriptEngine", caughtEx);
                    continue;
                }

                foreach (MethodInfo method in methods)
                {
                    if (!string.Equals(method.Name, "Run", StringComparison.Ordinal))
                    {
                        continue;
                    }

                    if (method.IsGenericMethodDefinition || method.ContainsGenericParameters)
                    {
                        continue;
                    }

                    ParameterInfo[] parameters = method.GetParameters();
                    if (parameters.Length == 2 &&
                        IsSupportedContextParameter(parameters[0].ParameterType, contextType) &&
                        IsSupportedArgsParameter(parameters[1].ParameterType))
                    {
                        twoArgMatches.Add(method);
                    }
                    else if (parameters.Length == 1 &&
                             IsSupportedContextParameter(parameters[0].ParameterType, contextType))
                    {
                        oneArgMatches.Add(method);
                    }
                }
            }

            List<MethodInfo> candidates = twoArgMatches.Count > 0 ? twoArgMatches : oneArgMatches;
            if (candidates.Count == 0)
            {
                return null;
            }

            if (candidates.Count == 1)
            {
                return candidates[0];
            }

            string candidateList = string.Join(", ", candidates.Select(FormatMethodSignature));
            throw new InvalidOperationException(
                $"Ambiguous script entry point: multiple matching public static 'Run' methods found ({candidateList}). " +
                "Keep a single matching entry point or define 'RevitMCP.Dynamic.DynamicScript.Run'.");
        }

        private static bool IsSupportedContextParameter(Type paramType, Type runtimeContextType)
        {
            if (paramType == typeof(object))
            {
                return false;
            }

            return typeof(IScriptExecutionContext).IsAssignableFrom(paramType) &&
                   paramType.IsAssignableFrom(runtimeContextType);
        }

        private static bool IsSupportedArgsParameter(Type paramType)
        {
            return paramType == typeof(Dictionary<string, object>) ||
                   paramType == typeof(IDictionary<string, object>) ||
                   paramType == typeof(IReadOnlyDictionary<string, object>);
        }

        private static object? InvokeRunMethod(
            MethodInfo runMethod,
            IScriptExecutionContext context,
            Dictionary<string, object>? arguments)
        {
            int paramCount = runMethod.GetParameters().Length;
            object?[] invokeArgs = paramCount == 1
                ? new object?[] { context }
                : new object?[] { context, arguments };
            return runMethod.Invoke(null, invokeArgs);
        }

        private static Type[] GetLoadableTypes(Assembly assembly)
        {
            try
            {
                return assembly.GetTypes();
            }
            catch (ReflectionTypeLoadException ex)
            {
                return ex.Types.Where(t => t != null).Cast<Type>().ToArray();
            }
        }

        private static string FormatMethodSignature(MethodInfo method)
        {
            string typeName = method.DeclaringType?.FullName ?? "<global>";
            string paramList = string.Join(", ", method.GetParameters().Select(p => p.ParameterType.Name));
            return $"{typeName}.{method.Name}({paramList})";
        }

        private static (byte[] PeBytes, byte[] PdbBytes, string AssemblyName) EmitScript(string sourceCode, string? sourcePath = null)
        {
            string treePath = SanitizeLineLabel(sourcePath);
            SyntaxTree syntaxTree = CSharpSyntaxTree.ParseText(sourceCode, options: ScriptParseOptions, path: treePath, encoding: Encoding.UTF8);
            string assemblyName = $"RevitMCP_Script_{Guid.NewGuid():N}";

            var references = new List<MetadataReference>();
            var addedAssemblyNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var addedPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            // Ensure fundamental runtime references are always present
            var coreAssemblies = new[]
            {
                typeof(object).Assembly,
                typeof(Console).Assembly,
                typeof(Enumerable).Assembly,
                typeof(IScriptExecutionContext).Assembly,
                typeof(Microsoft.CSharp.RuntimeBinder.Binder).Assembly,
                typeof(System.Text.Json.JsonSerializer).Assembly
            };

            foreach (var asm in coreAssemblies)
            {
                TryAddReference(asm, references, addedAssemblyNames, addedPaths, requireAllowlist: false);
            }

            foreach (var assembly in AppDomain.CurrentDomain.GetAssemblies())
            {
                TryAddReference(assembly, references, addedAssemblyNames, addedPaths, requireAllowlist: true);
            }

            var specificDiagnostics = new Dictionary<string, ReportDiagnostic>
            {
                { "CS0122", ReportDiagnostic.Suppress },
                { "CS0433", ReportDiagnostic.Suppress }
            };

            var compilationOptions = new CSharpCompilationOptions(
                OutputKind.DynamicallyLinkedLibrary,
                optimizationLevel: OptimizationLevel.Release,
                assemblyIdentityComparer: DesktopAssemblyIdentityComparer.Default)
                .WithSpecificDiagnosticOptions(specificDiagnostics);

            var compilation = CSharpCompilation.Create(
                assemblyName,
                new[] { syntaxTree },
                references,
                compilationOptions);

            using (var peStreamOut = new MemoryStream())
            using (var pdbStreamOut = new MemoryStream())
            {
                var emitOptions = new EmitOptions(debugInformationFormat: DebugInformationFormat.PortablePdb);
                EmitResult emitResult = compilation.Emit(peStreamOut, pdbStreamOut, options: emitOptions);

                if (!emitResult.Success)
                {
                    var failures = emitResult.Diagnostics
                        .Where(diagnostic => diagnostic.IsWarningAsError || diagnostic.Severity == DiagnosticSeverity.Error)
                        .Select(d =>
                        {
                            var span = d.Location.GetMappedLineSpan();
                            int line = span.StartLinePosition.Line + 1;
                            int col = span.StartLinePosition.Character + 1;
                            string filePrefix = string.IsNullOrEmpty(span.Path) ? string.Empty : $"{span.Path}:";
                            return $"{d.Id} [{filePrefix}line {line}, col {col}]: {d.GetMessage()}";
                        });

                    string errorList = string.Join(Environment.NewLine, failures);
                    throw new RoslynCompilationException($"Compilation failed:\n{errorList}");
                }

                return (peStreamOut.ToArray(), pdbStreamOut.ToArray(), assemblyName);
            }
        }

        private static void TryAddReference(
            Assembly assembly,
            List<MetadataReference> references,
            HashSet<string> addedAssemblyNames,
            HashSet<string> addedPaths,
            bool requireAllowlist)
        {
            try
            {
                if (assembly.IsDynamic || string.IsNullOrWhiteSpace(assembly.Location))
                {
                    return;
                }

                string? simpleName = assembly.GetName().Name;
                if (string.IsNullOrWhiteSpace(simpleName))
                {
                    return;
                }

                if (requireAllowlist && !IsAllowedScriptReference(simpleName))
                {
                    return;
                }

                if (!addedAssemblyNames.Add(simpleName!) || !addedPaths.Add(assembly.Location))
                {
                    return;
                }

                if (!File.Exists(assembly.Location))
                {
                    return;
                }

                MetadataReference metadataRef = _metadataReferenceCache.GetOrAdd(
                    assembly.Location,
                    static path => MetadataReference.CreateFromFile(path));
                references.Add(metadataRef);
            }
            catch (Exception caughtEx)
            {
                RevitMCP.Shared.Diagnostics.ExceptionTrace.Log("RoslynScriptEngine", caughtEx);
                // Ignore inaccessible assemblies
            }
        }

        public static bool IsAllowedScriptReference(string? simpleAssemblyName)
        {
            if (string.IsNullOrWhiteSpace(simpleAssemblyName))
            {
                return false;
            }

            string name = simpleAssemblyName!.Trim();

            if (name.Equals("mscorlib", StringComparison.OrdinalIgnoreCase) ||
                name.Equals("netstandard", StringComparison.OrdinalIgnoreCase) ||
                name.Equals("System", StringComparison.OrdinalIgnoreCase) ||
                name.StartsWith("System.", StringComparison.OrdinalIgnoreCase) ||
                name.Equals("Microsoft.CSharp", StringComparison.OrdinalIgnoreCase) ||
                name.Equals("WindowsBase", StringComparison.OrdinalIgnoreCase) ||
                name.Equals("PresentationCore", StringComparison.OrdinalIgnoreCase) ||
                name.Equals("PresentationFramework", StringComparison.OrdinalIgnoreCase) ||
                name.Equals("AdWindows", StringComparison.OrdinalIgnoreCase) ||
                name.StartsWith("RevitAPI", StringComparison.OrdinalIgnoreCase) ||
                name.StartsWith("RevitMCP.", StringComparison.OrdinalIgnoreCase) ||
                name.Equals("Newtonsoft.Json", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            return false;
        }

        private static string ComputeSha256(string input)
        {
            using var sha256 = SHA256.Create();
            byte[] bytes = sha256.ComputeHash(Encoding.UTF8.GetBytes(input));
            return BitConverter.ToString(bytes).Replace("-", "").ToLowerInvariant();
        }
    }

#if NET8_0_OR_GREATER
    public class CollectibleAssemblyLoadContext : AssemblyLoadContext
    {
        public CollectibleAssemblyLoadContext(string name) : base(name, isCollectible: true)
        {
        }

        protected override Assembly? Load(AssemblyName assemblyName)
        {
            return null; // Resolve from default context
        }
    }
#endif

    public class RoslynCompilationException : Exception
    {
        public RoslynCompilationException(string message) : base(message)
        {
        }
    }
}
