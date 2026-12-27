using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using ModelContextProtocol.Server;
using ModelContextProtocol;
using System.ComponentModel;
using OwlCore.Storage;
using OwlCore.Storage.System.IO;
using OwlCore.Storage.Mcp;
using System.Text;
using System.Collections.Concurrent;
using ModelContextProtocol.Protocol;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Reflection;
using OwlCore.Diagnostics;
using OwlCore.Kubo;
using Ipfs.Http;
using OwlCore.Extensions;
using Ipfs;
using Ipfs.CoreApi;
using CommunityToolkit.Diagnostics;
using System.Runtime.InteropServices;
using OwlCore.Storage.Memory;
using System.Threading.RateLimiting;

var startTime = DateTime.Now;

// Cancellation
var cancellationTokenSource = new CancellationTokenSource();
var cancellationToken = cancellationTokenSource.Token;
McpServerShutdownTool.CancellationTokenSource = cancellationTokenSource;

Console.CancelKeyPress += (sender, eventArgs) =>
{
    eventArgs.Cancel = true;
    cancellationTokenSource.Cancel();
};

// Ensure proper UTF-8 encoding for console output
Console.OutputEncoding = Encoding.UTF8;
Console.InputEncoding = Encoding.UTF8;

// Working data
var appData = new SystemFolder(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData));
var owlCoreFolder = (SystemFolder)await appData.CreateFolderAsync("OwlCore", overwrite: false, cancellationToken);
var ocKuboFolder = (SystemFolder)await owlCoreFolder.CreateFolderAsync("Kubo", overwrite: false, cancellationToken);
var storageFolder = (SystemFolder)await owlCoreFolder.CreateFolderAsync("Storage", overwrite: false, cancellationToken);
var mcpWorkingFolder = (SystemFolder)await storageFolder.CreateFolderAsync("Mcp", overwrite: false, cancellationToken);

Logger.LogInformation($"Using data folder at {owlCoreFolder.Id}");

var builder = Host.CreateApplicationBuilder(args);
builder.Logging.AddConsole(consoleLogOptions =>
{
    // Configure all logs to go to stderr
    consoleLogOptions.LogToStandardErrorThreshold = Microsoft.Extensions.Logging.LogLevel.Trace;
});

// Clone the MCP SDK's own default JsonSerializerOptions and inject our source-gen context.
// This ensures the SDK's built-in resolvers (McpJsonUtilities, AIJsonUtilities) remain present
// while also making our custom record types (DriveInfoResult, etc.) serializable.
var jsonOptions = new System.Text.Json.JsonSerializerOptions(McpJsonUtilities.DefaultOptions);
jsonOptions.TypeInfoResolverChain.Add(MountSerializerContext.Default);

// Register tools programmatically — no [McpServerTool] or [McpServerToolType] attributes needed.
// McpServerTool.Create(MethodInfo, options) handles static methods; trimmer preserves them via DynamicDependency.
var toolOptions = new McpServerToolCreateOptions { SerializerOptions = jsonOptions };
var tools = new List<McpServerTool>();
RegisterToolsFrom(typeof(StorageTools), toolOptions, tools);
RegisterToolsFrom(typeof(StorageWriteTools), toolOptions, tools);
RegisterToolsFrom(typeof(TimeTool), toolOptions, tools);
RegisterToolsFrom(typeof(McpServerShutdownTool), toolOptions, tools);
RegisterToolsFrom(typeof(FileLauncherTool), toolOptions, tools);
RegisterToolsFrom(typeof(IpfsGetCidTool), toolOptions, tools);

builder.Services
    .AddMcpServer()
    .WithStdioServerTransport()
    .WithTools(tools);

// Uses the 2-param Create(MethodInfo, McpServerToolCreateOptions) overload for static methods.
[System.Diagnostics.CodeAnalysis.DynamicDependency(System.Diagnostics.CodeAnalysis.DynamicallyAccessedMemberTypes.PublicMethods, typeof(StorageTools))]
[System.Diagnostics.CodeAnalysis.DynamicDependency(System.Diagnostics.CodeAnalysis.DynamicallyAccessedMemberTypes.PublicMethods, typeof(StorageWriteTools))]
[System.Diagnostics.CodeAnalysis.DynamicDependency(System.Diagnostics.CodeAnalysis.DynamicallyAccessedMemberTypes.PublicMethods, typeof(TimeTool))]
[System.Diagnostics.CodeAnalysis.DynamicDependency(System.Diagnostics.CodeAnalysis.DynamicallyAccessedMemberTypes.PublicMethods, typeof(FileLauncherTool))]
[System.Diagnostics.CodeAnalysis.DynamicDependency(System.Diagnostics.CodeAnalysis.DynamicallyAccessedMemberTypes.PublicMethods, typeof(IpfsGetCidTool))]
static void RegisterToolsFrom(
    [System.Diagnostics.CodeAnalysis.DynamicallyAccessedMembers(System.Diagnostics.CodeAnalysis.DynamicallyAccessedMemberTypes.PublicMethods)] Type toolType,
    McpServerToolCreateOptions options,
    List<McpServerTool> tools)
{
    foreach (var method in toolType.GetMethods(System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.DeclaredOnly))
    {
        if (method.IsSpecialName) continue;
        tools.Add(McpServerTool.Create(method, (object?)null, options));
    }
}

