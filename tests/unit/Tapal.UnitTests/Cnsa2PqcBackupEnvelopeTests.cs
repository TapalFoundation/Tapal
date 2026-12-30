// SPDX-License-Identifier: Apache-2.0
// Copyright (c) 2026 Tapal Foundation contributors.

using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Xml.Linq;
using Innvt.Framework.Contracts.Crypto;
using Tapal.Release;

namespace Tapal.UnitTests;

public sealed class Cnsa2PqcBackupEnvelopeTests
{
    private readonly BouncyCastlePqcCryptoProvider _crypto = new(preferNativeNet10: true);
    private readonly TapalPqcBackupEnvelopeService _service;

    public Cnsa2PqcBackupEnvelopeTests()
    {
        _service = new TapalPqcBackupEnvelopeService(_crypto);
    }

    [Fact]
    public void SealAndSign_TryVerifyAndOpen_RoundTripsWithInnvTke1MagicAndTapalBackupV1Context()
    {
        var kemSeed = _crypto.GenerateMlKem1024Seed64();
        var (kemPub, kemPriv) = _crypto.ImportMlKem1024FromSeed(kemSeed);
        var dsaSeed = _crypto.GenerateMlDsa87Seed32();
        var (dsaPub, dsaPriv) = _crypto.ImportMlDsa87FromSeed(dsaSeed);

        var plaintext = "{\"schemaVersion\":6,\"accounts\":[{\"accountId\":\"acc-1\",\"emailAddress\":\"alice@example.org\"}]}"u8.ToArray();
        var document = _service.SealAndSign(plaintext, kemPub, dsaPriv, dsaPub, TapalPqcBackupEnvelopeService.DefaultContext);

        Assert.Equal(TapalPqcBackupEnvelopeService.EnvelopeFormatVersion, document.FormatVersion);
        Assert.Equal(TapalPqcBackupEnvelopeService.KemAlgorithmName, document.KemAlgorithm);
        Assert.Equal(TapalPqcBackupEnvelopeService.KdfAlgorithmName, document.KdfAlgorithm);
        Assert.Equal(TapalPqcBackupEnvelopeService.AeadAlgorithmName, document.AeadAlgorithm);
        Assert.Equal(TapalPqcBackupEnvelopeService.SignatureAlgorithmName, document.SignatureAlgorithm);
        Assert.Equal(TapalPqcBackupEnvelopeService.DefaultContext, document.Context);

        var rawEnvelope = Convert.FromBase64String(document.EnvelopeBase64);
        Assert.StartsWith("INNVTKE1", Encoding.ASCII.GetString(rawEnvelope, 0, 8), StringComparison.Ordinal);

        var serialized = TapalPqcBackupEnvelopeService.SerializeEnvelopeJson(document);
        Assert.True(TapalPqcBackupEnvelopeService.TryDeserializeEnvelopeJson(serialized, out var roundTrippedDoc));
        Assert.NotNull(roundTrippedDoc);

        Assert.True(_service.TryVerifyAndOpen(roundTrippedDoc, kemPriv, dsaPub, out var opened, out var failure, TapalPqcBackupEnvelopeService.DefaultContext));
        Assert.Null(failure);
        Assert.Equal(plaintext, opened);

        // Seed-derived private key opens the same envelope cleanly.
        Assert.True(_service.TryVerifyAndOpen(roundTrippedDoc, kemSeed, dsaPub, out var openedWithSeed, out var seedFailure, TapalPqcBackupEnvelopeService.DefaultContext));
        Assert.Null(seedFailure);
        Assert.Equal(plaintext, openedWithSeed);
    }

    [Fact]
    public void TryVerifyAndOpen_RejectsWrongRecipientKey()
    {
        var (kemPub, _) = _crypto.GenerateMlKem1024KeyPair();
        var (_, wrongKemPriv) = _crypto.GenerateMlKem1024KeyPair();
        var (dsaPub, dsaPriv) = _crypto.GenerateSigningKeyPair(InnvtPqcSignatureAlgorithm.MlDsa87);

        var payload = "tapal-settings-payload"u8;
        var document = _service.SealAndSign(payload, kemPub, dsaPriv, dsaPub);

        Assert.False(_service.TryVerifyAndOpen(document, wrongKemPriv, dsaPub, out var opened, out var failure));
        Assert.Equal("mlkem1024_aesgcm_open_failed", failure);
        Assert.Empty(opened);
    }

