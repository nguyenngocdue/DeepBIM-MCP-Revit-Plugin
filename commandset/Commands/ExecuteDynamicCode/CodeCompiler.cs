using System.IO;
using System.Reflection;
using System.Runtime.ExceptionServices;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Emit;
using Microsoft.CodeAnalysis.Text;
using Newtonsoft.Json;
#if NET
using System.Runtime.Loader;
#endif

namespace RevitMCPCommandSet.Commands.ExecuteDynamicCode
{
    public sealed class CodeDiagnostic
    {
        [JsonProperty("line")]
        public int? Line { get; set; }

        [JsonProperty("column")]
        public int? Column { get; set; }

        [JsonProperty("id")]
        public string Id { get; set; }

        [JsonProperty("message")]
        public string Message { get; set; }
    }

    public sealed class CompileException : Exception
    {
        public IReadOnlyList<CodeDiagnostic> Diagnostics { get; }

        public CompileException(IReadOnlyList<CodeDiagnostic> diagnostics)
            : base("Code compilation error:\n" + string.Join("\n", diagnostics.Select(d =>
                d.Line.HasValue ? $"Line {d.Line}, col {d.Column}: {d.Id} {d.Message}" : $"{d.Id} {d.Message}")))
        {
            Diagnostics = diagnostics;
        }
    }

    /// <summary>
    /// A compiled snippet. Dispose after the call so .NET 8+ can unload its assembly.
    /// </summary>
    public sealed class CompiledCode : IDisposable
    {
        private readonly MethodInfo _method;
#if NET
        private AssemblyLoadContext _context;

        internal CompiledCode(MethodInfo method, AssemblyLoadContext context)
        {
            _method = method;
            _context = context;
        }
#else
        internal CompiledCode(MethodInfo method)
        {
            _method = method;
        }
#endif

        public object Invoke(object[] arguments)
        {
            try
            {
                return _method.Invoke(null, arguments);
            }
            catch (TargetInvocationException ex) when (ex.InnerException != null)
            {
                ExceptionDispatchInfo.Capture(ex.InnerException).Throw();
                throw;
            }
        }

        public void Dispose()
        {
#if NET
            _context?.Unload();
            _context = null;
#endif
        }
    }

    /// <summary>
    /// Compiles a method body written against Revit API into an in-memory assembly.
    /// Variables in scope: uiapp, uidoc, doc (alias document), parameters, args, print.
    /// </summary>
    public static class CodeCompiler
    {
        public const string SnippetPath = "snippet.cs";
        private const int MaxDiagnostics = 20;

        private static readonly string[] DefaultUsings =
        {
            "System",
            "System.Collections.Generic",
            "System.Linq",
            "System.Text",
            "Autodesk.Revit.DB",
            "Autodesk.Revit.DB.Architecture",
            "Autodesk.Revit.DB.Mechanical",
            "Autodesk.Revit.DB.Structure",
            "Autodesk.Revit.UI",
            "Autodesk.Revit.UI.Selection",
            "Newtonsoft.Json.Linq",
        };

        private static readonly Regex UsingDirective = new Regex(
            @"^\s*using\s+(static\s+)?[A-Za-z_][\w.]*(\s*=\s*[A-Za-z_][\w.]*)?\s*;\s*$",
            RegexOptions.Compiled);

        private static readonly Regex SnippetLine = new Regex(
            Regex.Escape(SnippetPath) + @":line (\d+)", RegexOptions.Compiled);

        private static readonly object ReferenceLock = new object();
        private static List<MetadataReference> _references;
        private static int _referenceSourceCount = -1;

        public static CompiledCode Compile(string code, IEnumerable<string> extraUsings)
        {
            var text = BuildSource(code, extraUsings);
            var tree = CSharpSyntaxTree.ParseText(
                SourceText.From(text, Encoding.UTF8),
                new CSharpParseOptions(LanguageVersion.Latest),
                path: "wrapper.cs");

            var compilation = CSharpCompilation.Create(
                "AIGeneratedCode_" + Guid.NewGuid().ToString("N"),
                new[] { tree },
                References(),
                new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, optimizationLevel: OptimizationLevel.Debug));

            using (var pe = new MemoryStream())
            using (var pdb = new MemoryStream())
            {
                var emitted = compilation.Emit(pe, pdb, options: new EmitOptions(debugInformationFormat: DebugInformationFormat.PortablePdb));
                if (!emitted.Success)
                {
                    throw new CompileException(emitted.Diagnostics
                        .Where(d => d.Severity == DiagnosticSeverity.Error)
                        .Take(MaxDiagnostics)
                        .Select(ToDiagnostic)
                        .ToList());
                }

                pe.Position = 0;
                pdb.Position = 0;
#if NET
                var context = new ScriptLoadContext();
                var assembly = context.LoadFromStream(pe, pdb);
                return new CompiledCode(EntryPoint(assembly), context);
#else
                var assembly = Assembly.Load(pe.ToArray(), pdb.ToArray());
                return new CompiledCode(EntryPoint(assembly));
#endif
            }
        }

