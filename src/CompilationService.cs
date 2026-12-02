using System.Diagnostics;
using System.Runtime;
using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Emit;
using Microsoft.CodeAnalysis.Text;
using Oxide.CompilerServices;
using Serilog;
using Serilog.Events;

namespace Oxide.Compiler;

public class CompilationService
{
    private static readonly EmitOptions EmitOptions = new(debugInformationFormat: DebugInformationFormat.PortablePdb);

    private readonly ILogger _logger;
    private readonly OxideResolver _oxideResolver;

    public CompilationService(ILogger logger, OxideResolver oxideResolver)
    {
        _logger = logger;
        _oxideResolver = oxideResolver;
    }

    public CompilerMessage Compile(int id, CompilerData compilerData)
    {
        Stopwatch stopwatch = Stopwatch.StartNew();
        _logger.Information($"Starting compilation of job id {id} | Total Plugins: {compilerData.SourceFiles.Length}");

        if (_logger.IsEnabled(LogEventLevel.Debug))
        {
            _logger.Debug(DescribeJob(compilerData));
        }

        try
        {
            List<CompilerError> errors = new();
            CompilationResult compilationResult = new();
            int compiled = CompileSources(compilerData, errors, compilationResult);
            compilationResult.Errors = errors.ToArray();

            CompilerMessage message = new()
            {
                Id = id,
                Type = MessageType.Data,
                Payload = PayloadSerializer.Write(compilationResult)
            };

            if (compilationResult.Data.Length > 0)
            {
                _logger.Information($"Successfully compiled {compiled}/{compilerData.SourceFiles.Length} plugins for job {id} in {stopwatch.ElapsedMilliseconds}ms");
            }
            else
            {
                _logger.Error($"Failed to compile job {id} in {stopwatch.ElapsedMilliseconds}ms");
            }

            return message;
        }
        catch (Exception exception)
        {
            _logger.Error(exception, $"Error while compiling job {id}");
            return ErrorMessage(id, $"An error occurred while compiling: {exception}");
        }
    }

    internal static CompilerMessage ErrorMessage(int id, string message)
    {
        CompilerError error = new CompilerError();
        error.Message = message;

        CompilerMessage reply = new CompilerMessage();
        reply.Id = id;
        reply.Type = MessageType.Error;
        reply.Payload = PayloadSerializer.Write(new[] { error });
        return reply;
    }

    private static LanguageVersion GetLanguageVersion(CompilerLanguageVersion version)
    {
        return version switch
        {
            CompilerLanguageVersion.Preview => LanguageVersion.Preview,
            CompilerLanguageVersion.V15 => LanguageVersion.CSharp15,
            CompilerLanguageVersion.V14 => LanguageVersion.CSharp14,
            CompilerLanguageVersion.V13 => LanguageVersion.CSharp13,
            CompilerLanguageVersion.V12 => LanguageVersion.CSharp12,
            CompilerLanguageVersion.V11 => LanguageVersion.CSharp11,
            CompilerLanguageVersion.V10 => LanguageVersion.CSharp10,
            CompilerLanguageVersion.V9 => LanguageVersion.CSharp9,
            CompilerLanguageVersion.V8 => LanguageVersion.CSharp8,
            CompilerLanguageVersion.V7 => LanguageVersion.CSharp7,
            CompilerLanguageVersion.V6 => LanguageVersion.CSharp6,
            CompilerLanguageVersion.V5 => LanguageVersion.CSharp5,
            CompilerLanguageVersion.V4 => LanguageVersion.CSharp4,
            CompilerLanguageVersion.V3 => LanguageVersion.CSharp3,
            CompilerLanguageVersion.V2 => LanguageVersion.CSharp2,
            CompilerLanguageVersion.V1 => LanguageVersion.CSharp1,
            _ => LanguageVersion.Latest
        };
    }

    private static string DescribeJob(CompilerData compilerData)
    {
        StringBuilder details = new();
        details.Append($"Settings[CSVersion: {GetLanguageVersion(compilerData.Version)}, Debug: {compilerData.Debug}, Preprocessor: {string.Join(", ", compilerData.Preprocessor)}]");
        AppendFiles(details, "Reference Files:", compilerData.ReferenceFiles);
        AppendFiles(details, "Plugin Files:", compilerData.SourceFiles);
        return details.ToString();
    }

    private static void AppendFiles(StringBuilder details, string title, CompilerFile[] files)
    {
        if (files.Length == 0)
        {
            return;
        }

        details.AppendLine().Append(title);
        for (int i = 0; i < files.Length; i++)
        {
            CompilerFile file = files[i];
            details.AppendLine().Append($"  - [{i + 1}] {Path.GetFileName(file.Name)}({file.Data?.Length ?? 0})");
        }
    }

