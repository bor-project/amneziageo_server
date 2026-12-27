using System.Net;
using System.Text;
using System.Text.Json;
using AmneziaGeo.Server.Api.Xray;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.Logging.Abstractions;

namespace AmneziaGeo.Server.Tests;

public sealed class XrayAdapterTests
{
    [Fact]
    public async Task ReconcilesAnAcknowledgementLostAfterCreatingAnInbound()
    {
        var ct = TestContext.Current.CancellationToken;
        var id = Guid.NewGuid();
        var tag = "ag-" + id.ToString("N");
        var present = false;
        var posts = 0;
        var kept = new { id = 2, tag = "external", protocol = "vless", port = 443 };
        var created = new
        {
            id = 9, tag, remark = "test", protocol = "vless", port = 4040, enable = true,
            settings = new { decryption = "none", clients = Array.Empty<object>() },
            streamSettings = new { network = "tcp", security = "none" },
            sniffing = new { enabled = false }
        };
        var handler = new Stub((method, path) =>
        {
            if (path.EndsWith("/inbounds/list", StringComparison.Ordinal))
            {
                return Ok(present ? new object[] { kept, created } : [kept]);
            }

            if (path.EndsWith("/inbounds/add", StringComparison.Ordinal))
            {
                posts++;
                present = true;
                throw new TaskCanceledException();
            }

            return Status();
        });
        var directory = Directory.CreateTempSubdirectory("ag-xui-");
        try
        {
            var adapter = await OpenAsync(directory.FullName, handler, ct).ConfigureAwait(true);
            var settings = JsonSerializer.SerializeToElement(new { decryption = "none" });
            var stream = JsonSerializer.SerializeToElement(new { network = "tcp" });
            var sniffing = JsonSerializer.SerializeToElement(new { enabled = false });
            var request = new XrayInboundCreate(id, "test", "vless", "", 4040, true, settings, stream, sniffing);

            var first = await adapter.EnsureInboundAsync(request, ct).ConfigureAwait(true);
            var second = await adapter.EnsureInboundAsync(request, ct).ConfigureAwait(true);
            var inventory = await adapter.ListInboundsAsync(ct).ConfigureAwait(true);

            Assert.Equal(XrayChangeState.Recorded, first.State);
            Assert.Equal(first, second);
            Assert.Equal(1, posts);
            Assert.Contains(inventory, inbound => inbound.Tag == "external");
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task RetriesAfterAnUnknownSaveAndHandlesPermissionFailure()
    {
        var ct = TestContext.Current.CancellationToken;
        var sends = 0;
        var unreachable = false;
        var handler = new Stub((method, path) =>
        {
            if (path.EndsWith("/inbounds/list", StringComparison.Ordinal))
            {
                if (unreachable)
                {
                    throw new HttpRequestException();
                }

                return Ok(Array.Empty<object>());
            }

            if (path.EndsWith("/inbounds/add", StringComparison.Ordinal))
            {
                sends++;
                if (sends == 1)
                {
                    unreachable = true;
                    throw new TaskCanceledException();
                }

                return new HttpResponseMessage(HttpStatusCode.Forbidden);
            }

            return Status();
        });
        var directory = Directory.CreateTempSubdirectory("ag-xui-");
        try
        {
            var adapter = await OpenAsync(directory.FullName, handler, ct).ConfigureAwait(true);
            var empty = JsonSerializer.SerializeToElement(new { });
            var request = new XrayInboundCreate(Guid.NewGuid(), "test", "vless", "", 4040, false, empty, empty, empty);

            var pending = await adapter.EnsureInboundAsync(request, ct).ConfigureAwait(true);
            unreachable = false;
            var denied = await adapter.EnsureInboundAsync(request, ct).ConfigureAwait(true);

            Assert.Equal(XrayChangeState.Unknown, pending.State);
            Assert.Equal(XrayChangeState.Rejected, denied.State);
            Assert.Equal("xray-forbidden", denied.Code);
            Assert.Equal(2, sends);
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task KeepsTheTokenProtectedAndRejectsADifferentPanel()
    {
        var ct = TestContext.Current.CancellationToken;
        var panelId = "panel-a";
        var token = Guid.NewGuid().ToString();
        var handler = new Stub((method, path) => Status(panelId));
        var directory = Directory.CreateTempSubdirectory("ag-xui-");
        try
        {
            var settings = Settings(directory.FullName);
            var address = XuiSettings.Address("https://xui.example/location/panel/");
            await settings.SaveAsync(address, token, panelId, ct).ConfigureAwait(true);
            var file = Path.Combine(directory.FullName, "3x-ui.json");
            var serialized = await File.ReadAllTextAsync(file, ct).ConfigureAwait(true);
            var stored = await settings.ReadAsync(ct).ConfigureAwait(true);
            var connection = new XuiConnection(settings, handler);
            var visible = await connection.ReadSettingsAsync(ct).ConfigureAwait(true);

            Assert.Equal("https://xui.example/location/", visible.Url);
            Assert.True(visible.HasToken);
            Assert.DoesNotContain(token, serialized, StringComparison.Ordinal);
            Assert.NotNull(stored);
            Assert.Equal(token, settings.ReadToken(stored));

            panelId = "panel-b";
            var ex = await Assert.ThrowsAsync<XrayFailure>(() => connection.ReadStatusAsync(ct)).ConfigureAwait(true);
            Assert.Equal("xray-panel-changed", ex.Code);
            Assert.Equal("xray-address", Assert.Throws<XrayFailure>(() => XuiSettings.Address("http://xui.example")).Code);
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    private static async Task<XuiAdapter> OpenAsync(string directory, Stub handler, CancellationToken ct)
    {
        var settings = Settings(directory);
        var address = new Uri("https://xui.example/");
        await settings.SaveAsync(address, "token", "panel-a", ct).ConfigureAwait(false);
        var connection = new XuiConnection(settings, handler);
        return new XuiAdapter(connection);
    }

    private static XuiSettings Settings(string directory)
    {
        var provider = new EphemeralDataProtectionProvider();
        return new XuiSettings(directory, provider, NullLogger<XuiSettings>.Instance);
    }

    private static HttpResponseMessage Status(string id = "panel-a") =>
        Ok(new { panelGuid = id, panelVersion = "3.13.0", xray = new { state = "running", version = "26.12.22" } });

    private static HttpResponseMessage Ok(object value)
    {
        var json = JsonSerializer.Serialize(new { success = true, obj = value });
        return new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json")
        };
    }

    private sealed class Stub : HttpMessageHandler, IHttpClientFactory
    {
        private readonly Func<HttpMethod, string, HttpResponseMessage> _reply;

        /// <summary>
        /// ctor
        /// </summary>
        public Stub(Func<HttpMethod, string, HttpResponseMessage> reply)
        {
            _reply = reply;
        }

        public HttpClient CreateClient(string name) => new(this, disposeHandler: false);

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var response = _reply(request.Method, request.RequestUri!.AbsolutePath);
            return Task.FromResult(response);
        }
    }
}
