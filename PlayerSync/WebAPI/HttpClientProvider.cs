using MareSynchronos.MareConfiguration;
using MareSynchronos.WebAPI.SignalR;
using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Reflection;
using System.Text;

namespace MareSynchronos.WebAPI;

public class HttpClientProvider : IDisposable
{
    private readonly ServerConfigService? _serverConfigService;
    private HttpClient? _currentClient;

    public HttpClientProvider(ServerConfigService? serverConfigService = null)
    {
        _serverConfigService = serverConfigService;
    }

    private Uri? GetConfiguredServiceUri()
    {
        var config = _serverConfigService?.Current;
        if (config == null || config.ServerStorage == null || config.ServerStorage.Count == 0)
            return null;

        var idx = config.CurrentServer;
        if (idx < 0 || idx >= config.ServerStorage.Count)
            idx = 0;

        var raw = config.ServerStorage[idx]?.ServerUri;
        return Uri.TryCreate(raw, UriKind.Absolute, out var uri) ? uri : null;
    }

    // Called by whoever is currently directly accepting a HttpClient and using it
    public HttpClient GetHttpClient()
    {
        if (_currentClient == null)
        {
            RecreateHttpClient();
        }

        if (_currentClient == null)
        {
            throw new ObjectDisposedException(nameof(HttpClientProvider));
        }

        return _currentClient;
    }

    public void RecreateHttpClient(string? proxyUri = null)
    {
        // 1.15.6.444 (Blocker 3): disable automatic redirects and validate every DNS-resolved IP in ConnectCallback
        // so redirects or DNS records resolving to loopback/RFC1918/link-local cannot bypass TryValidateDownloadUrl.
        SocketsHttpHandler handler = new()
        {
            AllowAutoRedirect = false,
            UseProxy = false,

            PooledConnectionLifetime = TimeSpan.FromMinutes(10),
            PooledConnectionIdleTimeout = TimeSpan.FromMinutes(2),
            ConnectCallback = (context, ct) => NetworkUrlValidation.ConnectWithIpValidationAsync(
                context.DnsEndPoint.Host,
                context.DnsEndPoint.Port,
                GetConfiguredServiceUri(),
                ct),
        };

        if (!string.IsNullOrWhiteSpace(proxyUri))
        {
            // this doesn't need to be encrypted as the traffic passing through the proxy itself is https
            Uri proxyServerUri = new Uri($"http://{proxyUri}:8080", UriKind.Absolute);
            var proxyServer = new WebProxy(proxyServerUri)
            {
                // setup credentials
                UseDefaultCredentials = false
            };

            handler.UseProxy = true;
            handler.Proxy = proxyServer;
        }

        var redirectHandler = new SafeRedirectHandler(handler, GetConfiguredServiceUri);
        var newClient = new HttpClient(redirectHandler, disposeHandler: true);
        var ver = Assembly.GetExecutingAssembly().GetName().Version;
        newClient.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("PlayerSync", ver!.Major + "." + ver!.Minor + "." + ver!.Build));
        newClient.Timeout = Timeout.InfiniteTimeSpan; // we set CancellationToken timeouts for various requests

        var oldClient = Interlocked.Exchange(ref _currentClient, newClient); // Atomically swap in the new client and get out the previous client in a thread-safe manner

        oldClient?.CancelPendingRequests();
        oldClient?.Dispose();
    }

    public void Dispose()
    {
        HttpClient? currentClient;

        currentClient = Interlocked.Exchange(ref _currentClient, null);

        currentClient?.CancelPendingRequests();
        currentClient?.Dispose();
    }
}
