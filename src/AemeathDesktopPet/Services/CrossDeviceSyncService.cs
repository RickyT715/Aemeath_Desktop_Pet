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

                    var envelope = JsonSerializer.Deserialize<SyncEnvelope>(latestLine, JsonOpts);
                    if (envelope == null)
                        continue;

                    var payload = UnwrapEnvelope(envelope, sc.Passphrase);
                    if (payload == null)
                        continue;

                    peersRead++;
                    if (sc.SyncMemories)
                        impMem += MergeMemories(payload.Memories, sourceWasEncrypted: envelope.Encrypted);
                    if (sc.SyncReminders)
                        impRem += MergeReminders(payload.Reminders);
                    if (sc.SyncThreads)
                    {
                        var (tCount, mCount) = MergeConversations(payload.Threads, payload.Messages);
                        impThreads += tCount;
                        impMsgs += mCount;
                    }
                    if (sc.SyncNotes)
                        impNotes += MergeScratchNotes(payload.ScratchNotes);
                    if (sc.SyncPersona && payload.Persona != null)
                        personaUpdated |= MergePersona(payload.Persona);
                }

                // 2. Build & write our own device snapshot envelope (atomic temp-file replace)
                var localPayload = BuildLocalSnapshot(sc);
                var localEnvelope = WrapEnvelope(myDeviceId, myDeviceName, localPayload, sc.EncryptPayload, sc.Passphrase);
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

                // Always propagate forgotten / prevent_relearn tombstones (zero ciphertext, ContentHash only)
                if (string.Equals(item.Status, "forgotten", StringComparison.OrdinalIgnoreCase) || item.PreventRelearn)
                {
                    payload.Memories.Add(CloneForSync(item, item.IsEncrypted ? MemoryCryptoService.EncryptedDiskPlaceholder : item.Content, clearLocalCipher: true));
                    continue;
                }

                var decision = ContextualIntegrityGate.Evaluate(item, destination);
                if (decision.Action == EgressDecisionKind.Block)
                    continue;

                if (item.IsEncrypted)
                {
                    // Inside E2EE AES-256-GCM envelope: unwrap machine-local DPAPI ciphertext so peer re-encrypts with its own DEK
                    var plaintext = _memoryCrypto?.ResolvePlaintextContent(item);
                    if (string.IsNullOrWhiteSpace(plaintext) || plaintext == MemoryCryptoService.EncryptedDiskPlaceholder)
                        continue;
                    payload.Memories.Add(CloneForSync(item, plaintext, clearLocalCipher: true));
                }
                else
                {
                    payload.Memories.Add(item);
                }
            }
        }
        if (sc.SyncReminders)
            payload.Reminders = _db.ListReminders(includeCompleted: true);
        if (sc.SyncThreads)
        {
            payload.Threads = _db.ListConversationThreads(limit: 100);
            foreach (var t in payload.Threads)
                payload.Messages.AddRange(_db.ListConversationMessages(t.Id, limit: 200));
        }
        if (sc.SyncNotes)
            payload.ScratchNotes = _db.ListScratchNotesWithLatestContent();
        if (sc.SyncPersona)
        {
            var p = _config.Config.Persona;
            payload.Persona = new PersonaConfig
            {
                PresetId = p.PresetId,
                DisplayName = p.DisplayName,
                CustomSystemPrompt = p.CustomSystemPrompt,
                UseRoleplayEmotes = p.UseRoleplayEmotes,
                IncludePetStateInPrompt = p.IncludePetStateInPrompt,
                UpdatedAtUtc = p.UpdatedAtUtc
            };
        }
        return payload;
    }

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
        IsPinned = src.IsPinned,
        Polarity = src.Polarity,
        SpeakerSource = src.SpeakerSource,
        InvalidatedAtUtc = src.InvalidatedAtUtc,
        CreatedAtUtc = src.CreatedAtUtc,
        UpdatedAtUtc = src.UpdatedAtUtc
    };

    private int MergeMemories(List<CanonicalMemoryItem>? incoming, bool sourceWasEncrypted)
    {
        if (incoming == null || incoming.Count == 0)
            return 0;

        var changed = 0;
        var allLocal = _db.ListMemoryItems(statusFilter: null);
        var localById = allLocal.ToDictionary(m => m.Id, StringComparer.Ordinal);
        var localTombstoneHashes = new HashSet<string>(
            allLocal
                .Where(m => (m.PreventRelearn || string.Equals(m.Status, "forgotten", StringComparison.OrdinalIgnoreCase))
                            && !string.IsNullOrWhiteSpace(m.ContentHash))
                .Select(m => m.ContentHash),
            StringComparer.OrdinalIgnoreCase);

        foreach (var remote in incoming)
        {
            if (string.IsNullOrWhiteSpace(remote.Id))
                continue;

            var remoteTombstone = remote.PreventRelearn || string.Equals(remote.Status, "forgotten", StringComparison.OrdinalIgnoreCase);
            var declaredTier = MemorySensitivityHelper.Parse(remote.SensitivityTier);
            var classifiedTier = !remoteTombstone && !remote.IsEncrypted && !string.IsNullOrWhiteSpace(remote.Content)
                ? PrivacySensitivityClassifier.Classify(remote.Content, remote.Category).Tier
                : declaredTier;
            var tier = (MemorySensitivityTier)Math.Max((int)declaredTier, (int)classifiedTier);

            if (tier == MemorySensitivityTier.L3_VaultSecret)
            {
                _db.AppendAudit("sync", "reject_l3_import", "blocked", $"Rejected L3 memory '{remote.Id}' from peer sync.");
                continue;
            }

            // V8 Defense in Depth: reject active L2 items arriving outside AES-256-GCM E2EE envelope
            // (even if peer spoofed sensitivity_tier='L0' on L2 PII content!)
            if (!remoteTombstone && tier == MemorySensitivityTier.L2_SensitivePrivate && !sourceWasEncrypted)
            {
                _db.AppendAudit("sync", "reject_unencrypted_l2_import", "blocked", $"Rejected active L2 memory '{remote.Id}' from unencrypted sync envelope.");
                continue;
            }

            // Ensure effective classified tier is propagated before local encrypted storage
            if (!remoteTombstone && tier == MemorySensitivityTier.L2_SensitivePrivate)
                remote.SensitivityTier = "L2";

            // Cross-device tombstone-wins by ContentHash (prevents resurrecting forgotten L2 items under new IDs)
            if (!remoteTombstone && !string.IsNullOrWhiteSpace(remote.ContentHash) && localTombstoneHashes.Contains(remote.ContentHash))
                continue;

            var preparedRemote = PrepareRemoteForLocalStorage(remote, remoteTombstone);

            if (!localById.TryGetValue(remote.Id, out var local))
            {
                _db.UpsertMemoryItem(preparedRemote);
                localById[remote.Id] = preparedRemote;
                if (remoteTombstone && !string.IsNullOrWhiteSpace(remote.ContentHash))
                    localTombstoneHashes.Add(remote.ContentHash);
                changed++;
                continue;
            }

            // Security invariant: PreventRelearn / forgotten tombstones ALWAYS win across devices!
            var localTombstone = local.PreventRelearn || string.Equals(local.Status, "forgotten", StringComparison.OrdinalIgnoreCase);

            if (localTombstone && !remoteTombstone)
                continue;

            if (remoteTombstone && !localTombstone)
            {
                _db.ForgetMemoryItem(remote.Id, preventRelearn: remote.PreventRelearn);
                if (!string.IsNullOrWhiteSpace(remote.ContentHash))
                    localTombstoneHashes.Add(remote.ContentHash);
                changed++;
                continue;
            }

            if (remote.UpdatedAtUtc > local.UpdatedAtUtc || remote.Revision > local.Revision)
            {
                _db.UpsertMemoryItem(preparedRemote);
                changed++;
            }
        }

        return changed;
    }

    private CanonicalMemoryItem PrepareRemoteForLocalStorage(CanonicalMemoryItem remote, bool isTombstone)
    {
        if (isTombstone)
            return remote;

        var tier = MemorySensitivityHelper.Parse(remote.SensitivityTier);
        if (tier == MemorySensitivityTier.L2_SensitivePrivate && _memoryCrypto != null && !remote.IsEncrypted)
        {
            var scopes = PrivacySensitivityClassifier.ParseScopeTags(remote.ScopeTagsJson);
            var summary = string.IsNullOrWhiteSpace(remote.SearchSummary)
                ? ReversiblePseudonymizer.BuildSafeSearchSummary(remote.Content, scopes)
                : remote.SearchSummary;
            return _memoryCrypto.PrepareForEncryptedStorage(remote, summary);
        }

        return remote;
    }

    private int MergeReminders(List<ReminderItem>? incoming)
    {
        if (incoming == null || incoming.Count == 0)
            return 0;

        var changed = 0;
        var localById = _db.ListReminders(includeCompleted: true)
            .ToDictionary(r => r.Id, StringComparer.Ordinal);

        foreach (var remote in incoming)
        {
            if (string.IsNullOrWhiteSpace(remote.Id))
                continue;

            if (!localById.TryGetValue(remote.Id, out var local) || remote.UpdatedAtUtc > local.UpdatedAtUtc)
            {
                _db.UpsertReminder(remote);
                changed++;
            }
        }
        return changed;
    }

    private (int Threads, int Messages) MergeConversations(
        List<ConversationThreadRecord>? threads,
        List<ConversationMessageRecord>? messages)
    {
        var tChanged = 0;
        var mChanged = 0;

        if (threads != null && threads.Count > 0)
        {
            var localThreads = _db.ListConversationThreads(limit: 500)
                .ToDictionary(t => t.Id, StringComparer.Ordinal);
            foreach (var remote in threads)
            {
                if (string.IsNullOrWhiteSpace(remote.Id))
                    continue;
                if (!localThreads.TryGetValue(remote.Id, out var local) || remote.UpdatedAtUtc > local.UpdatedAtUtc)
                {
                    _db.UpsertConversationThread(remote);
                    tChanged++;
                }
            }
        }

        if (messages != null && messages.Count > 0)
        {
            foreach (var msg in messages)
            {
                if (string.IsNullOrWhiteSpace(msg.Id) || string.IsNullOrWhiteSpace(msg.ThreadId))
                    continue;
                if (_db.UpsertConversationMessageIfMissing(msg))
                    mChanged++;
            }
        }

        return (tChanged, mChanged);
    }

    private int MergeScratchNotes(List<ScratchNoteSyncEntry>? notes)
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

            var local = _db.GetScratchNoteBySlug(remote.Slug);
            if (local == null || remote.UpdatedAtUtc > local.UpdatedAtUtc)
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
                record.UpdatedAtUtc = remote.UpdatedAtUtc;
                _db.SaveScratchNoteVersion(record, remote.Content ?? "");
                changed++;
            }
        }

        return changed;
    }

    private bool MergePersona(PersonaConfig remote)
    {
        var local = _config.Config.Persona;
        if (remote.UpdatedAtUtc <= local.UpdatedAtUtc)
            return false;

        local.PresetId = remote.PresetId;
        local.DisplayName = remote.DisplayName;
        local.CustomSystemPrompt = remote.CustomSystemPrompt;
        local.UseRoleplayEmotes = remote.UseRoleplayEmotes;
        local.IncludePetStateInPrompt = remote.IncludePetStateInPrompt;
        local.UpdatedAtUtc = remote.UpdatedAtUtc;
        _config.Save();
        return true;
    }

    internal static SyncEnvelope WrapEnvelope(
        string deviceId,
        string deviceName,
        SyncSnapshotPayload payload,
        bool encrypt,
        string passphrase)
    {
        var payloadJson = JsonSerializer.Serialize(payload, JsonOpts);
        var env = new SyncEnvelope
        {
            SchemaVersion = 1,
            DeviceId = deviceId,
            DeviceName = deviceName,
            ExportedAtUtc = DateTime.UtcNow,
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

        using (var aes = new AesGcm(key, 16))
        {
            aes.Encrypt(nonce, plainBytes, cipherBytes, tag);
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
                var salt = Convert.FromBase64String(envelope.SaltBase64);
                var nonce = Convert.FromBase64String(envelope.NonceBase64);
                var cipherBytes = Convert.FromBase64String(envelope.CiphertextBase64);
                var tag = Convert.FromBase64String(envelope.TagBase64);
                var key = Rfc2898DeriveBytes.Pbkdf2(passphrase, salt, Pbkdf2Iterations, HashAlgorithmName.SHA256, 32);
                var plainBytes = new byte[cipherBytes.Length];
                using (var aes = new AesGcm(key, 16))
                {
                    aes.Decrypt(nonce, cipherBytes, tag, plainBytes);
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
