// SPDX-License-Identifier: Apache-2.0
// Copyright (c) 2026 Tapal Foundation contributors.

using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Innvt.Framework.Contracts.Crypto;

namespace Tapal.Release;

/// <summary>
/// Serialized CNSA 2.0 encrypted backup envelope pairing an <c>INNVTKE1</c> hybrid
/// (<c>ML-KEM-1024 + HKDF-SHA-512 + AES-256-GCM</c>) ciphertext with a domain-separated
/// FIPS 204 <c>ML-DSA-87</c> signature and SHA-512 ciphertext digest.
/// </summary>
public sealed record TapalPqcBackupEnvelopeDocument(
    string FormatVersion,
    string KemAlgorithm,
    string KdfAlgorithm,
    string AeadAlgorithm,
    string SignatureAlgorithm,
    string Context,
    DateTimeOffset SealedAtUtc,
    string EnvelopeBase64,
    string EnvelopeSha512Hex,
    string SignerPublicKeyBase64,
    string SignatureBase64);

/// <summary>
/// Detached CNSA 2.0 FIPS 204 <c>ML-DSA-87</c> signature sidecar for <c>innvt-backup.manifest.v1.json</c>.
/// </summary>
public sealed record TapalPqcDetachedManifestSignatureDocument(
    string FormatVersion,
    string SignatureAlgorithm,
    string DigestAlgorithm,
    string Context,
    DateTimeOffset SignedAtUtc,
    string ManifestSha512Hex,
    string SignerPublicKeyBase64,
    string SignatureBase64);

[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    WriteIndented = true)]
[JsonSerializable(typeof(TapalPqcBackupEnvelopeDocument))]
[JsonSerializable(typeof(TapalPqcDetachedManifestSignatureDocument))]
internal sealed partial class TapalPqcBackupJsonContext : JsonSerializerContext;

/// <summary>
/// Cross-platform NSA CNSA 2.0 backup envelope protection and manifest authentication
/// service backed by <see cref="IPqcCryptoProvider"/> (<see cref="BouncyCastlePqcCryptoProvider"/>).
/// </summary>
public sealed class TapalPqcBackupEnvelopeService
{
    public const string DefaultContext = "tapal-backup-v1";
    public const string EnvelopeMagic = "INNVTKE1";
    public const string EnvelopeFormatVersion = "tapal-pqc-backup-envelope-v1";
    public const string ManifestSignatureFormatVersion = "tapal-pqc-manifest-signature-v1";
    public const string ManifestSignatureFileName = "innvt-backup.manifest.v1.sig.json";

    public const string KemAlgorithmName = "ML-KEM-1024";
    public const string KdfAlgorithmName = "HKDF-SHA-512";
    public const string AeadAlgorithmName = "AES-256-GCM";
    public const string SignatureAlgorithmName = "ML-DSA-87";
    public const string DigestAlgorithmName = "SHA-512";

    private static readonly byte[] EnvelopeMagicBytes = Encoding.ASCII.GetBytes(EnvelopeMagic);
    private static readonly byte[] EnvelopeTranscriptPrefix = Encoding.UTF8.GetBytes("TAPAL-PQC-BACKUP-ENVELOPE-V1\0");
    private static readonly byte[] ManifestTranscriptPrefix = Encoding.UTF8.GetBytes("TAPAL-PQC-BACKUP-MANIFEST-V1\0");

    private readonly IPqcCryptoProvider _crypto;

    public TapalPqcBackupEnvelopeService(IPqcCryptoProvider? cryptoProvider = null)
    {
        _crypto = cryptoProvider ?? new BouncyCastlePqcCryptoProvider(preferNativeNet10: true);
    }

    public IPqcCryptoProvider CryptoProvider => _crypto;

