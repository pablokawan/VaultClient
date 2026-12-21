using VaultClient.Testing;

await ManagedCompatibilityScenario.RunAsync();
await TestScenarios.RunAsync(args);