    [Fact]
    public void TryVerifyAndOpen_RejectsWrongContextAndAadMismatch()
    {
        var (kemPub, kemPriv) = _crypto.GenerateMlKem1024KeyPair();
        var (dsaPub, dsaPriv) = _crypto.GenerateSigningKeyPair(InnvtPqcSignatureAlgorithm.MlDsa87);

        var payload = "tapal-settings-payload"u8;
        var document = _service.SealAndSign(payload, kemPub, dsaPriv, dsaPub, TapalPqcBackupEnvelopeService.DefaultContext);

        Assert.False(_service.TryVerifyAndOpen(document, kemPriv, dsaPub, out var wrongCtxOut, out var wrongCtxFailure, "tapal-backup-v2"));
        Assert.Equal("context_mismatch", wrongCtxFailure);
        Assert.Empty(wrongCtxOut);

        // Rewrite claimed context header without re-sealing or re-signing -> fails closed at signature verification.
        var forgedContextDoc = document with { Context = "tapal-backup-v2" };
        Assert.False(_service.TryVerifyAndOpen(forgedContextDoc, kemPriv, dsaPub, out var forgedOut, out var forgedFailure, "tapal-backup-v2"));
        Assert.Equal("mldsa87_signature_verification_failed", forgedFailure);
        Assert.Empty(forgedOut);
    }

    [Fact]
    public void TryVerifyAndOpen_RejectsSignerSubstitutionAndTamperedEnvelopeHeaderCiphertextOrSignature()
    {
        var (kemPub, kemPriv) = _crypto.GenerateMlKem1024KeyPair();
        var (dsaPub, dsaPriv) = _crypto.GenerateSigningKeyPair(InnvtPqcSignatureAlgorithm.MlDsa87);
        var (attackerDsaPub, attackerDsaPriv) = _crypto.GenerateSigningKeyPair(InnvtPqcSignatureAlgorithm.MlDsa87);

        var payload = "tapal-settings-sensitive-backup-entry"u8;
        var document = _service.SealAndSign(payload, kemPub, dsaPriv, dsaPub);

        // 1. Wrong expected signer public key rejected.
        Assert.False(_service.TryVerifyAndOpen(document, kemPriv, attackerDsaPub, out var wrongKeyOut, out var wrongKeyFailure));
        Assert.Equal("signer_public_key_mismatch", wrongKeyFailure);
        Assert.Empty(wrongKeyOut);

        // 2. Wrong header algorithm rejected.
        var badHeader = document with { KemAlgorithm = "ML-KEM-512" };
        Assert.False(_service.TryVerifyAndOpen(badHeader, kemPriv, dsaPub, out var badHeaderOut, out var badHeaderFailure));
        Assert.Equal("unsupported_envelope_algorithm_header", badHeaderFailure);
        Assert.Empty(badHeaderOut);

        // 3. Ciphertext flip across INNVTKE1 magic, KEM CT, GCM nonce/tag, and ciphertext body.
        var raw = Convert.FromBase64String(document.EnvelopeBase64);
        foreach (var offset in new[] { 0, 12, 8 + InnvtPqcConstants.MlKem1024CiphertextBytes + 2, 8 + InnvtPqcConstants.MlKem1024CiphertextBytes + 12 + 3, raw.Length - 1 })
        {
            var mutated = raw.ToArray();
            mutated[offset] ^= 0x01;
            var mutatedBase64 = Convert.ToBase64String(mutated);
            var mutatedDoc = document with
            {
                EnvelopeBase64 = mutatedBase64,
                EnvelopeSha512Hex = Convert.ToHexStringLower(_crypto.HashSha512(mutated))
            };
            Assert.False(_service.TryVerifyAndOpen(mutatedDoc, kemPriv, dsaPub, out var mutatedOut, out var mutatedFailure));
            Assert.Equal(offset == 0 ? "invalid_hybrid_envelope_magic" : "mldsa87_signature_verification_failed", mutatedFailure);
            Assert.Empty(mutatedOut);

            // Even if an attacker re-signs the mutated ciphertext with their own key, expected signer check fails closed.
            var attackerReSigned = _service.SealAndSign(payload, kemPub, attackerDsaPriv, attackerDsaPub);
            Assert.False(_service.TryVerifyAndOpen(attackerReSigned, kemPriv, dsaPub, out _, out var attackerFailure));
            Assert.Equal("signer_public_key_mismatch", attackerFailure);
        }

        // 4. Recomputed SHA-512 mismatch alone fails closed.
        var swappedDigestDoc = document with
        {
            EnvelopeSha512Hex = new string('0', 128)
        };
        Assert.False(_service.TryVerifyAndOpen(swappedDigestDoc, kemPriv, dsaPub, out var digestOut, out var digestFailure));
        Assert.Equal("envelope_sha512_mismatch", digestFailure);
        Assert.Empty(digestOut);

        // 5. ML-DSA-87 signature bit flip fails closed.
        var rawSig = Convert.FromBase64String(document.SignatureBase64);
        rawSig[128] ^= 0x40;
        var badSigDoc = document with { SignatureBase64 = Convert.ToBase64String(rawSig) };
        Assert.False(_service.TryVerifyAndOpen(badSigDoc, kemPriv, dsaPub, out var sigOut, out var sigFailure));
        Assert.Equal("mldsa87_signature_verification_failed", sigFailure);
        Assert.Empty(sigOut);
    }

