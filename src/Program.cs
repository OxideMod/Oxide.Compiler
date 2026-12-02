using Oxide.CompilerServices;
using Serilog;
using Serilog.Core;

namespace Oxide.Compiler;

public static class Program
{
    public static int Main(string[] args)
    {
        CompilerSettings settings = CompilerSettings.Parse(args);
        if (settings.PipeName.Length == 0)
        {
            Console.Error.WriteLine($"Oxide.Compiler is started by Oxide, {CompilerSwitches.Pipe} is missing");
            return 1;
        }

        using Logger logger = new LoggerConfiguration()
            .MinimumLevel.Is(settings.LogLevel)
            .WriteTo.File(settings.LogFile, rollOnFileSizeLimit: true, fileSizeLimitBytes: 5000000,
                retainedFileCountLimit: 5, shared: true)
            .CreateLogger();

        try
        {
            OxideResolver resolver = new OxideResolver(logger, settings.LibraryDirectory);
            CompilationService compilationService = new CompilationService(logger, resolver);
            using CompilerWorker worker = new CompilerWorker(logger, settings, compilationService);
            return worker.Run();
        }
        catch (Exception exception)
        {
            logger.Fatal(exception, "The compiler stopped because of an error");
            return 1;
        }
    }
}
