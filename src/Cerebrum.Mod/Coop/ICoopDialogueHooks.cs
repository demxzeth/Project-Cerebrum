using Cerebrum.Core.Contracts;

namespace Cerebrum.Mod.Coop;

/// <summary>
/// Dialogue-bridge hooks into the co-op layer: remote (host) LLM generation for guests,
/// stable player attribution for memory writes, and post-dialogue memory-change notifications
/// that drive delta synchronization. All members must be safe to call from background threads.
/// </summary>
public interface ICoopDialogueHooks
{
    /// <summary>True when this client should generate replies on the host instead of locally.</summary>
    bool ShouldUseRemoteLlm { get; }

    /// <summary>Stable GUID of the local player installation (null when solo/offline).</summary>
    string? LocalPlayerGuid { get; }

    /// <summary>Display name of the local player for memory attribution (null when solo/offline).</summary>
    string? LocalPlayerDisplayName { get; }

    /// <summary>
    /// Generates a reply on the host for the given NPC conversation.
    /// Returns null when remote generation is unavailable (bridge falls back to local generation).
    /// </summary>
    Task<string?> GenerateRemoteReplyAsync(
        NpcProfile npc,
        string playerMessage,
        WorldContext world,
        CancellationToken cancellationToken);

    /// <summary>Called after dialogue turns were appended locally (drives delta sync).</summary>
    void OnDialogueMemoryWritten(string npcId);
}
