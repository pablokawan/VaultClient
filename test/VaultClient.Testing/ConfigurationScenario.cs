using System.Net;
using System.Text;
using Microsoft.Extensions.Configuration;
using Vault;
using Vault.Configuration;

namespace Vault.Testing;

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

        await CheckSnapshotLimitsAsync();
        await CheckRefreshTimeoutAsync();
        await CheckSharedClientAsync();
    }

    static async Task CheckSharedClientAsync()
    {
        using var handler = new FixtureHandler();
        using var http = new HttpClient(handler) { BaseAddress = new Uri("http://localhost/") };
        var settings = new VaultClientSettings(http.BaseAddress, new FixtureTokens()) { HttpClient = http };
        await using IVaultClient vault = new VaultClient(settings);
        using (var config = (ConfigurationRoot)new ConfigurationBuilder()
            .AddVaultConfiguration(vault, "sample").Build())
        {
            Check(config["shared:Name"] == "original", "configuration provider accepts the high-level client interface");
            var provider = config.Providers.OfType<VaultConfigurationProvider>().Single();
            handler.Version = 2;
            Check(await provider.RefreshAsync() && config["shared:Name"] == "updated", "high-level client supports configuration refresh");
        }
        Check(await vault.ReadAsync("sample/shared") is { Version: 2 },
            "disposing configuration preserves the shared high-level client");
    }

    static async Task CheckSnapshotLimitsAsync()
    {
        using var handler = new FixtureHandler();
        using var http = new HttpClient(handler) { BaseAddress = new Uri("http://localhost/") };
        var client = new VaultKvClient(http, new FixtureTokens());
        long originalBytes = Encoding.UTF8.GetByteCount("shared:Nameoriginalshared:child:Items:0oneshared:child:Items:1two");

        Check(VaultConfigurationProvider.DefaultMaxSnapshotBytes == 16 * 1024 * 1024,
            "default configuration snapshot limit is 16 MiB");
        using var config = (ConfigurationRoot)new ConfigurationBuilder()
            .AddVaultConfiguration(client, "sample", maxSnapshotBytes: originalBytes).Build();
        var provider = config.Providers.OfType<VaultConfigurationProvider>().Single();
        Check(config["shared:Name"] == "original", "snapshot accepts its exact UTF-8 size limit");
        handler.Version = 3;
        try { await provider.RefreshAsync(); throw new Exception("Expected snapshot size limit"); }
        catch (InvalidOperationException ex) when (ex.Message == "Vault configuration snapshot exceeds its size limit.") { }
        Check(config["shared:Name"] == "original" && config["shared:child:Items:1"] == "two",
            "oversize multi-secret refresh preserves the entire snapshot and counts UTF-8 bytes");

        using var expanded = (ConfigurationRoot)new ConfigurationBuilder()
            .AddVaultConfiguration(client, "sample", maxSnapshotBytes: originalBytes + 8).Build();
        Check(expanded["shared:Name"] == "éééééééé", "increasing the snapshot limit permits larger secret values");

        handler.Version = 1;
        using (var watched = (ConfigurationRoot)new ConfigurationBuilder()
            .AddVaultConfiguration(client, "sample", reloadInterval: TimeSpan.FromMilliseconds(50), maxSnapshotBytes: originalBytes).Build())
        {
            int requestsBeforeOverflow = handler.Requests;
            handler.Version = 3;
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            while (handler.Requests < requestsBeforeOverflow + 6)
                await Task.Delay(20, deadline.Token);
            Check(watched["shared:Name"] == "original", "watcher retains the previous snapshot when the size limit is exceeded");
            handler.Version = 2;
            while (watched["shared:Name"] != "updated")
                await Task.Delay(20, deadline.Token);
            Check(watched["shared:Name"] == "updated", "watcher recovers after an oversized snapshot");
        }

        using var defaultConfig = (ConfigurationRoot)new ConfigurationBuilder()
            .AddVaultConfiguration(client, "sample").Build();
        var defaultProvider = defaultConfig.Providers.OfType<VaultConfigurationProvider>().Single();
        handler.LargeValueBody = "{\"data\":{\"metadata\":{\"version\":4},\"data\":{\"Name\":\""
            + new string('x', 8 * 1024 * 1024) + "\"}}}";
        try { await defaultProvider.RefreshAsync(); throw new Exception("Expected default snapshot size limit"); }
        catch (InvalidOperationException ex) when (ex.Message == "Vault configuration snapshot exceeds its size limit.") { }
        Check(defaultConfig["shared:Name"] == "updated" && defaultConfig["Name"] is null,
            "default limit rejects more than 16 MiB aggregated across individually smaller responses");

        try { using var invalid = new VaultConfigurationProvider(client, "sample", maxSnapshotBytes: 0); throw new Exception("Expected invalid size limit"); }
        catch (ArgumentOutOfRangeException) { }
        try { using var invalid = new VaultConfigurationProvider(client, "sample", refreshTimeout: TimeSpan.Zero); throw new Exception("Expected invalid time limit"); }
        catch (ArgumentOutOfRangeException) { }
    }

    static async Task CheckRefreshTimeoutAsync()
    {
        using var handler = new FixtureHandler();
        using var http = new HttpClient(handler) { BaseAddress = new Uri("http://localhost/"), Timeout = TimeSpan.FromSeconds(5) };
        var client = new VaultKvClient(http, new FixtureTokens());
        using var config = (ConfigurationRoot)new ConfigurationBuilder()
            .AddVaultConfiguration(client, "sample", refreshTimeout: TimeSpan.FromSeconds(1)).Build();
        var provider = config.Providers.OfType<VaultConfigurationProvider>().Single();
        handler.Version = 2;
        handler.DelayMilliseconds = 400;
        try { await provider.RefreshAsync(); throw new Exception("Expected refresh timeout"); }
        catch (TimeoutException) { }
        Check(config["shared:Name"] == "original", "overall deadline spans multiple requests and retains the previous snapshot");

        using var callerCancellation = new CancellationTokenSource(TimeSpan.FromMilliseconds(50));
        try { await provider.RefreshAsync(callerCancellation.Token); throw new Exception("Expected caller cancellation"); }
        catch (OperationCanceledException) when (callerCancellation.IsCancellationRequested) { }
        Check(config["shared:Name"] == "original", "caller cancellation retains the previous snapshot");
        handler.DelayMilliseconds = 0;
        Check(await provider.RefreshAsync() && config["shared:Name"] == "updated", "refresh can recover after a timeout");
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
        public volatile int DelayMilliseconds;
        public volatile string? LargeValueBody;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref Requests);
            if (DelayMilliseconds > 0)
                await Task.Delay(DelayMilliseconds, cancellationToken);
            var path = request.RequestUri!.AbsolutePath;
            string? body = path switch
            {
                "/v1/kv/data/sample" or "/v1/kv/data/sample/shared" when LargeValueBody is not null => LargeValueBody,
                "/v1/kv/data/sample" when Root => """{"data":{"metadata":{"version":1},"data":{"RootValue":"root"}}}""",
                "/v1/kv/data/sample" => null,
                "/v1/kv/metadata/sample" => """{"data":{"keys":["shared","shared/"]}}""",
                "/v1/kv/metadata/sample/shared" => """{"data":{"keys":["child"]}}""",
                "/v1/kv/data/sample/shared" when Deleted => null,
                "/v1/kv/data/sample/shared" when Fail => null,
                "/v1/kv/data/sample/shared" when Duplicates => """{"data":{"metadata":{"version":1},"data":{"Name":"a","name":"b"}}}""",
                "/v1/kv/data/sample/shared" when Version == 3 => """{"data":{"metadata":{"version":3},"data":{"Name":"éééééééé"}}}""",
                "/v1/kv/data/sample/shared" => Version == 1
                    ? """{"data":{"metadata":{"version":1},"data":{"Name":"original"}}}"""
                    : """{"data":{"metadata":{"version":2},"data":{"Name":"updated"}}}""",
                "/v1/kv/data/sample/shared/child" => """{"data":{"metadata":{"version":1},"data":{"Items":["one","two"]}}}""",
                _ => throw new InvalidOperationException("Unexpected fixture path")
            };
            var status = body is not null ? HttpStatusCode.OK : Fail ? HttpStatusCode.Forbidden : HttpStatusCode.NotFound;
            return new HttpResponseMessage(status) { Content = new StringContent(body ?? "{}", Encoding.UTF8, "application/json") };
        }
    }

}
