using MindAttic.Legion;

namespace MindAttic.Tickets.Cli.Reasoning;

/// <summary>
/// The one model call behind <c>tickets reason</c> and <c>tickets gaps</c>, made through MindAttic.Legion, which owns every
/// model call; keys resolve from MindAttic.Vault's shared store inside Legion, never here. One strong model, not a panel:
/// the first configured provider (or the one asked for) at the requested tier, falling through to the next on a failure.
/// Each candidate's key is health-checked through Legion before it's asked for real (M.TIX-T612): a key that's there but
/// revoked, exhausted or misbehaving is skipped and said so, the same as one that's missing, rather than silently trying
/// the real call and letting a weaker fallback provider answer unremarked.
/// </summary>
public static class PlanModel
{
    public static async Task<(string Provider, string Model, string Reply)> AskAsync(PlanPrompt prompt, string? provider, ModelTier tier,
        int maxTokens, TimeSpan timeout, CancellationToken ct = default)
    {
        using var http = new HttpClient { Timeout = timeout };
        var legion = new LegionClient(http);
        var health = new LlmHealthCheck(legion);
        var chain = provider is not null ? [provider] : LlmProviderCatalog.DefaultIds.ToList();
        var errors = new List<string>();
        var skipped = new List<string>();
        foreach (var id in chain)
        {
            if (!legion.IsProviderConfigured(id)) { errors.Add($"{id}: no key in the Vault"); continue; }
            var probe = await health.CheckOneAsync(id, timeout, ct);
            if (probe.Status != "OK")
            {
                errors.Add($"{id}: {probe.Status}");
                skipped.Add(id);
                continue;
            }
            var model = LlmProviderCatalog.GetTieredModel(id, tier);
            try
            {
                var reply = await legion.CallAsync(id, prompt.System, prompt.User, maxTokens, temperature: 0.2, modelOverride: model, ct: ct);
                if (!string.IsNullOrWhiteSpace(reply))
                {
                    if (skipped.Count > 0)
                        Console.Error.WriteLine($"Skipped unhealthy provider(s) ahead of {id} in the chain: {string.Join(", ", skipped)}.");
                    return (id, model ?? "default", reply);
                }
                errors.Add($"{id}: empty reply");
            }
            catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or InvalidOperationException)
            {
                errors.Add($"{id}: {ex.Message.Split('\n')[0]}");
            }
        }
        throw new InvalidOperationException("No model answered through Legion (run 'legion health'): " + string.Join("; ", errors));
    }

    public static ModelTier ParseTier(string tier) =>
        Enum.TryParse<ModelTier>(tier, ignoreCase: true, out var t) ? t : throw new ArgumentException($"Unknown tier '{tier}' (low, medium, high, higher, highest).");
}
