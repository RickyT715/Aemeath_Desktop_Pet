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

    private readonly ISecretStore _secretStore;
    private readonly object _keyLock = new();
    private byte[]? _cachedKey;

    public MemoryCryptoService(ISecretStore secretStore)
    {
        _secretStore = secretStore;
    }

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

    public string? Decrypt(byte[]? ciphertext, string? nonceB64, string? tagB64)
    {
        if (ciphertext == null || string.IsNullOrWhiteSpace(nonceB64) || string.IsNullOrWhiteSpace(tagB64))
            return null;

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

    public static string ComputeNormalizedContentHash(string? text)
    {
        var normalized = (text ?? "").Trim().ToLowerInvariant();
        if (string.IsNullOrEmpty(normalized))
            return "";
        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes(normalized));
        return Convert.ToHexString(bytes).ToLowerInvariant();
    }

    /// <summary>
    /// Prepares a disk-safe clone of an L2/L3 CanonicalMemoryItem with AES-256-GCM ciphertext
    /// and a masked placeholder in the plaintext content column.
    /// </summary>
    public CanonicalMemoryItem PrepareForEncryptedStorage(CanonicalMemoryItem source, string safeSearchSummary)
    {
        var plaintext = source.Content ?? "";
        var (cipher, nonceB64, tagB64) = Encrypt(plaintext);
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
            CreatedAtUtc = source.CreatedAtUtc,
            UpdatedAtUtc = source.UpdatedAtUtc
        };
    }

    public string ResolvePlaintextContent(CanonicalMemoryItem item)
    {
        if (!item.IsEncrypted)
            return item.Content ?? "";

        var decrypted = Decrypt(item.CiphertextBlob, item.NonceB64, item.TagB64);
        if (decrypted != null)
            return decrypted;

        return !string.IsNullOrWhiteSpace(item.SearchSummary)
            ? item.SearchSummary
            : EncryptedDiskPlaceholder;
    }

    public void DecryptInPlace(CanonicalMemoryItem item)
    {
        if (!item.IsEncrypted)
            return;

        var decrypted = Decrypt(item.CiphertextBlob, item.NonceB64, item.TagB64);
        if (decrypted != null)
            item.Content = decrypted;
    }

    public void EncryptProposalInPlace(PendingMemoryProposal proposal, string maskedPreview)
    {
        var (cipher, nonceB64, tagB64) = Encrypt(proposal.ProposedContent ?? "");
        proposal.IsEncrypted = true;
        proposal.CiphertextBlob = cipher;
        proposal.NonceB64 = nonceB64;
        proposal.TagB64 = tagB64;
        proposal.ProposedContent = maskedPreview;
    }

    public string ResolveProposalPlaintext(PendingMemoryProposal proposal)
    {
        if (!proposal.IsEncrypted)
            return proposal.ProposedContent ?? "";

        return Decrypt(proposal.CiphertextBlob, proposal.NonceB64, proposal.TagB64)
            ?? proposal.ProposedContent
            ?? EncryptedDiskPlaceholder;
    }

    public KnowledgeVaultEntry CreateEncryptedVaultEntry(string title, string category, string secretContent)
    {
        var (cipher, nonceB64, tagB64) = Encrypt(secretContent);
        return new KnowledgeVaultEntry
        {
            Title = (title ?? "").Trim(),
            Category = string.IsNullOrWhiteSpace(category) ? "private_note" : category.Trim().ToLowerInvariant(),
            CiphertextBlob = cipher,
            NonceB64 = nonceB64,
            TagB64 = tagB64,
            CreatedAtUtc = DateTime.UtcNow,
            UpdatedAtUtc = DateTime.UtcNow
        };
    }

    public string? UnlockVaultEntry(KnowledgeVaultEntry entry)
    {
        var plain = Decrypt(entry.CiphertextBlob, entry.NonceB64, entry.TagB64);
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
