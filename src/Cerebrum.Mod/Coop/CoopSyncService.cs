using System.Collections.Concurrent;
using System.Security;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Cerebrum.Core.Config;
using Cerebrum.Core.Contracts;
using Cerebrum.Core.Coop;
using Cerebrum.Core.Gameplay;
using Cerebrum.Core.Memory;
using Cerebrum.Core.Prompts;
using Cerebrum.Core.Tools;
using Cerebrum.Mod.Gameplay;
using Longhouse.Butter;
using Longhouse.Core;

namespace Cerebrum.Mod.Coop;

/// <summary>
/// Co-op synchronization over <see cref="ICoopTransportService"/> (Longhouse.Butter).
/// The host instance is authoritative for campaign memory: guests pull a full snapshot of
/// the campaign folder on connect, LLM generation can be proxied to the host (serialized
/// per NPC so dialogues never interleave), and post-dialogue file deltas flow in both
/// directions. Player identity (stable GUID + display name) attributes every turn/fact
/// so NPCs treat each visitor as a distinct person.
/// </summary>
public sealed class CoopSyncService : ICoopDialogueHooks, IDisposable
{
    private const int ProtocolVersion = 1;
    private const double DirtySweepIntervalSeconds = 10.0;
    private const int ConnectRetryAttempts = 20;
    private const int ConnectRetryDelayMs = 3000;
    private const int RemoteGenerationTimeoutSeconds = 180;
    private const int MaxSyncFileBytes = 4 * 1024 * 1024;
    private const int MaxSyncFileBase64Length = ((MaxSyncFileBytes + 2) / 3) * 4;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    private readonly ICoopTransportService _transport;
    private readonly ILogger _logger;
    private readonly PlayerIdentityStore _identityStore;
    private readonly Func<CerebrumConfig> _configProvider;
    private readonly JsonMemoryStore _memoryStore;
    private readonly NpcDossierStore _dossierStore;
    private readonly CampaignLedger? _ledger;
    private readonly RumorService? _rumorService;
    private readonly DialoguePromptBuilder _promptBuilder;
    private readonly ILlmClient _llmClient;
    private readonly MemorySummarizer _summarizer;
    private readonly LonghouseGameplayHub? _hub;
    private readonly Func<WorldContext> _worldProvider;
    private readonly Func<WorldContext> _liveWorldProvider;
    private readonly Func<string?> _slotNameProvider;
    private readonly Action<string> _onCampaignReplaced;
    private readonly string _modDirectory;

    private readonly ConcurrentDictionary<int, PeerInfo> _peers = new();
    private readonly ConcurrentDictionary<string, TaskCompletionSource<string?>> _pendingGenerations = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _generationGates = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, string> _fileHashes = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, byte[]> _stagingFiles = new(StringComparer.OrdinalIgnoreCase);
    private readonly object _stagingLock = new();
    private readonly object _loopCtsLock = new();

    private CancellationTokenSource? _loopCts;
    private bool _started;
    private bool _disposed;
    private double _tickAccumulator;
    private WorldContext? _cachedWorldContext;

    public CoopSyncService(
        ICoopTransportService transport,
        ILogger logger,
        PlayerIdentityStore identityStore,
        Func<CerebrumConfig> configProvider,
        JsonMemoryStore memoryStore,
        NpcDossierStore dossierStore,
        CampaignLedger? ledger,
        RumorService? rumorService,
        DialoguePromptBuilder promptBuilder,
        ILlmClient llmClient,
        MemorySummarizer summarizer,
        LonghouseGameplayHub? hub,
        Func<WorldContext> worldProvider,
        Func<string?> slotNameProvider,
        Action<string> onCampaignReplaced,
        string modDirectory)
    {
        _transport = transport ?? throw new ArgumentNullException(nameof(transport));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _identityStore = identityStore ?? throw new ArgumentNullException(nameof(identityStore));
        _configProvider = configProvider ?? throw new ArgumentNullException(nameof(configProvider));
        _memoryStore = memoryStore ?? throw new ArgumentNullException(nameof(memoryStore));
        _dossierStore = dossierStore ?? throw new ArgumentNullException(nameof(dossierStore));
        _ledger = ledger;
        _rumorService = rumorService;
        _promptBuilder = promptBuilder ?? throw new ArgumentNullException(nameof(promptBuilder));
        _llmClient = llmClient ?? throw new ArgumentNullException(nameof(llmClient));
        _summarizer = summarizer ?? throw new ArgumentNullException(nameof(summarizer));
        _hub = hub;
        _worldProvider = worldProvider ?? throw new ArgumentNullException(nameof(worldProvider));
        _liveWorldProvider = () => _hub?.BuildLiveWorldContext(_worldProvider()) ?? _worldProvider();
        _slotNameProvider = slotNameProvider ?? throw new ArgumentNullException(nameof(slotNameProvider));
        _onCampaignReplaced = onCampaignReplaced ?? throw new ArgumentNullException(nameof(onCampaignReplaced));
        _modDirectory = modDirectory ?? throw new ArgumentNullException(nameof(modDirectory));

        _transport.MessageReceived += OnTransportMessage;
        _transport.PeerDisconnected += OnPeerDisconnected;
        _transport.HostDisconnected += OnHostDisconnected;
    }

    private sealed record PeerInfo(string Guid, string DisplayName);

