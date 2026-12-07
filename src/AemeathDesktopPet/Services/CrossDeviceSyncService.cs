using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AemeathDesktopPet.Models;

namespace AemeathDesktopPet.Services;

public sealed record CrossDeviceSyncReport(
    bool Succeeded,
    int PeerDevicesRead,
    int ImportedMemories,
    int ImportedReminders,
    int ImportedThreads,
    int ImportedMessages,
    int ImportedNotes,
    bool PersonaUpdated,
    bool Encrypted,
    string Message);

internal sealed class SyncEnvelope
{
    public int SchemaVersion { get; set; } = 1;
    public string DeviceId { get; set; } = "";
    public string DeviceName { get; set; } = "";
    public DateTime ExportedAtUtc { get; set; } = DateTime.UtcNow;
    public long Seq { get; set; }
    public int EnvelopeAadVersion { get; set; }
    public bool Encrypted { get; set; }
    public string PayloadJson { get; set; } = "";
    public string SaltBase64 { get; set; } = "";
    public string NonceBase64 { get; set; } = "";
    public string CiphertextBase64 { get; set; } = "";
    public string TagBase64 { get; set; } = "";
}

internal sealed class SyncSnapshotPayload
{
    public List<CanonicalMemoryItem> Memories { get; set; } = new();
    public List<ReminderItem> Reminders { get; set; } = new();
    public List<ConversationThreadRecord> Threads { get; set; } = new();
    public List<ConversationMessageRecord> Messages { get; set; } = new();
    public List<ScratchNoteSyncEntry> ScratchNotes { get; set; } = new();
    public PersonaConfig? Persona { get; set; }
}