    public TapalPqcBackupEnvelopeDocument SealAndSign(
        ReadOnlySpan<byte> plaintext,
        ReadOnlySpan<byte> recipientMlKem1024PublicKey,
        ReadOnlySpan<byte> signingMlDsa87PrivateKey,
        ReadOnlySpan<byte> signingMlDsa87PublicKey,
        string context = DefaultContext)
    {
        var (normalizedContext, contextBytes) = ValidateContext(context);
        if (recipientMlKem1024PublicKey.Length != InnvtPqcConstants.MlKem1024PublicKeyBytes)
        {
            throw new ArgumentException(
                $"Recipient ML-KEM-1024 public key must be {InnvtPqcConstants.MlKem1024PublicKeyBytes} bytes.",
                nameof(recipientMlKem1024PublicKey));
        }

        ValidateSigningKeyPairLengths(signingMlDsa87PrivateKey, signingMlDsa87PublicKey);

        var hybridEnvelope = _crypto.SealHybridEnvelope(recipientMlKem1024PublicKey, plaintext, contextBytes);
        var sha512Hex = Convert.ToHexStringLower(_crypto.HashSha512(hybridEnvelope));
        var transcript = BuildEnvelopeTranscript(contextBytes, hybridEnvelope, signingMlDsa87PublicKey);
        var signature = _crypto.Sign(
            InnvtPqcSignatureAlgorithm.MlDsa87,
            signingMlDsa87PrivateKey,
            transcript,
            contextBytes);

        return new TapalPqcBackupEnvelopeDocument(
            FormatVersion: EnvelopeFormatVersion,
            KemAlgorithm: KemAlgorithmName,
            KdfAlgorithm: KdfAlgorithmName,
            AeadAlgorithm: AeadAlgorithmName,
            SignatureAlgorithm: SignatureAlgorithmName,
            Context: normalizedContext,
            SealedAtUtc: DateTimeOffset.UtcNow,
            EnvelopeBase64: Convert.ToBase64String(hybridEnvelope),
            EnvelopeSha512Hex: sha512Hex,
            SignerPublicKeyBase64: Convert.ToBase64String(signingMlDsa87PublicKey),
            SignatureBase64: Convert.ToBase64String(signature));
    }

    public bool TryVerifyAndOpen(
        TapalPqcBackupEnvelopeDocument? envelope,
        ReadOnlySpan<byte> recipientMlKem1024PrivateKey,
        ReadOnlySpan<byte> expectedSigningMlDsa87PublicKey,
        out byte[] plaintext,
        out string? failureReason,
        string expectedContext = DefaultContext)
    {
        plaintext = [];
        failureReason = null;

        if (envelope is null)
        {
            failureReason = "missing_envelope";
            return false;
        }

        if (!string.Equals(envelope.FormatVersion, EnvelopeFormatVersion, StringComparison.Ordinal) ||
            !string.Equals(envelope.KemAlgorithm, KemAlgorithmName, StringComparison.Ordinal) ||
            !string.Equals(envelope.KdfAlgorithm, KdfAlgorithmName, StringComparison.Ordinal) ||
            !string.Equals(envelope.AeadAlgorithm, AeadAlgorithmName, StringComparison.Ordinal) ||
            !string.Equals(envelope.SignatureAlgorithm, SignatureAlgorithmName, StringComparison.Ordinal))
        {
            failureReason = "unsupported_envelope_algorithm_header";
            return false;
        }

        if (string.IsNullOrWhiteSpace(expectedContext))
        {
            failureReason = "invalid_expected_context";
            return false;
        }

        var normalizedExpectedContext = expectedContext.Trim();
        var contextBytes = Encoding.UTF8.GetBytes(normalizedExpectedContext);
        if (contextBytes.Length == 0 || contextBytes.Length > InnvtPqcConstants.MaxContextBytes)
        {
            failureReason = "invalid_expected_context";
            return false;
        }

        if (!string.Equals(envelope.Context, normalizedExpectedContext, StringComparison.Ordinal))
        {
            failureReason = "context_mismatch";
            return false;
        }

        if (expectedSigningMlDsa87PublicKey.Length != InnvtPqcConstants.MlDsa87PublicKeyBytes)
        {
            failureReason = "invalid_expected_signer_key_length";
            return false;
        }

        if (recipientMlKem1024PrivateKey.Length != InnvtPqcConstants.MlKem1024PrivateKeyBytes &&
            recipientMlKem1024PrivateKey.Length != InnvtPqcConstants.MlKem1024SeedBytes)
        {
            failureReason = "invalid_recipient_key_length";
            return false;
        }

        if (!TryDecodeBase64(envelope.EnvelopeBase64, out var hybridEnvelope) ||
            !TryDecodeBase64(envelope.SignerPublicKeyBase64, out var signerPublicKey) ||
            !TryDecodeBase64(envelope.SignatureBase64, out var signature))
        {
            failureReason = "malformed_base64_payload";
            return false;
        }

        if (hybridEnvelope.Length < InnvtPqcConstants.HybridEnvelopeHeaderBytes ||
            !hybridEnvelope.AsSpan(0, EnvelopeMagicBytes.Length).SequenceEqual(EnvelopeMagicBytes))
        {
            failureReason = "invalid_hybrid_envelope_magic";
            return false;
        }

        if (signerPublicKey.Length != InnvtPqcConstants.MlDsa87PublicKeyBytes ||
            !CryptographicOperations.FixedTimeEquals(signerPublicKey, expectedSigningMlDsa87PublicKey))
        {
            failureReason = "signer_public_key_mismatch";
            return false;
        }

        var computedSha512 = _crypto.HashSha512(hybridEnvelope);
        if (!TryDecodeHex(envelope.EnvelopeSha512Hex, out var declaredSha512) ||
            computedSha512.Length != declaredSha512.Length ||
            !CryptographicOperations.FixedTimeEquals(computedSha512, declaredSha512))
        {
            failureReason = "envelope_sha512_mismatch";
            return false;
        }

        var transcript = BuildEnvelopeTranscript(contextBytes, hybridEnvelope, signerPublicKey);
        if (signature.Length != InnvtPqcConstants.MlDsa87SignatureBytes ||
            !_crypto.Verify(InnvtPqcSignatureAlgorithm.MlDsa87, signerPublicKey, transcript, signature, contextBytes))
        {
            failureReason = "mldsa87_signature_verification_failed";
            return false;
        }

        if (!_crypto.TryOpenHybridEnvelope(recipientMlKem1024PrivateKey, hybridEnvelope, contextBytes, out var decrypted))
        {
            failureReason = "mlkem1024_aesgcm_open_failed";
            return false;
        }

        plaintext = decrypted;
        return true;
    }