// Logging
var logFile = await mcpWorkingFolder.CreateFileAsync($"OwlCore.Storage.Mcp.{startTime.Ticks}.log", overwrite: false, cancellationToken);
var logStream = await logFile.OpenWriteAsync(cancellationToken);
using var logWriter = new StreamWriter(logStream) { AutoFlush = true };
Logger.MessageReceived += Logger_MessageReceived;
void Logger_MessageReceived(object? sender, LoggerMessageEventArgs e)
{
    if (e.Level == OwlCore.Diagnostics.LogLevel.Trace)
        return;

    // Set console color based on log level
    var originalColor = Console.ForegroundColor;
    switch (e.Level)
    {
        case OwlCore.Diagnostics.LogLevel.Warning:
            Console.ForegroundColor = ConsoleColor.Yellow;
            break;
        case OwlCore.Diagnostics.LogLevel.Error:
        case OwlCore.Diagnostics.LogLevel.Critical:
            Console.ForegroundColor = ConsoleColor.Red;
            break;
    }

    try
    {
        var msg = $"+{Math.Round((DateTime.Now - startTime).TotalMilliseconds)}ms {Path.GetFileNameWithoutExtension(e.CallerFilePath)} {e.CallerMemberName}  [{e.Level}] {e.Exception} {e.Message}";
        logWriter.WriteLine(msg);
        logWriter.Flush();

        if (e.Level == OwlCore.Diagnostics.LogLevel.Error || e.Level == OwlCore.Diagnostics.LogLevel.Critical)
            Console.Error.WriteLine(msg);
    }
    finally
    {
        // Always restore the original color
        Console.ForegroundColor = originalColor;
    }
}

/* Custom startup args
Move closing comment up to enable (fully or partially) 
var customStartupArgs = "";
args = customStartupArgs.Split(' ').ToArray();
*/

AppDomain.CurrentDomain.UnhandledException += (object sender, UnhandledExceptionEventArgs e) => Logger.LogError(e.ExceptionObject?.ToString() ?? "Error message not found", e.ExceptionObject as Exception);
AppDomain.CurrentDomain.FirstChanceException += (object? sender, System.Runtime.ExceptionServices.FirstChanceExceptionEventArgs e) => Logger.LogError(e.Exception?.ToString() ?? "Error message not found", e.Exception);
TaskScheduler.UnobservedTaskException += (object? sender, UnobservedTaskExceptionEventArgs e) => { Logger.LogError(e.Exception?.ToString() ?? "Error message not found", e.Exception); e.SetObserved(); };

// Set up KuboBootstrapper and IpfsClient
var userProfileFolder = new SystemFolder(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile));
var kuboRepoFolder = (SystemFolder)await userProfileFolder.CreateFolderAsync(".ipfs", overwrite: false, cancellationToken);
var kubo = new KuboBootstrapper(kuboRepoFolder.Path)
{
    BinaryWorkingFolder = ocKuboFolder,
    LaunchConflictMode = BootstrapLaunchConflictMode.Attach,
    ApiUri = new Uri("http://127.0.0.1:5001"),
    GatewayUri = new Uri("http://127.0.0.1:8080"),
    ApiUriMode = ConfigMode.UseExisting,
    GatewayUriMode = ConfigMode.UseExisting,
};

await kubo.StartAsync();

// Initialize protocol registry with IPFS client
ProtocolRegistry.Initialize(kubo.Client);

// Initialize storage system and restore mounts before starting the server
await ProtocolRegistry.EnsureInitializedAsync(cancellationToken);

await builder.Build().RunAsync(cancellationToken);

// [McpServerToolType]
public static class EchoTool
{
    [Description("Echoes the message back to the client.")]
    public static string Echo(string message) => $"hello {message}";
}

