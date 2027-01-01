using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;

namespace RaindropServer.Tests;

/// <summary>
/// How the executable stops, asked of the executable itself: signals and the end of the input reach a
/// process, not a class. An input that is open and silent holds the console loop exactly as a terminal
/// nobody is typing at does.
/// </summary>
public class ConsoleTests
{
    private const int Interrupt = 2; // SIGINT, which is what Ctrl-C sends
    private const int Terminate = 15; // SIGTERM

    [Theory]
    [InlineData(Interrupt)]
    [InlineData(Terminate)]
    public async Task A_signal_stops_a_server_whose_console_waits_for_a_command(int signal)
    {
        if (OperatingSystem.IsWindows())
            return; // There is no signal to send another process there.

        if (signal == Interrupt && await InterruptIsIgnoredAsync())
            return;

        await using var server = await RunningServer.StartAsync();

        server.Signal(signal);

        Assert.Equal(0, await server.ExitCodeAsync());
        Assert.Contains("Shutting down...", server.Output);
    }

    [Fact]
    public async Task A_signal_at_a_question_answers_no_and_stops_the_server()
    {
        if (OperatingSystem.IsWindows())
            return;

        await using var server = await RunningServer.StartAsync();
        await server.TypeAsync("purge-plaintext");
        await server.WaitForAsync("Type 'yes':");

        server.Signal(Terminate);

        Assert.Equal(0, await server.ExitCodeAsync());
        Assert.Contains("Nothing was deleted.", server.Output);
        Assert.Contains("Shutting down...", server.Output);
    }

    [Fact]
    public async Task A_server_without_a_console_serves_until_it_is_signalled()
    {
        if (OperatingSystem.IsWindows())
            return;

        await using var server = await RunningServer.StartAsync();
        server.EndInput();

        await Task.Delay(TimeSpan.FromSeconds(1));
        Assert.False(server.HasExited);
        using (var client = new TcpClient())
            await client.ConnectAsync("localhost", server.Port);

        server.Signal(Terminate);

        Assert.Equal(0, await server.ExitCodeAsync());
    }

    [Fact]
    public async Task Commands_are_answered_and_quit_stops_the_server()
    {
        await using var server = await RunningServer.StartAsync();

        await server.TypeAsync("drivers");
        await server.WaitForAsync("enabled:   sqlite");
        await server.TypeAsync("purge-plaintext");
        await server.WaitForAsync("Type 'yes':");
        await server.TypeAsync("yes");
        await server.WaitForAsync("Deleted 0 plaintext message(s)");
        await server.TypeAsync("quit");

        Assert.Equal(0, await server.ExitCodeAsync());
        Assert.Contains("Shutting down...", server.Output);
    }

    /// <summary>
    /// Whether these tests run with SIGINT ignored, as a shell has a script's background jobs do. The
    /// server inherits that and rightly ignores it too, which leaves nothing to test.
    /// </summary>
    private static async Task<bool> InterruptIsIgnoredAsync()
    {
        using var shell = Process.Start("/bin/sh", ["-c", "kill -INT $$"]);
        await shell.WaitForExitAsync();
        return shell.ExitCode == 0;
    }

    /// <summary>A <c>ServerCli</c> process of its own, with its files in a folder of its own.</summary>
    private sealed class RunningServer : IAsyncDisposable
    {
        private static readonly TimeSpan Patience = TimeSpan.FromSeconds(30);

        private readonly Process _process;
        private readonly string _folder;
        private readonly StringBuilder _output = new();
        private readonly Task _reading;

        private RunningServer(Process process, string folder, int port)
        {
            _process = process;
            _folder = folder;
            Port = port;
            _reading = Task.WhenAll(ReadAsync(process.StandardOutput), ReadAsync(process.StandardError));
        }

        public int Port { get; }

        public bool HasExited => _process.HasExited;

        public string Output
        {
            get
            {
                lock (_output)
                    return _output.ToString();
            }
        }

