#pragma warning disable CS1998

using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using FanucStudio.Contracts.Models;
using FanucStudio.Contracts.Serialization;
using FanucStudio.Contracts.Yaml;
using l99.driver.@base;
using l99.driver.fanuc.ipc;
using l99.driver.fanuc.simulation;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Hosting.WindowsServices;

// ReSharper disable once CheckNamespace
namespace l99.driver.fanuc;

// ReSharper disable once ClassNeverInstantiated.Global
internal class Program
{
    private static async Task<int> Main(string[] args)
    {
        IpcOptions options;
        try
        {
            options = IpcOptions.Parse(args);
        }
        catch (ArgumentException ex)
        {
            await Console.Error.WriteLineAsync(ex.Message);
            return 2;
        }

        if (!options.IpcEnabled)
        {
            Directory.SetCurrentDirectory(AppDomain.CurrentDomain.BaseDirectory);

            var standaloneHostBuilder = Host.CreateDefaultBuilder(args);

            if (WindowsServiceHelpers.IsWindowsService())
                standaloneHostBuilder.UseWindowsService();

            // ReSharper disable once UnusedParameter.Local
            await standaloneHostBuilder.ConfigureServices((hostContext, services) =>
                {
                    services.AddSingleton(args);
                    services.AddHostedService<FanucService>();
                })
                .Build()
                .RunAsync();

            return 0;
        }

        if (!string.IsNullOrWhiteSpace(options.ConfigDir))
            Directory.SetCurrentDirectory(Path.GetFullPath(options.ConfigDir));
        else
            Directory.SetCurrentDirectory(AppDomain.CurrentDomain.BaseDirectory);

        var token = await IpcServer.ReadTokenFromStdinAsync(Console.In, TimeSpan.FromSeconds(5));
        if (token is null)
        {
            await Console.Error.WriteLineAsync("Invalid or missing IPC token on stdin.");
            return 2;
        }

        Exception? fatalException = null;
        var ipcHostBuilder = Host.CreateDefaultBuilder();
        await ipcHostBuilder.ConfigureServices((_, services) =>
            {
                services.AddHostedService(sp => new FanucService(
                    args,
                    options,
                    token,
                    sp.GetRequiredService<IHostApplicationLifetime>(),
                    ex => Interlocked.CompareExchange(ref fatalException, ex, null)));
            })
            .Build()
            .RunAsync();

        return fatalException is null ? 0 : 1;
    }
}

public class FanucService : BackgroundService
{
    private readonly string[] _args;
    private readonly IpcOptions _options;
    private readonly string? _ipcToken;
    private readonly IHostApplicationLifetime? _lifetime;
    private readonly Action<Exception>? _onFatalException;

    public FanucService(string[] args)
        : this(args, new IpcOptions(), null, null, null)
    {
    }

    public FanucService(
        string[] args,
        IpcOptions options,
        string? ipcToken,
        IHostApplicationLifetime? lifetime,
        Action<Exception>? onFatalException = null)
    {
        _args = args;
        _options = options;
        _ipcToken = ipcToken;
        _lifetime = lifetime;
        _onFatalException = onFatalException;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!_options.IpcEnabled)
        {
            var config = await Bootstrap.Start(_args);
            Machines machines = await Machines.CreateMachines(config);
            await machines.RunAsync(stoppingToken);
            await Bootstrap.Stop();
            return;
        }

        TelemetryTap.IsEnabled = true;
        await using var ipc = new IpcServer(
            _options.IpcPort!.Value,
            _ipcToken!,
            _options.Simulate,
            () => _lifetime?.StopApplication());

        using var eofCts = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
        Task? eofTask = null;

        try
        {
            await ipc.StartAsync(stoppingToken);
            await Console.Out.WriteLineAsync($"IPC_READY {IpcJson.Serialize(new IpcReadyMessage(ipc.BoundPort))}");
            await Console.Out.FlushAsync();

            eofTask = IpcServer.StartStdinEofMonitor(
                Console.In,
                () => _lifetime?.StopApplication(),
                eofCts.Token);

            if (_options.Simulate)
            {
                var configDir = Directory.GetCurrentDirectory();
                var appConfig = ConfigYamlSerializer.Load(
                    ReadFileIfExists(Path.Combine(configDir, "config.system.yml")),
                    ReadFileIfExists(Path.Combine(configDir, "config.user.yml")),
                    ReadFileIfExists(Path.Combine(configDir, "config.machines.yml")));
                await SimulatedMachineRunner.RunAsync(appConfig, stoppingToken);
            }
            else
            {
                var config = await Bootstrap.Start(_args);
                Machines machines = await Machines.CreateMachines(config);
                await machines.RunAsync(stoppingToken);
            }

            // Empty-list guard: keep IPC server alive if no enabled machines are running.
            if (!stoppingToken.IsCancellationRequested)
            {
                try
                {
                    await Task.Delay(Timeout.Infinite, stoppingToken);
                }
                catch (OperationCanceledException)
                {
                }
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !stoppingToken.IsCancellationRequested)
        {
            _onFatalException?.Invoke(ex);
            throw;
        }
        finally
        {
            eofCts.Cancel();
            TelemetryTap.IsEnabled = false;
            try
            {
                await Bootstrap.Stop();
            }
            catch
            {
            }
            await ipc.StopAsync();
            _ = eofTask;
        }
    }

    private static string ReadFileIfExists(string path) =>
        File.Exists(path) ? File.ReadAllText(path) : string.Empty;
}
#pragma warning restore CS1998
