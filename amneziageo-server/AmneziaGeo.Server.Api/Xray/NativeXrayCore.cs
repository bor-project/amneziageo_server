using System.ComponentModel;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using AmneziaGeo.Server.Api.Xray.Rpc;
using Google.Protobuf;
using Grpc.Core;
using Grpc.Net.Client;
using RouteContext = AmneziaGeo.Server.Api.Xray.Rpc.RouteContext;

namespace AmneziaGeo.Server.Api.Xray;

internal interface IXrayCoreProcess : IAsyncDisposable
{
    string State { get; }
    bool Running { get; }
    int Port { get; }
    Task<string> VersionAsync(CancellationToken ct);
    Task ValidateAsync(string config, CancellationToken ct);
    Task RestartAsync(string? config, CancellationToken ct);
    Task<XrayRouteResult> TestAsync(XrayRouteQuestion question, CancellationToken ct);
    Task<NativeXrayUsage> UsageAsync(bool withAddresses, CancellationToken ct);
}

internal sealed class NativeXrayCore : IXrayCoreProcess, IXrayRuleUpdater, IXrayUserRemover
{
    private readonly string _binary;
    private readonly ILogger<NativeXrayCore> _logger;
    private Process? _process;
    private GrpcChannel? _channel;
    private string? _version;
    private volatile string _state = "stopped";
    private int _port;

    /// <summary>
    /// ctor
    /// </summary>
    public NativeXrayCore(IConfiguration configuration, ILogger<NativeXrayCore> logger)
    {
        _binary = Executable(configuration);
        _logger = logger;
    }

    internal static string Executable(IConfiguration configuration)
    {
        if (configuration["Xray:Executable"] is { Length: > 0 } path)
        {
            return path;
        }

        var local = Path.Combine(AppContext.BaseDirectory, "xray");
        return File.Exists(local) ? local : "xray";
    }

    public string State => _state == "running" && !Running ? "error" : _state;
    public bool Running
    {
        get
        {
            var process = _process;
            if (_state != "running" || process is null || _channel is null)
            {
                return false;
            }
            try
            {
                return !process.HasExited;
            }
            catch (InvalidOperationException ex) when (process != _process)
            {
                _logger.LogDebug(ex, "Xray-core stopped during a status check");
                return false;
            }
        }
    }
    public int Port
    {
        get
        {
            if (_port == 0)
            {
                using var socket = new TcpListener(IPAddress.Loopback, 0);
                socket.Start();
                _port = ((IPEndPoint)socket.LocalEndpoint).Port;
            }
            return _port;
        }
    }

