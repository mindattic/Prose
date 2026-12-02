namespace Prose.UnitTests;

using Microsoft.Extensions.Configuration;
using MindAttic.Legion;
using Prose.Core.Services;

/// <summary>
/// Coverage for the cloud-native credential resolution chain introduced by the
/// MindAttic.Vault adoption (commit 18b999389): SettingsService.VaultConfiguration
/// MUST take precedence over env vars, the shared MindAtticCredentialStore, and the
/// legacy Settings.json field — and MUST fall through cleanly when unset, blank, or
/// whitespace so the existing test fleet keeps passing.
/// Since PRS-T1412 the text-LLM ApiKey getters (claude, openai, gemini, deepseek,
/// mistral, kimi, perplexity, xai/grok, groq, together, openrouter, fireworks, cohere)
/// no longer consult VaultConfiguration, env vars or the legacy field at all — see
/// LampSettingsTests for their Vault-only coverage. This fixture now covers only the
/// non-text-LLM providers (elevenlabs, here-maps, google-maps) that still go through
/// the full chain, plus the one case (openai, pre-LAMP bare-folder redirect) where the
/// Vault-only path still falls through to the shared MindAttic credential store.
/// </summary>
[TestFixture]
public class SettingsServiceVaultTests
{
    private SettingsService svc = null!;
    private string tempDir = null!;
    private string? prevCredsEnv;
    private IConfiguration? prevVaultConfig;

    private static IConfiguration BuildConfig(params (string Key, string Value)[] pairs)
    {
        var dict = new Dictionary<string, string?>();
        foreach (var (k, v) in pairs) dict[k] = v;
        return new ConfigurationBuilder().AddInMemoryCollection(dict).Build();
    }

    [SetUp]
    public void Setup()
    {
        tempDir = Path.Combine(Path.GetTempPath(), "ss_vault_test_" + Guid.NewGuid().ToString("N")[..8]);
        prevCredsEnv = Environment.GetEnvironmentVariable("MINDATTIC_LLM_CREDENTIALS");
        Environment.SetEnvironmentVariable("MINDATTIC_LLM_CREDENTIALS", Path.Combine(tempDir, "creds"));
        prevVaultConfig = SettingsService.VaultConfiguration;
        SettingsService.VaultConfiguration = null;
        svc = new SettingsService(tempDir);
    }

    [TearDown]
    public void Teardown()
    {
        svc.Dispose();
        SettingsService.VaultConfiguration = prevVaultConfig;
        Environment.SetEnvironmentVariable("MINDATTIC_LLM_CREDENTIALS", prevCredsEnv);
        ClearProviderEnvVars();
        if (Directory.Exists(tempDir))
            Directory.Delete(tempDir, true);
    }

    private static void ClearProviderEnvVars()
    {
        foreach (var v in new[]
        {
            "PROSE_CLAUDE_API_KEY", "PROSE_OPENAI_API_KEY", "PROSE_GEMINI_API_KEY",
            "PROSE_ELEVENLABS_API_KEY", "PROSE_MAP_API_KEY", "PROSE_GOOGLE_MAPS_API_KEY",
            "PROSE_DEEPSEEK_API_KEY", "PROSE_MISTRAL_API_KEY", "PROSE_GROK_API_KEY",
            "PROSE_GROQ_API_KEY", "PROSE_TOGETHER_API_KEY", "PROSE_OPENROUTER_API_KEY",
            "PROSE_FIREWORKS_API_KEY", "PROSE_COHERE_API_KEY",
        })
        {
            Environment.SetEnvironmentVariable(v, null);
        }
    }

    // ── The one Vault-only tier the text-LLM keys keep (PRS-T1412): the pre-LAMP
    // bare-folder redirect's own fallback to the shared MindAttic credential store. ──

    [Test]
    public void Vault_NoVaultNoEnv_FallsBackToCredentialStore()
    {
        MindAtticCredentialStore.SetKey("openai", "store-openai");

        Assert.That(svc.OpenAiApiKey, Is.EqualTo("store-openai"));
    }

    // ── Non-text-LLM providers — still go through the full chain ──────────────

    [Test]
    public void Vault_ResolvesElevenLabsKey()
    {
        SettingsService.VaultConfiguration = BuildConfig(
            ("MindAttic:Vault:LLM:elevenlabs:apiKey", "vault-eleven"));

        Assert.That(svc.ElevenLabsApiKey, Is.EqualTo("vault-eleven"));
    }

    [Test]
    public void Vault_ResolvesHereMapsKey()
    {
        SettingsService.VaultConfiguration = BuildConfig(
            ("MindAttic:Vault:LLM:here-maps:apiKey", "vault-here"));

        Assert.That(svc.MapApiKey, Is.EqualTo("vault-here"));
    }

    [Test]
    public void Vault_ResolvesGoogleMapsKey()
    {
        SettingsService.VaultConfiguration = BuildConfig(
            ("MindAttic:Vault:LLM:google-maps:apiKey", "vault-google"));

        Assert.That(svc.GoogleMapsApiKey, Is.EqualTo("vault-google"));
    }

    // ── Provider matrix — every property that still goes through ResolveApiKey ─
    // Locks the provider-id contract. If any provider's key path drifts away
    // from "MindAttic:Vault:LLM:<id>:apiKey" this matrix fails fast. The
    // text-LLM providers are gone from here since PRS-T1412 (Vault-only now;
    // see LampSettingsTests for their coverage).

    [TestCase("elevenlabs", nameof(SettingsService.ElevenLabsApiKey))]
    [TestCase("here-maps",  nameof(SettingsService.MapApiKey))]
    [TestCase("google-maps", nameof(SettingsService.GoogleMapsApiKey))]
    public void Vault_ProviderMatrix_RoutesEachKey(string providerId, string propertyName)
    {
        var expected = $"vault-{providerId}";
        SettingsService.VaultConfiguration = BuildConfig(
            ($"MindAttic:Vault:LLM:{providerId}:apiKey", expected));

        var prop = typeof(SettingsService).GetProperty(propertyName)
            ?? throw new InvalidOperationException($"Property {propertyName} not found");
        var actual = (string?)prop.GetValue(svc);

        Assert.That(actual, Is.EqualTo(expected),
            $"VaultConfiguration[MindAttic:Vault:LLM:{providerId}:apiKey] should drive {propertyName}");
    }
}