    [Fact]
    public void SignDetachedManifest_VerifyRoundTripAndTamperRejection()
    {
        var (dsaPub, dsaPriv) = _crypto.GenerateSigningKeyPair(InnvtPqcSignatureAlgorithm.MlDsa87);
        var (otherPub, _) = _crypto.GenerateSigningKeyPair(InnvtPqcSignatureAlgorithm.MlDsa87);
        var manifestBytes = "{\"schemaVersion\":1,\"applicationId\":\"com.tapal.app\",\"provider\":\"customFolder\",\"cadence\":\"daily\"}"u8.ToArray();

        var signed = _service.SignDetachedManifest(manifestBytes, dsaPriv, dsaPub, TapalPqcBackupEnvelopeService.DefaultContext);
        var sigJson = TapalPqcBackupEnvelopeService.SerializeDetachedManifestSignatureJson(signed);
        Assert.True(TapalPqcBackupEnvelopeService.TryDeserializeDetachedManifestSignatureJson(sigJson, out var parsed));
        Assert.NotNull(parsed);

        Assert.True(_service.TryVerifyDetachedManifest(manifestBytes, parsed, dsaPub, out var okFailure));
        Assert.Null(okFailure);

        // Wrong signer key rejected.
        Assert.False(_service.TryVerifyDetachedManifest(manifestBytes, parsed, otherPub, out var keyFailure));
        Assert.Equal("signer_public_key_mismatch", keyFailure);

        // Wrong context rejected.
        Assert.False(_service.TryVerifyDetachedManifest(manifestBytes, parsed, dsaPub, out var ctxFailure, "wrong-context"));
        Assert.Equal("context_mismatch", ctxFailure);

        // Mutated manifest bytes rejected.
        var tamperedManifest = manifestBytes.ToArray();
        tamperedManifest[20] ^= 0x01;
        Assert.False(_service.TryVerifyDetachedManifest(tamperedManifest, parsed, dsaPub, out var tamperFailure));
        Assert.Equal("manifest_sha512_mismatch", tamperFailure);
    }

    [Fact]
    public void OssBoundaryAndCvePinsMatchStep10Contract()
    {
        var appRoot = FindAppRoot();
        var tapalRoot = Directory.GetParent(Directory.GetParent(appRoot)!.FullName)!.FullName;

        Assert.True(File.Exists(Path.Combine(tapalRoot, "AGENTS.md")));

        var packagesProps = File.ReadAllText(Path.Combine(appRoot, "Directory.Packages.props"));
        var packagesDoc = XDocument.Parse(packagesProps);
        Assert.Equal("true", packagesDoc.Root!.Descendants("CentralPackageTransitivePinningEnabled").Single().Value);
        Assert.Contains(
            packagesDoc.Root.Descendants("PackageVersion"),
            el => (string?)el.Attribute("Include") == "BouncyCastle.Cryptography" && (string?)el.Attribute("Version") == "2.7.0");
        Assert.Contains(
            packagesDoc.Root.Descendants("PackageVersion"),
            el => (string?)el.Attribute("Include") == "Microsoft.Bcl.Cryptography" && (string?)el.Attribute("Version") == "10.0.16");
        Assert.Contains(
            packagesDoc.Root.Descendants("PackageVersion"),
            el => (string?)el.Attribute("Include") == "Innvt.Framework.Contracts.Crypto");

        var frameworkProps = File.ReadAllText(Path.Combine(appRoot, "build", "Tapal.Framework.props"));
        Assert.Contains("OpenSource", frameworkProps, StringComparison.Ordinal);
        Assert.Contains("OfficialPackage", frameworkProps, StringComparison.Ordinal);
        Assert.Contains("LocalSource", frameworkProps, StringComparison.Ordinal);
        Assert.Contains("INNVT001", frameworkProps, StringComparison.Ordinal);
        Assert.Contains("INNVT004", frameworkProps, StringComparison.Ordinal);

        var publicExportCi = File.ReadAllText(Path.Combine(appRoot, ".github", "workflows", "public-export-ci.yml"));
        Assert.DoesNotContain("INNVT_FRAMEWORK_PUBLIC_SOURCE_ROOT", publicExportCi, StringComparison.Ordinal);
        Assert.Contains("InnvtFrameworkMode: OpenSource", publicExportCi, StringComparison.Ordinal);
    }

    private static string FindAppRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "Tapal.slnx")))
        {
            directory = directory.Parent;
        }

        return directory?.FullName ?? throw new DirectoryNotFoundException("Could not locate Tapal.slnx.");
    }
}