    public TapalPqcDetachedManifestSignatureDocument SignDetachedManifest(
        ReadOnlySpan<byte> manifestUtf8Bytes,
        ReadOnlySpan<byte> signingMlDsa87PrivateKey,
        ReadOnlySpan<byte> signingMlDsa87PublicKey,
        string context = DefaultContext)
    {
        if (manifestUtf8Bytes.IsEmpty)
        {
            throw new ArgumentException("Manifest payload cannot be empty.", nameof(manifestUtf8Bytes));
        }

        var (normalizedContext, contextBytes) = ValidateContext(context);
        ValidateSigningKeyPairLengths(signingMlDsa87PrivateKey, signingMlDsa87PublicKey);

        var digest = _crypto.HashSha512(manifestUtf8Bytes);
        var transcript = BuildManifestTranscript(contextBytes, digest, signingMlDsa87PublicKey);
        var signature = _crypto.Sign(
            InnvtPqcSignatureAlgorithm.MlDsa87,
            signingMlDsa87PrivateKey,
            transcript,
            contextBytes);

        return new TapalPqcDetachedManifestSignatureDocument(
            FormatVersion: ManifestSignatureFormatVersion,
            SignatureAlgorithm: SignatureAlgorithmName,
            DigestAlgorithm: DigestAlgorithmName,
            Context: normalizedContext,
            SignedAtUtc: DateTimeOffset.UtcNow,
            ManifestSha512Hex: Convert.ToHexStringLower(digest),
            SignerPublicKeyBase64: Convert.ToBase64String(signingMlDsa87PublicKey),
            SignatureBase64: Convert.ToBase64String(signature));
    }