public static class McpServerShutdownTool
{
    public static CancellationTokenSource? CancellationTokenSource { get; set; }

    [Description("Shuts down the entire OwlCore.Storage MCP server. The MCP client harness may or may not support auto-restart.")]
    public static void Shutdown([Description("Some harnesses need a non-graceful exit with an error code to auto-restart. Do not guess, ask if not known, ask to proceduralize once known.")] bool nonGraceful)
    {
        if (nonGraceful)
        {
            Environment.Exit(-1);
            return;
        }

        Guard.IsNotNull(CancellationTokenSource);
        CancellationTokenSource.Cancel();
    }
}

public static class TimeTool
{
    private static RateLimiter _timeCallRateLimiter = new SlidingWindowRateLimiter(new()
    {
        AutoReplenishment = true,
        PermitLimit = 2, // 2 not 1 to allow for "check after nearby approaching deadline" comparison.
        QueueLimit = 0,
        SegmentsPerWindow = 10,
        Window = TimeSpan.FromSeconds(10),
    });

    [Description("Gets the current date and time, optionally before and after a delay. Rate limited to two time checks (including failed attempts) per sliding window of size 10 seconds. Two checks per sliding window enables \"check after nearby approaching deadline\" comparison.")]
    public static async Task<string> Time([Description("If not null, sleeps this duration then reports time after delay. Minimum 5s, exclude/null for instant time check.")] int? sleepMs = null)
    {
        try
        {
            if (sleepMs is { } sleepMsVal)
            {
                // Use new variable name so name doesn't appear as ".Value" from nullable. 
                Guard.IsGreaterThanOrEqualTo(sleepMsVal, 5000);
                Guard.IsLessThan(sleepMsVal, 60000);
            }

            // Ensure caller does not spam time checks
            using var rateLimitInnerLease = _timeCallRateLimiter.AttemptAcquire();
            if (!rateLimitInnerLease.IsAcquired)
            {
                var rateLimitedMsg = $"Rate limited: You've called the time tool too quickly";
                var retryMsg = "Please orient intension without spam, wait, and try again later";
                var sleepMsg = sleepMs is not null ? "Sleep request not honored" : "";

                string[] exMsgs = sleepMs is not null ? [rateLimitedMsg, sleepMsg, retryMsg] : [rateLimitedMsg, retryMsg];
                throw new McpException(string.Join(". ", exMsgs));
            }

            var preDelay = $"{DateTime.Now:D} {DateTime.Now:G}";

            if (sleepMs is not null)
            {
                await Task.Delay(sleepMs.Value);
            }

            var postDelay = $"{DateTime.Now:D} {DateTime.Now:G}";
            if (sleepMs is not null)
            {
                return $"""
            Before sleep: {preDelay}
            Now: {postDelay}
            """;
            }
            else
            {
                return $"{postDelay}";
            }
        }
        catch (McpException) { throw; }
        catch (ArgumentException ex)
        {
            throw new McpException($"Failed: {ex.Message}", ex, McpErrorCode.InvalidParams);
        }
        catch (Exception ex)
        {
            throw new McpException($"Failed: {ex.Message}", ex, McpErrorCode.InternalError);
        }
    }
}

// [McpServerToolType]
public static class UuidTool
{
    [Description("Generates a new UUID.")]
    public static string GenerateUuid() => Guid.NewGuid().ToString();
}

// [McpServerToolType]
public static class CalculatorTool
{
    [Description("Adds two numbers together.")]
    public static double Add(double a, double b) => a + b;

    [Description("Subtracts the second number from the first.")]
    public static double Subtract(double a, double b) => a - b;

    [Description("Multiplies two numbers.")]
    public static double Multiply(double a, double b) => a * b;

    [Description("Divides the first number by the second.")]
    public static double Divide(double a, double b) => b != 0 ? a / b : throw new ArgumentException("Division by zero is not allowed");
}

/// <summary>

/// Determines how start_file launches the target.
/// </summary>
public enum StartMode
{
    /// <summary>
    /// Execute a binary/script with captured stdio. The fileId must point to an executable file (not a folder).
    /// Returns { exitCode, stdout, stderr, timedOut }.
    /// </summary>
    ExecuteShellBinary,

    /// <summary>
    /// Open a file (document, image, audio, video, etc.) in the default GUI application. Fire-and-forget, no stdio capture.
    /// </summary>
    LaunchGraphicalApplication,
}