        /// <summary>Line in the caller's snippet where a runtime exception was thrown, if known.</summary>
        public static int? RuntimeLine(Exception ex)
        {
            var match = SnippetLine.Match(ex.StackTrace ?? string.Empty);
            return match.Success ? int.Parse(match.Groups[1].Value) : (int?)null;
        }

        private static string BuildSource(string code, IEnumerable<string> extraUsings)
        {
            var usings = new List<string>();
            foreach (var u in DefaultUsings.Concat(extraUsings ?? Enumerable.Empty<string>()))
            {
                var name = (u ?? string.Empty).Trim();
                if (name.StartsWith("using ", StringComparison.Ordinal)) name = name.Substring(6);
                name = name.TrimEnd(';').Trim();
                if (name.Length > 0) usings.Add("using " + name + ";");
            }

            // Leading using directives are lifted out of the method body; they become
            // blank lines so snippet line numbers stay the caller's line numbers.
            var lines = code.Replace("\r\n", "\n").Split('\n');
            for (var i = 0; i < lines.Length; i++)
            {
                var trimmed = lines[i].Trim();
                if (trimmed.Length == 0 || trimmed.StartsWith("//", StringComparison.Ordinal)) continue;
                if (!UsingDirective.IsMatch(lines[i])) break;
                usings.Add(trimmed);
                lines[i] = string.Empty;
            }

            var sb = new StringBuilder();
            foreach (var u in usings.Distinct(StringComparer.Ordinal)) sb.AppendLine(u);
            sb.AppendLine("namespace AIGeneratedCode");
            sb.AppendLine("{");
            sb.AppendLine("    public static class CodeExecutor");
            sb.AppendLine("    {");
            sb.AppendLine("        public static object Execute(Autodesk.Revit.UI.UIApplication uiapp, Autodesk.Revit.UI.UIDocument uidoc, Autodesk.Revit.DB.Document doc, object[] parameters, Newtonsoft.Json.Linq.JObject args, System.Action<object> print)");
            sb.AppendLine("        {");
            sb.AppendLine("            var document = doc;");
            sb.AppendLine($"#line 1 \"{SnippetPath}\"");
            sb.AppendLine(string.Join("\n", lines));
            sb.AppendLine("#line default");
            sb.AppendLine("#pragma warning disable CS0162");
            sb.AppendLine("            return null;");
            sb.AppendLine("        }");
            sb.AppendLine("    }");
            sb.AppendLine("}");
            return sb.ToString();
        }

        private static CodeDiagnostic ToDiagnostic(Diagnostic d)
        {
            var span = d.Location.GetMappedLineSpan();
            var inSnippet = span.IsValid && span.Path == SnippetPath;
            return new CodeDiagnostic
            {
                Line = inSnippet ? span.StartLinePosition.Line + 1 : (int?)null,
                Column = inSnippet ? span.StartLinePosition.Character + 1 : (int?)null,
                Id = d.Id,
                Message = d.GetMessage(),
            };
        }

        private static MethodInfo EntryPoint(Assembly assembly) =>
            assembly.GetType("AIGeneratedCode.CodeExecutor").GetMethod("Execute");

        private static List<MetadataReference> References()
        {
            var loaded = AppDomain.CurrentDomain.GetAssemblies()
                .Where(a => !a.IsDynamic && !string.IsNullOrEmpty(LocationOf(a)))
                .ToList();

            lock (ReferenceLock)
            {
                if (_references != null && loaded.Count == _referenceSourceCount) return _references;

                _references = loaded
                    .GroupBy(a => a.GetName().Name, StringComparer.OrdinalIgnoreCase)
                    .Select(g => g.OrderByDescending(a => a.GetName().Version).First())
                    .Select(a => (MetadataReference)MetadataReference.CreateFromFile(a.Location))
                    .ToList();
                _referenceSourceCount = loaded.Count;
                return _references;
            }
        }

        private static string LocationOf(Assembly assembly)
        {
            try
            {
                return assembly.Location;
            }
            catch (NotSupportedException)
            {
                return null;
            }
        }

#if NET
        private sealed class ScriptLoadContext : AssemblyLoadContext
        {
            public ScriptLoadContext() : base("AIGeneratedCode", isCollectible: true)
            {
            }

            // Revit 2026+ isolates add-ins in their own contexts, so resolve against
            // whatever is already loaded instead of the default context only.
            protected override Assembly Load(AssemblyName name) =>
                AppDomain.CurrentDomain.GetAssemblies()
                    .Where(a => !a.IsDynamic && string.Equals(a.GetName().Name, name.Name, StringComparison.OrdinalIgnoreCase))
                    .OrderByDescending(a => a.GetName().Version)
                    .FirstOrDefault();
        }
#endif
    }
}
