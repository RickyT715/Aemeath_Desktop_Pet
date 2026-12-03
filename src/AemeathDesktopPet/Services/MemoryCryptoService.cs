using System.Security.Cryptography;
using System.Text;
using AemeathDesktopPet.Models;

namespace AemeathDesktopPet.Services;

/// <summary>
/// Authenticated AES-256-GCM field-level encryption engine for L2 Sensitive Private memories,
/// pending L2 proposals, and MIRIX-2.0 L3 Knowledge Vault entries.
/// The 256-bit Data Encryption Key (DEK) is generated locally and sealed inside Windows DPAPI
/// (ISecretStore -> secrets.vault), so plaintext L2/L3 personal secrets never touch SQLite disk.
/// </summary>
public sealed class MemoryCryptoService
{
    private const int KeyBytes = 32;
    private const int NonceBytes = 12;
    private const int TagBytes = 16;

    public const string EncryptedDiskPlaceholder = "[Encrypted Private Memory]";
    public const int CurrentAadVersion = 1;

    private readonly ISecretStore _secretStore;
    private readonly object _keyLock = new();
    private byte[]? _cachedKey;
    private long _decryptCallCount;

    public long DecryptCallCount => Interlocked.Read(ref _decryptCallCount);

    public MemoryCryptoService(ISecretStore secretStore)
    {
        _secretStore = secretStore;
    }

    public static byte[] BuildAadBytes(string table, string id)
        => Encoding.UTF8.GetBytes($"{table}|{id}|v8");

    public (byte[] Ciphertext, string NonceB64, string TagB64) Encrypt(string plaintext)
    {
        var key = GetOrCreateKey();
        var plainBytes = Encoding.UTF8.GetBytes(plaintext ?? "");
        var nonce = RandomNumberGenerator.GetBytes(NonceBytes);
        var ciphertext = new byte[plainBytes.Length];
        var tag = new byte[TagBytes];

        using (var aes = new AesGcm(key, TagBytes))
        {
            aes.Encrypt(nonce, plainBytes, ciphertext, tag);
        }

        return (ciphertext, Convert.ToBase64String(nonce), Convert.ToBase64String(tag));
    }

    public (byte[] Ciphertext, string NonceB64, string TagB64, int AadVersion) EncryptWithAad(
        string plaintext,
        string table,
        string id)
    {
        var key = GetOrCreateKey();
        var plainBytes = Encoding.UTF8.GetBytes(plaintext ?? "");
        var nonce = RandomNumberGenerator.GetBytes(NonceBytes);
        var ciphertext = new byte[plainBytes.Length];
        var tag = new byte[TagBytes];
        var aad = BuildAadBytes(table, id);

        using (var aes = new AesGcm(key, TagBytes))
        {
            aes.Encrypt(nonce, plainBytes, ciphertext, tag, aad);
        }

        return (ciphertext, Convert.ToBase64String(nonce), Convert.ToBase64String(tag), CurrentAadVersion);
    }