    // ---------- ICoopDialogueHooks ----------

    public bool ShouldUseRemoteLlm
    {
        get
        {
            CerebrumConfig cfg = _configProvider();
            return _started
                   && cfg.CoopEnabled
                   && string.Equals(cfg.CoopLlmSource, "Host", StringComparison.OrdinalIgnoreCase)
                   && _transport.IsConnectedToHost;
        }
    }

    public string? LocalPlayerGuid => _started ? CurrentIdentity().Guid : null;

    public string? LocalPlayerDisplayName => _started ? CurrentIdentity().DisplayName : null;

    public async Task<string?> GenerateRemoteReplyAsync(
        NpcProfile npc,
        string playerMessage,
        WorldContext world,
        CancellationToken cancellationToken)
    {
        if (!ShouldUseRemoteLlm)
        {
            return null;
        }

        PlayerIdentity identity = CurrentIdentity();
        string requestId = Guid.NewGuid().ToString("N");
        var tcs = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        _pendingGenerations[requestId] = tcs;
        try
        {
            var request = new GenRequestMessage
            {
                Kind = "gen_request",
                RequestId = requestId,
                NpcId = npc.NpcId,
                NpcDisplayName = npc.DisplayName,
                Settlement = npc.Settlement,
                Role = npc.RoleOrOccupation,
                Age = npc.Age,
                Gender = npc.Gender,
                PlayerGuid = identity.Guid,
                PlayerName = identity.DisplayName,
                Message = playerMessage,
                Language = _configProvider().Language,
                KnowsName = npc.KnowsPlayerName &&
                            string.Equals(npc.KnownPlayerName, identity.DisplayName, StringComparison.OrdinalIgnoreCase)
            };

            if (!_transport.SendToHost(Serialize(request)))
            {
                return null;
            }

            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeoutCts.CancelAfter(TimeSpan.FromSeconds(RemoteGenerationTimeoutSeconds));
            return await tcs.Task.WaitAsync(timeoutCts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            _logger.Warn("[Cerebrum][Coop] Remote generation cancelled/timed out; falling back to local generation.");
            return null;
        }
        finally
        {
            _pendingGenerations.TryRemove(requestId, out _);
        }
    }

    public void OnDialogueMemoryWritten(string npcId)
    {
        if (!_started || _disposed)
        {
            return;
        }

        try
        {
            SweepDirtyFiles(excludePeerId: -1);
        }
        catch (Exception ex)
        {
            _logger.Warn($"[Cerebrum][Coop] Dirty sweep after dialogue failed: {ex.Message}");
        }
    }

    // ---------- Lifecycle ----------

    /// <summary>
    /// (Re)starts coop for the active campaign: listens and/or connects out depending on
    /// the configured role. Safe to call on every campaign switch.
    /// </summary>
    public void StartForCampaign()
    {
        if (_disposed)
        {
            return;
        }

        CerebrumConfig cfg = _configProvider();
        if (!cfg.CoopEnabled)
        {
            StopInternal();
            _started = false;
            _logger.Info("[Cerebrum][Coop] Disabled in config; skipping transport start.");
            return;
        }

        // Already connected as a guest (e.g. snapshot just installed and the store rebound):
        // keep the session and just refresh file hashes — reconnecting would loop snapshots.
        if (_transport.IsConnectedToHost)
        {
            _started = true;
            ResetHashesFromDisk();
            _logger.Info("[Cerebrum][Coop] Already connected to host; keeping session, hashes refreshed.");
            return;
        }

        // Already listening as authoritative host (e.g. host loaded another save):
        // keep the listener alive so guests stay connected and push the new campaign snapshot.
        string role = string.IsNullOrWhiteSpace(cfg.CoopRole) ? "Auto" : cfg.CoopRole.Trim();
        bool wantListen = !string.Equals(role, "Guest", StringComparison.OrdinalIgnoreCase);
        bool wantConnect = !string.Equals(role, "Host", StringComparison.OrdinalIgnoreCase);
        if (IsAuthoritativeHost && wantListen && !wantConnect)
        {
            _started = true;
            ResetHashesFromDisk();
            PushSnapshotToPeers();
            _logger.Info("[Cerebrum][Coop] Host campaign switched; listener kept alive and snapshot pushed to peers.");
            return;
        }

        StopInternal();

        _started = true;
        CancellationToken loopToken;
        lock (_loopCtsLock)
        {
            _loopCts = new CancellationTokenSource();
            loopToken = _loopCts.Token;
        }
        _peers.Clear();
        ResetHashesFromDisk();

        if (wantListen)
        {
            bool listening = _transport.StartListening(cfg.CoopHostPort);
            _logger.Info(listening
                ? $"[Cerebrum][Coop] Host listening on port {cfg.CoopHostPort} (role={role})."
                : $"[Cerebrum][Coop] Could not listen on port {cfg.CoopHostPort} (role={role}); continuing as guest/candidate.");
        }

        if (wantConnect)
        {
            _ = Task.Run(() => ConnectLoopAsync(cfg.CoopHostAddress, cfg.CoopHostPort, loopToken));
        }
        else
        {
            _logger.Info("[Cerebrum][Coop] Role=Host: authoritative for campaign memory.");
        }
    }

    /// <summary>If guests are connected, pushes a fresh snapshot (used after host campaign switches).</summary>
    public void PushSnapshotToPeers()
    {
        if (!_started || _disposed || !IsAuthoritativeHost)
        {
            return;
        }

        foreach (int peerId in _peers.Keys)
        {
            SendSnapshotToPeer(peerId);
        }
    }

    public void Tick(float deltaSeconds)
    {
        if (!_started || _disposed)
        {
            return;
        }

        _tickAccumulator += deltaSeconds;
        if (_tickAccumulator < DirtySweepIntervalSeconds)
        {
            return;
        }

        _tickAccumulator = 0;
        try
        {
            _cachedWorldContext = _liveWorldProvider();
        }
        catch
        {
            // Keep previous cached world context.
        }

        try
        {
            SweepDirtyFiles(excludePeerId: -1);
        }
        catch (Exception ex)
        {
            _logger.Warn($"[Cerebrum][Coop] Periodic dirty sweep failed: {ex.Message}");
        }
    }

    public void Stop()
    {
        StopInternal();
        _started = false;
    }

    private void StopInternal()
    {
        CancellationTokenSource? ctsToDispose;
        lock (_loopCtsLock)
        {
            ctsToDispose = _loopCts;
            _loopCts = null;
        }

        if (ctsToDispose is not null)
        {
            try
            {
                ctsToDispose.Cancel();
            }
            catch (ObjectDisposedException)
            {
                // Already disposed.
            }

            try
            {
                ctsToDispose.Dispose();
            }
            catch (ObjectDisposedException)
            {
                // Already disposed.
            }
        }

        _transport.DisconnectFromHost();
        _transport.StopListening();
        _peers.Clear();
        foreach (var pending in _pendingGenerations.Values)
        {
            pending.TrySetResult(null);
        }

        _pendingGenerations.Clear();
        DisposeGenerationGates();
    }

    private void DisposeGenerationGates()
    {
        foreach (var kv in _generationGates)
        {
            if (_generationGates.TryRemove(kv.Key, out SemaphoreSlim? gate))
            {
                try
                {
                    gate.Dispose();
                }
                catch (ObjectDisposedException)
                {
                    // Already disposed.
                }
            }
        }
    }

    private CancellationToken CaptureLoopToken()
    {
        lock (_loopCtsLock)
        {
            if (_loopCts is null)
            {
                return new CancellationToken(canceled: true);
            }

            try
            {
                return _loopCts.Token;
            }
            catch (ObjectDisposedException)
            {
                return new CancellationToken(canceled: true);
            }
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _transport.MessageReceived -= OnTransportMessage;
        _transport.PeerDisconnected -= OnPeerDisconnected;
        _transport.HostDisconnected -= OnHostDisconnected;
        Stop();
    }

    // ---------- Identity ----------

    private PlayerIdentity CurrentIdentity()
    {
        CerebrumConfig cfg = _configProvider();
        string? inGameName = null;
        try
        {
            inGameName = _hub?.Player?.GetSnapshot()?.Name;
        }
        catch
        {
            // Snapshot unavailable outside gameplay; fall through to world context name.
        }

        if (string.IsNullOrWhiteSpace(inGameName) || LonghouseGameplayHub.IsRawUeActorName(inGameName))
        {
            string? worldPlayerName = _worldProvider().PlayerName;
            inGameName = LonghouseGameplayHub.IsRawUeActorName(worldPlayerName) ? null : worldPlayerName;
        }

        return _identityStore.Resolve(cfg.CoopPlayerNameOverride, inGameName);
    }

    private bool IsAuthoritativeHost => _transport.IsListening && !_transport.IsConnectedToHost;

    // ---------- Connection loop (guest side) ----------

    private async Task ConnectLoopAsync(string hostAddress, int port, CancellationToken ct)
    {
        for (int attempt = 1; attempt <= ConnectRetryAttempts && !ct.IsCancellationRequested && !_disposed; attempt++)
        {
            if (_transport.IsConnectedToHost)
            {
                break;
            }

            bool connected = false;
            try
            {
                connected = await _transport.ConnectToHostAsync(hostAddress, port, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }

            if (connected)
            {
                // Guest wins over host-candidate listening in Auto mode.
                if (_transport.IsListening)
                {
                    _transport.StopListening();
                    _logger.Info("[Cerebrum][Coop] Connected to host; stopped listening (guest role).");
                }

                PlayerIdentity identity = CurrentIdentity();
                var hello = new HelloMessage
                {
                    Kind = "hello",
                    Guid = identity.Guid,
                    Name = identity.DisplayName,
                    Slot = _slotNameProvider() ?? string.Empty,
                    Version = ProtocolVersion
                };
                _transport.SendToHost(Serialize(hello));
                _logger.Info($"[Cerebrum][Coop] Hello sent as '{identity.DisplayName}' ({identity.Guid[..8]}…), awaiting snapshot.");
                return;
            }

            if (attempt < ConnectRetryAttempts)
            {
                _logger.Info($"[Cerebrum][Coop] Host {hostAddress}:{port} unreachable (attempt {attempt}/{ConnectRetryAttempts}); retrying in {ConnectRetryDelayMs / 1000}s.");
                try
                {
                    await Task.Delay(ConnectRetryDelayMs, ct).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
            }
        }

        if (!_transport.IsConnectedToHost && !_disposed)
        {
            _logger.Info("[Cerebrum][Coop] No host reachable; running standalone (authoritative for own dialogues).");
        }
    }

    // ---------- Transport handlers ----------

    private void OnPeerDisconnected(int peerId)
    {
        if (_peers.TryRemove(peerId, out var peer))
        {
            _logger.Info($"[Cerebrum][Coop] Guest '{peer.DisplayName}' ({peer.Guid[..8]}…) disconnected.");
        }
    }

    private void OnHostDisconnected(string reason)
    {
        _logger.Warn($"[Cerebrum][Coop] Host connection lost ({reason}); running standalone until reconnect.");
        foreach (var pending in _pendingGenerations.Values)
        {
            pending.TrySetResult(null);
        }

        _pendingGenerations.Clear();
        // Re-enter connect loop so a returning host can resync us.
        if (_started && !_disposed)
        {
            CerebrumConfig cfg = _configProvider();
            if (cfg.CoopEnabled && !string.Equals(cfg.CoopRole, "Host", StringComparison.OrdinalIgnoreCase))
            {
                CancellationToken loopToken = CaptureLoopToken();
                if (!loopToken.IsCancellationRequested)
                {
                    _ = Task.Run(() => ConnectLoopAsync(cfg.CoopHostAddress, cfg.CoopHostPort, loopToken));
                }
            }
        }
    }

    private void OnTransportMessage(int peerId, byte[] payload)
    {
        if (_disposed || !_started || payload.Length == 0)
        {
            return;
        }

        try
        {
            using var doc = JsonDocument.Parse(payload);
            JsonElement root = doc.RootElement;
            if (!root.TryGetProperty("kind", out var kindElement) || kindElement.ValueKind != JsonValueKind.String)
            {
                return;
            }

            string kind = kindElement.GetString() ?? string.Empty;
            switch (kind)
            {
                case "hello":
                    HandleHello(peerId, root);
                    break;
                case "snapshot_file":
                    HandleSnapshotFile(root);
                    break;
                case "snapshot_done":
                    HandleSnapshotDone(root);
                    break;
                case "delta":
                    HandleDelta(peerId, root);
                    break;
                case "gen_request":
                    JsonElement reqClone = root.Clone();
                    _ = Task.Run(async () =>
                    {
                        try
                        {
                            await HandleGenRequestAsync(peerId, reqClone).ConfigureAwait(false);
                        }
                        catch (Exception ex)
                        {
                            _logger.Error($"[Cerebrum][Coop] Unhandled gen_request error from peer #{peerId}: {ex.Message}");
                        }
                    });
                    break;
                case "gen_response":
                    HandleGenResponse(root);
                    break;
            }
        }
        catch (Exception ex)
        {
            _logger.Warn($"[Cerebrum][Coop] Failed to handle transport message: {ex.Message}");
        }
    }

    // ---------- Host: hello / snapshot ----------

    private void HandleHello(int peerId, JsonElement root)
    {
        if (!IsAuthoritativeHost)
        {
            return;
        }

        string guid = GetString(root, "guid") ?? string.Empty;
        string name = GetString(root, "name") ?? "Player";
        _peers[peerId] = new PeerInfo(guid, name);
        _logger.Info($"[Cerebrum][Coop] Guest '{name}' ({ShortGuid(guid)}) joined; sending campaign snapshot.");
        SendSnapshotToPeer(peerId);
    }

    private void SendSnapshotToPeer(int peerId)
    {
        string? dir = _memoryStore.SaveDirectory;
        if (string.IsNullOrWhiteSpace(dir) || !Directory.Exists(dir))
        {
            var empty = new SnapshotDoneMessage
            {
                Kind = "snapshot_done",
                CampaignId = _memoryStore.CampaignId ?? string.Empty,
                FileCount = 0
            };
            _transport.SendToPeer(peerId, Serialize(empty));
            return;
        }

        int count = 0;
        foreach (string rel in EnumerateSyncFiles(dir))
        {
            byte[] bytes;
            try
            {
                string fullPath = Path.Combine(dir, ToLocalPath(rel));
                var fi = new FileInfo(fullPath);
                if (!fi.Exists || fi.Length > MaxSyncFileBytes)
                {
                    if (fi.Exists && fi.Length > MaxSyncFileBytes)
                    {
                        _logger.Warn($"[Cerebrum][Coop] Skipping snapshot file '{rel}': size {fi.Length} exceeds {MaxSyncFileBytes} bytes.");
                    }

                    continue;
                }

                bytes = ReadFileBytes(fullPath);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SecurityException)
            {
                _logger.Warn($"[Cerebrum][Coop] Skipping unreadable snapshot file '{rel}': {ex.Message}");
                continue;
            }

            var msg = new SnapshotFileMessage
            {
                Kind = "snapshot_file",
                Rel = rel,
                Data = Convert.ToBase64String(bytes)
            };
            if (_transport.SendToPeer(peerId, Serialize(msg)))
            {
                count++;
            }
        }

        var done = new SnapshotDoneMessage
        {
            Kind = "snapshot_done",
            CampaignId = _memoryStore.CampaignId ?? string.Empty,
            FileCount = count
        };
        _transport.SendToPeer(peerId, Serialize(done));
        _logger.Info($"[Cerebrum][Coop] Snapshot sent to peer #{peerId}: {count} file(s).");
    }

    // ---------- Guest: snapshot apply ----------

    private void HandleSnapshotFile(JsonElement root)
    {
        string? rel = GetString(root, "rel");
        string? data = GetString(root, "data");
        if (string.IsNullOrWhiteSpace(rel) || data is null)
        {
            return;
        }

        if (!IsAllowedSyncFile(rel))
        {
            _logger.Warn($"[Cerebrum][Coop] Ignoring disallowed snapshot file '{rel}'.");
            return;
        }

        if (data.Length > MaxSyncFileBase64Length)
        {
            _logger.Warn($"[Cerebrum][Coop] Ignoring oversized snapshot file '{rel}' (base64 len={data.Length}).");
            return;
        }

        try
        {
            byte[] bytes = Convert.FromBase64String(data);
            if (bytes.Length > MaxSyncFileBytes)
            {
                _logger.Warn($"[Cerebrum][Coop] Ignoring oversized snapshot file '{rel}' ({bytes.Length} bytes > {MaxSyncFileBytes}).");
                return;
            }

            lock (_stagingLock)
            {
                _stagingFiles[rel] = bytes;
            }
        }
        catch (FormatException)
        {
            _logger.Warn($"[Cerebrum][Coop] Ignoring snapshot file '{rel}' with invalid base64 payload.");
        }
    }

    private void HandleSnapshotDone(JsonElement root)
    {
        string campaignId = GetString(root, "campaignId") ?? string.Empty;
        Dictionary<string, byte[]> staged;
        lock (_stagingLock)
        {
            staged = new Dictionary<string, byte[]>(_stagingFiles, StringComparer.OrdinalIgnoreCase);
            _stagingFiles.Clear();
        }

        if (string.IsNullOrWhiteSpace(campaignId))
        {
            _logger.Warn("[Cerebrum][Coop] Snapshot done without campaign id; ignoring.");
            return;
        }

        try
        {
            string targetDir = MemoryPathResolver.ResolveSaveDirectory(_modDirectory, campaignId);
            BackupExistingDirectory(targetDir);

            Directory.CreateDirectory(targetDir);
            foreach (var (rel, bytes) in staged)
            {
                WriteSyncFile(targetDir, rel, bytes);
            }

            _fileHashes.Clear();
            foreach (var (rel, bytes) in staged)
            {
                _fileHashes[rel] = ComputeHash(bytes);
            }

            _logger.Info($"[Cerebrum][Coop] Snapshot installed ({staged.Count} files) into campaign '{campaignId}'; rebinding local store.");
            _onCampaignReplaced(campaignId);
        }
        catch (Exception ex)
        {
            _logger.Error($"[Cerebrum][Coop] Failed to install snapshot: {ex.Message}");
        }
    }

    private static void BackupExistingDirectory(string targetDir)
    {
        if (!Directory.Exists(targetDir))
        {
            return;
        }

        bool hasFiles = Directory.EnumerateFileSystemEntries(targetDir).Any();
        if (!hasFiles)
        {
            return;
        }

        string backupBase = targetDir + ".pre-coop-" + DateTimeOffset.UtcNow.ToString("yyyyMMddHHmmss-fff");
        string backupDir = backupBase;
        int suffix = 1;
        while (Directory.Exists(backupDir))
        {
            backupDir = $"{backupBase}-{suffix++}";
        }

        Directory.Move(targetDir, backupDir);
    }

    // ---------- Delta sync ----------

    private void HandleDelta(int peerId, JsonElement root)
    {
        string? originGuid = GetString(root, "originGuid");
        string? dir = _memoryStore.SaveDirectory;
        if (string.IsNullOrWhiteSpace(dir))
        {
            return;
        }

        if (!root.TryGetProperty("files", out var files) || files.ValueKind != JsonValueKind.Array)
        {
            return;
        }

        int applied = 0;
        var acceptedForRebroadcast = new List<SyncFileDto>();
        foreach (JsonElement file in files.EnumerateArray())
        {
            string? rel = GetString(file, "rel");
            string? data = GetString(file, "data");
            if (string.IsNullOrWhiteSpace(rel) || data is null)
            {
                continue;
            }

            if (!IsAllowedSyncFile(rel))
            {
                _logger.Warn($"[Cerebrum][Coop] Ignoring disallowed delta file '{rel}'.");
                continue;
            }

            if (data.Length > MaxSyncFileBase64Length)
            {
                _logger.Warn($"[Cerebrum][Coop] Ignoring oversized delta file '{rel}' (base64 len={data.Length}).");
                continue;
            }

            try
            {
                byte[] bytes = Convert.FromBase64String(data);
                if (bytes.Length > MaxSyncFileBytes)
                {
                    _logger.Warn($"[Cerebrum][Coop] Ignoring oversized delta file '{rel}' ({bytes.Length} bytes > {MaxSyncFileBytes}).");
                    continue;
                }

                WriteSyncFile(dir, rel, bytes);
                _fileHashes[rel] = ComputeHash(bytes);
                applied++;
                acceptedForRebroadcast.Add(new SyncFileDto { Rel = rel, Data = data });
            }
            catch (Exception ex) when (ex is FormatException or IOException or UnauthorizedAccessException or InvalidOperationException)
            {
                _logger.Warn($"[Cerebrum][Coop] Failed to apply delta file '{rel}': {ex.Message}");
            }
        }

        _logger.Info($"[Cerebrum][Coop] Applied delta from '{ShortGuid(originGuid)}': {applied} file(s).");

        // Host rebroadcasts guest-originated deltas to the remaining peers.
        if (IsAuthoritativeHost && acceptedForRebroadcast.Count > 0)
        {
            var rebroadcast = new DeltaMessage
            {
                Kind = "delta",
                OriginGuid = originGuid ?? string.Empty,
                Files = acceptedForRebroadcast
            };
            _transport.Broadcast(Serialize(rebroadcast), excludePeerId: peerId);
        }
    }

    private void SweepDirtyFiles(int excludePeerId)
    {
        string? dir = _memoryStore.SaveDirectory;
        if (string.IsNullOrWhiteSpace(dir) || !Directory.Exists(dir))
        {
            return;
        }

        var changed = new List<SyncFileDto>();
        foreach (string rel in EnumerateSyncFiles(dir))
        {
            byte[] bytes;
            try
            {
                bytes = ReadFileBytes(Path.Combine(dir, ToLocalPath(rel)));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                continue;
            }

            string hash = ComputeHash(bytes);
            if (_fileHashes.TryGetValue(rel, out string? known) && string.Equals(known, hash, StringComparison.Ordinal))
            {
                continue;
            }

            _fileHashes[rel] = hash;
            changed.Add(new SyncFileDto { Rel = rel, Data = Convert.ToBase64String(bytes) });
        }

        if (changed.Count == 0)
        {
            return;
        }

        var delta = new DeltaMessage
        {
            Kind = "delta",
            OriginGuid = CurrentIdentity().Guid,
            Files = changed
        };
        byte[] payload = Serialize(delta);
        if (_transport.IsConnectedToHost)
        {
            _transport.SendToHost(payload);
        }
        else if (IsAuthoritativeHost)
        {
            _transport.Broadcast(payload, excludePeerId);
        }

        _logger.Info($"[Cerebrum][Coop] Delta sent: {changed.Count} changed file(s) ({string.Join(", ", changed.Take(4).Select(f => f.Rel))}).");
    }

    private void ResetHashesFromDisk()
    {
        _fileHashes.Clear();
        string? dir = _memoryStore.SaveDirectory;
        if (string.IsNullOrWhiteSpace(dir) || !Directory.Exists(dir))
        {
            return;
        }

        foreach (string rel in EnumerateSyncFiles(dir))
        {
            try
            {
                _fileHashes[rel] = ComputeHash(ReadFileBytes(Path.Combine(dir, ToLocalPath(rel))));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Skip unreadable files; dirty sweep will pick them up later.
            }
        }
    }

    private static IEnumerable<string> EnumerateSyncFiles(string saveDir)
    {
        var rels = new List<string>();
        foreach (string name in new[] { MemoryPathResolver.CampaignFileName, MemoryPathResolver.RumorsFileName, CampaignLedger.LedgerFileName })
        {
            string full = Path.Combine(saveDir, name);
            if (File.Exists(full))
            {
                rels.Add(name);
            }
        }

        string npcsDir = Path.Combine(saveDir, NpcDossierStore.NpcsDirectoryName);
        if (Directory.Exists(npcsDir))
        {
            foreach (string file in Directory.EnumerateFiles(npcsDir, "*.json"))
            {
                string rel = $"{NpcDossierStore.NpcsDirectoryName}/{Path.GetFileName(file)}";
                if (!IsEphemeralNpcPath(rel))
                {
                    rels.Add(rel);
                }
            }
        }

        return rels;
    }

    private static bool IsAllowedSyncFile(string relPath)
    {
        if (string.IsNullOrWhiteSpace(relPath))
        {
            return false;
        }

        string trimmed = relPath.Trim();
        if (!trimmed.EndsWith(".json", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        return !IsEphemeralNpcPath(trimmed);
    }

    private static bool IsEphemeralNpcPath(string relPath)
    {
        string fileName = Path.GetFileNameWithoutExtension(ToLocalPath(relPath));
        return string.IsNullOrWhiteSpace(fileName) ||
               string.Equals(fileName, "npc_unknown", StringComparison.OrdinalIgnoreCase) ||
               fileName.StartsWith("npc_unknown_", StringComparison.OrdinalIgnoreCase);
    }

    private string WriteSyncFile(string saveDir, string relPath, byte[] bytes)
    {
        string localRel = ToLocalPath(relPath);
        string fullPath = Path.GetFullPath(Path.Combine(saveDir, localRel));
        string normalizedRoot = Path.GetFullPath(saveDir);
        if (!normalizedRoot.EndsWith(Path.DirectorySeparatorChar))
        {
            normalizedRoot += Path.DirectorySeparatorChar;
        }

        if (!fullPath.StartsWith(normalizedRoot, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException($"Sync path escaped save directory: '{relPath}'.");
        }

        string? parent = Path.GetDirectoryName(fullPath);
        if (!string.IsNullOrWhiteSpace(parent))
        {
            Directory.CreateDirectory(parent);
        }

        object fileLock = JsonFileStorage.GetLockForPath(fullPath);
        lock (fileLock)
        {
            string tempPath = fullPath + ".coop-tmp-" + Guid.NewGuid().ToString("N");
            File.WriteAllBytes(tempPath, bytes);
            File.Move(tempPath, fullPath, overwrite: true);
        }

        return fullPath;
    }

    // ---------- Host: remote generation ----------

    private void HandleGenResponse(JsonElement root)
    {
        string? requestId = GetString(root, "requestId");
        if (string.IsNullOrWhiteSpace(requestId))
        {
            return;
        }

        string? reply = GetString(root, "reply");
        if (_pendingGenerations.TryGetValue(requestId, out var tcs))
        {
            tcs.TrySetResult(string.IsNullOrWhiteSpace(reply) ? null : reply);
        }
    }

    private async Task HandleGenRequestAsync(int peerId, JsonElement root)
    {
        var request = new GenRequestMessage
        {
            Kind = "gen_request",
            RequestId = GetString(root, "requestId") ?? string.Empty,
            NpcId = GetString(root, "npcId") ?? string.Empty,
            NpcDisplayName = GetString(root, "npcDisplayName") ?? "Villager",
            Settlement = GetString(root, "settlement") ?? "Valley",
            Role = GetString(root, "role") ?? "Villager",
            Age = root.TryGetProperty("age", out var ageEl) && ageEl.ValueKind == JsonValueKind.Number ? ageEl.GetInt32() : null,
            Gender = GetString(root, "gender"),
            PlayerGuid = GetString(root, "playerGuid") ?? string.Empty,
            PlayerName = GetString(root, "playerName") ?? "Player",
            Message = GetString(root, "message") ?? string.Empty,
            Language = GetString(root, "language") ?? "ru",
            KnowsName = root.TryGetProperty("knowsName", out var knowsEl) && knowsEl.ValueKind == JsonValueKind.True
        };

        if (string.IsNullOrWhiteSpace(request.NpcId) || string.IsNullOrWhiteSpace(request.RequestId))
        {
            _logger.Warn($"[Cerebrum][Coop] Ignoring gen_request from peer #{peerId} with missing npcId or requestId.");
            return;
        }

        _logger.Info($"[Cerebrum][Coop] Received gen_request #{ShortGuid(request.RequestId)} from peer #{peerId} ('{request.PlayerName}' -> '{request.NpcId}', msgLen={request.Message.Length}).");

        CancellationToken loopToken = CaptureLoopToken();
        SemaphoreSlim gate = _generationGates.GetOrAdd(request.NpcId, _ => new SemaphoreSlim(1, 1));
        bool entered = false;
        string? reply = null;
        string? error = null;
        try
        {
            await gate.WaitAsync(loopToken).ConfigureAwait(false);
            entered = true;
            reply = await GenerateReplyForGuestAsync(request, loopToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            error = "cancelled";
            _logger.Info($"[Cerebrum][Coop] Host generation cancelled for npc='{request.NpcId}'.");
        }
        catch (ObjectDisposedException)
        {
            error = "disposed";
            _logger.Info($"[Cerebrum][Coop] Host generation aborted (gate disposed) for npc='{request.NpcId}'.");
        }
        catch (Exception ex)
        {
            error = ex.Message;
            _logger.Error($"[Cerebrum][Coop] Host generation failed for npc='{request.NpcId}': {ex.Message}");
        }
        finally
        {
            if (entered)
            {
                try
                {
                    gate.Release();
                }
                catch (ObjectDisposedException)
                {
                    // Gate disposed during shutdown/campaign switch.
                }
            }
        }

        var response = new GenResponseMessage
        {
            Kind = "gen_response",
            RequestId = request.RequestId,
            Reply = reply,
            Error = error
        };
        _transport.SendToPeer(peerId, Serialize(response));

        // Memory files changed during generation (turns/ledger): push delta to other guests.
        try
        {
            SweepDirtyFiles(excludePeerId: peerId);
        }
        catch (Exception ex)
        {
            _logger.Warn($"[Cerebrum][Coop] Post-generation delta sweep failed: {ex.Message}");
        }
    }

    private async Task<string?> GenerateReplyForGuestAsync(GenRequestMessage request, CancellationToken cancellationToken)
    {
        CerebrumConfig cfg = _configProvider();
        WorldContext world = _cachedWorldContext ?? _worldProvider();
        double inGameDay = GameDayCalculator.ComputeInGameDay(world);

        var profile = new NpcProfile(
            request.NpcId,
            request.NpcDisplayName,
            request.Role,
            request.Settlement)
        {
            Age = request.Age,
            Gender = request.Gender,
            CurrentPlayerGuid = request.PlayerGuid,
            CurrentPlayerDisplayName = request.PlayerName
        };

        if (_dossierStore.IsInitialized)
        {
            try
            {
                profile = _dossierStore.LoadOrCreate(profile).EnrichProfile(profile) with
                {
                    CurrentPlayerGuid = request.PlayerGuid,
                    CurrentPlayerDisplayName = request.PlayerName
                };
            }
            catch (Exception ex)
            {
                _logger.Warn($"[Cerebrum][Coop] Dossier enrich failed for '{request.NpcId}': {ex.Message}");
            }
        }

        ConversationSummary? summary = _memoryStore.GetSummary(request.NpcId);
        IReadOnlyList<NpcMemoryFact> memories = _memoryStore.GetMemories(request.NpcId, limit: 16);
        IReadOnlyList<DialogueTurnRecord> turns = _memoryStore.GetRecentTurns(request.NpcId, cfg.SlidingWindowTurns);
        IReadOnlyList<VillageRumor> rumors = _rumorService?.GetRelevantRumors(request.Settlement, inGameDay, limit: 3)
            ?? _memoryStore.GetActiveRumors(request.Settlement, inGameDay, limit: 3);

        string attributedMessage = $"[{request.PlayerName}] {request.Message}";
        PromptPayload payload = _promptBuilder.Build(
            profile,
            world,
            summary,
            memories,
            turns,
            attributedMessage,
            rumors: rumors,
            configOverride: cfg);

        _logger.Info($"[Cerebrum][Coop] Host generating reply for guest '{request.PlayerName}' -> npc='{request.NpcId}' (model='{cfg.Model}').");
        LlmCompletionResult result = await _llmClient.CompleteChatAsync(payload.Messages, includeTools: false, cancellationToken).ConfigureAwait(false);

        string rawReply = result.Content?.Trim() ?? string.Empty;
        ParsedAssistantReply parsed = ToolCallParser.Parse(rawReply);
        string cleaned = DialoguePromptBuilder.StripMemoryRecallMarkers(parsed.VisibleText);
        string visible = DialoguePromptBuilder.ExtractAsideRemark(cleaned, out _, out _);
        string finalReply = string.IsNullOrWhiteSpace(visible) ? cfg.GetFallbackReply() : visible;

        // Authoritative memory write on the host (single writer keeps dialogues from interleaving).
        _memoryStore.AppendTurn(
            request.NpcId,
            "Player",
            request.Message,
            inGameDay,
            request.Settlement,
            request.PlayerGuid,
            request.PlayerName);
        _memoryStore.AppendTurn(request.NpcId, "Npc", finalReply, inGameDay, request.Settlement);
        _ledger?.RecordSpokenDay(request.NpcId, inGameDay);

        if (_dossierStore.IsInitialized)
        {
            _dossierStore.RecordKnownPlayer(request.NpcId, request.PlayerGuid, request.PlayerName, request.KnowsName);
        }

        _summarizer.TriggerBackgroundSummarization(
            request.NpcId,
            request.NpcDisplayName,
            inGameDay,
            settlement: request.Settlement,
            cancellationToken: cancellationToken,
            isSessionStillValid: () => !_disposed && !cancellationToken.IsCancellationRequested,
            playerGuid: request.PlayerGuid,
            playerName: request.PlayerName);

        return finalReply;
    }

    // ---------- Helpers ----------

    private static byte[] Serialize<T>(T message) => JsonSerializer.SerializeToUtf8Bytes(message, JsonOptions);

    private static string? GetString(JsonElement root, string property)
        => root.TryGetProperty(property, out var el) && el.ValueKind == JsonValueKind.String ? el.GetString() : null;

    private static string ShortGuid(string? guid)
    {
        string value = guid?.Trim() ?? string.Empty;
        return value.Length > 8 ? value[..8] : value;
    }

    private static string ComputeHash(byte[] bytes)
        => Convert.ToHexString(SHA256.HashData(bytes));

    private static byte[] ReadFileBytes(string fullPath) => File.ReadAllBytes(fullPath);

    private static string ToLocalPath(string relPath)
        => relPath.Replace('/', Path.DirectorySeparatorChar).Replace('\\', Path.DirectorySeparatorChar);

    // ---------- Wire DTOs ----------

    private sealed class HelloMessage
    {
        public string Kind { get; set; } = string.Empty;
        public string Guid { get; set; } = string.Empty;
        public string Name { get; set; } = string.Empty;
        public string Slot { get; set; } = string.Empty;
        public int Version { get; set; }
    }

    private sealed class SnapshotFileMessage
    {
        public string Kind { get; set; } = string.Empty;
        public string Rel { get; set; } = string.Empty;
        public string Data { get; set; } = string.Empty;
    }

    private sealed class SnapshotDoneMessage
    {
        public string Kind { get; set; } = string.Empty;
        public string CampaignId { get; set; } = string.Empty;
        public int FileCount { get; set; }
    }

    private sealed class SyncFileDto
    {
        public string Rel { get; set; } = string.Empty;
        public string Data { get; set; } = string.Empty;
    }

    private sealed class DeltaMessage
    {
        public string Kind { get; set; } = string.Empty;
        public string OriginGuid { get; set; } = string.Empty;
        public List<SyncFileDto> Files { get; set; } = new();
    }

    private sealed class GenRequestMessage
    {
        public string Kind { get; set; } = string.Empty;
        public string RequestId { get; set; } = string.Empty;
        public string NpcId { get; set; } = string.Empty;
        public string NpcDisplayName { get; set; } = string.Empty;
        public string Settlement { get; set; } = string.Empty;
        public string Role { get; set; } = string.Empty;
        public int? Age { get; set; }
        public string? Gender { get; set; }
        public string PlayerGuid { get; set; } = string.Empty;
        public string PlayerName { get; set; } = string.Empty;
        public string Message { get; set; } = string.Empty;
        public string Language { get; set; } = "ru";
        public bool KnowsName { get; set; }
    }

    private sealed class GenResponseMessage
    {
        public string Kind { get; set; } = string.Empty;
        public string RequestId { get; set; } = string.Empty;
        public string? Reply { get; set; }
        public string? Error { get; set; }
    }
}
