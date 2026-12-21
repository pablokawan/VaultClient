using System.Net;
using System.Text;
using Microsoft.Extensions.Configuration;
using VaultClient;
using VaultClient.Configuration;

namespace VaultClient.Testing;

internal static class ConfigurationScenario
{
    public static async Task RunAsync()
    {
        using var handler = new FixtureHandler();
        using var http = new HttpClient(handler) { BaseAddress = new Uri("http://localhost/") };
        var client = new VaultKvClient(http, new FixtureTokens());
        using var config = (ConfigurationRoot)new ConfigurationBuilder().AddVaultConfiguration(client, "sample").Build();
        var provider = config.Providers.OfType<VaultConfigurationProvider>().Single();

        handler.Root = true;
        Check(await provider.RefreshAsync() && config["RootValue"] == "root", "KV root object flattens without an extra path prefix");
        handler.Root = false;
        Check(await provider.RefreshAsync() && config["RootValue"] is null, "removed root values leave the snapshot");
        Check(config["shared:Name"] == "original" && config["shared:child:Items:1"] == "two",
            "leaf and folder coexist; arrays flatten");
        handler.Version = 2;
        Check(await provider.RefreshAsync() && config["shared:Name"] == "updated", "refresh updates values");
        Check(!await provider.RefreshAsync(), "unchanged snapshot does not reload");
        using (var callbackDeadline = new CancellationTokenSource(TimeSpan.FromSeconds(2)))
        {
            bool reentered = false;
            using var registration = provider.GetReloadToken().RegisterChangeCallback(_ =>
            {
                reentered = !provider.RefreshAsync(callbackDeadline.Token).GetAwaiter().GetResult();
            }, null);
            handler.Version = 1;
            Check(await provider.RefreshAsync() && reentered, "reload callback can reenter refresh");
        }
        using (var registration = provider.GetReloadToken().RegisterChangeCallback(_ =>
            throw new InvalidOperationException("Fixture subscriber failure."), null))
        {
            handler.Version = 2;
            Check(await provider.RefreshAsync() && config["shared:Name"] == "updated",
                "subscriber failure does not discard the new snapshot");
        }
        handler.Fail = true;
        try { await provider.RefreshAsync(); throw new Exception("Expected read failure"); }
        catch (VaultRequestException) { }
        Check(config["shared:Name"] == "updated", "failed refresh preserves previous snapshot");
        handler.Fail = false;
        handler.Duplicates = true;
        try { await provider.RefreshAsync(); throw new Exception("Expected collision"); }
        catch (InvalidOperationException) { }
        Check(config["shared:Name"] == "updated", "duplicate JSON keys preserve previous snapshot");
        handler.Duplicates = false;
        handler.Deleted = true;
        Check(await provider.RefreshAsync() && config["shared:Name"] is null, "successful refresh removes deleted values");

        handler.Deleted = false;
        handler.Version = 1;
        var requestsBeforeIdle = handler.Requests;
        await Task.Delay(150);
        Check(handler.Requests == requestsBeforeIdle, "watcher disabled by default");
        using var watched = (ConfigurationRoot)new ConfigurationBuilder()
            .AddVaultConfiguration(client, "sample", reloadInterval: TimeSpan.FromMilliseconds(50)).Build();
        handler.Version = 2;
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        while (watched["shared:Name"] != "updated")
            await Task.Delay(20, deadline.Token);
        Check(watched["shared:Name"] == "updated", "optional watcher reloads configuration");
        watched.Dispose();
        await Task.Delay(100);
        var requestsAfterDispose = handler.Requests;
        await Task.Delay(150);
        Check(handler.Requests == requestsAfterDispose, "watcher stops after configuration disposal");
    }

    static void Check(bool value, string message)
    {
        if (!value) throw new Exception(message);
        Console.WriteLine("OK: " + message);
    }

    sealed class FixtureTokens : IVaultTokenSource
    {
        public ValueTask<string> GetTokenAsync(CancellationToken cancellationToken = default) => ValueTask.FromResult("fixture");
    }

    sealed class FixtureHandler : HttpMessageHandler
    {
        public int Requests;
        public volatile int Version = 1;
        public volatile bool Fail;
        public volatile bool Duplicates;
        public volatile bool Deleted;
        public volatile bool Root;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref Requests);
            var path = request.RequestUri!.AbsolutePath;
            string? body = path switch
            {
                "/v1/kv/data/sample" when Root => """{"data":{"metadata":{"version":1},"data":{"RootValue":"root"}}}""",
                "/v1/kv/data/sample" => null,
                "/v1/kv/metadata/sample" => """{"data":{"keys":["shared","shared/"]}}""",
                "/v1/kv/metadata/sample/shared" => """{"data":{"keys":["child"]}}""",
                "/v1/kv/data/sample/shared" when Deleted => null,
                "/v1/kv/data/sample/shared" when Fail => null,
                "/v1/kv/data/sample/shared" when Duplicates => """{"data":{"metadata":{"version":1},"data":{"Name":"a","name":"b"}}}""",
                "/v1/kv/data/sample/shared" => Version == 1
                    ? """{"data":{"metadata":{"version":1},"data":{"Name":"original"}}}"""
                    : """{"data":{"metadata":{"version":2},"data":{"Name":"updated"}}}""",
                "/v1/kv/data/sample/shared/child" => """{"data":{"metadata":{"version":1},"data":{"Items":["one","two"]}}}""",
                _ => throw new InvalidOperationException("Unexpected fixture path")
            };
            var status = body is not null ? HttpStatusCode.OK : Fail ? HttpStatusCode.Forbidden : HttpStatusCode.NotFound;
            return Task.FromResult(new HttpResponseMessage(status) { Content = new StringContent(body ?? "{}", Encoding.UTF8, "application/json") });
        }
    }

}
