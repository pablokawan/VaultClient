namespace VaultClient.Testing;

internal static class TestScenarios
{
    public static async Task RunAsync(string[] args)
    {
        await AuthenticationScenario.RunAsync();
        await ReliabilityScenario.RunAsync();
        await ConfigurationScenario.RunAsync();
        if (args.Length != 0)
            await VaultScenario.RunAsync(args);
    }
}