    private int CompileSources(CompilerData compilerData, List<CompilerError> errors,
        CompilationResult compilationResult)
    {
        try
        {
            if (compilerData.SourceFiles.Length == 0)
            {
                throw new ArgumentException("No source files provided", nameof(compilerData.SourceFiles));
            }

            HashSet<MetadataReference> references = new();
            foreach (CompilerFile referenceFile in compilerData.ReferenceFiles)
            {
                string extension = Path.GetExtension(referenceFile.Name);
                if (extension != ".dll" && extension != ".exe")
                {
                    _logger.Warning("Ignoring unhandled project reference: {0}", Path.GetFileName(referenceFile.Name));
                    continue;
                }

                references.Add(_oxideResolver.GetOrAddReference(referenceFile));
            }

            _logger.Debug("Added {0} project references", references.Count);

            List<SyntaxTree> syntaxTrees = new();
            CSharpParseOptions parseOptions = new(GetLanguageVersion(compilerData.Version),
                preprocessorSymbols: compilerData.Preprocessor);

            foreach (CompilerFile compilerFile in compilerData.SourceFiles)
            {
                if (compilerFile.Data == null)
                {
                    throw new ArgumentException($"Source file {Path.GetFileName(compilerFile.Name)} has no data");
                }

                SourceText sourceText = SourceText.From(compilerFile.Data, compilerFile.Data.Length, Encoding.UTF8);
                syntaxTrees.Add(CSharpSyntaxTree.ParseText(sourceText, parseOptions, Path.GetFullPath(compilerFile.Name)));
            }

            _logger.Debug("Added {0} plugins to the project", syntaxTrees.Count);

            CSharpCompilationOptions compilationOptions = new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary,
                    metadataReferenceResolver: _oxideResolver, allowUnsafe: true, deterministic: true,
                    optimizationLevel: compilerData.Debug ? OptimizationLevel.Debug : OptimizationLevel.Release)
                .WithAssemblyIdentityComparer(DesktopAssemblyIdentityComparer.Default);

            string assemblyName = Path.GetRandomFileName();
            CSharpCompilation compilation = CSharpCompilation.Create(assemblyName, syntaxTrees, references,
                compilationOptions);

            compilationResult.Name = assemblyName;

            return CompileProject(compilation, errors, compilationResult);
        }
        finally
        {
            _oxideResolver.Cleanup();

            GCSettings.LargeObjectHeapCompactionMode = GCLargeObjectHeapCompactionMode.CompactOnce;
            GC.Collect(GC.MaxGeneration, GCCollectionMode.Aggressive, true, true);
        }
    }

    private int CompileProject(CSharpCompilation compilation, List<CompilerError> errors,
        CompilationResult compilationResult)
    {
        using MemoryStream peStream = new();
        using MemoryStream pdbStream = new();

        EmitResult result = compilation.Emit(peStream, pdbStream, options: EmitOptions);

        if (result.Success)
        {
            compilationResult.Data = peStream.ToArray();
            compilationResult.Symbols = pdbStream.ToArray();
            return compilation.SyntaxTrees.Length;
        }

        bool modified = false;

        foreach (Diagnostic diagnostic in result.Diagnostics)
        {
            string diagnosticMessage = diagnostic.GetMessage();

            _logger.Debug("[{0}] [{1}] Diagnostic - {2}", diagnostic.Id, diagnostic.Severity, diagnosticMessage);

            if (diagnostic.Severity != DiagnosticSeverity.Error)
            {
                continue;
            }

            SyntaxTree? syntaxTree = diagnostic.Location.SourceTree;
            if (syntaxTree == null)
            {
                if (!errors.Exists(existing => existing.File.Length == 0 && existing.Message == diagnosticMessage))
                {
                    CompilerError error = new CompilerError();
                    error.Message = diagnosticMessage;
                    errors.Add(error);

                    _logger.Error($"[{diagnostic.Id}] {diagnosticMessage}");
                }

                continue;
            }

            string fileName = Path.GetFileNameWithoutExtension(syntaxTree.FilePath);
            FileLinePositionSpan lineSpan = diagnostic.Location.GetLineSpan();
            int line = lineSpan.StartLinePosition.Line + 1;
            int position = lineSpan.StartLinePosition.Character + 1;

            errors.Add(new CompilerError
            {
                Message = $"{diagnosticMessage} at {line}:{position}",
                File = fileName,
                Line = line,
                Position = position
            });

            if (compilation.SyntaxTrees.Contains(syntaxTree))
            {
                compilation = compilation.RemoveSyntaxTrees(syntaxTree);

                _logger.Error("Failed to compile {0} - {1} (L: {2} | P: {3}) | Removing from project",
                    fileName, diagnosticMessage, line, position);

                modified = true;
            }
        }

        if (modified && compilation.SyntaxTrees.Length > 0)
        {
            return CompileProject(compilation, errors, compilationResult);
        }

        return 0;
    }
}