    public async Task<string> VersionAsync(CancellationToken ct)
    {
        if (_version is not null)
        {
            return _version;
        }

        try
        {
            using var tool = Launch("version");
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(5));
            try
            {
                var response = await tool.StandardOutput.ReadToEndAsync(timeout.Token).ConfigureAwait(false);
                await tool.WaitForExitAsync(timeout.Token).ConfigureAwait(false);
                var parts = response.Split(' ', 3);
                if (parts.Length >= 2 && parts[0] == "Xray")
                {
                    _version = parts[1];
                    if (_state == "missing")
                    {
                        _state = "stopped";
                    }
                    return _version;
                }
            }
            finally
            {
                await TerminateAsync(tool).ConfigureAwait(false);
            }
        }
        catch (Exception ex) when (ex is XrayFailure or IOException || ex is OperationCanceledException && !ct.IsCancellationRequested)
        {
            _logger.LogWarning(ex, "Could not read the Xray version");
        }
        return string.Empty;
    }

    public async Task ValidateAsync(string config, CancellationToken ct)
    {
        using var tool = Launch("run", "-test", "-c", "stdin:");
        try
        {
            await FeedAsync(tool, config, ct).ConfigureAwait(false);
            await tool.WaitForExitAsync(ct).ConfigureAwait(false);
            if (tool.ExitCode != 0)
            {
                throw new XrayFailure("xray-core-failed");
            }
        }
        finally
        {
            await TerminateAsync(tool).ConfigureAwait(false);
        }
    }

    public async Task ReplaceRulesAsync(string document, CancellationToken ct)
    {
        if (!Running)
        {
            throw new XrayFailure("xray-routing-core");
        }

        var server = $"--server=127.0.0.1:{Port}";
        using var tool = Launch("api", "adrules", server, "stdin:");
        try
        {
            await FeedAsync(tool, document, ct).ConfigureAwait(false);
            await tool.WaitForExitAsync(ct).ConfigureAwait(false);
            if (tool.ExitCode != 0)
            {
                throw new XrayFailure("xray-routing-unconfirmed");
            }
        }
        finally
        {
            await TerminateAsync(tool).ConfigureAwait(false);
        }
    }

    public async Task RemoveUserAsync(
        string inboundTag,
        string email,
        CancellationToken ct)
    {
        var channel = _channel ?? throw new XrayFailure("xray-routing-core");
        var handlers = new HandlerService.HandlerServiceClient(channel);
        var remove = new RemoveUserOperation { Email = email };
        var operation = new AlterInboundRequest.Types.Operation
        {
            Type = "xray.app.proxyman.command.RemoveUserOperation",
            Value = remove.ToByteString()
        };
        var change = new AlterInboundRequest { Tag = inboundTag, Operation = operation };
        var options = new CallOptions(cancellationToken: ct);
        using var request = handlers.AlterInboundAsync(change, options);
        await request.ResponseAsync.ConfigureAwait(false);
        var query = new GetInboundUserRequest { Tag = inboundTag };
        using var read = handlers.GetInboundUsersAsync(query, options);
        var result = await read.ResponseAsync.ConfigureAwait(false);
        if (result.Users.Any(user => string.Equals(user.Email, email, StringComparison.OrdinalIgnoreCase)))
        {
            throw new XrayFailure("xray-client-request");
        }
    }

    public async Task RestartAsync(string? config, CancellationToken ct)
    {
        await DisposeAsync().ConfigureAwait(false);
        if (config is null)
        {
            return;
        }
        _state = "error";
        var tool = Launch("run", "-c", "stdin:");
        _process = tool;
        try
        {
            await FeedAsync(tool, config, ct).ConfigureAwait(false);
            var connection = new SocketsHttpHandler { UseProxy = false };
            var options = new GrpcChannelOptions { HttpHandler = connection, DisposeHttpClient = true };
            var url = $"http://127.0.0.1:{Port}";
            _channel = GrpcChannel.ForAddress(url, options);
            var stats = new StatsService.StatsServiceClient(_channel);
            var query = new Empty();
            var ready = new CallOptions(cancellationToken: ct).WithWaitForReady();
            using var check = stats.GetSysStatsAsync(query, ready);
            var exit = tool.WaitForExitAsync(ct);
            var first = await Task.WhenAny(check.ResponseAsync, exit).ConfigureAwait(false);
            if (first == exit || tool.HasExited)
            {
                throw new XrayFailure("xray-core-failed");
            }
            await check.ResponseAsync.ConfigureAwait(false);
            _state = "running";
        }
        finally
        {
            if (_state != "running")
            {
                await DisposeAsync().ConfigureAwait(false);
                _state = "error";
            }
        }
    }

    public async Task<XrayRouteResult> TestAsync(XrayRouteQuestion question, CancellationToken ct)
    {
        var channel = _channel ?? throw new XrayFailure("xray-routing-core");
        var client = new RoutingService.RoutingServiceClient(channel);
        var context = new RouteContext
        {
            Inbound = question.Tag,
            Port = (uint)question.Port,
            SourcePort = (uint)question.SourcePort,
            User = question.Email,
            Network = question.Network == "tcp" ? RouteContext.Types.Network.Tcp : RouteContext.Types.Network.Udp
        };
        if (question.IsAddress)
        {
            var address = IPAddress.Parse(question.Host);
            var bytes = address.GetAddressBytes();
            var value = ByteString.CopyFrom(bytes);
            context.Addresses.Add(value);
            if (question.Domain is { } domain)
            {
                context.Domain = domain;
            }
        }
        else
        {
            context.Domain = question.Host;
        }
        var request = new RouteQuery { Context = context };
        if (question.OutboundOnly)
        {
            request.FieldSelectors.Add("outbound");
        }
        try
        {
            var deadline = DateTime.UtcNow.AddSeconds(4);
            using var call = client.TestRouteAsync(request, deadline: deadline, cancellationToken: ct);
            var result = await call.ResponseAsync.ConfigureAwait(false);
            var groups = result.Groups.ToArray();
            var targets = result.Addresses.Where(ip => ip.Length is 4 or 16)
                .Select(ip => new IPAddress(ip.Span)).Distinct().ToArray();
            return new XrayRouteResult(true, result.Outbound, groups) { Addresses = targets };
        }
        catch (RpcException ex) when (ex.StatusCode == StatusCode.Unknown && ex.Status.Detail.Contains("no clue", StringComparison.OrdinalIgnoreCase))
        {
            _logger.LogDebug(ex, "No explicit Xray rule matched");
            return new XrayRouteResult(false, "direct", []);
        }
        catch (RpcException ex)
        {
            _logger.LogWarning(ex, "Could not test the Xray route");
            throw new XrayFailure("xray-routing-unconfirmed");
        }
    }

    public async Task<NativeXrayUsage> UsageAsync(bool withAddresses, CancellationToken ct)
    {
        var channel = _channel ?? throw new XrayFailure("xray-routing-core");
        var client = new StatsService.StatsServiceClient(channel);
        var deadline = DateTime.UtcNow.AddSeconds(3);
        var request = new CounterQuery { Name = "user>>>" };
        var query = client.QueryStatsAsync(request, deadline: deadline, cancellationToken: ct);
        var response = await query.ResponseAsync.ConfigureAwait(false);
        var bytes = response.Items.ToDictionary(item => item.Name, item => item.Value, StringComparer.OrdinalIgnoreCase);
        var counts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var online = default(Dictionary<string, string[]>);
        if (withAddresses)
        {
            online = new Dictionary<string, string[]>(StringComparer.OrdinalIgnoreCase);
            var empty = new Empty();
            var call = client.GetUsersStatsAsync(empty, deadline: deadline, cancellationToken: ct);
            var users = await call.ResponseAsync.ConfigureAwait(false);
            foreach (var user in users.Users)
            {
                counts[user.Email] = user.Addresses.Count;
                online[user.Email] = user.Addresses.Select(item => item.Ip).ToArray();
            }
        }
        return new NativeXrayUsage(bytes, counts) { Online = online };
    }

    private Process Launch(params string[] args)
    {
        var options = new ProcessStartInfo(_binary)
        {
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardError = true,
            RedirectStandardOutput = true
        };
        foreach (var argument in args)
        {
            options.ArgumentList.Add(argument);
        }
        try
        {
            var process = Process.Start(options) ?? throw new XrayFailure("xray-core-failed");
            process.BeginErrorReadLine();
            if (args[0] is "run" or "api")
            {
                process.BeginOutputReadLine();
            }
            return process;
        }
        catch (Win32Exception ex)
        {
            _logger.LogWarning(ex, "Could not start Xray-core");
            _state = "missing";
            throw new XrayFailure("xray-core-missing");
        }
    }

    private static async Task FeedAsync(Process tool, string config, CancellationToken ct)
    {
        var text = config.AsMemory();
        await tool.StandardInput.WriteAsync(text, ct).ConfigureAwait(false);
        tool.StandardInput.Close();
    }

    private async Task TerminateAsync(Process process)
    {
        try
        {
            if (!process.HasExited)
            {
                process.Kill();
            }
            await process.WaitForExitAsync().ConfigureAwait(false);
        }
        catch (InvalidOperationException ex) when (process.HasExited)
        {
            _logger.LogDebug(ex, "Xray-core already exited");
        }
    }

    public async ValueTask DisposeAsync()
    {
        _channel?.Dispose();
        _channel = null;
        var process = _process;
        _process = null;
        if (process is not null)
        {
            await TerminateAsync(process).ConfigureAwait(false);
            process.Dispose();
        }
        _state = "stopped";
    }
}