        public static async Task<RunningServer> StartAsync()
        {
            var folder = Directory.CreateDirectory(
                Path.Combine(Path.GetTempPath(), $"raindrop-console-{Guid.NewGuid():N}")).FullName;

            var probe = new TcpListener(IPAddress.Loopback, 0);
            probe.Start();
            var port = ((IPEndPoint)probe.LocalEndpoint).Port;
            probe.Stop();

            // The runtime these tests run on, which may be newer than the one the server is built for.
            var dotnet = Path.Combine(RuntimeEnvironment.GetRuntimeDirectory(), "..", "..", "..",
                OperatingSystem.IsWindows() ? "dotnet.exe" : "dotnet");
            var start = new ProcessStartInfo(Path.GetFullPath(dotnet))
            {
                ArgumentList = { "exec", "--roll-forward", "Major", Path.Combine(AppContext.BaseDirectory, "ServerCli.dll") },
                WorkingDirectory = folder,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };

            // Only what is set here configures it, not the settings of whoever runs the tests.
            foreach (var name in start.Environment.Keys.Where(name => name.StartsWith("RAINDROP_")).ToList())
                start.Environment.Remove(name);

            start.Environment["RAINDROP_URLS"] = $"https://localhost:{port}";
            start.Environment["RAINDROP_DB_PROVIDER"] = "sqlite";
            start.Environment["RAINDROP_DB_CONNECTION_STRING"] = $"Data Source={Path.Combine(folder, "raindrop.db")}";
            start.Environment["RAINDROP_TLS_CERTIFICATE_PATH"] = Path.Combine(folder, "raindrop.pfx");
            start.Environment["RAINDROP_TLS_IDENTITY_KEY_PATH"] = Path.Combine(folder, "server-identity.key");
            start.Environment["RAINDROP_ATTACHMENTS_PATH"] = Path.Combine(folder, "attachments");
            start.Environment["RAINDROP_DASHBOARD_ENABLED"] = "false"; // raindrop.json gives it a fixed port.

            var server = new RunningServer(Process.Start(start)!, folder, port);

            try
            {
                await server.WaitForAsync("'quit' to stop.");
                return server;
            }
            catch
            {
                await server.DisposeAsync();
                throw;
            }
        }

        public async Task TypeAsync(string line)
        {
            await _process.StandardInput.WriteLineAsync(line);
            await _process.StandardInput.FlushAsync();
        }

        public void EndInput() => _process.StandardInput.Close();

        public void Signal(int signal) => Assert.Equal(0, SendSignal(_process.Id, signal));

        public async Task WaitForAsync(string text)
        {
            var waited = Stopwatch.StartNew();

            while (!Output.Contains(text))
            {
                if (_process.HasExited || waited.Elapsed > Patience)
                    Assert.Fail($"The server never printed \"{text}\". It printed:\n{Output}");

                await Task.Delay(20);
            }
        }

        /// <summary>The code the server exits with, once it has; fails the test if it keeps running.</summary>
        public async Task<int> ExitCodeAsync()
        {
            try
            {
                await _process.WaitForExitAsync().WaitAsync(Patience);
            }
            catch (TimeoutException)
            {
                Assert.Fail($"The server was still running after {Patience.TotalSeconds} seconds. It printed:\n{Output}");
            }

            await _reading;
            return _process.ExitCode;
        }

        public async ValueTask DisposeAsync()
        {
            if (!_process.HasExited)
                _process.Kill();

            await _process.WaitForExitAsync();
            await _reading;
            _process.Dispose();
            Directory.Delete(_folder, recursive: true);
        }

        private async Task ReadAsync(StreamReader reader)
        {
            var buffer = new char[1024];

            // By the character rather than the line: a question ends without one.
            while (await reader.ReadAsync(buffer) is > 0 and var read)
                lock (_output)
                    _output.Append(buffer, 0, read);
        }

        [DllImport("libc", EntryPoint = "kill")]
        private static extern int SendSignal(int processId, int signal);
    }
}
