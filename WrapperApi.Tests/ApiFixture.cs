using System.Diagnostics;
using System.IdentityModel.Tokens.Jwt;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Security.Claims;
using System.Text;
using Microsoft.EntityFrameworkCore;
using Microsoft.IdentityModel.Tokens;
using WrapperApi.Data;
using WrapperApi.Models;

namespace WrapperApi.Tests;

/// <summary>
/// The real API as a separate process, on a new, empty Postgres that is deleted afterwards.
/// Needs `initdb` and `postgres` on the PATH. Settings on this machine (LOVAMAP_CORE_DB,
/// appsettings.json, ...) are not used, so the tests cannot reach a real database.
/// </summary>
public sealed class ApiFixture : IAsyncLifetime
{
    private const string Issuer = "lovamap-tests";
    private static readonly string JwtKey = new('x', 80);

    private readonly string _root = Directory.CreateTempSubdirectory("lovamap-tests-").FullName;
    private Process? _postgres;
    private ApiProcess? _api;

    public string InputDir => Path.Combine(_root, "input");
    public string OutputDir => Path.Combine(_root, "output");
    public string ConnectionString { get; private set; } = "";

    public async Task InitializeAsync()
    {
        // Local jobs fail at once instead of starting real containers on this machine
        var docker = Path.Combine(Directory.CreateDirectory(Path.Combine(_root, "bin")).FullName, "docker");
        File.WriteAllText(docker, "#!/bin/sh\nexit 1\n");
        File.SetUnixFileMode(docker, UnixFileMode.UserRead | UnixFileMode.UserExecute);

        var data = Path.Combine(_root, "db");
        var port = FreePort();
        using (var initdb = Run("initdb", ["-D", data, "-U", "postgres", "-A", "trust", "--no-sync", "-E", "UTF8"]))
        {
            await initdb.WaitForExitAsync();
            if (initdb.ExitCode != 0) throw new InvalidOperationException("initdb failed.");
        }
        _postgres = Run("postgres", ["-D", data, "-p", $"{port}", "-c", "listen_addresses=127.0.0.1",
            "-c", "unix_socket_directories=", "-c", "fsync=off"]);
        ConnectionString = $"Host=127.0.0.1;Port={port};Username=postgres;Database=lovamap_tests";
        await WaitForPortAsync(port, _postgres);
        _api = await StartApiAsync();
    }

    /// <summary>Start another API on the same database, with extra settings.</summary>
    public async Task<ApiProcess> StartApiAsync(params (string Key, string Value)[] settings)
    {
        var port = FreePort();
        var environment = new Dictionary<string, string>
        {
            ["PATH"] = $"{Path.Combine(_root, "bin")}:{Environment.GetEnvironmentVariable("PATH")}",
            ["HOME"] = _root,
            ["DOTNET_ROLL_FORWARD"] = "Major",
            ["ASPNETCORE_ENVIRONMENT"] = "Testing",
            ["ASPNETCORE_URLS"] = $"http://127.0.0.1:{port}",
            ["ENVIRONMENT"] = "Test",
            ["LOVAMAP_CORE_DB"] = ConnectionString,
            ["LOVAMAP_INPUT_DIR"] = InputDir,
            ["LOVAMAP_OUTPUT_DIR"] = OutputDir,
            ["Jwt__Issuer"] = Issuer,
            ["Jwt__Key"] = JwtKey,
            ["Admin__Email"] = "admin@example.org",
            ["Admin__Password"] = "Only-for-tests-1",
        };
        foreach (var (key, value) in settings) environment[key] = value;

        var api = new ApiProcess(new Uri($"http://127.0.0.1:{port}"));
        // Started in the temporary folder, so the appsettings files of this machine are not read
        api.Process = Run(Environment.ProcessPath!.EndsWith("dotnet") ? Environment.ProcessPath : "dotnet",
            [Path.Combine(AppContext.BaseDirectory, "WrapperApi.dll")], _root, environment, api.Log);
        await WaitForPortAsync(port, api.Process, api.Log);
        return api;
    }

    public DataContext NewDb() =>
        new(new DbContextOptionsBuilder<DataContext>().UseNpgsql(ConnectionString).Options);

    public async Task<Job> AddJobAsync(Action<Job>? change = null)
    {
        var job = new Job
        {
            JobId = $"job-{Guid.NewGuid():N}",
            FileName = $"{Guid.NewGuid()}.json",
            InitiatorType = InitiatorType.User
        };
        change?.Invoke(job);
        await using var db = NewDb();
        db.Jobs.Add(job);
        await db.SaveChangesAsync();
        return job;
    }