    public bool TryVerifyDetachedManifest(
        ReadOnlySpan<byte> manifestUtf8Bytes,
        TapalPqcDetachedManifestSignatureDocument? signatureDocument,
        ReadOnlySpan<byte> expectedSigningMlDsa87PublicKey,
        out string? failureReason,
        string expectedContext = DefaultContext)
    {
        failureReason = null;

        if (manifestUtf8Bytes.IsEmpty || signatureDocument is null)
        {
            failureReason = "missing_manifest_or_signature";
            return false;
        }

        if (!string.Equals(signatureDocument.FormatVersion, ManifestSignatureFormatVersion, StringComparison.Ordinal) ||
            !string.Equals(signatureDocument.SignatureAlgorithm, SignatureAlgorithmName, StringComparison.Ordinal) ||
            !string.Equals(signatureDocument.DigestAlgorithm, DigestAlgorithmName, StringComparison.Ordinal))
        {
            failureReason = "unsupported_manifest_signature_header";
            return false;
        }

        if (string.IsNullOrWhiteSpace(expectedContext))
        {
            failureReason = "invalid_expected_context";
            return false;
        }

        var normalizedExpectedContext = expectedContext.Trim();
        var contextBytes = Encoding.UTF8.GetBytes(normalizedExpectedContext);
        if (contextBytes.Length == 0 || contextBytes.Length > InnvtPqcConstants.MaxContextBytes)
        {
            failureReason = "invalid_expected_context";
            return false;
        }

        if (!string.Equals(signatureDocument.Context, normalizedExpectedContext, StringComparison.Ordinal))
        {
            failureReason = "context_mismatch";
            return false;
        }

        if (expectedSigningMlDsa87PublicKey.Length != InnvtPqcConstants.MlDsa87PublicKeyBytes)
        {
            failureReason = "invalid_expected_signer_key_length";
            return false;
        }

        if (!TryDecodeBase64(signatureDocument.SignerPublicKeyBase64, out var signerPublicKey) ||
            !TryDecodeBase64(signatureDocument.SignatureBase64, out var signature))
        {
            failureReason = "malformed_base64_signature";
            return false;
        }

        if (signerPublicKey.Length != InnvtPqcConstants.MlDsa87PublicKeyBytes ||
            !CryptographicOperations.FixedTimeEquals(signerPublicKey, expectedSigningMlDsa87PublicKey))
        {
            failureReason = "signer_public_key_mismatch";
            return false;
        }

        var computedDigest = _crypto.HashSha512(manifestUtf8Bytes);
        if (!TryDecodeHex(signatureDocument.ManifestSha512Hex, out var declaredDigest) ||
            computedDigest.Length != declaredDigest.Length ||
            !CryptographicOperations.FixedTimeEquals(computedDigest, declaredDigest))
        {
            failureReason = "manifest_sha512_mismatch";
            return false;
        }

        var transcript = BuildManifestTranscript(contextBytes, computedDigest, signerPublicKey);
        if (signature.Length != InnvtPqcConstants.MlDsa87SignatureBytes ||
            !_crypto.Verify(InnvtPqcSignatureAlgorithm.MlDsa87, signerPublicKey, transcript, signature, contextBytes))
        {
            failureReason = "mldsa87_signature_verification_failed";
            return false;
        }

        return true;
    }

    public static string SerializeEnvelopeJson(TapalPqcBackupEnvelopeDocument document)
    {
        ArgumentNullException.ThrowIfNull(document);
        return JsonSerializer.Serialize(document, TapalPqcBackupJsonContext.Default.TapalPqcBackupEnvelopeDocument);
    }

