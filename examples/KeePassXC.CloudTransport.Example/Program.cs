using System.Net;
using KeePassXC.CloudTransport;

if (args.Length == 1 && args[0] == "--live") return await LiveAcceptance.RunAsync();
if (args.Length != 0) return 2;

// This deliberately performs no network access and requires no real credentials.
var remotePath = CloudPath.Combine("example", "config.json");
if (remotePath != "example/config.json") return 1;
using var handler = new SmokeHandler();
await using var connection = CloudTransportFactory.Create(new CloudConnectionOptions
{
    Provider = CloudProvider.WebDav, Endpoint = "https://smoke.invalid/", CredentialTarget = "smoke"
}, new CloudTransportServices { Secrets = new SmokeSecrets(), HttpHandler = handler });
var status = await connection.CheckAsync();
if (status.Availability != CloudAvailability.Available || connection.Metrics.HttpRequests != 1) return 1;
Console.WriteLine("[PASS] CloudTransport NativeAOT smoke / public API linked");
return 0;

sealed class SmokeSecrets : ICloudSecretStore
{
    public (string User, string Password) Read(string target) => ("test", "test-only");
    public void Write(string target, string user, string secret) => throw new NotSupportedException();
}
sealed class SmokeHandler : HttpMessageHandler
{
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        => Task.FromResult(new HttpResponseMessage((HttpStatusCode)207)
        {
            Content = new StringContent("<d:multistatus xmlns:d=\"DAV:\"><d:response><d:href>/</d:href><d:propstat><d:prop><d:resourcetype><d:collection/></d:resourcetype></d:prop><d:status>HTTP/1.1 200 OK</d:status></d:propstat></d:response></d:multistatus>")
        });
}
