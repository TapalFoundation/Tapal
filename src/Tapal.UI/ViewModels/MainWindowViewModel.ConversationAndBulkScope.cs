// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.

using Tapal.App.Services;

namespace Tapal.App.ViewModels;

public sealed partial class MainWindowViewModel
{
    private TapalConversationAndBulkScopeService? conversationAndBulkScopeService;

    internal TapalConversationAndBulkScopeService ConversationAndBulkScope =>
        conversationAndBulkScopeService ??= new TapalConversationAndBulkScopeService();

    internal BulkActionScopeReceipt PreviewBulkActionScope(
        MailActionScopeKind scopeKind,
        BulkMailOperationKind operationKind,
        IReadOnlyList<BulkSelectionItemDescriptor> selectedItems) =>
        ConversationAndBulkScope.EvaluateBulkActionScope(scopeKind, operationKind, selectedItems);
}
