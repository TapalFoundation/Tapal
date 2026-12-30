// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.

namespace Tapal.IntegrationTests;

/// <summary>
/// Serializes SQLite, native keychain/credential, and large-scale benchmark fixtures that
/// contend on disk/CPU timeouts or shared SQLCipher/process resources when executed in parallel.
/// </summary>
[CollectionDefinition("TapalIntegrationHeavySequential", DisableParallelization = true)]
public sealed class IntegrationHeavySequentialCollection
{
}
