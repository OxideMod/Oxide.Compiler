using Oxide.CompilerServices;
using Serilog.Events;

namespace Oxide.Compiler;

public sealed class CompilerSettings
{
    public string PipeName { get; private set; } = string.Empty;

    public int ParentProcessId { get; private set; }

    public string LibraryDirectory { get; private set; } = AppContext.BaseDirectory;

    public string LogFile { get; private set; } = Path.Combine(Environment.CurrentDirectory, "oxide.compiler.log");

    public LogEventLevel LogLevel { get; private set; } = LogEventLevel.Information;

    public static CompilerSettings Parse(string[] args)
    {
        CompilerSettings settings = new CompilerSettings();

        for (int i = 0; i + 1 < args.Length; i++)
        {
            string value = args[i + 1];
            switch (args[i])
            {
                case CompilerSwitches.Pipe:
                    settings.PipeName = value;
                    break;

                case CompilerSwitches.Parent:
                    int.TryParse(value, out int processId);
                    settings.ParentProcessId = processId;
                    break;

                case CompilerSwitches.Libraries:
                    settings.LibraryDirectory = value;
                    break;

                case CompilerSwitches.LogFile:
                    settings.LogFile = value;
                    break;

                case CompilerSwitches.Verbosity:
                    if (Enum.TryParse(value, true, out LogEventLevel level))
                    {
                        settings.LogLevel = level;
                    }

                    break;

                default:
                    continue;
            }

            i++;
        }

        return settings;
    }
}