    public async Task<Job?> FindJobAsync(int id)
    {
        await using var db = NewDb();
        return await db.Jobs.AsNoTracking().SingleOrDefaultAsync(j => j.Id == id);
    }

    /// <summary>Log in as a new user.</summary>
    public async Task<(HttpClient Http, User User)> UserAsync(string? role = null, ApiProcess? on = null)
    {
        var name = $"{Guid.NewGuid():N}@example.org";
        var user = new User { UserName = name, Email = name };
        await using var db = NewDb();
        db.Users.Add(user);
        await db.SaveChangesAsync();
        return (LogIn(on, "user", user.Id, role), user);
    }

    /// <summary>Log in as a new client.</summary>
    public async Task<(HttpClient Http, Client Client)> ClientAsync(Action<Client>? change = null, ApiProcess? on = null)
    {
        var client = new Client { ClientId = $"client-{Guid.NewGuid():N}", DisplayName = "Test client" };
        change?.Invoke(client);
        await using var db = NewDb();
        db.Clients.Add(client);
        await db.SaveChangesAsync();
        return (LogIn(on, "client", client.Id.ToString(), null), client);
    }

    /// <summary>Same claims as JwtGeneratorHelper.</summary>
    private HttpClient LogIn(ApiProcess? on, string tokenType, string id, string? role)
    {
        var claims = new List<Claim> { new(ClaimTypes.NameIdentifier, id), new("tokenType", tokenType) };
        if (role != null) claims.Add(new(ClaimTypes.Role, role));
        var token = new JwtSecurityToken(Issuer, Issuer, claims, expires: DateTime.UtcNow.AddHours(1),
            signingCredentials: new SigningCredentials(
                new SymmetricSecurityKey(Encoding.UTF8.GetBytes(JwtKey)), SecurityAlgorithms.HmacSha512));
        var http = new HttpClient { BaseAddress = (on ?? _api!).Url };
        http.DefaultRequestHeaders.Authorization =
            new AuthenticationHeaderValue("Bearer", new JwtSecurityTokenHandler().WriteToken(token));
        return http;
    }

    private static Process Run(string program, string[] args, string? directory = null,
        Dictionary<string, string>? environment = null, StringBuilder? log = null)
    {
        var info = new ProcessStartInfo(program) { RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var arg in args) info.ArgumentList.Add(arg);
        if (directory != null) info.WorkingDirectory = directory;
        if (environment != null)
        {
            info.Environment.Clear();
            foreach (var (key, value) in environment) info.Environment[key] = value;
        }
        var process = Process.Start(info)!;
        void Save(object _, DataReceivedEventArgs e) { if (log != null) lock (log) log.AppendLine(e.Data); }
        process.OutputDataReceived += Save;
        process.ErrorDataReceived += Save;
        process.BeginOutputReadLine();
        process.BeginErrorReadLine();
        return process;
    }

    private static int FreePort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }

    private static async Task WaitForPortAsync(int port, Process process, StringBuilder? log = null)
    {
        for (var attempt = 0; attempt < 300; attempt++)
        {
            if (process.HasExited) break;
            try
            {
                using var tcp = new TcpClient();
                await tcp.ConnectAsync(IPAddress.Loopback, port);
                return;
            }
            catch (SocketException) { await Task.Delay(100); }
        }
        await Task.Delay(200);
        throw new InvalidOperationException($"The process did not start.\n{log}");
    }

    public async Task DisposeAsync()
    {
        if (_api != null) await _api.DisposeAsync();
        if (_postgres != null)
        {
            // SIGINT makes Postgres stop cleanly. Killing it leaves a shared memory segment behind each time,
            // and macOS only has room for 32: after that, no Postgres starts until the next reboot.
            using (var interrupt = Run("kill", ["-INT", $"{_postgres.Id}"])) await interrupt.WaitForExitAsync();
            if (!_postgres.WaitForExit(TimeSpan.FromSeconds(10))) _postgres.Kill();
            await _postgres.WaitForExitAsync();
            _postgres.Dispose();
        }
        Directory.Delete(_root, recursive: true);
    }
}

public sealed class ApiProcess(Uri url) : IAsyncDisposable
{
    public Uri Url { get; } = url;
    public StringBuilder Log { get; } = new();
    public Process Process { get; set; } = null!;

    /// <summary>Stops the API at once, without a clean shutdown.</summary>
    public async ValueTask DisposeAsync()
    {
        if (!Process.HasExited) Process.Kill();
        await Process.WaitForExitAsync();
        Process.Dispose();
    }
}

[CollectionDefinition("api")]
public class ApiCollection : ICollectionFixture<ApiFixture> { }
