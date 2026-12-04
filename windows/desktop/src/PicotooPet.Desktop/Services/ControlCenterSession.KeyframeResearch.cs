using System.Text.Json;

namespace PicotooPet.Desktop.Services;

public sealed partial class ControlCenterSession
{
    // Existing WPF paired session and approval center, not a second host or CLI.
    // This creates ONLY a Pending resource approval. No Worker/GPU starts here.
    public async Task<JsonElement> RequestKeyframeResearchAuthorizationAsync(JsonElement frozenScope, CancellationToken ct)
    {
        using var client = CreateWorkerChallengePreflightClient();
        return await client.RegisterKeyframeResearchAsync(frozenScope, ct).ConfigureAwait(false);
    }
}