/// <summary>
/// Vendor-neutral Cross-Device Sync engine backed by any user-chosen sync folder
/// (OneDrive, iCloud Drive, Syncthing, Dropbox, NAS, etc.).
/// Writes one per-device JSONL file (&lt;SyncFolder&gt;/devices/&lt;deviceId&gt;.jsonl) to eliminate
/// binary SQLite file lock conflicts, supports optional AES-256-GCM encryption, enforces
/// tombstone-wins merge for forgotten/prevent-relearn memories, and NEVER syncs secrets.vault
/// or machine-local device-profile.json.
/// </summary>
public sealed class CrossDeviceSyncService
{
    private const int Pbkdf2Iterations = 100_000;
    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true
    };

    private readonly AssistantDatabase _db;
    private readonly ConfigService _config;
    private readonly DeviceProfileService _deviceProfile;
    private readonly MemoryCryptoService? _memoryCrypto;
    private readonly string _dataDir;
    private readonly object _syncLock = new();

    public DateTime? LastSyncUtc { get; private set; }
    public string LastSyncSummary { get; private set; } = "Never synced";

    public event Action<CrossDeviceSyncReport>? SyncCompleted;

    public CrossDeviceSyncService(
        AssistantDatabase db,
        ConfigService config,
        DeviceProfileService deviceProfile,
        string? dataDirectory = null,
        MemoryCryptoService? memoryCrypto = null)
    {
        _db = db;
        _config = config;
        _deviceProfile = deviceProfile;
        _memoryCrypto = memoryCrypto;
        _dataDir = AppDataRoot.ResolveDataDirectory(dataDirectory);
    }

    public bool IsConfigured
    {
        get
        {
            var sc = _config.Config.Sync;
            return sc.Enabled && !string.IsNullOrWhiteSpace(sc.SyncFolderPath);
        }
    }

    /// <summary>
    /// Exports this device's syncable state into devices/&lt;deviceId&gt;.jsonl and merges all peer
    /// devices' JSONL files atomically with Tombstone-Wins (memories) + LWW conflict resolution.
    /// </summary>
    public CrossDeviceSyncReport SyncNow()
    {
        lock (_syncLock)
        {
            var sc = _config.Config.Sync;
            if (!sc.Enabled)
                return new CrossDeviceSyncReport(false, 0, 0, 0, 0, 0, 0, false, false, "Cross-device sync is disabled.");

            var rootPath = ValidateSyncFolderPath(sc.SyncFolderPath);
            if (rootPath == null)
                return new CrossDeviceSyncReport(false, 0, 0, 0, 0, 0, 0, false, false, "Sync folder path is invalid or unsafe.");

            if (sc.EncryptPayload && string.IsNullOrWhiteSpace(sc.Passphrase))
            {
                return new CrossDeviceSyncReport(false, 0, 0, 0, 0, 0, 0, false, true,
                    "Sync encryption is enabled, but no passphrase is set in DPAPI vault.");
            }

            try
            {
                var devicesDir = Path.Combine(rootPath, "devices");
                Directory.CreateDirectory(devicesDir);

                var myDeviceId = SanitizeDeviceId(_deviceProfile.Profile.DeviceId);
                var myDeviceName = string.IsNullOrWhiteSpace(sc.DeviceName)
                    ? _deviceProfile.Profile.DeviceName
                    : sc.DeviceName.Trim();

                // 1. Pull & merge peer devices FIRST so our exported snapshot reflects merged state
                var peersRead = 0;
                var impMem = 0;
                var impRem = 0;
                var impThreads = 0;
                var impMsgs = 0;
                var impNotes = 0;
                var personaUpdated = false;

                foreach (var peerFile in Directory.EnumerateFiles(devicesDir, "*.jsonl"))
                {
                    var peerId = Path.GetFileNameWithoutExtension(peerFile);
                    if (string.Equals(peerId, myDeviceId, StringComparison.OrdinalIgnoreCase))
                        continue;

                    var latestLine = ReadLastNonEmptyLine(peerFile);
                    if (string.IsNullOrWhiteSpace(latestLine))
                        continue;

                    SyncEnvelope? envelope;
                    try
                    {
                        envelope = JsonSerializer.Deserialize<SyncEnvelope>(latestLine, JsonOpts);
                    }
                    catch
                    {
                        continue;
                    }
                    if (envelope == null)
                        continue;

                    // V8.1.1 Round 5 P0-07: In E2EE mode (or any encrypted envelope), reject empty/whitespace DeviceId
                    // strictly — NEVER fall back to unauthenticated filename as cursor key!
                    if ((sc.EncryptPayload || envelope.Encrypted) && string.IsNullOrWhiteSpace(envelope.DeviceId))
                    {
                        _db.AppendAudit("sync", "reject_empty_device_id", "blocked", $"file={peerId}");
                        continue;
                    }

                    var peerCursorKey = SanitizeDeviceId(
                        !string.IsNullOrWhiteSpace(envelope.DeviceId) ? envelope.DeviceId : peerId);

                    // V8.1 P0-07 / A2 E2EE Receiving Policy: when local E2EE is enabled, STRICTLY REJECT
                    // any unencrypted peer envelope (zero memories, tombstones, reminders, threads, notes, or persona!)
                    if (sc.EncryptPayload && !envelope.Encrypted)
                    {
                        _db.AppendAudit("sync", "reject_unencrypted_peer", "blocked", $"device={peerCursorKey}");
                        continue;
                    }

                    // V8.1.1 P0-07 Strict E2EE first-packet rule: when local E2EE is enabled, reject ANY
                    // envelope with envelopeAadVersion < 1 or seq < 1 REGARDLESS of last_seq (first packet included)!
                    if (sc.EncryptPayload && (envelope.EnvelopeAadVersion < 1 || envelope.Seq < 1))
                    {
                        _db.AppendAudit("sync", "reject_unauthenticated_e2ee_header", "blocked",
                            $"device={peerCursorKey} aad={envelope.EnvelopeAadVersion} seq={envelope.Seq}");
                        continue;
                    }

                    // V8.1 P0-07 Replay & Downgrade Protection: enforce persisted per-peer monotonic sequence cursor!
                    if (envelope.Seq < 0)
                    {
                        _db.AppendAudit("sync", "reject_invalid_seq", "blocked", $"device={peerCursorKey} seq={envelope.Seq}");
                        continue;
                    }

                    var lastSeq = _db.GetSyncPeerCursor(peerCursorKey);
                    if (lastSeq > 0 && envelope.Seq <= lastSeq)
                    {
                        _db.AppendAudit("sync", "skip_replayed_seq", "skipped", $"device={peerCursorKey} seq={envelope.Seq} last={lastSeq}");
                        continue;
                    }

                    var payload = UnwrapEnvelope(envelope, sc.Passphrase);
                    if (payload == null)
                    {
                        _db.AppendAudit("sync", "reject_invalid_envelope", "blocked", $"device={peerCursorKey}");
                        continue;
                    }

                    // Plan DB operations first, then commit memories + reminders + threads/messages + peer cursor
                    // atomically in ONE SQLite transaction!
                    var memoryOps = sc.SyncMemories
                        ? PlanMemoryMergeOps(payload.Memories, sourceWasEncrypted: envelope.Encrypted)
                        : new List<(CanonicalMemoryItem Item, bool IsForgetAction, bool PreventRelearn)>();
                    var reminderOps = sc.SyncReminders
                        ? PlanReminderMergeOps(payload.Reminders, sourceWasEncrypted: envelope.Encrypted)
                        : new List<ReminderItem>();
                    var (threadOps, messageOps) = (sc.SyncThreads && envelope.Encrypted)
                        ? PlanConversationMergeOps(payload.Threads, payload.Messages)
                        : (new List<ConversationThreadRecord>(), new List<ConversationMessageRecord>());

                    // V8.1.1: Write scratch notes BEFORE advancing the peer sequence cursor so a file-write
                    // failure never skips the packet permanently!
                    var noteChg = sc.SyncNotes
                        ? MergeScratchNotes(payload.ScratchNotes, sourceWasEncrypted: envelope.Encrypted)
                        : 0;

                    var (mChg, rChg, tChg, msgChg) = _db.ApplySyncPeerImportAtomic(
                        peerCursorKey,
                        envelope.Seq,
                        memoryOps,
                        reminderOps,
                        threadOps,
                        messageOps);

                    peersRead++;
                    impMem += mChg;
                    impRem += rChg;
                    impThreads += tChg;
                    impMsgs += msgChg;
                    impNotes += noteChg;

                    if (sc.SyncPersona && payload.Persona != null && (!sc.EncryptPayload || envelope.Encrypted))
                        personaUpdated |= MergePersona(payload.Persona, sourceWasEncrypted: envelope.Encrypted);
                }

                // 2. Build & write our own device snapshot envelope (Wire v2 with monotonic seq + Header AAD)
                var localSeq = _db.NextLocalSyncSeq(myDeviceId);
                var localPayload = BuildLocalSnapshot(sc);
                var localEnvelope = WrapEnvelope(myDeviceId, myDeviceName, localPayload, sc.EncryptPayload, sc.Passphrase, localSeq);
                var myFile = Path.Combine(devicesDir, $"{myDeviceId}.jsonl");
                var serializedLine = JsonSerializer.Serialize(localEnvelope, JsonOpts) + "\n";

                var tempFile = $"{myFile}.{Guid.NewGuid():N}.tmp";
                try
                {
                    File.WriteAllText(tempFile, serializedLine, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
                    File.Move(tempFile, myFile, overwrite: true);
                }
                finally
                {
                    if (File.Exists(tempFile))
                    {
                        try
                        { File.Delete(tempFile); }
                        catch { }
                    }
                }

                LastSyncUtc = DateTime.UtcNow;
                var encTag = sc.EncryptPayload ? "AES-256-GCM" : "JSONL";
                var summary = $"Synced ({encTag}) with {peersRead} peer(s): +{impMem} mem, +{impRem} rem, +{impThreads} threads/{impMsgs} msgs, +{impNotes} notes"
                              + (personaUpdated ? ", persona updated." : ".");
                LastSyncSummary = summary;
                _db.AppendAudit("sync", "cross_device_sync", "completed", summary);

                var report = new CrossDeviceSyncReport(
                    true, peersRead, impMem, impRem, impThreads, impMsgs, impNotes, personaUpdated, sc.EncryptPayload, summary);
                SyncCompleted?.Invoke(report);
                return report;
            }
            catch (Exception ex)
            {
                var err = $"Cross-device sync failed: {ex.Message}";
                LastSyncSummary = err;
                _db.AppendAudit("sync", "cross_device_sync", "failed", ex.GetType().Name);
                return new CrossDeviceSyncReport(false, 0, 0, 0, 0, 0, 0, false, sc.EncryptPayload, err);
            }
        }
    }

    private SyncSnapshotPayload BuildLocalSnapshot(SyncConfig sc)
    {
        var payload = new SyncSnapshotPayload();
        if (sc.SyncMemories)
        {
            var destination = sc.EncryptPayload
                ? MemoryEgressDestination.CrossDeviceSyncEncrypted
                : MemoryEgressDestination.CrossDeviceSyncPlain;

            foreach (var item in _db.ListMemoryItems(statusFilter: null))
            {
                var tier = MemorySensitivityHelper.Parse(item.SensitivityTier);
                // L3 Vault secrets NEVER leave the local device
                if (tier == MemorySensitivityTier.L3_VaultSecret)
                    continue;

                // Always propagate forgotten / prevent_relearn tombstones with MINIMAL identity fields ONLY!
                if (string.Equals(item.Status, "forgotten", StringComparison.OrdinalIgnoreCase) || item.PreventRelearn)
                {
                    payload.Memories.Add(BuildMinimalTombstoneForSync(item));
                    continue;
                }

                // V8.1 P0-06: Evaluate destination BEFORE decrypting across ALL statuses (active/superseded/archived)!
                // Plain sync allows ONLY L0 — NEVER any L1/L2 in any status!
                var decision = ContextualIntegrityGate.Evaluate(item, destination);
                if (decision.Action == EgressDecisionKind.Block)
                    continue;

                if (item.IsEncrypted)
                {
                    if (!sc.EncryptPayload)
                        continue;
                    // Inside E2EE AES-256-GCM envelope: unwrap machine-local DPAPI ciphertext so peer re-encrypts with its own DEK
                    var plaintext = _memoryCrypto?.TryDecryptMemoryItem(item);
                    if (string.IsNullOrWhiteSpace(plaintext) || plaintext == MemoryCryptoService.EncryptedDiskPlaceholder)
                        continue;
                    payload.Memories.Add(CloneForSync(item, plaintext, clearLocalCipher: true));
                }
                else
                {
                    // V8.1.1 B1 Defense in Depth: in plain sync, ALWAYS re-classify plaintext content
                    // and refuse to export anything above L0_General even if a legacy/external writer
                    // mislabeled an L1/L2/L3 row as L0!
                    if (!sc.EncryptPayload)
                    {
                        var liveTier = PrivacySensitivityClassifier.Classify(item.Content, item.Category, explicitTier: null).Tier;
                        if (liveTier != MemorySensitivityTier.L0_General)
                            continue;
                    }
                    payload.Memories.Add(CloneForSync(item, item.Content, clearLocalCipher: true));
                }
            }
        }
        if (sc.SyncReminders)
        {
            var allReminders = _db.ListReminders(includeCompleted: true);
            payload.Reminders = allReminders
                .Where(r => IsReminderAllowedForSync(r, sc.EncryptPayload))
                .ToList();
        }

        // V8.1.1 P0-06 & A1/A2 & V9 Schema v11: NEVER export threads/messages in unencrypted plain sync,
        // PERMANENTLY exclude is_incognito == 1 threads AND is_incognito == 1 messages,
        // AND exclude locally tainted messages (evidence_tainted == 1) so older V8.1.1 peers never lose trust labels!
        if (sc.SyncThreads && sc.EncryptPayload)
        {
            var nonIncognitoThreads = _db.ListConversationThreads(limit: 100)
                .Where(t => !t.IsIncognito)
                .ToList();
            payload.Threads = nonIncognitoThreads;
            foreach (var t in nonIncognitoThreads)
            {
                payload.Messages.AddRange(
                    _db.ListConversationMessages(t.Id, limit: 200, excludeIncognito: true, excludeTainted: true)
                       .Where(m => !m.IsIncognito && m.EvidenceTainted != true));
            }
        }
        if (sc.SyncNotes)
        {
            var allNotes = _db.ListScratchNotesWithLatestContent();
            payload.ScratchNotes = allNotes
                .Where(n => IsNoteAllowedForSync(n, sc.EncryptPayload))
                .ToList();
        }
        if (sc.SyncPersona)
        {
            var p = _config.Config.Persona;
            var allowDisplayName = sc.EncryptPayload
                || PrivacySensitivityClassifier.Classify(p.DisplayName ?? "").Tier == MemorySensitivityTier.L0_General;
            payload.Persona = new PersonaConfig
            {
                PresetId = p.PresetId,
                DisplayName = allowDisplayName ? (p.DisplayName ?? "") : "",
                // V8.1.1 Round 5 P0-06: NEVER export free-text CustomSystemPrompt in plain unencrypted sync!
                CustomSystemPrompt = sc.EncryptPayload ? (p.CustomSystemPrompt ?? "") : "",
                UseRoleplayEmotes = p.UseRoleplayEmotes,
                IncludePetStateInPrompt = p.IncludePetStateInPrompt,
                UpdatedAtUtc = p.UpdatedAtUtc
            };
        }
        return payload;
    }

    private static CanonicalMemoryItem BuildMinimalTombstoneForSync(CanonicalMemoryItem src) => new()
    {
        Id = src.Id,
        Category = src.Category,
        MemoryType = src.MemoryType,
        MemoryKey = "",
        Content = "",
        Confidence = 0.0,
        Importance = 0.05,
        AccessCount = 0,
        LastAccessedUtc = null,
        EntitiesJson = "[]",
        Provenance = "tombstone",
        Revision = src.Revision,
        Status = "forgotten",
        PreventRelearn = src.PreventRelearn,
        ExpiresAtUtc = null,
        ValidFromUtc = src.ValidFromUtc,
        ValidUntilUtc = src.ValidUntilUtc,
        SupersededById = "",
        SensitivityTier = "L0",
        ScopeTagsJson = "[]",
        SceneKey = "",
        IsEncrypted = false,
        CiphertextBlob = null,
        NonceB64 = "",
        TagB64 = "",
        SearchSummary = "",
        EvidenceQuote = "",
        ContentHash = src.ContentHash ?? "",
        TtlDays = null,
        AadVersion = 0,
        StabilityDays = 14.0,
        CitedUsedCount = 0,
        LastCitedUtc = null,
        IsPinned = false,
        Polarity = 1,
        SpeakerSource = "user",
        InvalidatedAtUtc = src.InvalidatedAtUtc,
        CreatedAtUtc = src.CreatedAtUtc,
        UpdatedAtUtc = src.UpdatedAtUtc
    };

    private static CanonicalMemoryItem CloneForSync(CanonicalMemoryItem src, string content, bool clearLocalCipher) => new()
    {
        Id = src.Id,
        Category = src.Category,
        MemoryType = src.MemoryType,
        MemoryKey = src.MemoryKey,
        Content = content,
        Confidence = src.Confidence,
        Importance = src.Importance,
        AccessCount = src.AccessCount,
        LastAccessedUtc = src.LastAccessedUtc,
        EntitiesJson = src.EntitiesJson,
        Provenance = src.Provenance,
        Revision = src.Revision,
        Status = src.Status,
        PreventRelearn = src.PreventRelearn,
        ExpiresAtUtc = src.ExpiresAtUtc,
        ValidFromUtc = src.ValidFromUtc,
        ValidUntilUtc = src.ValidUntilUtc,
        SupersededById = src.SupersededById,
        SensitivityTier = src.SensitivityTier,
        ScopeTagsJson = src.ScopeTagsJson,
        SceneKey = src.SceneKey,
        IsEncrypted = clearLocalCipher ? false : src.IsEncrypted,
        CiphertextBlob = clearLocalCipher ? null : src.CiphertextBlob,
        NonceB64 = clearLocalCipher ? "" : src.NonceB64,
        TagB64 = clearLocalCipher ? "" : src.TagB64,
        SearchSummary = src.SearchSummary,
        EvidenceQuote = "",
        ContentHash = src.ContentHash,
        TtlDays = src.TtlDays,
        AadVersion = clearLocalCipher ? 0 : src.AadVersion,
        StabilityDays = src.StabilityDays,
        CitedUsedCount = src.CitedUsedCount,
        LastCitedUtc = src.LastCitedUtc,
        IsPinned = src.IsPinned,
        Polarity = src.Polarity,
        SpeakerSource = src.SpeakerSource,
        InvalidatedAtUtc = src.InvalidatedAtUtc,
        CreatedAtUtc = src.CreatedAtUtc,
        UpdatedAtUtc = src.UpdatedAtUtc
    };

    private List<(CanonicalMemoryItem Item, bool IsForgetAction, bool PreventRelearn)> PlanMemoryMergeOps(
        List<CanonicalMemoryItem>? incoming,
        bool sourceWasEncrypted)
    {
        var ops = new List<(CanonicalMemoryItem Item, bool IsForgetAction, bool PreventRelearn)>();
        if (incoming == null || incoming.Count == 0)
            return ops;

        var allLocal = _db.ListMemoryItems(statusFilter: null);
        var localById = allLocal.ToDictionary(m => m.Id, StringComparer.Ordinal);
        // V8.1.1 Round 7 P1-04: Hash-based relearn blocklist applies ONLY to strong tombstones
        // (m.PreventRelearn == true). Weak tombstones (status='forgotten', prevent_relearn=0) block
        // SAME-ID resurrection via localById without blocking legitimate DIFFERENT-ID re-learning.
        var localTombstoneHashes = new HashSet<string>(
            allLocal
                .Where(m => m.PreventRelearn && !string.IsNullOrWhiteSpace(m.ContentHash))
                .Select(m => m.ContentHash),
            StringComparer.OrdinalIgnoreCase);

        foreach (var remote in incoming)
        {
            if (string.IsNullOrWhiteSpace(remote.Id))
                continue;

            var remoteTombstone = remote.PreventRelearn || string.Equals(remote.Status, "forgotten", StringComparison.OrdinalIgnoreCase);
            var declaredTier = MemorySensitivityHelper.Parse(remote.SensitivityTier);
            var remoteSummaryOnlyEncrypted = remote.IsEncrypted
                || string.IsNullOrWhiteSpace(remote.Content)
                || string.Equals(remote.Content.Trim(), MemoryCryptoService.EncryptedDiskPlaceholder, StringComparison.Ordinal);
            var classifiedTier = !remoteTombstone && !remoteSummaryOnlyEncrypted
                ? PrivacySensitivityClassifier.Classify(remote.Content, remote.Category).Tier
                : (!remoteTombstone && !string.IsNullOrWhiteSpace(remote.SearchSummary)
                    ? PrivacySensitivityClassifier.Classify(remote.SearchSummary, remote.Category).Tier
                    : declaredTier);
            var tier = (MemorySensitivityTier)Math.Max((int)declaredTier, (int)classifiedTier);

            if (tier == MemorySensitivityTier.L3_VaultSecret)
            {
                _db.AppendAudit("sync", "reject_l3_import", "blocked", $"Rejected L3 memory '{remote.Id}' from peer sync.");
                continue;
            }

            // V8.1 Defense in Depth: reject active/superseded/archived L1 & L2 items arriving outside E2EE envelope!
            if (!remoteTombstone && !sourceWasEncrypted && tier >= MemorySensitivityTier.L1_PersonalPreference)
            {
                var action = tier == MemorySensitivityTier.L2_SensitivePrivate
                    ? "reject_unencrypted_l2_import"
                    : "reject_unencrypted_l1_import";
                _db.AppendAudit("sync", action, "blocked", $"Rejected {tier} memory '{remote.Id}' from unencrypted sync envelope.");
                continue;
            }

            // Ensure effective classified tier is propagated before local encrypted storage (both L1 and L2)
            if (!remoteTombstone && tier >= MemorySensitivityTier.L1_PersonalPreference)
                remote.SensitivityTier = MemorySensitivityHelper.ToCode(tier);

            // Normalize all deserialized timestamps to UTC so Rust RFC3339 `+00:00` (parsed as Local by STJ)
            // compares identically against SQLite UTC ticks on every timezone!
            remote.CreatedAtUtc = NormalizeUtc(remote.CreatedAtUtc);
            remote.UpdatedAtUtc = NormalizeUtc(remote.UpdatedAtUtc);
            remote.ExpiresAtUtc = NormalizeUtc(remote.ExpiresAtUtc);
            remote.InvalidatedAtUtc = NormalizeUtc(remote.InvalidatedAtUtc);
            remote.LastCitedUtc = NormalizeUtc(remote.LastCitedUtc);
            remote.LastAccessedUtc = NormalizeUtc(remote.LastAccessedUtc);

            // Cross-device tombstone-wins by ContentHash (prevents resurrecting forgotten items under new IDs)
            if (!remoteTombstone && !string.IsNullOrWhiteSpace(remote.ContentHash) && localTombstoneHashes.Contains(remote.ContentHash))
                continue;

            var preparedRemote = PrepareRemoteForLocalStorage(remote, remoteTombstone);

            if (!localById.TryGetValue(remote.Id, out var local))
            {
                // V8.1.1 Round 5 P1-03/P1-04: Unknown-ID remote tombstones MUST emit IsForgetAction: true
                // so they ALWAYS commit atomically (never dropped by LWW!) AND enqueue pending_sidecar_deletes!
                ops.Add((preparedRemote, IsForgetAction: remoteTombstone, PreventRelearn: remote.PreventRelearn));
                localById[remote.Id] = preparedRemote;
                if (remoteTombstone && remote.PreventRelearn && !string.IsNullOrWhiteSpace(remote.ContentHash))
                    localTombstoneHashes.Add(remote.ContentHash);
                continue;
            }

            // Security invariant: PreventRelearn / forgotten tombstones ALWAYS win across devices!
            var localTombstone = local.PreventRelearn || string.Equals(local.Status, "forgotten", StringComparison.OrdinalIgnoreCase);

            if (remoteTombstone)
            {
                // V8.1.1 Round 4: Handle remote tombstones unconditionally so a newer weak remote
                // tombstone NEVER falls through to LWW upsert and downgrades a strong local tombstone,
                // while a strong remote tombstone (even older) upgrades a weak local tombstone.
                var upgradesLocalTombstone = remote.PreventRelearn
                    && (!local.PreventRelearn
                        || (string.IsNullOrWhiteSpace(local.ContentHash) && !string.IsNullOrWhiteSpace(remote.ContentHash)));
                if (!localTombstone || upgradesLocalTombstone)
                {
                    ops.Add((preparedRemote, IsForgetAction: true, PreventRelearn: remote.PreventRelearn || local.PreventRelearn));
                    localById[remote.Id] = preparedRemote;
                }
                // V8.1.1 Round 9 P1-04: Only add remote.ContentHash to localTombstoneHashes when the REMOTE
                // tombstone itself is strong (remote.PreventRelearn). Local strong tombstones already seeded
                // local.ContentHash above; never let a weak remote tombstone poison the strong blocklist with H2!
                if (remote.PreventRelearn && !string.IsNullOrWhiteSpace(remote.ContentHash))
                    localTombstoneHashes.Add(remote.ContentHash);
                continue;
            }

            if (localTombstone)
                continue;

            var remoteUtc = NormalizeUtc(remote.UpdatedAtUtc);
            var localUtc = NormalizeUtc(local.UpdatedAtUtc);
            if (remoteUtc > localUtc || (remoteUtc == localUtc && remote.Revision > local.Revision))
            {
                // V8.1.1 Round 4 P1-04: Pass raw remote.Revision into the atomic tx so UpsertMemoryItemInTx
                // evaluates BOTH the in-tx LWW tie-break AND the monotonic revision bump against LIVE state!
                preparedRemote.Revision = Math.Max(1, remote.Revision);

                ops.Add((preparedRemote, IsForgetAction: false, PreventRelearn: remote.PreventRelearn));
                localById[remote.Id] = preparedRemote;
            }
        }

        return ops;
    }

    internal static DateTime NormalizeUtc(DateTime dt)
        => dt.Kind == DateTimeKind.Unspecified
            ? DateTime.SpecifyKind(dt, DateTimeKind.Utc)
            : dt.ToUniversalTime();

    internal static DateTime? NormalizeUtc(DateTime? dt)
        => dt.HasValue ? NormalizeUtc(dt.Value) : null;

    private CanonicalMemoryItem PrepareRemoteForLocalStorage(CanonicalMemoryItem remote, bool isTombstone)
    {
        if (isTombstone)
            return BuildMinimalTombstoneForSync(remote);

        // V8.1.1 Round 5 P0-09: Sanitize peer scope_tags strictly against canonical domain allowlist
        // BEFORE building SearchSummary or persisting to SQLite/memory_fts!
        var canonicalScopes = PrivacySensitivityClassifier.ParseScopeTags(remote.ScopeTagsJson);
        remote.ScopeTagsJson = PrivacySensitivityClassifier.SerializeScopeTags(canonicalScopes);

        var tier = MemorySensitivityHelper.Parse(remote.SensitivityTier);
        var isSummaryOnlyEncrypted = remote.IsEncrypted
            || string.IsNullOrWhiteSpace(remote.Content)
            || string.Equals(remote.Content.Trim(), MemoryCryptoService.EncryptedDiskPlaceholder, StringComparison.Ordinal);
        if (tier == MemorySensitivityTier.L2_SensitivePrivate && _memoryCrypto != null)
        {
            if (!isSummaryOnlyEncrypted)
            {
                // V8.1.1 Round 4/12/13 P0-09: ALWAYS regenerate local SearchSummary & upgrade canonical scopes
                // from decrypted plaintext Content using the current strengthened classifier/redactor!
                var mergedPlainScopes = PrivacySensitivityClassifier.UnionCanonicalScopes(
                    canonicalScopes,
                    PrivacySensitivityClassifier.InferScopes(remote.Content, remote.Category));
                var summary = ReversiblePseudonymizer.BuildSafeSearchSummary(
                    remote.Content,
                    mergedPlainScopes);
                var encrypted = _memoryCrypto.PrepareForEncryptedStorage(remote, summary);
                encrypted.ScopeTagsJson = PrivacySensitivityClassifier.SerializeScopeTags(mergedPlainScopes);
                encrypted.EntitiesJson = JsonSerializer.Serialize(CanonicalMemoryManager.ExtractEntities(summary));
                return encrypted;
            }

            // V8.1.1 Round 13 P0-09: Summary-only E2EE rows (e.g. Rust Wire v2 carrying placeholder/empty
            // content without row-level `isEncrypted` bool) preserve encrypted state, upgrade canonical scopes
            // from SearchSummary, and rescrub SearchSummary + EntitiesJson!
            remote.IsEncrypted = true;
            remote.Content = MemoryCryptoService.EncryptedDiskPlaceholder;
            var mergedScopes = AssistantDatabase.MergeLegacyEncryptedScopes(remote.SearchSummary ?? "", remote.Category, canonicalScopes);
            remote.ScopeTagsJson = PrivacySensitivityClassifier.SerializeScopeTags(mergedScopes);
            var cleanSummary = AssistantDatabase.RescrubLegacyEncryptedSummary(remote.SearchSummary ?? "", mergedScopes);
            remote.SearchSummary = cleanSummary;
            remote.EntitiesJson = string.IsNullOrWhiteSpace(cleanSummary)
                ? "[]"
                : JsonSerializer.Serialize(CanonicalMemoryManager.ExtractEntities(cleanSummary));
            return remote;
        }

        if (isSummaryOnlyEncrypted && (remote.IsEncrypted || !string.IsNullOrWhiteSpace(remote.SearchSummary)))
        {
            remote.IsEncrypted = true;
            remote.Content = MemoryCryptoService.EncryptedDiskPlaceholder;
            var mergedScopes = AssistantDatabase.MergeLegacyEncryptedScopes(remote.SearchSummary ?? "", remote.Category, canonicalScopes);
            remote.ScopeTagsJson = PrivacySensitivityClassifier.SerializeScopeTags(mergedScopes);
            var cleanSummary = AssistantDatabase.RescrubLegacyEncryptedSummary(remote.SearchSummary ?? "", mergedScopes);
            remote.SearchSummary = cleanSummary;
            remote.EntitiesJson = string.IsNullOrWhiteSpace(cleanSummary)
                ? "[]"
                : JsonSerializer.Serialize(CanonicalMemoryManager.ExtractEntities(cleanSummary));
        }

        return remote;
    }

    /// <summary>
    /// V8.1.1 P0-06: L3 Vault secrets NEVER sync (not even under E2EE); plain sync allows ONLY L0.
    /// </summary>
    private static bool IsReminderAllowedForSync(ReminderItem reminder, bool encrypted)
    {
        var tier = PrivacySensitivityClassifier.Classify($"{reminder.Title}\n{reminder.Notes}", "reminder").Tier;
        if (tier == MemorySensitivityTier.L3_VaultSecret)
            return false;
        return encrypted || tier == MemorySensitivityTier.L0_General;
    }

    private static bool IsNoteAllowedForSync(ScratchNoteSyncEntry note, bool encrypted)
    {
        var tier = PrivacySensitivityClassifier.Classify($"{note.Title}\n{note.Content}", "note").Tier;
        if (tier == MemorySensitivityTier.L3_VaultSecret)
            return false;
        return encrypted || tier == MemorySensitivityTier.L0_General;
    }

    private List<ReminderItem> PlanReminderMergeOps(List<ReminderItem>? incoming, bool sourceWasEncrypted)
    {
        var ops = new List<ReminderItem>();
        if (incoming == null || incoming.Count == 0)
            return ops;

        var localById = _db.ListReminders(includeCompleted: true)
            .ToDictionary(r => r.Id, StringComparer.Ordinal);

        foreach (var remote in incoming)
        {
            if (string.IsNullOrWhiteSpace(remote.Id))
                continue;
            if (!IsReminderAllowedForSync(remote, sourceWasEncrypted))
                continue;

            remote.CreatedAtUtc = NormalizeUtc(remote.CreatedAtUtc);
            remote.UpdatedAtUtc = NormalizeUtc(remote.UpdatedAtUtc);
            remote.DueAtUtc = NormalizeUtc(remote.DueAtUtc);
            remote.SnoozedUntilUtc = NormalizeUtc(remote.SnoozedUntilUtc);

            if (!localById.TryGetValue(remote.Id, out var local) ||
                NormalizeUtc(remote.UpdatedAtUtc) > NormalizeUtc(local.UpdatedAtUtc))
            {
                ops.Add(remote);
                localById[remote.Id] = remote;
            }
        }
        return ops;
    }

    private (List<ConversationThreadRecord> Threads, List<ConversationMessageRecord> Messages) PlanConversationMergeOps(
        List<ConversationThreadRecord>? threads,
        List<ConversationMessageRecord>? messages)
    {
        var threadOps = new List<ConversationThreadRecord>();
        var msgOps = new List<ConversationMessageRecord>();
        var localThreads = _db.ListConversationThreads(limit: 500)
            .ToDictionary(t => t.Id, StringComparer.Ordinal);
        // V8.1.1 P0-06: Load ALL incognito thread IDs (no 500-row cap!) so large histories never miss one
        var incognitoIds = _db.ListAllIncognitoThreadIds();

        if (threads != null && threads.Count > 0)
        {
            foreach (var remote in threads)
            {
                if (string.IsNullOrWhiteSpace(remote.Id))
                    continue;
                if (remote.IsIncognito)
                {
                    incognitoIds.Add(remote.Id);
                    continue;
                }
                if (localThreads.TryGetValue(remote.Id, out var local) && local.IsIncognito)
                {
                    incognitoIds.Add(remote.Id);
                    continue;
                }

                remote.CreatedAtUtc = NormalizeUtc(remote.CreatedAtUtc);
                remote.UpdatedAtUtc = NormalizeUtc(remote.UpdatedAtUtc);
                if (local == null || NormalizeUtc(remote.UpdatedAtUtc) > NormalizeUtc(local.UpdatedAtUtc))
                {
                    threadOps.Add(remote);
                    localThreads[remote.Id] = remote;
                }
            }
        }

        if (messages != null && messages.Count > 0)
        {
            foreach (var msg in messages)
            {
                if (string.IsNullOrWhiteSpace(msg.Id) || string.IsNullOrWhiteSpace(msg.ThreadId))
                    continue;
                if (msg.IsIncognito || incognitoIds.Contains(msg.ThreadId))
                    continue;
                msg.CreatedAtUtc = NormalizeUtc(msg.CreatedAtUtc);
                // V9 Schema v11: ALWAYS stamp imported peer messages unknown trust (NULL, fail-closed)!
                msg.EvidenceTainted = null;
                msgOps.Add(msg);
            }
        }

        return (threadOps, msgOps);
    }

    private int MergeScratchNotes(List<ScratchNoteSyncEntry>? notes, bool sourceWasEncrypted)
    {
        if (notes == null || notes.Count == 0)
            return 0;

        var changed = 0;
        var notesDir = Path.Combine(_dataDir, "notes");
        Directory.CreateDirectory(notesDir);

        foreach (var remote in notes)
        {
            if (string.IsNullOrWhiteSpace(remote.Slug))
                continue;
            if (!IsNoteAllowedForSync(remote, sourceWasEncrypted))
                continue;

            var remoteUtc = NormalizeUtc(remote.UpdatedAtUtc);
            var local = _db.GetScratchNoteBySlug(remote.Slug);
            if (local == null || remoteUtc > NormalizeUtc(local.UpdatedAtUtc))
            {
                var safeSlug = SanitizeDeviceId(remote.Slug);
                var relPath = $"notes/{safeSlug}.md";
                var fullPath = Path.Combine(notesDir, $"{safeSlug}.md");
                File.WriteAllText(fullPath, remote.Content ?? "", Encoding.UTF8);

                var record = local ?? new ScratchNoteRecord
                {
                    NoteId = string.IsNullOrWhiteSpace(remote.NoteId) ? Guid.NewGuid().ToString("N") : remote.NoteId,
                    Slug = remote.Slug,
                    Title = remote.Title,
                    RelativePath = relPath,
                    CurrentVersion = 0
                };
                record.Title = remote.Title;
                record.CurrentVersion = Math.Max(record.CurrentVersion + 1, remote.Version);
                record.UpdatedAtUtc = remoteUtc;
                _db.SaveScratchNoteVersion(record, remote.Content ?? "");
                changed++;
            }
        }

        return changed;
    }

    private bool MergePersona(PersonaConfig remote, bool sourceWasEncrypted = true)
    {
        var local = _config.Config.Persona;
        var remoteUtc = NormalizeUtc(remote.UpdatedAtUtc);
        if (remoteUtc <= NormalizeUtc(local.UpdatedAtUtc))
            return false;

        local.PresetId = remote.PresetId;
        if (sourceWasEncrypted
            || PrivacySensitivityClassifier.Classify(remote.DisplayName ?? "").Tier == MemorySensitivityTier.L0_General)
        {
            local.DisplayName = remote.DisplayName ?? "";
        }
        // V8.1.1 Round 5 P0-06: Only merge free-text CustomSystemPrompt from E2EE envelopes
        if (sourceWasEncrypted)
            local.CustomSystemPrompt = remote.CustomSystemPrompt;
        local.UseRoleplayEmotes = remote.UseRoleplayEmotes;
        local.IncludePetStateInPrompt = remote.IncludePetStateInPrompt;
        local.UpdatedAtUtc = remoteUtc;
        _config.Save();
        return true;
    }

    /// <summary>
    /// Shared C# &amp; Rust Wire Format v2 Header AAD:
    /// UTF-8 bytes of `"{deviceId}|{schemaVersion}|{seq}|{(encrypted ? "true" : "false")}"`.
    /// </summary>
    internal static byte[] BuildEnvelopeAad(string deviceId, int schemaVersion, long seq, bool encrypted)
        => Encoding.UTF8.GetBytes($"{deviceId}|{schemaVersion}|{seq}|{(encrypted ? "true" : "false")}");

    internal static SyncEnvelope WrapEnvelope(
        string deviceId,
        string deviceName,
        SyncSnapshotPayload payload,
        bool encrypt,
        string passphrase,
        long seq = 1)
    {
        if (encrypt && string.IsNullOrWhiteSpace(deviceId))
            throw new ArgumentException("DeviceId is required for encrypted sync envelopes.", nameof(deviceId));

        var payloadJson = JsonSerializer.Serialize(payload, JsonOpts);
        var env = new SyncEnvelope
        {
            SchemaVersion = 2,
            DeviceId = deviceId,
            DeviceName = deviceName,
            ExportedAtUtc = DateTime.UtcNow,
            Seq = seq,
            EnvelopeAadVersion = 1,
            Encrypted = encrypt
        };

        if (!encrypt)
        {
            env.PayloadJson = payloadJson;
            return env;
        }

        var salt = RandomNumberGenerator.GetBytes(16);
        var nonce = RandomNumberGenerator.GetBytes(12);
        var key = Rfc2898DeriveBytes.Pbkdf2(passphrase, salt, Pbkdf2Iterations, HashAlgorithmName.SHA256, 32);
        var plainBytes = Encoding.UTF8.GetBytes(payloadJson);
        var cipherBytes = new byte[plainBytes.Length];
        var tag = new byte[16];
        var aad = BuildEnvelopeAad(env.DeviceId, env.SchemaVersion, env.Seq, env.Encrypted);

        using (var aes = new AesGcm(key, 16))
        {
            aes.Encrypt(nonce, plainBytes, cipherBytes, tag, aad);
        }

        env.SaltBase64 = Convert.ToBase64String(salt);
        env.NonceBase64 = Convert.ToBase64String(nonce);
        env.CiphertextBase64 = Convert.ToBase64String(cipherBytes);
        env.TagBase64 = Convert.ToBase64String(tag);
        return env;
    }

    internal static SyncSnapshotPayload? UnwrapEnvelope(SyncEnvelope envelope, string passphrase)
    {
        try
        {
            string json;
            if (!envelope.Encrypted)
            {
                json = envelope.PayloadJson;
            }
            else
            {
                if (string.IsNullOrWhiteSpace(passphrase))
                    return null;

                // V8.1.1 P0-07 Strict E2EE first-packet rule: EVERY encrypted envelope MUST carry
                // a non-empty authenticated DeviceId, header AAD (envelopeAadVersion >= 1), and seq >= 1.
                if (string.IsNullOrWhiteSpace(envelope.DeviceId) || envelope.EnvelopeAadVersion < 1 || envelope.Seq < 1)
                    return null;

                var salt = Convert.FromBase64String(envelope.SaltBase64);
                var nonce = Convert.FromBase64String(envelope.NonceBase64);
                var cipherBytes = Convert.FromBase64String(envelope.CiphertextBase64);
                var tag = Convert.FromBase64String(envelope.TagBase64);

                // Validate exact cryptographic parameter lengths BEFORE constructing AES-GCM!
                if (salt.Length != 16 || nonce.Length != 12 || tag.Length != 16)
                    return null;

                var key = Rfc2898DeriveBytes.Pbkdf2(passphrase, salt, Pbkdf2Iterations, HashAlgorithmName.SHA256, 32);
                var plainBytes = new byte[cipherBytes.Length];
                using (var aes = new AesGcm(key, 16))
                {
                    var aad = BuildEnvelopeAad(envelope.DeviceId, envelope.SchemaVersion, envelope.Seq, envelope.Encrypted);
                    aes.Decrypt(nonce, cipherBytes, tag, plainBytes, aad);
                }
                json = Encoding.UTF8.GetString(plainBytes);
            }

            return JsonSerializer.Deserialize<SyncSnapshotPayload>(json, JsonOpts);
        }
        catch
        {
            return null;
        }
    }

    private static string? ValidateSyncFolderPath(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
            return null;
        try
        {
            var full = Path.GetFullPath(path.Trim());
            if (Directory.Exists(full))
            {
                var di = new DirectoryInfo(full);
                if (di.Attributes.HasFlag(FileAttributes.ReparsePoint))
                    return null;
            }
            return full;
        }
        catch
        {
            return null;
        }
    }

    private static string? ReadLastNonEmptyLine(string path)
    {
        string? last = null;
        foreach (var line in File.ReadLines(path, Encoding.UTF8))
        {
            if (!string.IsNullOrWhiteSpace(line))
                last = line;
        }
        return last;
    }

    private static string SanitizeDeviceId(string raw)
    {
        var sb = new StringBuilder();
        foreach (var ch in raw ?? "")
        {
            if (char.IsLetterOrDigit(ch) || ch is '-' or '_')
                sb.Append(ch);
        }
        return sb.Length == 0 ? "device" : sb.ToString();
    }
}