public static class FileLauncherTool
{
    [Description($"Process.Start a specific {nameof(fileId)} using either {nameof(StartMode)}.{nameof(StartMode.ExecuteShellBinary)} (0) to run/execute a shell binary/command with captured stdio (returns exitCode/stdout/stderr) or {nameof(StartMode)}.{nameof(StartMode.LaunchGraphicalApplication)} (1) to open a file in the default GUI app. Not recommended for storage reads or writes. Protocol scheme aliases are supported and encouraged for brevity.")]
    public static async Task<StartResult> Start(
        [Description($"Informs how to Process.Start the given {nameof(fileId)}. Valid values: 0 = {nameof(StartMode)}.{nameof(StartMode.ExecuteShellBinary)} to execute a binary with captured stdio; 1 = {nameof(StartMode)}.{nameof(StartMode.LaunchGraphicalApplication)} to open a document/media/app in the default GUI handler. Do not pass out-of-range values.")] StartMode fileIdStartMode,
        [Description($"The ID of the binary file to {nameof(StartMode)}.{nameof(StartMode.ExecuteShellBinary)} or {nameof(StartMode)}.{nameof(StartMode.LaunchGraphicalApplication)} per {nameof(fileIdStartMode)}. This MUST be a file (never folder). This MUST NOT contain any {nameof(processArguments)}. File is copied to local storage if non-local file is given. Protocol scheme aliases are supported and encouraged for brevity.")] string fileId,
        [Description("Arguments passed to the started process. Storage aliases embedded inline are resolved before launch, e.g. \"diff -- customalias://relative/path/file.md\".")] string processArguments = "",
        [Description("Working directory for the process to start in. May be any locally browse-able protocol alias; aliases are resolved to full paths before launch.")] string? processWorkingDirectory = null,
        [Description($"Text to write to stdin. Only used with {nameof(StartMode)}.{nameof(StartMode.ExecuteShellBinary)}.")] string? processStdin = null,
        [Description($"Timeout in ms for {nameof(StartMode)}.{nameof(StartMode.ExecuteShellBinary)}. Default 30000. Ignored for {nameof(StartMode)}.{nameof(StartMode.LaunchGraphicalApplication)}.")] int processStartTimeoutMs = 30000,
        [Description($"Shell verb for {nameof(StartMode)}.{nameof(StartMode.LaunchGraphicalApplication)} (e.g. 'open'). Ignored for {nameof(StartMode)}.{nameof(StartMode.ExecuteShellBinary)}.")] string? processStartVerb = null,
        [Description("When async is true, the tool call will not wait for the process to exit before returning. Instead, the mcp server child process stays alive in the background with stdio routed to `memory://tools/start/{pid}/` (or children of exact folderId = `ProcessStdioMemoryPersistFolderId`) until it exits or is killed.")] bool async = false,
        [Description("Whether to overwrite the local copy of a started non-local file. Default false.")] bool overwrite = false)
    {
        try
        {
            if (!Enum.IsDefined(fileIdStartMode))
            {
                var validModes = string.Join(", ", Enum.GetValues<StartMode>().Select(mode => $"{(int)mode} ({mode})"));
                throw new McpException(
                    $"Invalid {nameof(fileIdStartMode)} value '{(int)fileIdStartMode}'. Valid values are: {validModes}. " +
                    $"Use 0 for {nameof(StartMode.ExecuteShellBinary)} or 1 for {nameof(StartMode.LaunchGraphicalApplication)}; sentinel and out-of-range values are not supported.",
                    McpErrorCode.InvalidParams);
            }

            if (string.IsNullOrWhiteSpace(fileId))
                throw new McpException("File ID cannot be empty", McpErrorCode.InvalidParams);

            // Reject bare command names — must be a storage ID
            if (!fileId.Contains('/') && !fileId.Contains('\\') && !fileId.Contains("://"))
                throw new McpException(
                    $"'{fileId}' is not a valid storage ID. Provide the full filesystem ID (e.g., '/usr/bin/{fileId}') or a protocol ID (e.g., 'mfs://{fileId}'). " +
                    $"Bare command names are not supported.",
                    McpErrorCode.InvalidParams);

            // ExecuteShellBinary: fileId MUST be an executable binary, not a document/data file.
            // The model often confuses this — it passes a document as fileId and puts the real command in cliArguments.
            if (fileIdStartMode == StartMode.ExecuteShellBinary)
            {
                var fileExtLower = Path.GetExtension(fileId).ToLowerInvariant();
                // Known non-executable extensions → the model is confused about what fileId means
                var nonExecutableExtensions = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
                {
                    ".md", ".txt", ".json", ".xml", ".yaml", ".yml", ".toml", ".csv", ".tsv",
                    ".html", ".htm", ".css", ".js", ".ts", ".jsx", ".tsx",
                    ".png", ".jpg", ".jpeg", ".gif", ".bmp", ".svg", ".webp", ".ico",
                    ".mp3", ".wav", ".flac", ".ogg", ".aac", ".m4a",
                    ".mp4", ".mkv", ".avi", ".mov", ".webm",
                    ".pdf", ".doc", ".docx", ".xls", ".xlsx", ".ppt", ".pptx",
                    ".zip", ".tar", ".gz", ".bz2", ".xz", ".7z", ".rar",
                    ".cs", ".py", ".rb", ".java", ".go", ".rs", ".c", ".cpp", ".h", ".hpp",
                    ".log", ".ini", ".cfg", ".conf", ".env",
                };

                if (nonExecutableExtensions.Contains(fileExtLower))
                    throw new McpException(
                        $"WRONG USAGE: '{fileId}' is a {fileExtLower} file, not an executable binary. " +
                        $"In {nameof(StartMode.ExecuteShellBinary)} mode, fileId must be the EXECUTABLE BINARY to run (e.g., '/usr/bin/git'), " +
                        $"and cliArguments are the arguments TO that binary. " +
                        $"To open '{fileId}' in a GUI app, use mode={nameof(StartMode.LaunchGraphicalApplication)} instead. " +
                        $"Example: to run 'git add .', set fileId='/usr/bin/git' and cliArguments='add .'.",
                        McpErrorCode.InvalidParams);
            }

            // Resolve working directory — must be a local filesystem directory
            if (processWorkingDirectory != null && processWorkingDirectory.Contains("://"))
            {
                var resolvedWd = ProtocolRegistry.ResolveAliasToFullId(processWorkingDirectory);
                if (Directory.Exists(resolvedWd))
                    processWorkingDirectory = resolvedWd;
                else
                    throw new McpException(
                        $"Working directory '{processWorkingDirectory}' resolved to '{resolvedWd}' which is not a local filesystem directory.",
                        McpErrorCode.InvalidParams);
            }

            // Resolve protocol aliases in arguments (e.g., "quadra://home/source/" -> "/media/arlog/Quadra/home/source/")
            processArguments = ProtocolRegistry.ResolveAliasesInText(processArguments ?? "");

            // Resolve the file ID to a local filesystem ID
            var resolvedId = ProtocolRegistry.ResolveAliasToFullId(fileId);

            // Reject folders — fileIdToStart must be a file, never a folder
            if (Directory.Exists(resolvedId)
                || (StorageTools._storableRegistry.TryGetValue(fileId, out var earlyStorable) && earlyStorable is IFolder)
                || (StorageTools._storableRegistry.TryGetValue(resolvedId, out earlyStorable) && earlyStorable is IFolder))
                throw new McpException(
                    $"'{fileId}' is a folder, not a file. The {nameof(fileId)} parameter must point to a FILE. " +
                    $"To execute a command in this directory, set {nameof(fileId)} to the binary (e.g., '/usr/bin/git') " +
                    $"and {nameof(processWorkingDirectory)} to '{fileId}'.",
                    McpErrorCode.InvalidParams);

            string localId;

            if (File.Exists(resolvedId))
            {
                localId = resolvedId;
            }
            else
            {
                // Non-local file — copy to a deterministic local location via storage API
                var cancellationToken = CancellationToken.None;
                await StorageTools.EnsureStorableRegistered(fileId, cancellationToken);

                IFile? storageFile = null;
                if (StorageTools._storableRegistry.TryGetValue(fileId, out var storable) && storable is IFile f1)
                    storageFile = f1;
                else if (StorageTools._storableRegistry.TryGetValue(resolvedId, out storable) && storable is IFile f2)
                    storageFile = f2;

                if (storageFile == null)
                    throw new McpException($"File not found: '{fileId}'", McpErrorCode.InvalidParams);

                // Create download folder under temp: ./owlcore/storage/mcp/downloads/startfile/
                var tempRoot = new SystemFolder(Path.GetTempPath());
                var downloadFolder = (SystemFolder)await tempRoot.CreateFolderByRelativePathAsync(
                    "owlcore/storage/mcp/downloads/startfile/", overwrite: false, cancellationToken);

                // Deterministic file name: hash of underlying file ID + original extension
                var idHash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(
                    Encoding.UTF8.GetBytes(storageFile.Id)))[..16];
                var ext = Path.GetExtension(storageFile.Name);
                var localFileName = $"{idHash}{ext}";

                await downloadFolder.CreateCopyOfAsync(storageFile, overwrite, localFileName);

                localId = Path.Combine(downloadFolder.Path, localFileName);
            }

            // LaunchGraphicalApplication: open with default GUI handler, fire-and-forget
            if (fileIdStartMode == StartMode.LaunchGraphicalApplication)
            {
                if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
                {
                    Guard.IsNullOrWhiteSpace(processArguments);
                    processArguments = $"/c start \"\" \"{localId}\"";
                    localId = "C:\\Windows\\System32\\cmd.exe";
                }

                var shellPsi = new ProcessStartInfo
                {
                    FileName = localId,
                    UseShellExecute = true,
                    CreateNoWindow = true,
                    Verb = processStartVerb ?? "open",
                    Arguments = processArguments ?? "",
                };

                var shellProcess = Process.Start(shellPsi);
                if (shellProcess == null)
                    throw new McpException($"Failed to open: '{fileId}'", McpErrorCode.InternalError);

                return new StartResult(
                    Pid: shellProcess.Id,
                    Mode: fileIdStartMode.ToString(),
                    Started: true,
                    Message: $"Opened '{fileId}' with default application."
                );
            }

            // ExecuteShellBinary: ensure file is executable, then run with captured stdio
            if (!OperatingSystem.IsWindows())
            {
                try
                {
                    // Skip chmod if file is already executable
                    var fileInfo = new FileInfo(localId);
                    if (!fileInfo.UnixFileMode.HasFlag(UnixFileMode.UserExecute))
                        ProcessHelpers.EnableExecutablePermissions(localId);
                }
                catch (Exception ex)
                {
                    Logger.LogWarning($"Could not set executable permissions on '{localId}': {ex.Message}");
                    // Continue anyway — the file may already be executable
                }
            }

            // Captured mode: redirect stdio, wait for exit
            var psi = new ProcessStartInfo
            {
                FileName = localId,
                Arguments = processArguments ?? "",
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                RedirectStandardInput = true,
                CreateNoWindow = true,
                WorkingDirectory = processWorkingDirectory
                    ?? Path.GetDirectoryName(localId)
                    ?? Path.GetTempPath(),
            };

            var process = Process.Start(psi);
            if (process == null)
                throw new McpException($"Failed to start process: '{fileId}'", McpErrorCode.InternalError);

            // Setup to persist process stdio to memory
            await StorageTools.EnsureStorableRegistered("memory://", default);
            var memoryRoot = (MemoryFolder?)StorageTools._storableRegistry["memory://"];
            Guard.IsNotNull(memoryRoot);

            var createPathItems = memoryRoot.CreateFoldersAlongRelativePathAsync($"./tools/start/{process.Id}/", default, default);
            MemoryFolder? thisProcessRunDir = null;
            await foreach (MemoryFolder item in createPathItems)
            {
                // Register new folders along relative path
                // copied code from GetFolderItems
                await RegisterStorableAsync(item);

                // Get last item in chain (at loop end)
                thisProcessRunDir = item;
            }
            Guard.IsNotNull(thisProcessRunDir);

            // Stdio handling
            if (processStdin != null)
                await process.StandardInput.WriteAsync(processStdin);

            process.StandardInput.Close();

            var stdoutSourceFile = new StreamFile(process.StandardOutput.BaseStream) { ShouldDispose = true };
            var stdoutTask = thisProcessRunDir.CreateCopyOfAsync(stdoutSourceFile, overwrite: true, "stdout", default);

            var stderrSourceFile = new StreamFile(process.StandardError.BaseStream) { ShouldDispose = true };
            var stderrTask = thisProcessRunDir.CreateCopyOfAsync(stderrSourceFile, overwrite: true, "stderr", default);

            bool timedOut = false;
            IChildFile? stdoutFile = null;
            IChildFile? stderrFile = null;
            if (!async)
            {
                var processCompletionTask = Task.WhenAll(stdoutTask, stderrTask);
                await process.WaitForExitAsync();

                var completedTask = await Task.WhenAny(processCompletionTask, Task.Delay(processStartTimeoutMs));
                timedOut = completedTask != processCompletionTask;

                if (timedOut)
                {
                    try { process.Kill(entireProcessTree: true); } catch { }

                    try { await processCompletionTask.WaitAsync(TimeSpan.FromSeconds(5)); } catch { }

                    if (!processCompletionTask.IsCompleted)
                    {
                        try { process.StandardOutput.Close(); } catch { }
                        try { process.StandardError.Close(); } catch { }
                        try { await processCompletionTask.WaitAsync(TimeSpan.FromSeconds(1)); } catch { }
                    }
                }
                else
                {
                    await processCompletionTask;
                }

                // Capture the returned files (best-effort; may be null if timed out and never completed)
                stdoutFile = await stdoutTask;
                stderrFile = await stderrTask;
            }

            var stdinFile = await thisProcessRunDir.CreateFileAsync("stdin", overwrite: true, default);

            var cwdFile = await thisProcessRunDir.CreateFileAsync("cwd", overwrite: true, default);
            var binaryPathFile = await thisProcessRunDir.CreateFileAsync("bin", overwrite: true, default);
            var argumentsFile = await thisProcessRunDir.CreateFileAsync("args", overwrite: true, default);

            await new IStorable[] { stdinFile, cwdFile, binaryPathFile, argumentsFile }.InParallel(RegisterStorableAsync);

            if (processStdin is not null)
                await stdinFile.WriteTextAsync(processStdin);

            if (psi.WorkingDirectory is not null)
                await cwdFile.WriteTextAsync(psi.WorkingDirectory, default);

            await binaryPathFile.WriteTextAsync(psi.FileName, default);
            await argumentsFile.WriteTextAsync(psi.Arguments, default);

            string? stdout = null;
            string? stderr = null;
            
            if (stdoutFile is not null)
                stdout = await stdoutFile.ReadTextAsync();

            if (stderrFile is not null)
                stderr = await stderrFile.ReadTextAsync();

            if (timedOut)
            {
                process.Dispose();

                return new StartResult(
                    Pid: process.Id,
                    Mode: fileIdStartMode.ToString(),
                    ExitCode: -1,
                    Stdout: string.IsNullOrEmpty(stdout) ? null : TrimToMaxByteLength(stdout, thisProcessRunDir.Id, "stdout", stdoutFile?.Id, $"{process.Id}"),
                    Stderr: string.IsNullOrEmpty(stderr) ? null : TrimToMaxByteLength(stderr, thisProcessRunDir.Id, "stderr", stderrFile?.Id, $"{process.Id}"),
                    TimedOut: true,
                    Error: $"Process timed out after {processStartTimeoutMs}ms and was killed.",
                    ProcessStdioMemoryPersistFolderId: thisProcessRunDir.Id
                );
            }

            return new StartResult(
                Pid: process.Id,
                Mode: fileIdStartMode.ToString(),
                ExitCode: async ? null : process.ExitCode,
                Stdout: string.IsNullOrEmpty(stdout) ? null : TrimToMaxByteLength(stdout, thisProcessRunDir.Id, "stdout", stdoutFile?.Id, $"{process.Id}"),
                Stderr: string.IsNullOrEmpty(stderr) ? null : TrimToMaxByteLength(stderr, thisProcessRunDir.Id, "stderr", stderrFile?.Id, $"{process.Id}"),
                TimedOut: false,
                ProcessStdioMemoryPersistFolderId: thisProcessRunDir.Id
            );
        }
        catch (McpException)
        {
            throw;
        }
        catch (Exception ex)
        {
            throw new McpException($"Failed to start file '{fileId}': {ex.Message}", ex, McpErrorCode.InternalError);
        }
    }


    private const int StartStdioRangeMaxBytes = 4 * 1024 - 192; // 8 KB divided by two (stderr+stdout) minus overhead for truncation message
    private static string TrimToMaxByteLength(string content, string processRunRelPathDir, string trimmedContentKind, string? fullPersistedFileId, string pid)
    {
        var lines = content.Split(["\r\n", "\r", "\n"], StringSplitOptions.None);
        var result = string.Join('\n', lines);
        var endLine = lines.Length;

        if (Encoding.UTF8.GetByteCount(result) <= StartStdioRangeMaxBytes)
            return result;

        // Trim lines until we're under the limit
        int keep = lines.Length;
        while (keep > 1)
        {
            var trimmed = string.Join('\n', lines[..keep]);
            if (Encoding.UTF8.GetByteCount(trimmed) <= StartStdioRangeMaxBytes)
            {
                var excludedLines = endLine - keep;
                return trimmed
                    + $"\n\n[Output truncated to {StartStdioRangeMaxBytes} bytes. "
                    + $"{excludedLines} lines excluded. Read fullPersistedFileId `{fullPersistedFileId}` in exact folderId `{processRunRelPathDir}` by file name `{trimmedContentKind}`, or navigate manually to its parent from the alias by relative path `memory://tools/start/{pid}/` (process pid = folder name), with startLine {keep + 1} to continue.]";
            }
            keep--;
        }

        // Even line 1 alone exceeds the limit: hard-cut it by UTF-8 bytes and point at the
        // persisted file from line 1, column after the cut — which holds the complete line.
        int messageBudget = 256;
        var bytes = Encoding.UTF8.GetBytes(lines[0]);
        int cut = Math.Min(bytes.Length, StartStdioRangeMaxBytes - messageBudget);
        while (cut > 0 && (bytes[cut] & 0xC0) == 0x80) cut--; // back off to a char boundary
        var prefix = Encoding.UTF8.GetString(bytes[..cut]);
        var resumeColumn = prefix.Length + 1; // 1-based column: first char after the inline partial view
        return prefix
            + $"\n\n[Output truncated to {StartStdioRangeMaxBytes} bytes: line 1 alone exceeds the limit, the line above is a partial view. "
            + $"Read fullPersistedFileId {fullPersistedFileId} named `./{trimmedContentKind}` in folderId `{processRunRelPathDir}` from startLine 1, startColumn {resumeColumn} to continue.]";
    }

    private static async Task RegisterStorableAsync(IStorable storable)
    {
        StorageTools._storableRegistry[storable.Id] = storable;
        string itemId = ProtocolRegistry.IsCustomProtocol(storable.Id) ? StorageTools.CreateCustomItemId(storable.Id, storable.Name) : storable.Id;
        StorageTools._storableRegistry[itemId] = storable;
        string externalId = await ProtocolRegistry.SubstituteWithMountAliasAsync(itemId, storable.Id);
        if (externalId != itemId)
            StorageTools._storableRegistry[externalId] = storable;
        externalId = StorageTools.NormalizeOutboundAliasId(externalId, storable);
        StorageTools._storableRegistry[externalId] = storable;
    }
}

