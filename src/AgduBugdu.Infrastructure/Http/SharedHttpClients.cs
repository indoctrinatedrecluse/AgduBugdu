using System;
using System.Net.Http;
using System.Net.Http.Headers;
using AgduBugdu.Core;

namespace AgduBugdu.Infrastructure.Http;

/// <summary>
/// Provides shared, connection-pooling HttpClient instances to prevent socket exhaustion.
/// </summary>
public static class SharedHttpClients
{
    private static readonly Lazy<HttpClient> LicenseClientLazy = new(() =>
    {
        var handler = new SocketsHttpHandler { PooledConnectionLifetime = TimeSpan.FromMinutes(15) };
        var client = new HttpClient(handler, disposeHandler: true)
        {
            Timeout = TimeSpan.FromSeconds(15)
        };
        client.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        client.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("AgduBugdu-Client", AppVersionInfo.CurrentVersion));
        return client;
    });

    public static HttpClient LicenseHttpClient => LicenseClientLazy.Value;
}
