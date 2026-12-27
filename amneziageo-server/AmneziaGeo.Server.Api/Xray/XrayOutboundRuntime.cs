using System.Collections.Concurrent;
using System.ComponentModel;
using System.Diagnostics;
using System.Security.Cryptography;
using AmneziaGeo.Server.Routing.Host;
using AmneziaGeo.Server.Routing.Outbound;
using Microsoft.AspNetCore.DataProtection;

namespace AmneziaGeo.Server.Api.Xray;

internal sealed class XrayOutboundRuntime : IXrayOutbound, IAsyncDisposable
{
    internal const string CredentialPurpose = "AmneziaGeo.Xray.OutboundCredential.v1";
    private static readonly TimeSpan Startup = TimeSpan.FromSeconds(5);
    private readonly ConcurrentDictionary<string, Session> _running = new(StringComparer.Ordinal);
    private readonly IConfiguration _configuration;
    private readonly IHostNetwork _network;
    private readonly IDataProtector _credentials;
    private readonly ILogger<XrayOutboundRuntime> _logger;

    /// <summary>
    /// ctor
    /// </summary>
    public XrayOutboundRuntime(
        IHostNetwork network,
        IDataProtectionProvider protection,
        IConfiguration configuration,
        ILogger<XrayOutboundRuntime> logger)
    {
        _network = network;
        _credentials = protection.CreateProtector(CredentialPurpose);
        _configuration = configuration;
        _logger = logger;
    }

    public bool IsRunning(OutboundConfig connection) =>
        _running.TryGetValue(connection.Name, out var session) && session.Credential == connection.XrayCredential
        && session.Mtu == connection.Mtu && !session.Exit.IsCompleted;

    public async Task StartAsync(OutboundConfig connection, CancellationToken ct)
    {
        if (IsRunning(connection) && _network.HasLink(connection.Name))
        {
            return;
        }

        await StopAsync(connection.Name, ct).ConfigureAwait(false);
        if (!OperatingSystem.IsLinux() || _network.HasLink(connection.Name))
        {
            throw new InvalidOperationException("xray-outbound-interface");
        }

        var profile = Read(connection);
        var body = XrayOutboundProfile.Build(connection, profile);
        var executable = _configuration["Xray:OutboundExecutable"] ?? NativeXrayCore.Executable(_configuration);
        var start = new ProcessStartInfo(executable)
        {
            UseShellExecute = false, RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
        };
        start.ArgumentList.Add("run");
        start.ArgumentList.Add("-c");
        start.ArgumentList.Add("stdin:");
        var process = Launch(start);
        var closed = process.WaitForExitAsync(CancellationToken.None);
        var output = process.StandardOutput.BaseStream.CopyToAsync(Stream.Null);
        var errors = process.StandardError.BaseStream.CopyToAsync(Stream.Null);
        var drain = Task.WhenAll(output, errors);
        var session = new Session(process, closed, drain, connection.XrayCredential, connection.Mtu);
        var ready = false;
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(Startup);
            var text = body.AsMemory();
            await process.StandardInput.WriteAsync(text, timeout.Token).ConfigureAwait(false);
            process.StandardInput.Close();
            await ReadyAsync(connection.Name, closed, timeout.Token).ConfigureAwait(false);
            if (!_running.TryAdd(connection.Name, session))
            {
                throw new InvalidOperationException("xray-outbound-interface");
            }

            ready = true;
        }
        catch (Exception ex) when (ex is IOException || ex is OperationCanceledException && !ct.IsCancellationRequested)
        {
            _logger.LogWarning(ex, "Could not start Xray outbound {Name}", connection.Name);
            throw new InvalidOperationException("xray-outbound-core");
        }
        finally
        {
            if (!ready)
            {
                await EndAsync(session).ConfigureAwait(false);
            }
        }
    }

    public async Task StopAsync(string name, CancellationToken ct)
    {
        if (_running.TryRemove(name, out var session))
        {
            await EndAsync(session).ConfigureAwait(false);
        }
    }

    public async ValueTask DisposeAsync()
    {
        foreach (var name in _running.Keys)
        {
            await StopAsync(name, CancellationToken.None).ConfigureAwait(false);
        }
    }

    private XrayOutboundProfile Read(OutboundConfig connection)
    {
        try
        {
            var link = _credentials.Unprotect(connection.XrayCredential);
            return XrayOutboundProfile.Read(link) ?? throw new InvalidOperationException("xray-outbound-config");
        }
        catch (CryptographicException ex)
        {
            _logger.LogWarning(ex, "Could not open Xray outbound {Name}", connection.Name);
            throw new InvalidOperationException("xray-outbound-config");
        }
    }

    private Process Launch(ProcessStartInfo start)
    {
        try
        {
            return Process.Start(start) ?? throw new InvalidOperationException("xray-outbound-core");
        }
        catch (Win32Exception ex)
        {
            _logger.LogWarning(ex, "Could not launch the Xray core");
            throw new InvalidOperationException("xray-outbound-core");
        }
    }

    private async Task ReadyAsync(string name, Task exited, CancellationToken ct)
    {
        var wait = TimeSpan.FromMilliseconds(50);
        while (!exited.IsCompleted)
        {
            if (_network.HasLink(name))
            {
                return;
            }

            await Task.Delay(wait, ct).ConfigureAwait(false);
        }

        throw new InvalidOperationException("xray-outbound-core");
    }

    private async Task EndAsync(Session session)
    {
        using var process = session.Process;
        if (!session.Exit.IsCompleted)
        {
            try
            {
                process.Kill(entireProcessTree: true);
            }
            catch (InvalidOperationException ex) when (process.HasExited)
            {
                _logger.LogDebug(ex, "Xray outbound had already stopped");
            }
        }

        var budget = TimeSpan.FromSeconds(3);
        await session.Exit.WaitAsync(budget).ConfigureAwait(false);
        await session.Drain.WaitAsync(budget).ConfigureAwait(false);
    }

    private sealed record Session(Process Process, Task Exit, Task Drain, string Credential, int Mtu);
}