public static class IpfsGetCidTool
{
    [Description("Gets the Content Identifier (CID) for a file or folder. If the item isn't already addressable in IPFS, it will be added using provided options.")]
    public static async Task<string> Cid(string fileId, bool? allowAdd = null, bool? pin = null, bool? onlyHash = null, int? cidVersion = null, bool? noCopy = null, bool? fsCache = null)
    {
        try
        {
            // Resolve protocol aliases to actual file paths
            var resolvedPath = ProtocolRegistry.ResolveAliasToFullId(fileId);

            // Get the storable item
            var item = StorageTools._storableRegistry.TryGetValue(resolvedPath, out var storable) ? storable : throw new McpException($"File not found: '{fileId}'", McpErrorCode.InvalidParams);

            // Account for known implementations that use GetCidAsync wrappers to add support.
            {
                // System.IO
                if (item is not IAddFileToGetCid && item is SystemFile systemFile)
                    item = new ContentAddressedSystemFile(systemFile.Path, ProtocolRegistry.IpfsClient);

                if (item is not IAddFileToGetCid && item is SystemFolder systemFolder)
                    item = new ContentAddressedSystemFolder(systemFolder.Path, ProtocolRegistry.IpfsClient);
            }

            // Create AddFileOptions if needed (only for items requiring IPFS add)
            if (item is IAddFileToGetCid && allowAdd != true && noCopy != true && onlyHash != true)
                throw new McpException($"This operation requires adding data to the IPFS blockstore, but allowAdd is false. User must be aware that this will take additional disk space and they must proactively request or reactively approve those implications. If they haven't done explicitly this already, ask them now.", McpErrorCode.InvalidParams);

            AddFileOptions? addOptions = null;
            if (allowAdd != true && (pin.HasValue || onlyHash.HasValue || cidVersion.HasValue || noCopy.HasValue || fsCache.HasValue))
            {
                addOptions = new AddFileOptions
                {
                    Pin = pin,
                    OnlyHash = onlyHash,
                    CidVersion = cidVersion,
                    NoCopy = noCopy,
                    FsCache = fsCache
                };
            }

            // Get CID using OwlCore.Kubo extension method            
            Cid cid;
            try
            {
                // Try parameterless overload first (for MFS, IPNS, etc.)
                cid = await item.GetCidAsync(ProtocolRegistry.IpfsClient, addOptions ?? new AddFileOptions(), CancellationToken.None);
            }
            catch (NotSupportedException)
            {
                throw new McpException($"Item requires adding data to IPFS but allowAdd is false", McpErrorCode.InvalidParams);
            }

            return cid.ToString();
        }
        catch (McpException)
        {
            throw; // Re-throw MCP exceptions as-is
        }
        catch (Exception ex)
        {
            throw new McpException($"Failed to get CID for '{fileId}': {ex.Message}", ex, McpErrorCode.InternalError);
        }
    }
}