    public string? Decrypt(byte[]? ciphertext, string? nonceB64, string? tagB64)
    {
        if (ciphertext == null || string.IsNullOrWhiteSpace(nonceB64) || string.IsNullOrWhiteSpace(tagB64))
            return null;

        Interlocked.Increment(ref _decryptCallCount);
        try
        {
            var key = GetOrCreateKey();
            var nonce = Convert.FromBase64String(nonceB64);
            var tag = Convert.FromBase64String(tagB64);
            var plainBytes = new byte[ciphertext.Length];

            using (var aes = new AesGcm(key, TagBytes))
            {
                aes.Decrypt(nonce, ciphertext, tag, plainBytes);
            }

            return Encoding.UTF8.GetString(plainBytes);
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// Decrypts AES-256-GCM ciphertext with row-bound AAD when aadVersion >= 1
    /// (`AAD = "{table}|{id}|v8"`), preventing cross-row ciphertext swapping.
    /// Legacy rows with aadVersion == 0 seamlessly fall back to empty AAD.
    /// </summary>
    public string? DecryptWithAad(
        byte[]? ciphertext,
        string? nonceB64,
        string? tagB64,
        string table,
        string id,
        int aadVersion)
    {
        if (aadVersion <= 0)
            return Decrypt(ciphertext, nonceB64, tagB64);

        if (ciphertext == null || string.IsNullOrWhiteSpace(nonceB64) || string.IsNullOrWhiteSpace(tagB64))
            return null;

        Interlocked.Increment(ref _decryptCallCount);
        try
        {
            var key = GetOrCreateKey();
            var nonce = Convert.FromBase64String(nonceB64);
            var tag = Convert.FromBase64String(tagB64);
            var plainBytes = new byte[ciphertext.Length];
            var aad = BuildAadBytes(table, id);

            using (var aes = new AesGcm(key, TagBytes))
            {
                aes.Decrypt(nonce, ciphertext, tag, plainBytes, aad);
            }

            return Encoding.UTF8.GetString(plainBytes);
        }
        catch
        {
            return null;
        }
    }

    public static string ComputeNormalizedContentHash(string? text)
    {
        var normalized = (text ?? "").Trim().ToLowerInvariant();
        if (string.IsNullOrEmpty(normalized))
            return "";
        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes(normalized));
        return Convert.ToHexString(bytes).ToLowerInvariant();
    }

    /// <summary>
    /// Prepares a disk-safe clone of an L2/L3 CanonicalMemoryItem with AAD-bound AES-256-GCM ciphertext
    /// (`aad_version=1`, `AAD="memory_items|{id}|v8"`) and a masked placeholder in the plaintext content column.
    /// </summary>
    public CanonicalMemoryItem PrepareForEncryptedStorage(CanonicalMemoryItem source, string safeSearchSummary)
    {
        var plaintext = source.Content ?? "";
        var (cipher, nonceB64, tagB64, aadVer) = EncryptWithAad(plaintext, "memory_items", source.Id);
        var contentHash = string.IsNullOrWhiteSpace(source.ContentHash)
            ? ComputeNormalizedContentHash(plaintext)
            : source.ContentHash;
        return new CanonicalMemoryItem
        {
            Id = source.Id,
            Category = source.Category,
            MemoryType = source.MemoryType,
            MemoryKey = source.MemoryKey,
            Content = EncryptedDiskPlaceholder,
            Confidence = source.Confidence,
            Importance = source.Importance,
            AccessCount = source.AccessCount,
            LastAccessedUtc = source.LastAccessedUtc,
            EntitiesJson = source.EntitiesJson,
            Provenance = source.Provenance,
            Revision = source.Revision,
            Status = source.Status,
            PreventRelearn = source.PreventRelearn,
            ExpiresAtUtc = source.ExpiresAtUtc,
            ValidFromUtc = source.ValidFromUtc,
            ValidUntilUtc = source.ValidUntilUtc,
            SupersededById = source.SupersededById,
            SensitivityTier = source.SensitivityTier,
            ScopeTagsJson = source.ScopeTagsJson,
            SceneKey = source.SceneKey,
            IsEncrypted = true,
            CiphertextBlob = cipher,
            NonceB64 = nonceB64,
            TagB64 = tagB64,
            SearchSummary = safeSearchSummary,
            EvidenceQuote = "",
            ContentHash = contentHash,
            TtlDays = source.TtlDays,
            AadVersion = aadVer,
            StabilityDays = source.StabilityDays,
            CitedUsedCount = source.CitedUsedCount,
            LastCitedUtc = source.LastCitedUtc,
            IsPinned = source.IsPinned,
            Polarity = source.Polarity,
            SpeakerSource = source.SpeakerSource,
            InvalidatedAtUtc = source.InvalidatedAtUtc,
            CreatedAtUtc = source.CreatedAtUtc,
            UpdatedAtUtc = source.UpdatedAtUtc
        };
    }

    public string ResolvePlaintextContent(CanonicalMemoryItem item)
    {
        if (!item.IsEncrypted)
            return item.Content ?? "";

        var decrypted = DecryptWithAad(item.CiphertextBlob, item.NonceB64, item.TagB64, "memory_items", item.Id, item.AadVersion);
        if (decrypted != null)
            return decrypted;

        return !string.IsNullOrWhiteSpace(item.SearchSummary)
            ? item.SearchSummary
            : EncryptedDiskPlaceholder;
    }

    public string? TryDecryptMemoryItem(CanonicalMemoryItem item)
    {
        if (!item.IsEncrypted)
            return item.Content ?? "";
        return DecryptWithAad(item.CiphertextBlob, item.NonceB64, item.TagB64, "memory_items", item.Id, item.AadVersion);
    }

    public void DecryptInPlace(CanonicalMemoryItem item)
    {
        if (!item.IsEncrypted)
            return;

        var decrypted = DecryptWithAad(item.CiphertextBlob, item.NonceB64, item.TagB64, "memory_items", item.Id, item.AadVersion);
        if (decrypted != null)
            item.Content = decrypted;
    }

    public void EncryptProposalInPlace(PendingMemoryProposal proposal, string maskedPreview)
    {
        var (cipher, nonceB64, tagB64, aadVer) = EncryptWithAad(proposal.ProposedContent ?? "", "pending_memory_proposals", proposal.Id);
        proposal.IsEncrypted = true;
        proposal.CiphertextBlob = cipher;
        proposal.NonceB64 = nonceB64;
        proposal.TagB64 = tagB64;
        proposal.AadVersion = aadVer;
        proposal.ProposedContent = maskedPreview;
    }

    public string ResolveProposalPlaintext(PendingMemoryProposal proposal)
    {
        if (!proposal.IsEncrypted)
            return proposal.ProposedContent ?? "";

        return DecryptWithAad(proposal.CiphertextBlob, proposal.NonceB64, proposal.TagB64, "pending_memory_proposals", proposal.Id, proposal.AadVersion)
            ?? proposal.ProposedContent
            ?? EncryptedDiskPlaceholder;
    }

    /// <summary>
    /// Returns authenticated plaintext for proposal approval; returns null if an encrypted
    /// proposal fails AES-256-GCM verification so a masked preview is never committed as plaintext.
    /// </summary>
    public string? TryDecryptProposalPlaintext(PendingMemoryProposal proposal)
    {
        if (!proposal.IsEncrypted)
            return proposal.ProposedContent ?? "";

        return DecryptWithAad(
            proposal.CiphertextBlob,
            proposal.NonceB64,
            proposal.TagB64,
            "pending_memory_proposals",
            proposal.Id,
            proposal.AadVersion);
    }

    public KnowledgeVaultEntry CreateEncryptedVaultEntry(string title, string category, string secretContent)
    {
        var id = Guid.NewGuid().ToString("N")[..12];
        var (cipher, nonceB64, tagB64, aadVer) = EncryptWithAad(secretContent, "knowledge_vault", id);
        return new KnowledgeVaultEntry
        {
            Id = id,
            Title = (title ?? "").Trim(),
            Category = string.IsNullOrWhiteSpace(category) ? "private_note" : category.Trim().ToLowerInvariant(),
            CiphertextBlob = cipher,
            NonceB64 = nonceB64,
            TagB64 = tagB64,
            AadVersion = aadVer,
            CreatedAtUtc = DateTime.UtcNow,
            UpdatedAtUtc = DateTime.UtcNow
        };
    }

    public string? UnlockVaultEntry(KnowledgeVaultEntry entry)
    {
        var plain = DecryptWithAad(entry.CiphertextBlob, entry.NonceB64, entry.TagB64, "knowledge_vault", entry.Id, entry.AadVersion);
        if (plain != null)
            entry.UnlockedPlaintext = plain;
        return plain;
    }

    private byte[] GetOrCreateKey()
    {
        lock (_keyLock)
        {
            if (_cachedKey != null)
                return _cachedKey;

            var stored = _secretStore.GetSecret(SecretKeys.MemoryDataEncryptionKey);
            if (!string.IsNullOrWhiteSpace(stored))
            {
                try
                {
                    var decoded = Convert.FromBase64String(stored);
                    if (decoded.Length == KeyBytes)
                    {
                        _cachedKey = decoded;
                        return _cachedKey;
                    }
                }
                catch
                {
                    // Fall through to regenerate valid 256-bit DEK
                }
            }

            _cachedKey = RandomNumberGenerator.GetBytes(KeyBytes);
            _secretStore.SetSecret(SecretKeys.MemoryDataEncryptionKey, Convert.ToBase64String(_cachedKey));
            return _cachedKey;
        }
    }
}