    public static bool TryDeserializeEnvelopeJson(string json, out TapalPqcBackupEnvelopeDocument? document)
    {
        document = null;
        if (string.IsNullOrWhiteSpace(json))
        {
            return false;
        }

        try
        {
            document = JsonSerializer.Deserialize(json, TapalPqcBackupJsonContext.Default.TapalPqcBackupEnvelopeDocument);
            return document is not null;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    public static string SerializeDetachedManifestSignatureJson(TapalPqcDetachedManifestSignatureDocument document)
    {
        ArgumentNullException.ThrowIfNull(document);
        return JsonSerializer.Serialize(
            document,
            TapalPqcBackupJsonContext.Default.TapalPqcDetachedManifestSignatureDocument);
    }

    public static bool TryDeserializeDetachedManifestSignatureJson(
        string json,
        out TapalPqcDetachedManifestSignatureDocument? document)
    {
        document = null;
        if (string.IsNullOrWhiteSpace(json))
        {
            return false;
        }

        try
        {
            document = JsonSerializer.Deserialize(
                json,
                TapalPqcBackupJsonContext.Default.TapalPqcDetachedManifestSignatureDocument);
            return document is not null;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static (string NormalizedContext, byte[] ContextBytes) ValidateContext(string context)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(context);
        var normalized = context.Trim();
        var bytes = Encoding.UTF8.GetBytes(normalized);
        if (bytes.Length == 0 || bytes.Length > InnvtPqcConstants.MaxContextBytes)
        {
            throw new ArgumentOutOfRangeException(
                nameof(context),
                $"Backup envelope context must be 1..{InnvtPqcConstants.MaxContextBytes} UTF-8 bytes.");
        }

        return (normalized, bytes);
    }

    private static void ValidateSigningKeyPairLengths(
        ReadOnlySpan<byte> signingMlDsa87PrivateKey,
        ReadOnlySpan<byte> signingMlDsa87PublicKey)
    {
        if (signingMlDsa87PublicKey.Length != InnvtPqcConstants.MlDsa87PublicKeyBytes)
        {
            throw new ArgumentException(
                $"Signing ML-DSA-87 public key must be {InnvtPqcConstants.MlDsa87PublicKeyBytes} bytes.",
                nameof(signingMlDsa87PublicKey));
        }

        if (signingMlDsa87PrivateKey.Length != InnvtPqcConstants.MlDsa87PrivateKeyBytes &&
            signingMlDsa87PrivateKey.Length != InnvtPqcConstants.MlDsa87SeedBytes)
        {
            throw new ArgumentException(
                $"Signing ML-DSA-87 private key must be {InnvtPqcConstants.MlDsa87PrivateKeyBytes} bytes (expanded) or {InnvtPqcConstants.MlDsa87SeedBytes} bytes (seed).",
                nameof(signingMlDsa87PrivateKey));
        }
    }

    private static byte[] BuildEnvelopeTranscript(
        ReadOnlySpan<byte> contextBytes,
        ReadOnlySpan<byte> hybridEnvelope,
        ReadOnlySpan<byte> signerPublicKey)
    {
        var total =
            EnvelopeTranscriptPrefix.Length +
            4 + contextBytes.Length +
            4 + hybridEnvelope.Length +
            4 + signerPublicKey.Length;
        var buffer = new byte[total];
        var span = buffer.AsSpan();
        var offset = 0;

        EnvelopeTranscriptPrefix.CopyTo(span[offset..]);
        offset += EnvelopeTranscriptPrefix.Length;

        WriteLengthPrefixed(span, ref offset, contextBytes);
        WriteLengthPrefixed(span, ref offset, hybridEnvelope);
        WriteLengthPrefixed(span, ref offset, signerPublicKey);
        return buffer;
    }

    private static byte[] BuildManifestTranscript(
        ReadOnlySpan<byte> contextBytes,
        ReadOnlySpan<byte> manifestSha512,
        ReadOnlySpan<byte> signerPublicKey)
    {
        var total =
            ManifestTranscriptPrefix.Length +
            4 + contextBytes.Length +
            4 + manifestSha512.Length +
            4 + signerPublicKey.Length;
        var buffer = new byte[total];
        var span = buffer.AsSpan();
        var offset = 0;

        ManifestTranscriptPrefix.CopyTo(span[offset..]);
        offset += ManifestTranscriptPrefix.Length;

        WriteLengthPrefixed(span, ref offset, contextBytes);
        WriteLengthPrefixed(span, ref offset, manifestSha512);
        WriteLengthPrefixed(span, ref offset, signerPublicKey);
        return buffer;
    }

    private static void WriteLengthPrefixed(Span<byte> destination, ref int offset, ReadOnlySpan<byte> value)
    {
        BinaryPrimitives.WriteInt32LittleEndian(destination.Slice(offset, 4), value.Length);
        offset += 4;
        value.CopyTo(destination.Slice(offset, value.Length));
        offset += value.Length;
    }

    private static bool TryDecodeBase64(string? value, out byte[] bytes)
    {
        bytes = [];
        if (string.IsNullOrWhiteSpace(value))
        {
            return false;
        }

        try
        {
            bytes = Convert.FromBase64String(value);
            return true;
        }
        catch (FormatException)
        {
            return false;
        }
    }

    private static bool TryDecodeHex(string? value, out byte[] bytes)
    {
        bytes = [];
        if (string.IsNullOrWhiteSpace(value) || value.Length != 128)
        {
            return false;
        }

        try
        {
            bytes = Convert.FromHexString(value);
            return true;
        }
        catch (FormatException)
        {
            return false;
        }
    }
}
