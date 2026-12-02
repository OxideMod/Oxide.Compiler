using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Reflection;
using System.Text;
using Oxide.CompilerServices;
using Serilog;

namespace Oxide.Compiler;

public sealed class CompilerWorker : IDisposable
{
    private const int ConnectTimeoutMilliseconds = 30000;

    private readonly ILogger _logger;
    private readonly CompilerSettings _settings;
    private readonly CompilationService _compilationService;
    private readonly ReferenceCache _referenceCache = new ReferenceCache();
    private readonly BlockingCollection<CompileJob> _jobs = new BlockingCollection<CompileJob>();
    private readonly ManualResetEventSlim _shutdown = new ManualResetEventSlim();
    private MessageConnection? _connection;
    private int _exitCode;

    private sealed class CompileJob
    {
        public int Id;
        public CompilerData Data = null!;
    }

    public CompilerWorker(ILogger logger, CompilerSettings settings, CompilationService compilationService)
    {
        _logger = logger;
        _settings = settings;
        _compilationService = compilationService;
    }

    // Returns the process exit code once the compiler is told to shut down.
    public int Run()
    {
        string version = GetVersion();
        _logger.Information("Starting compiler v{0}, log level {1}", version, _settings.LogLevel);

        Console.CancelKeyPress += OnCancelKeyPress;
        WatchParentProcess();
        if (_shutdown.IsSet)
        {
            return 0;
        }

        Thread worker = new Thread(CompileJobs);
        worker.IsBackground = true;
        worker.Priority = ThreadPriority.BelowNormal;
        worker.CurrentCulture = CultureInfo.InvariantCulture;
        worker.Name = "Compile worker";
        worker.Start();

        _connection = MessageConnection.Connect(_settings.PipeName, ConnectTimeoutMilliseconds, OnReceived, OnClosed);

        CompilerMessage ready = new CompilerMessage();
        ready.Type = MessageType.Ready;
        ready.Payload = Encoding.UTF8.GetBytes(version);
        Send(ready);

        _shutdown.Wait();
        return _exitCode;
    }

    public void Dispose()
    {
        _jobs.CompleteAdding();
        if (_connection != null)
        {
            _connection.Dispose();
        }
    }

    private static string GetVersion()
    {
        Assembly assembly = Assembly.GetExecutingAssembly();
        AssemblyInformationalVersionAttribute? attribute = assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>();
        if (attribute == null)
        {
            return assembly.GetName().Version!.ToString();
        }

        // The SDK appends "+<commit>" to the version.
        return attribute.InformationalVersion.Split('+')[0];
    }

    private void OnCancelKeyPress(object? sender, ConsoleCancelEventArgs args)
    {
        args.Cancel = true;
        RequestShutdown("Ctrl+C");
    }

    private void WatchParentProcess()
    {
        if (_settings.ParentProcessId <= 0)
        {
            _logger.Warning("Parent process is not defined, compiler may stay open if parent is improperly shutdown");
            return;
        }

        try
        {
            Process parentProcess = Process.GetProcessById(_settings.ParentProcessId);
            parentProcess.EnableRaisingEvents = true;
            parentProcess.Exited += OnParentExited;

            if (parentProcess.HasExited)
            {
                RequestShutdown("parent process exited");
                return;
            }

            _logger.Information("Watching parent process ([{0}] {1}) for shutdown", parentProcess.Id, parentProcess.ProcessName);
        }
        catch (ArgumentException)
        {
            RequestShutdown("parent process exited");
        }
        catch (Exception exception)
        {
            _logger.Error(exception, "Failed to attach to parent process, compiler may stay open if parent is improperly shutdown");
        }
    }

    private void OnParentExited(object? sender, EventArgs args)
    {
        RequestShutdown("parent process shutdown");
    }

    // Runs on the connection's reader thread. References are resolved here, in the order the jobs were sent,
    // because a job may refer to bytes that an earlier job carried.
    private void OnReceived(CompilerMessage message)
    {
        if (message.Type != MessageType.Data)
        {
            return;
        }

        CompilerData data;
        try
        {
            data = PayloadSerializer.ReadCompilerData(message.Payload);
        }
        catch (InvalidDataException exception)
        {
            _logger.Error("Unable to decode compile job {0}: {1}", message.Id, exception.Message);
            Send(CompilationService.ErrorMessage(message.Id, $"Invalid compile job payload: {exception.Message}"));
            return;
        }

        if (!_referenceCache.Resolve(data, out string missingReference))
        {
            string error = $"Reference {missingReference} not sent on this connection";
            _logger.Error("Unable to compile job {0}: {1}", message.Id, error);
            Send(CompilationService.ErrorMessage(message.Id, error));
            return;
        }

        CompileJob job = new CompileJob();
        job.Id = message.Id;
        job.Data = data;
        _jobs.Add(job);
    }

    private void OnClosed(ConnectionCloseReason reason, Exception? exception)
    {
        if (reason == ConnectionCloseReason.ProtocolMismatch)
        {
            _logger.Fatal(exception!.Message);
            _exitCode = (int)CompilerExitCode.ProtocolMismatch;
        }
        else if (reason == ConnectionCloseReason.CorruptFrame)
        {
            _logger.Fatal("Received a corrupt frame: {0}", exception!.Message);
            _exitCode = (int)CompilerExitCode.CorruptFrame;
        }

        RequestShutdown("message stream closed");
    }

    private void CompileJobs()
    {
        foreach (CompileJob job in _jobs.GetConsumingEnumerable())
        {
            Send(_compilationService.Compile(job.Id, job.Data));
        }
    }

    private void Send(CompilerMessage message)
    {
        try
        {
            _connection!.Send(message);
        }
        catch (Exception exception)
        {
            _logger.Error("Error sending message to server: {0}", exception.Message);
        }
    }

    private void RequestShutdown(string source)
    {
        _logger.Information("Shutting down: {0}", source);
        _shutdown.Set();
    }
}
